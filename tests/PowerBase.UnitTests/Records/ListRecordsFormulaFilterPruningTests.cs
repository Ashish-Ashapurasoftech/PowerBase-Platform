using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Records.Queries.ListRecords;
using PowerBase.Application.Relationships;
using PowerBase.Application.Reports;
using PowerBase.Domain.Entities;
using PowerBase.Formula;

namespace PowerBase.UnitTests.Records;

/// <summary>
/// A record list filtered on a calculated field streams every record of the table, so each batch of that stream must read and work out only
/// what the filter needs (the fields it names, what its formula reads, the reference column of a lookup it uses) — not every column, lookup,
/// summary and formula of the table. The requested page alone is then read again, in full, so it comes back exactly as before.
/// </summary>
public class ListRecordsFormulaFilterPruningTests
{
    private readonly AppTable _table = new() { Id = 17, PublicId = Guid.NewGuid(), Name = "Orders" };

    private static AppField Stored(int fid, string name, string type = "Text") =>
        new() { Id = fid, Fid = fid, Name = name, TypeCode = type, PhysicalColumnName = $"f_{fid}" };

    private static AppField Formula(int fid, string name, string expression) =>
        new() { Id = fid, Fid = fid, Name = name, TypeCode = "Formula_Text", Settings = $"{{\"expression\":{System.Text.Json.JsonSerializer.Serialize(expression)}}}" };

    // Name (6) is what the filter's formula reads; Note (8) and Other (9) are columns nothing in the filter touches.
    private readonly AppField _name = Stored(6, "Name");
    private readonly AppField _note = Stored(8, "Note");
    private readonly AppField _other = Stored(9, "Other");
    private readonly AppField _label = Formula(7, "Label", "[Name] & \"x\"");              // the formula the list is filtered on
    private readonly AppField _shout = Formula(10, "Shout", "[Note] & \"!\"");              // a formula the filter does not need
    private readonly AppField _parentName = new()                                         // a lookup the filter does not need
    {
        Id = 20, Fid = 20, Name = "ParentName", TypeCode = "Lookup",
        Settings = """{"relationshipId":7,"referenceFid":9,"sourceTableId":5,"sourceFid":21,"sourceTypeCode":"Text","resultTypeCode":"Text","displayAsLinkToParent":false}""",
    };

    private static IReadOnlyDictionary<string, object?> Row(long id, Guid publicId, string name, string note, string other) =>
        new Dictionary<string, object?> { ["Id"] = id, ["PublicId"] = publicId, ["f_6"] = name, ["f_8"] = note, ["f_9"] = other };

    private static FormulaProjector NewProjector()
    {
        var runtime = Substitute.For<IFormulaRuntimeContext>();
        runtime.UrlRoot.Returns(string.Empty);
        return new FormulaProjector(
            new FormulaEngine(), Substitute.For<IQueryContext>(), runtime,
            Substitute.For<IAppTableRepository>(), Substitute.For<IAppFieldRepository>(), Substitute.For<IRecordRepository>(),
            Substitute.For<IAppRepository>());
    }

    [Fact]
    public async Task A_formula_filter_streams_only_the_fields_it_needs_and_reads_the_page_in_full()
    {
        var all = new List<AppField> { _name, _note, _other, _label, _shout, _parentName };
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };

        var tableRepo = Substitute.For<IAppTableRepository>();
        var fieldRepo = Substitute.For<IAppFieldRepository>();
        var records = Substitute.For<IRecordRepository>();
        var enforcer = Substitute.For<IRolePermissionEnforcer>();
        var relational = Substitute.For<IRelationalProjector>();
        tableRepo.GetByPublicIdAsync(_table.PublicId).Returns(_table);
        fieldRepo.ListByTableAsync(_table.Id).Returns(all);
        enforcer.GetTableAccessAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(new TableAccessContext
            {
                Unrestricted = false, ViewScope = PowerBase.Domain.Constants.RecordScopes.AllRecords,
                VisibleFields = [_name, _note, _label, _shout],
                // Label contains "a": the formula has no column, so the list streams every record and tests the formula on each.
                ViewFilter = new FilterGroup { Logic = "and", Nodes = [new FilterNode { Condition = new FilterCondition { FieldId = 7, Operator = "contains", Value = "a" } }] },
            });

        var tableRows = new List<IReadOnlyDictionary<string, object?>>
        {
            Row(1, ids[0], "a1", "n1", "o1"),
            Row(2, ids[1], "b2", "n2", "o2"),
            Row(3, ids[2], "a3", "n3", "o3"),
        };
        // The stream asks for its batch by Id (once with rows, then an empty batch ends it) and the page is asked for again by PublicId.
        records.ListBatchAfterIdAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Is<long>(a => a == 0L), Arg.Any<int>(),
                Arg.Any<FilterGroup?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlySet<long>?>(), Arg.Any<long?>())
            .Returns(ci => Task.FromResult<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(
                tableRows.Select(r => (IReadOnlyDictionary<string, object?>)r.Where(kv => ci.ArgAt<IReadOnlyList<AppField>>(1)
                    .Any(f => f.PhysicalColumnName == kv.Key) || kv.Key is "Id" or "PublicId").ToDictionary(kv => kv.Key, kv => kv.Value)).ToList()));
        records.ListByPublicIdsAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyList<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(
                ci.ArgAt<IReadOnlyList<Guid>>(2).Select(id => tableRows.First(r => (Guid)r["PublicId"]! == id)).ToList()));
        relational.ProjectAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult<IReadOnlyList<IReadOnlyDictionary<long, object?>>>(
                ci.ArgAt<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(2).Select(_ => (IReadOnlyDictionary<long, object?>)new Dictionary<long, object?>()).ToList()));
        var handler = new ListRecordsQueryHandler(tableRepo, fieldRepo, records, enforcer, Substitute.For<IUserRepository>(), NewProjector(), relational);

        // Rows 1 and 3 match; the second page of one row is row 3.
        var result = await handler.HandleAsync(new ListRecordsQuery(_table.PublicId, 2, 1));

        result.TotalCount.Should().Be(2);
        result.Items.Should().ContainSingle();
        var item = result.Items[0];
        item.Id.Should().Be(ids[2]);
        item.Fields["7"].Should().Be("a3x");                 // the filter's own formula
        item.Fields["10"].Should().Be("n3!");                // a formula the stream skipped, worked out for the page after all
        item.Fields["6"].Should().Be("a3");
        item.Fields["8"].Should().Be("n3");

        // The stream's read: the column the filter's formula reads, and not the ones nothing in the filter touches.
        var streamRead = records.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IRecordRepository.ListBatchAfterIdAsync))
            .Select(c => (IReadOnlyList<AppField>)c.GetArguments()[1]!).First();
        streamRead.Select(f => f.Fid).Should().Contain(6).And.NotContain([8, 9]);

        // The relational projector is not asked for the unrelated lookup while streaming, and is for the page.
        var projections = relational.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IRelationalProjector.ProjectAsync))
            .Select(c => (IReadOnlyList<AppField>)c.GetArguments()[1]!).ToList();
        projections.Should().HaveCount(2);
        projections[0].Should().NotContain(f => f.Fid == 20);
        projections[1].Should().Contain(f => f.Fid == 20);

        // The page: only the one record asked for, read with every column.
        var pageReads = records.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IRecordRepository.ListByPublicIdsAsync)).ToList();
        pageReads.Should().ContainSingle();
        ((IReadOnlyList<Guid>)pageReads[0].GetArguments()[2]!).Should().Equal(ids[2]);
        ((IReadOnlyList<AppField>)pageReads[0].GetArguments()[1]!).Select(f => f.Fid).Should().Contain([6, 8, 9]);
    }
}
