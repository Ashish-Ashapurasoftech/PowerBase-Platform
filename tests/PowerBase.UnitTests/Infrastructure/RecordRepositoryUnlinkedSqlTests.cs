using System.Reflection;
using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Reports;
using PowerBase.Domain.Entities;
using PowerBase.Infrastructure.Persistence;
using PowerBase.Infrastructure.Repositories;

namespace PowerBase.UnitTests.Infrastructure;

/// <summary>An "unlinked" relationship's reference column holds plain data (Text "8"), not parent row Ids: the SQL paths that
/// read it as one must produce nothing — never a comparison of f_X to a BIGINT.</summary>
public class RecordRepositoryUnlinkedSqlTests
{
    private const string LookupOfParentName = """{"relationshipId":1,"referenceFid":10,"sourceTableId":99,"sourceFid":6,"sourceTypeCode":"Text"}""";
    private const string LookupOfParentRange = """{"relationshipId":1,"referenceFid":10,"sourceTableId":99,"sourceFid":8,"sourceTypeCode":"NumericRange"}""";

    private static Dictionary<long, AppField> Fields(string referenceTypeCode) => new()
    {
        [10] = new AppField { Id = 10, Fid = 10, Name = "Project", TypeCode = referenceTypeCode },
        [11] = new AppField { Id = 11, Fid = 11, Name = "Project - Name", TypeCode = "Lookup", Settings = LookupOfParentName },
        [12] = new AppField { Id = 12, Fid = 12, Name = "Project - Term", TypeCode = "Lookup", Settings = LookupOfParentRange },
    };

    private static (RecordRepository Repo, ITenantConnectionFactory Factory) Repository()
    {
        var factory = Substitute.For<ITenantConnectionFactory>();
        var repo = new RecordRepository(factory, Substitute.For<IQueryContext>(), Substitute.For<IMessagePublisher>(),
            Substitute.For<IEncryptionService>(), Substitute.For<IControlConnectionFactory>());
        return (repo, factory);
    }

    private static readonly AppTable Child = new() { Id = 7, AppId = 1, Name = "Task" };
    private static readonly IReadOnlyCollection<object> Parents = new object[] { 8L };

    [Fact]
    public async Task AggregateByReference_UnlinkedReference_ReturnsEmptyWithoutQuery()
    {
        var (repo, factory) = Repository();

        var result = await repo.AggregateByReferenceAsync(Child, 10, "Count", null, Parents, null, fieldLookup: Fields("Text"));

        result.Should().BeEmpty();
        await factory.DidNotReceiveWithAnyArgs().CreateAsync(default);
    }

    [Fact]
    public async Task ListValuesByReference_UnlinkedReference_ReturnsEmptyWithoutQuery()
    {
        var (repo, factory) = Repository();

        var result = await repo.ListValuesByReferenceAsync(Child, 10, 11, null, Parents, null, null, false, Fields("Text"));

        result.Should().BeEmpty();
        await factory.DidNotReceiveWithAnyArgs().CreateAsync(default);
    }

    [Fact]
    public async Task ListRowsByReference_UnlinkedReference_ReturnsEmptyWithoutQuery()
    {
        var (repo, factory) = Repository();

        var result = await repo.ListRowsByReferenceAsync(Child, [], 10, Parents, null, Fields("Text"));

        result.Should().BeEmpty();
        await factory.DidNotReceiveWithAnyArgs().CreateAsync(default);
    }

    [Fact]
    public void LookupColumnExpr_UnlinkedReference_EmitsNull()
    {
        var fields = Fields("Text");

        var sql = RecordRepository.LookupColumnExpr(fields[11], "c", fields);

        sql.Should().Be("CAST(NULL AS NVARCHAR(400))");
        sql.Should().NotContain("c.f_10");
    }

    [Fact]
    public void LookupColumnExpr_LinkedReference_ReadsTheParent()
    {
        var fields = Fields("Reference");

        RecordRepository.LookupColumnExpr(fields[11], "c", fields)
            .Should().Be("(SELECT lk.f_6 FROM data.t_99 lk WHERE lk.Id = c.f_10 AND lk.IsDeleted = 0)");
    }

    [Fact]
    public void LookupColumnExpr_PartialList_AnotherFieldsIdEqualsTheReferenceFid_StillReadsTheParent()
    {
        // A partial field list (report used fields, a filter's tree fields): the Lookup is in it, its Reference (Fid 10) is not, and
        // some other field's row Id happens to be 10. The lookup dictionary is keyed by Id and Fid, so key 10 finds that field —
        // it must not be taken for the Reference and read as "unlinked".
        var fields = new Dictionary<long, AppField>
        {
            [10] = new AppField { Id = 10, Fid = 25, Name = "Notes", TypeCode = "Text" },
            [25] = new AppField { Id = 10, Fid = 25, Name = "Notes", TypeCode = "Text" },
            [11] = new AppField { Id = 11, Fid = 11, Name = "Project - Name", TypeCode = "Lookup", Settings = LookupOfParentName },
        };

        RecordRepository.LookupColumnExpr(fields[11], "c", fields)
            .Should().Be("(SELECT lk.f_6 FROM data.t_99 lk WHERE lk.Id = c.f_10 AND lk.IsDeleted = 0)");
    }

    [Fact]
    public void TargetColumnExpr_LookupThroughUnlinked_EmitsNull()
    {
        var fields = Fields("Number");

        RecordRepository.TargetColumnExpr(11, null, fields).Should().Be("CAST(NULL AS NVARCHAR(400))");
    }

    [Fact]
    public void RangeValueExpr_LookupThroughUnlinked_EmitsNull()
    {
        var (value, hasValue) = RangeValue(12, Fields("Text"))!.Value;

        value.Should().Be("NULL");
        hasValue.Should().Be("1 = 0");
    }

    [Fact]
    public void RangeValueExpr_LookupThroughLinked_ReadsTheParent()
    {
        var (value, _) = RangeValue(12, Fields("Reference"))!.Value;

        value.Should().Contain("lk.Id = c.f_10");
    }

    private static (string Value, string HasValue)? RangeValue(int targetFid, IReadOnlyDictionary<long, AppField> fields) =>
        ((string, string)?)typeof(RecordRepository).GetMethod("RangeValueExpr", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [targetFid, null, fields]);

    [Fact]
    public void BuildReportOrderBy_LookupThroughUnlinked_DropsTheKey()
    {
        // ORDER BY CAST(NULL ...) is rejected by SQL Server (Msg 408, constant in the ORDER BY list); all-NULL sorts nothing anyway.
        var fields = Fields("Text");

        RecordRepository.BuildReportOrderBy([new SortSpec { FieldId = 11 }], fields, new HashSet<long> { 11 }).Should().Be("Id");
        RecordRepository.BuildReportOrderBy([new SortSpec { FieldId = 11 }, new SortSpec { FieldId = 10, Desc = true }], fields, new HashSet<long> { 11 })
            .Should().NotContain("CAST(NULL").And.Contain("f_10 DESC");
    }

    [Fact]
    public void BuildReportOrderBy_LookupThroughLinked_SortsOnTheParentColumn()
    {
        var fields = Fields("Reference");

        RecordRepository.BuildReportOrderBy([new SortSpec { FieldId = 11 }], fields, new HashSet<long> { 11 })
            .Should().Contain("lk.f_6").And.Contain("= t.f_10");
    }

    [Fact]
    public void BuildReportFilterWhere_LookupThroughUnlinked_ComparesNullWithoutJoin()
    {
        var fields = Fields("Text");
        var group = new FilterGroup { Logic = "and", Nodes = [new FilterNode { Condition = new FilterCondition { FieldId = 11, Operator = "eq", Value = "Apollo" } }] };

        var sql = RecordRepository.BuildReportFilterWhere(group, new Dapper.DynamicParameters(), fields, new HashSet<long> { 11 });

        sql.Should().Contain("CAST(NULL AS NVARCHAR(400))").And.NotContain("f_10");
    }
}
