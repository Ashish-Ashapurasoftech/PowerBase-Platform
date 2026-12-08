using FluentAssertions;
using PowerBase.API.QuickbaseApi.V1.Services;
using PowerBase.Application.Reports;
using Xunit;

namespace PowerBase.UnitTests.QuickbaseApi;

/// <summary>
/// 2026-12-08: API_DoQuery hung on a 1.14M-row table ({3.EX.'1140320'}, no slist). The in-memory query pass now lets SQL
/// pre-narrow the rows with the conditions SQL can judge itself.
/// </summary>
public class QbQueryHangFix1208Tests
{
    private const long FORMULA = 533;
    private static bool NotSql(long fid) => fid == FORMULA;

    private static FilterNode C(long fid, string op = "eq", string v = "1", long? valueFid = null) =>
        new() { Condition = new FilterCondition { FieldId = fid, Operator = op, Value = v, ValueFieldId = valueFid } };

    [Fact]
    public void SqlSafePrefilter_RecordIdAndFormula_KeepsOnlyRecordId()
    {
        var tree = new FilterGroup { Logic = "AND", Nodes = { C(3, v: "1140320"), C(FORMULA) } };
        var pre = QbRecordService.SqlSafePrefilter(tree, NotSql);
        pre.Should().NotBeNull();
        pre!.Nodes.Should().ContainSingle().Which.Condition!.FieldId.Should().Be(3);
    }

    [Fact]
    public void SqlSafePrefilter_LowercaseAnd_IsAccepted() =>
        QbRecordService.SqlSafePrefilter(new FilterGroup { Logic = "and", Nodes = { C(3) } }, NotSql).Should().NotBeNull();

    [Fact]
    public void SqlSafePrefilter_OrTree_GivesNull() =>
        QbRecordService.SqlSafePrefilter(new FilterGroup { Logic = "OR", Nodes = { C(3), C(FORMULA) } }, NotSql).Should().BeNull();

    [Fact]
    public void SqlSafePrefilter_OnlyFormula_GivesNull() =>
        QbRecordService.SqlSafePrefilter(new FilterGroup { Logic = "AND", Nodes = { C(FORMULA) } }, NotSql).Should().BeNull();

    [Fact]
    public void SqlSafePrefilter_Null_GivesNull() =>
        QbRecordService.SqlSafePrefilter(null, NotSql).Should().BeNull();

    [Fact]
    public void SqlSafePrefilter_FieldCompareToFormula_IsDropped() =>
        QbRecordService.SqlSafePrefilter(new FilterGroup { Logic = "AND", Nodes = { C(6, valueFid: FORMULA) } }, NotSql).Should().BeNull();

    [Fact]
    public void SqlSafePrefilter_NestedOrWithFormula_IsDropped_NestedSafeGroupKept()
    {
        var mixedOr = new FilterGroup { Logic = "OR", Nodes = { C(6), C(FORMULA) } };
        var safeOr = new FilterGroup { Logic = "OR", Nodes = { C(6), C(7) } };
        var tree = new FilterGroup { Logic = "AND", Nodes = { new FilterNode { Group = mixedOr }, new FilterNode { Group = safeOr } } };
        var pre = QbRecordService.SqlSafePrefilter(tree, NotSql);
        pre!.Nodes.Should().ContainSingle().Which.Group.Should().BeSameAs(safeOr);
    }

    [Fact]
    public void SqlSafePrefilter_NestedAndWithFormula_KeepsItsSafePart()
    {
        var innerAnd = new FilterGroup { Logic = "AND", Nodes = { C(6), C(FORMULA) } };
        var pre = QbRecordService.SqlSafePrefilter(new FilterGroup { Logic = "AND", Nodes = { new FilterNode { Group = innerAnd } } }, NotSql);
        pre!.Nodes.Should().ContainSingle().Which.Group!.Nodes.Should().ContainSingle().Which.Condition!.FieldId.Should().Be(6);
    }
}
