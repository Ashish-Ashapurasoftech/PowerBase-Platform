using System.Data;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Common.Models;
using PowerBase.Application.Pipelines;
using PowerBase.Application.Records;
using PowerBase.Domain.Entities;

namespace PowerBase.UnitTests.Pipelines;

/// <summary>A field of the record a Reference points at, read through the Reference: <c>{{trigger.fid_11.fid_6}}</c> (the parent's User
/// field) and <c>{{trigger.fid_11.fid_6.email}}</c> (that person's email) — Quickbase's <c>{{a.related_user_setting.email}}</c> on a
/// User-keyed relation, which PowerBase keeps as a Reference to the parent record.</summary>
public class PipelineReferenceParentTokenTests
{
    private static readonly AppTable Child = new() { Id = 100, AppId = 1, PublicId = Guid.NewGuid() };
    private static readonly AppTable Parent = new() { Id = 200, AppId = 1, PublicId = Guid.NewGuid() };

    private static List<AppField> ChildFields() => new()
    {
        new() { Id = 1, Fid = 6, Name = "Name", TypeCode = "Text", AppTableId = 100 },
        new() { Id = 3, Fid = 7, Name = "Notes", TypeCode = "Text", AppTableId = 100 },
        new() { Id = 4, Fid = 9, Name = "Assignee", TypeCode = "User", AppTableId = 100 },
        new() { Id = 5, Fid = 11, Name = "Related User Setting", TypeCode = "Reference", AppTableId = 100, Settings = "{\"relationshipId\":1,\"parentTableId\":200}" },
        new() { Id = 6, Fid = 12, Name = "Plain number", TypeCode = "Number", AppTableId = 100 },
        new() { Id = 7, Fid = 13, Name = "Client - Related User Setting", TypeCode = "Lookup", AppTableId = 100,
            Settings = "{\"relationshipId\":2,\"referenceFid\":14,\"sourceTableId\":300,\"sourceFid\":20,\"sourceTypeCode\":\"Reference\",\"resultTypeCode\":\"Reference\"}" },
        new() { Id = 8, Fid = 15, Name = "Client - Name", TypeCode = "Lookup", AppTableId = 100,
            Settings = "{\"relationshipId\":2,\"referenceFid\":14,\"sourceTableId\":300,\"sourceFid\":21,\"sourceTypeCode\":\"Text\",\"resultTypeCode\":\"Text\"}" },
    };

    private static List<AppField> ClientFields() => new()
    {
        new() { Id = 31, Fid = 20, Name = "Related User Setting", TypeCode = "Reference", AppTableId = 300, Settings = "{\"relationshipId\":3,\"parentTableId\":200}" },
        new() { Id = 32, Fid = 21, Name = "Name", TypeCode = "Text", AppTableId = 300 },
    };

    private static List<AppField> ParentFields() => new()
    {
        new() { Id = 21, Fid = 6, Name = "User", TypeCode = "User", AppTableId = 200 },
        new() { Id = 22, Fid = 8, Name = "Title", TypeCode = "Text", AppTableId = 200 },
    };

    private static async Task<IReadOnlyDictionary<long, object?>> RunAsync(string notesValue, string assigneeValue, string payload,
        Dictionary<long, Dictionary<string, object?>>? parentRows = null)
    {
        var recordRepo = Substitute.For<IRecordRepository>();
        var tableRepo = Substitute.For<IAppTableRepository>();
        var fieldRepo = Substitute.For<IAppFieldRepository>();
        var uow = Substitute.For<ITenantUnitOfWork>();
        var idempotency = Substitute.For<IPipelineStepIdempotencyRepository>();
        var interceptor = Substitute.For<IPipelineTriggerInterceptor>();
        var writeService = Substitute.For<IRecordWriteService>();
        var users = Substitute.For<IUserRepository>();
        users.GetNamesByIdsAsync(Arg.Any<IEnumerable<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, string> { [40021] = "Dipak Patel", [40022] = "Ronak Dhamsaniya" });
        users.GetByIdAsync(40021, Arg.Any<CancellationToken>()).Returns(new User { Id = 40021, Name = "dipak.p", FirstName = "Dipak", LastName = "Patel", Email = "dipak@example.com" });
        users.GetByIdAsync(40022, Arg.Any<CancellationToken>()).Returns(new User { Id = 40022, Name = "ronak.d", FirstName = "Ronak", LastName = "Dhamsaniya", Email = "ronak@example.com" });
        tableRepo.GetByPublicIdAsync(Child.PublicId, Arg.Any<CancellationToken>()).Returns(Child);
        tableRepo.GetByIdAsync(Parent.Id, Arg.Any<CancellationToken>()).Returns(Parent);
        fieldRepo.ListByTableAsync(Child.Id, Arg.Any<CancellationToken>()).Returns(ChildFields());
        fieldRepo.ListByTableAsync(Parent.Id, Arg.Any<CancellationToken>()).Returns(ParentFields());
        fieldRepo.ListByTableAsync(300, Arg.Any<CancellationToken>()).Returns(ClientFields());
        var rows = parentRows ?? new Dictionary<long, Dictionary<string, object?>>
        {
            [5] = new() { ["Id"] = 5L, ["f_6"] = 40021L, ["f_8"] = "Coordinator" },
            [6] = new() { ["Id"] = 6L, ["f_6"] = 40022L, ["f_8"] = "Rep" },
            [7] = new() { ["Id"] = 7L, ["f_6"] = null, ["f_8"] = null },
        };
        recordRepo.GetRowsByIdsAsync(Parent, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyList<long>>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyDictionary<long, IReadOnlyDictionary<string, object?>>)call.ArgAt<IReadOnlyList<long>>(2)
                .Where(rows.ContainsKey).ToDictionary(id => id, id => (IReadOnlyDictionary<string, object?>)rows[id]));
        uow.Transaction.Returns(Substitute.For<IDbTransaction>());
        idempotency.GetByExecutionKeyAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<byte[]>(), Arg.Any<IDbTransaction?>(), Arg.Any<CancellationToken>())
            .Returns((string?)null);
        var created = Guid.NewGuid();
        IReadOnlyDictionary<long, object?>? written = null;
        recordRepo.CreateAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Do<IReadOnlyDictionary<long, object?>>(v => written = v),
            Arg.Any<IDbTransaction>(), Arg.Any<CancellationToken>(), Arg.Any<Action<SearchIndexMessage>>()).Returns(created);
        recordRepo.GetActiveRecordIdByPublicIdAsync(Arg.Any<AppTable>(), created, Arg.Any<IDbTransaction>(), Arg.Any<CancellationToken>()).Returns(19L);

        var serviceProvider = Substitute.For<IServiceProvider>();
        serviceProvider.GetService(typeof(IUserRepository)).Returns(users);
        serviceProvider.GetService(typeof(IPipelineApiRequestDispatcher)).Returns(Substitute.For<IPipelineApiRequestDispatcher>());
        var engine = new PipelineEngine(
            Substitute.For<IPipelineRepository>(), recordRepo, writeService, tableRepo, fieldRepo,
            Substitute.For<IRelationshipRepository>(), Substitute.For<IEmailService>(), Substitute.For<IHttpClientFactory>(),
            Substitute.For<IFileStorageService>(), Options.Create(new PipelineExecutionOptions()),
            Substitute.For<ILogger<PipelineEngine>>(), interceptor, uow, Substitute.For<IPipelineAuditFormatter>(),
            Substitute.For<IQueryContext>(), Substitute.For<IServiceScopeFactory>(), serviceProvider,
            Substitute.For<IAdminRepository>(), Substitute.For<ITenantRepository>(), idempotency);

        var trigger = new PipelineStep { Id = 1, RefId = "trigger", Type = "trigger", Subtype = "record-added", ConfigJson = $"{{\"tableId\":\"{Child.PublicId}\"}}" };
        var create = new PipelineStep { Id = 2, RefId = "ref_create", Type = "action", Subtype = "create-record",
            ConfigJson = JsonSerializer.Serialize(new { TableId = Child.PublicId, FieldMappings = new[]
            {
                new { Field = "fid_7", Value = notesValue }, new { Field = "fid_9", Value = assigneeValue },
            } }) };
        var method = typeof(PipelineEngine).GetMethod("ExecuteStepWithServicesAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task<string>)method.Invoke(engine, new object[]
        {
            create, payload, new Dictionary<string, object> { ["_MessageId"] = Guid.NewGuid() }, new List<PipelineStep> { trigger, create },
            new Dictionary<string, object>(), 1L, new PipelineStepRun(), new List<PipelineEngine.RawStepAuditSnapshot>(), "step_1",
            recordRepo, tableRepo, fieldRepo, writeService, interceptor, uow, idempotency,
            Substitute.For<IFileStorageService>(), Substitute.For<IPipelineRecordSearchService>(), CancellationToken.None
        })!;
        return written!;
    }

    [Theory]
    [InlineData("email", "dipak@example.com")]
    [InlineData("first_name", "Dipak")]
    [InlineData("last_name", "Patel")]
    [InlineData("screen_name", "dipak.p")]
    [InlineData("id", "40021")]
    public async Task PersonOfTheParentRecord_ResolvesEachDetail(string detail, string expected)
    {
        var written = await RunAsync($"{{{{trigger.fid_11.fid_6.{detail}}}}}", "", "{\"trigger\":{\"fid_11\":5}}");
        Assert.Equal(expected, written[7]);
    }

    [Fact]
    public async Task ParentUserField_IntoAUserField_WritesTheUserId()
    {
        var written = await RunAsync("x", "{{trigger.fid_11.fid_6}}", "{\"trigger\":{\"fid_11\":6}}");
        Assert.Equal("40022", written[9]?.ToString());
    }

    [Fact]
    public async Task ParentUserField_IntoATextField_WritesThePersonsName()
    {
        var written = await RunAsync("{{trigger.fid_11.fid_6}}", "", "{\"trigger\":{\"fid_11\":5}}");
        Assert.Equal("Dipak Patel", written[7]);
    }

    [Fact]
    public async Task ParentTextField_ReadsTheParentsValue()
    {
        var written = await RunAsync("Role: {{trigger.fid_11.fid_8}} / {{trigger.fid_6}}", "", "{\"trigger\":{\"fid_11\":6,\"fid_6\":\"Ronak\"}}");
        Assert.Equal("Role: Rep / Ronak", written[7]);
    }

    [Fact]
    public async Task BlankReference_ReadsNothing()
    {
        var written = await RunAsync("{{trigger.fid_11.fid_6.email}}", "", "{\"trigger\":{\"fid_11\":null}}");
        Assert.False(written.ContainsKey(7));
    }

    [Fact]
    public async Task ParentWithNoPerson_ReadsNothing()
    {
        var written = await RunAsync("[{{trigger.fid_11.fid_6.email}}]", "", "{\"trigger\":{\"fid_11\":7}}");
        Assert.Equal("[]", written[7]);
    }

    [Fact]
    public async Task ParentRecordThatIsGone_ReadsNothing()
    {
        var written = await RunAsync("[{{trigger.fid_11.fid_8}}]", "", "{\"trigger\":{\"fid_11\":999}}");
        Assert.Equal("[]", written[7]);
    }

    [Fact]
    public async Task ParentFieldThatDoesNotExist_IsLeftAsWritten()
    {
        // Not a field of the parent table: the token is not one this feature reads, so it goes the usual way and fails to resolve.
        var written = await RunAsync("{{trigger.fid_11.fid_99}}", "", "{\"trigger\":{\"fid_11\":5}}");
        Assert.NotEqual("dipak@example.com", written.GetValueOrDefault(7)?.ToString());
    }

    [Fact]
    public async Task UserDetailOfAnOrdinaryUserField_StillWorks()
    {
        var written = await RunAsync("{{trigger.fid_9.email}}", "", "{\"trigger\":{\"fid_9\":40022}}");
        Assert.Equal("ronak@example.com", written[7]);
    }

    [Theory]
    [InlineData("{{trigger.fid_13.fid_6.email}}", "ronak@example.com")]
    [InlineData("{{trigger.fid_13.fid_6.first_name}}", "Ronak")]
    [InlineData("{{trigger.fid_13.fid_8}}", "Rep")]
    public async Task LookupOfAReference_ReadsThroughTheLookedUpParentRecord(string token, string expected)
    {
        var written = await RunAsync(token, "", "{\"trigger\":{\"fid_13\":6}}");
        Assert.Equal(expected, written[7]);
    }

    [Fact]
    public async Task LookupOfText_IsNotAReference()
    {
        var written = await RunAsync("[{{trigger.fid_15.fid_6.email}}]", "", "{\"trigger\":{\"fid_15\":6}}");
        Assert.NotEqual("[ronak@example.com]", written.GetValueOrDefault(7)?.ToString());
    }
}
