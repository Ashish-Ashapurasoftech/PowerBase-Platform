using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Domain.Entities;
using PowerBase.Formula;
using Row = System.Collections.Generic.IReadOnlyDictionary<string, object?>;

namespace PowerBase.UnitTests.Relationships;

/// <summary>
/// A Lookup reads its value from the parent row. With Azure AI Search on, the parent rows come from the search index when the batch
/// names at most 50 parents — but an index that holds only some of the table's rows (first indexing not finished, nothing pending in
/// the outbox) must not turn the missing parents into blank lookups: any parent the index lacks sends the read to SQL.
/// </summary>
public class RelationalProjectorAiParentTests
{
    private const long ChildTableId = 1, ParentTableId = 2;

    private static AppField Field(long id, int fid, long tableId, string type, string name, bool system = false, string? settings = null) =>
        new() { Id = id, Fid = fid, AppTableId = tableId, TypeCode = type, Name = name, IsSystem = system, Settings = settings, PhysicalColumnName = system ? "Id" : null };

    private static readonly AppTable Child = new() { Id = ChildTableId, AppId = 1 };
    private static readonly AppTable Parent = new() { Id = ParentTableId, AppId = 1 };

    private static (RelationalProjector Projector, IAzureSearchService Search, IRecordRepository Records, AppField Lookup) Build(Func<IReadOnlyList<long>, IReadOnlyList<SearchDocumentRow>> indexHolds)
    {
        var reference = Field(100, 10, ChildTableId, "Reference", "Parent", settings: "{\"relationshipId\":1,\"parentTableId\":2,\"resultTypeCode\":\"Number\"}");
        var lookup = Field(101, 11, ChildTableId, "Lookup", "Parent label", settings:
            "{\"relationshipId\":1,\"referenceFid\":10,\"sourceTableId\":2,\"sourceFid\":8,\"sourceTypeCode\":\"Text\",\"resultTypeCode\":\"Text\"}");
        reference.PhysicalColumnName = "f_10";

        // The parent's Id is the one field the index could hold; its label is read from SQL.
        var parentId = Field(200, 3, ParentTableId, "Number", "Id", system: true);
        parentId.IsFilterable = true;
        parentId.SearchSlot = "num_01";
        var parentLabel = Field(201, 8, ParentTableId, "Text", "Label");
        parentLabel.PhysicalColumnName = "f_8";
        IReadOnlyList<AppField> parentFields = [parentId, parentLabel];

        var tables = Substitute.For<IAppTableRepository>();
        tables.GetByIdAsync(default, default).ReturnsForAnyArgs(ci => Task.FromResult(ci.ArgAt<long>(0) == ParentTableId ? Parent : Child));
        var fields = Substitute.For<IAppFieldRepository>();
        fields.ListByTableAsync(ParentTableId, default).ReturnsForAnyArgs(Task.FromResult(parentFields));

        var records = Substitute.For<IRecordRepository>();
        records.GetRowsByIdsAsync(default, default, default, default).ReturnsForAnyArgs(ci =>
        {
            var ids = ci.ArgAt<IReadOnlyCollection<long>>(2);
            IReadOnlyDictionary<long, Row> rows = ids.ToDictionary(i => i, i => (Row)new Dictionary<string, object?> { ["Id"] = i, ["f_8"] = $"Parent {i}" });
            return Task.FromResult(rows);
        });

        var search = Substitute.For<IAzureSearchService>();
        search.IsGridSearchEnabled.Returns(true);
        search.IsHealthyAsync(default).ReturnsForAnyArgs(Task.FromResult(true));
        search.SearchDocumentsByFilterAsync(default, default, default, default, default, default, default).ReturnsForAnyArgs(ci =>
        {
            var wanted = System.Text.RegularExpressions.Regex.Matches(ci.ArgAt<string>(2), @"eq (\d+)").Select(m => long.Parse(m.Groups[1].Value)).ToList();
            return Task.FromResult<IReadOnlyList<SearchDocumentRow>>(indexHolds(wanted));
        });
        var outbox = Substitute.For<ISearchOutbox>();
        outbox.ListPendingRecordsAsync(default(long), default, default).ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<Guid>>(new List<Guid>()));

        var qc = Substitute.For<IQueryContext>();
        qc.TenantId.Returns(1L);
        var runtime = Substitute.For<IFormulaRuntimeContext>();
        runtime.UrlRoot.Returns(string.Empty);
        var formulas = new FormulaProjector(new FormulaEngine(), qc, runtime, tables, fields, records, Substitute.For<IAppRepository>());
        var projector = new RelationalProjector(tables, fields, records, Substitute.For<IRelationshipRepository>(), Substitute.For<IAppRepository>(),
            Substitute.For<IUserRepository>(), formulas, qc, materialized: null, logger: null, searchService: search, searchOutbox: outbox);
        return (projector, search, records, lookup);
    }

    private static List<Row> ChildRows(params long[] parentIds) =>
        parentIds.Select((p, i) => (Row)new Dictionary<string, object?> { ["Id"] = (long)(i + 1), ["f_10"] = p }).ToList();

    private static SearchDocumentRow Doc(long id) => new(Guid.NewGuid(), new Dictionary<string, object?> { ["num_01"] = (double)id });

    [Fact]
    public async Task ProjectAsync_IndexLacksTheParents_ReadsThemFromSqlSoNoLookupIsBlank()
    {
        var (projector, search, records, lookup) = Build(_ => []);   // the index holds no document of the parent table at all

        var result = await projector.ProjectAsync(Child, [lookup], ChildRows(7, 8, 9));

        result.Select(r => r[11]).Should().Equal("Parent 7", "Parent 8", "Parent 9");
        await search.ReceivedWithAnyArgs().SearchDocumentsByFilterAsync(default, default, default!, default!, default, default, default);
        await records.ReceivedWithAnyArgs().GetRowsByIdsAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task ProjectAsync_IndexHoldsOnlySomeParents_StillFillsEveryLookup()
    {
        var (projector, _, _, lookup) = Build(wanted => wanted.Where(i => i % 2 == 0).Select(Doc).ToList());

        var result = await projector.ProjectAsync(Child, [lookup], ChildRows(7, 8, 9, 10));

        result.Select(r => r[11]).Should().Equal("Parent 7", "Parent 8", "Parent 9", "Parent 10");
    }

    [Fact]
    public async Task ProjectAsync_IndexHoldsEveryParent_UsesTheIndexAndStillFillsTheLookup()
    {
        var (projector, search, _, lookup) = Build(wanted => wanted.Select(Doc).ToList());

        var result = await projector.ProjectAsync(Child, [lookup], ChildRows(7, 8));

        result.Select(r => r[11]).Should().Equal("Parent 7", "Parent 8");
        await search.ReceivedWithAnyArgs(1).SearchDocumentsByFilterAsync(default, default, default!, default!, default, default, default);
    }
}
