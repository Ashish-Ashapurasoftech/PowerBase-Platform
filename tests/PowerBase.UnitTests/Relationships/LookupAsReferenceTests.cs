using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Common.Models;
using PowerBase.Application.Relationships;
using PowerBase.Domain.Entities;
using PowerBase.Domain.FieldSettings;
using PowerBase.Formula;

namespace PowerBase.UnitTests.Relationships;

/// <summary>
/// A child Lookup used as the reference field of another relationship (Quickbase: a lookup as the reference). The Lookup stays a
/// Lookup; a hidden calculated Reference (ReferenceSettings.SourceLookupFid) holds the parent whose key equals the Lookup's value.
/// Child = Purchases; the Lookup "Client - Name" pulls Clients.Name through "Related Client"; the new parent = Departments.
/// </summary>
public class LookupAsReferenceTests
{
    private const long ClientTableId = 200;
    private const long DepartmentTableId = 100;
    private const int UpstreamRefFid = 6;   // Purchases.Related Client
    private const int LookupFid = 7;        // Purchases.Client - Name
    private const int HiddenRefFid = 8;     // Purchases.Client - Name (reference)
    private const int OriginalFid = 9;

    private static readonly JsonSerializerOptions Camel = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly IRecordRepository _recordRepo = Substitute.For<IRecordRepository>();
    private readonly IRelationshipRepository _relRepo = Substitute.For<IRelationshipRepository>();
    private readonly FormulaEngine _engine = new();

    private readonly AppTable _child = new() { Id = 77, AppId = 10, PublicId = Guid.NewGuid(), Name = "Purchases" };
    private readonly AppTable _clients = new() { Id = ClientTableId, AppId = 10, PublicId = Guid.NewGuid(), Name = "Clients" };
    private readonly AppTable _departments = new() { Id = DepartmentTableId, AppId = 10, PublicId = Guid.NewGuid(), Name = "Departments", KeyFieldId = 501 };

    private static readonly AppField ClientName = new() { Id = 300, Fid = 30, Name = "Name", TypeCode = "Text", PhysicalColumnName = "f_30" };

    private static AppField Lookup(int? usedAsReferenceFid = null, string sourceTypeCode = "Text") => new()
    {
        Id = 70, Fid = LookupFid, Name = "Client - Name", TypeCode = "Lookup",
        Settings = JsonSerializer.Serialize(new LookupSettings
        {
            RelationshipId = 3, ReferenceFid = UpstreamRefFid, SourceTableId = ClientTableId, SourceFid = 30,
            SourceTypeCode = sourceTypeCode, ResultTypeCode = sourceTypeCode, UsedAsReferenceFid = usedAsReferenceFid,
        }, Camel),
    };

    private static List<AppField> ChildFields(string? upstreamFormula = null) =>
    [
        new() { Id = 60, Fid = UpstreamRefFid, Name = "Related Client", TypeCode = "Reference", PhysicalColumnName = "f_6",
            Settings = JsonSerializer.Serialize(new ReferenceSettings { RelationshipId = 3, ParentTableId = ClientTableId, FormulaExpression = upstreamFormula }, Camel) },
        Lookup(HiddenRefFid),
        new() { Id = 80, Fid = HiddenRefFid, Name = "Client - Name (reference)", TypeCode = "Reference", PhysicalColumnName = "f_8", IsHidden = true,
            Settings = JsonSerializer.Serialize(new ReferenceSettings
            {
                RelationshipId = 5, ParentTableId = DepartmentTableId, SourceLookupFid = LookupFid, OriginalFid = OriginalFid,
            }, Camel) },
        new() { Id = 90, Fid = OriginalFid, Name = "Client - Name (reference) (original)", TypeCode = "Text", PhysicalColumnName = "f_9", IsHidden = true },
    ];

    public LookupAsReferenceTests()
    {
        _tableRepo.GetByIdAsync(ClientTableId, Arg.Any<CancellationToken>()).Returns(_clients);
        _tableRepo.GetByIdAsync(DepartmentTableId, Arg.Any<CancellationToken>()).Returns(_departments);
        _tableRepo.ListAliasesByAppAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new List<AppTableAliasDto>());
        _relRepo.GetByIdAsync(5, Arg.Any<CancellationToken>()).Returns(new Relationship { Id = 5, ParentTableId = DepartmentTableId, ChildTableId = 77 });
        _fieldRepo.ListByTableAsync(ClientTableId, Arg.Any<CancellationToken>()).Returns(new List<AppField> { ClientName });
        var key = new AppField { Id = 501, Fid = 20, Name = "Department Name", TypeCode = "Text", PhysicalColumnName = "f_20" };
        _fieldRepo.ListByTableAsync(DepartmentTableId, Arg.Any<CancellationToken>()).Returns(new List<AppField> { key });

        // Clients 11 = "it", 12 = "Account"; Departments: "IT" = 1.
        _recordRepo.GetRowsByIdsAsync(_clients, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var all = new Dictionary<long, IReadOnlyDictionary<string, object?>>
                {
                    [11] = new Dictionary<string, object?> { ["f_30"] = "it" },
                    [12] = new Dictionary<string, object?> { ["f_30"] = "Account" },
                };
                var ids = ci.Arg<IReadOnlyCollection<long>>();
                return (IReadOnlyDictionary<long, IReadOnlyDictionary<string, object?>>)all.Where(p => ids.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value);
            });
        _recordRepo.GetIdsByColumnValuesAsync(_departments, "f_20", Arg.Any<IReadOnlyCollection<object>>(), Arg.Any<CancellationToken>())
            .Returns(ci => ci.Arg<IReadOnlyCollection<object>>().Any(v => string.Equals(v as string, "IT", StringComparison.OrdinalIgnoreCase))
                ? new Dictionary<object, long> { ["IT"] = 1 }
                : new Dictionary<object, long>());
    }

    private Task<Dictionary<long, object?>> Resolve(List<AppField> fields, long? clientId, IReadOnlyCollection<long>? written = null) =>
        CalculatedReferenceResolver.ResolveAsync(_child, fields, new Dictionary<long, object?> { [UpstreamRefFid] = clientId }, written,
            _tableRepo, _fieldRepo, _recordRepo, _relRepo, _engine, CancellationToken.None);

    [Fact]
    public void CalculatedFields_IncludesTheLookupMadeReference()
    {
        CalculatedReferenceResolver.CalculatedFields(ChildFields()).Select(c => c.Field.Fid).Should().Equal(HiddenRefFid);
        CalculatedReferenceResolver.IsCalculatedField(ChildFields()[2]).Should().BeTrue();
        CalculatedReferenceResolver.IsCalculatedField(ChildFields()[0]).Should().BeFalse();
    }

    [Fact]
    public void WithoutCalculated_DropsAValueSentForTheHiddenReference()
    {
        var kept = CalculatedReferenceResolver.WithoutCalculated(ChildFields(),
            new Dictionary<long, object?> { [UpstreamRefFid] = 11L, [HiddenRefFid] = 999L });

        kept.Keys.Should().Equal(UpstreamRefFid);
    }

    [Fact]
    public async Task Resolve_LookupValueMatchesAParentKey_LinksIt_IgnoringCase()
    {
        var result = await Resolve(ChildFields(), 11);

        result[HiddenRefFid].Should().Be(1L);
        result.Should().ContainKey(OriginalFid).WhoseValue.Should().BeNull();
    }

    [Fact]
    public async Task Resolve_NoParentHasTheLookupValue_KeepsItInTheOriginalField()
    {
        var result = await Resolve(ChildFields(), 12);

        result[HiddenRefFid].Should().BeNull();
        result[OriginalFid].Should().Be("Account");
    }

    [Fact]
    public async Task Resolve_UpstreamReferenceBlank_ClearsTheParent()
    {
        var result = await Resolve(ChildFields(), null);

        result[HiddenRefFid].Should().BeNull();
        result.Should().ContainKey(OriginalFid).WhoseValue.Should().BeNull();
    }

    [Fact]
    public async Task Resolve_UpdateThatDoesNotTouchTheUpstreamReference_LeavesItAlone()
    {
        var result = await Resolve(ChildFields(), 11, written: [99]);

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task Resolve_UpdateOfTheUpstreamReference_WorksItOutAgain()
    {
        var result = await Resolve(ChildFields(), 11, written: [UpstreamRefFid]);

        result[HiddenRefFid].Should().Be(1L);
    }

    [Fact]
    public async Task ResolveRows_UsesEachRowsUpstreamParent()
    {
        var rows = new List<IReadOnlyDictionary<string, object?>>
        {
            new Dictionary<string, object?> { ["Id"] = 1L, ["f_6"] = 11L },
            new Dictionary<string, object?> { ["Id"] = 2L, ["f_6"] = 12L },
            new Dictionary<string, object?> { ["Id"] = 3L, ["f_6"] = DBNull.Value },
        };
        var fields = ChildFields();
        var keyTexts = new Dictionary<long, string>();

        var result = await CalculatedReferenceResolver.ResolveRowsAsync(_child, fields,
            JsonSerializer.Deserialize<ReferenceSettings>(fields[2].Settings!, Camel)!, rows,
            _tableRepo, _fieldRepo, _recordRepo, _relRepo, _engine, CancellationToken.None, keyTextByRow: keyTexts);

        result.Should().BeEquivalentTo(new Dictionary<long, long?> { [1] = 1, [2] = null, [3] = null });
        keyTexts.Should().BeEquivalentTo(new Dictionary<long, string> { [1] = "it", [2] = "Account" });
    }

    [Fact]
    public async Task FindProblem_AllowsAMatchingStoredLookup()
    {
        var fields = ChildFields();
        fields[1] = Lookup();

        (await LookupAsReference.FindProblemAsync(fields[1], fields, "Text", _fieldRepo, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task FindProblem_RefusesALookupAlreadyUsedAsReference()
    {
        var fields = ChildFields();

        (await LookupAsReference.FindProblemAsync(fields[1], fields, "Text", _fieldRepo, CancellationToken.None))
            .Should().Contain("already the reference");
    }

    [Fact]
    public async Task FindProblem_RefusesATypeThatDoesNotSuitTheKey()
    {
        var fields = ChildFields();
        fields[1] = Lookup();

        (await LookupAsReference.FindProblemAsync(fields[1], fields, "Date", _fieldRepo, CancellationToken.None))
            .Should().Contain("does not match");
    }

    [Fact]
    public async Task FindProblem_RefusesALookupThroughACalculatedReference()
    {
        var fields = ChildFields(upstreamFormula: "[Code]");
        fields[1] = Lookup();

        (await LookupAsReference.FindProblemAsync(fields[1], fields, "Text", _fieldRepo, CancellationToken.None))
            .Should().Contain("calculated reference");
    }

    [Fact]
    public async Task FindProblem_RefusesALookupOfAFormula()
    {
        _fieldRepo.ListByTableAsync(ClientTableId, Arg.Any<CancellationToken>()).Returns(new List<AppField>
        {
            new() { Id = 300, Fid = 30, Name = "Name", TypeCode = "Formula_Text" },
        });
        var fields = ChildFields();
        fields[1] = Lookup();

        (await LookupAsReference.FindProblemAsync(fields[1], fields, "Text", _fieldRepo, CancellationToken.None))
            .Should().Contain("holds what the user types");
    }

    [Fact]
    public async Task DeleteGuard_RefusesDeletingALookupUsedAsReference()
    {
        _relRepo.ListByTableAsync(_child.Id, Arg.Any<CancellationToken>()).Returns(new List<Relationship> { new() { Id = 5, ReferenceFieldId = 80 } });

        var act = () => RelationshipKeyFieldDeleteGuard.EnsureNotRelationshipKeyAsync(_child, [ChildFields()[1]], _relRepo, CancellationToken.None);

        (await act.Should().ThrowAsync<PowerBase.Domain.Exceptions.ConflictException>()).WithMessage("*reference field of a relationship*");
    }

    [Fact]
    public async Task DeleteGuard_AllowsAPlainLookup()
    {
        _relRepo.ListByTableAsync(_child.Id, Arg.Any<CancellationToken>()).Returns(new List<Relationship> { new() { Id = 5, ReferenceFieldId = 80 } });

        await RelationshipKeyFieldDeleteGuard.EnsureNotRelationshipKeyAsync(_child, [Lookup()], _relRepo, CancellationToken.None);
    }

    private void SourceTypeChangeSetup()
    {
        _relRepo.ListByParentTableAsync(ClientTableId, Arg.Any<CancellationToken>()).Returns(new List<Relationship> { new() { Id = 3, ParentTableId = ClientTableId, ChildTableId = 77 } });
        _fieldRepo.ListByTableAsync(77, Arg.Any<CancellationToken>()).Returns(ChildFields());
    }

    [Fact]
    public async Task TypeChange_SourceToATypeTheKeyCantMatch_IsRefused()
    {
        SourceTypeChangeSetup();

        (await LookupAsReference.FindTypeChangeProblemAsync(_clients, ClientName, "Number", _relRepo, _tableRepo, _fieldRepo, CancellationToken.None))
            .Should().Contain("Client - Name").And.Contain("Departments");
    }

    [Fact]
    public async Task TypeChange_SourceToATypeStillMatchingTheKey_IsAllowed()
    {
        SourceTypeChangeSetup();

        (await LookupAsReference.FindTypeChangeProblemAsync(_clients, ClientName, "MultiSelect", _relRepo, _tableRepo, _fieldRepo, CancellationToken.None))
            .Should().BeNull();
    }

    [Fact]
    public async Task TypeChange_OfTheLookupItselfOrTheHiddenReference_IsRefused()
    {
        var fields = ChildFields();
        (await LookupAsReference.FindTypeChangeProblemAsync(_child, fields[1], "Text", _relRepo, _tableRepo, _fieldRepo, CancellationToken.None))
            .Should().Contain("reference field of a relationship");
        (await LookupAsReference.FindTypeChangeProblemAsync(_child, fields[2], "Number", _relRepo, _tableRepo, _fieldRepo, CancellationToken.None))
            .Should().Contain("worked out from a lookup");
    }

    [Fact]
    public async Task TypeChange_OfTheUpstreamReferenceALookupAsReferencePullsThrough_IsRefused()
    {
        var fields = ChildFields();
        _fieldRepo.ListByTableAsync(_child.Id, Arg.Any<CancellationToken>()).Returns(fields);

        foreach (var target in new[] { "Text", "Number", "ReportLink" })
            (await LookupAsReference.FindTypeChangeProblemAsync(_child, fields[0], target, _relRepo, _tableRepo, _fieldRepo, CancellationToken.None))
                .Should().Be("'Related Client' is used by a lookup field that is the reference of another relationship. Delete that relationship before changing its type.");
    }

    [Fact]
    public async Task TypeChange_OfAReferenceNoLookupAsReferenceUses_IsAllowed()
    {
        var fields = ChildFields();
        fields[1] = Lookup();   // the Lookup is no longer the reference of anything
        _fieldRepo.ListByTableAsync(_child.Id, Arg.Any<CancellationToken>()).Returns(fields);

        (await LookupAsReference.FindTypeChangeProblemAsync(_child, fields[0], "Text", _relRepo, _tableRepo, _fieldRepo, CancellationToken.None))
            .Should().BeNull();
    }

    [Fact]
    public async Task TypeChange_OfAFieldNoLookupReferenceShows_IsAllowed()
    {
        SourceTypeChangeSetup();
        var other = new AppField { Id = 301, Fid = 31, Name = "Phone", TypeCode = "Text" };

        (await LookupAsReference.FindTypeChangeProblemAsync(_clients, other, "Number", _relRepo, _tableRepo, _fieldRepo, CancellationToken.None))
            .Should().BeNull();
    }

    [Fact]
    public async Task SetUsedAsReference_SetsAndClearsOnlyThatSetting()
    {
        var lookup = Lookup();
        await LookupAsReference.SetUsedAsReferenceAsync(_fieldRepo, lookup, HiddenRefFid, CancellationToken.None);
        JsonSerializer.Deserialize<LookupSettings>(lookup.Settings!, Camel)!.Should().BeEquivalentTo(new { UsedAsReferenceFid = HiddenRefFid, SourceFid = 30, ReferenceFid = UpstreamRefFid });

        await LookupAsReference.SetUsedAsReferenceAsync(_fieldRepo, lookup, null, CancellationToken.None);
        JsonSerializer.Deserialize<LookupSettings>(lookup.Settings!, Camel)!.UsedAsReferenceFid.Should().BeNull();
        await _fieldRepo.Received(2).UpdateSettingsAsync(70, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }
}
