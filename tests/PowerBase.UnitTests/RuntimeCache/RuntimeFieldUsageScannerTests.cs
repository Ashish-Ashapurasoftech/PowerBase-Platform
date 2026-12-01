using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using FluentAssertions;
using PowerBase.Application.Compute;
using PowerBase.Application.Reports;
using PowerBase.Application.RuntimeCache;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.RuntimeCache;

/// <summary>P1 of PLAN_Runtime_Field_Cache.md: which runtime fields are Group 1 (filter / group by), their kind, and the tables they read.</summary>
public class RuntimeFieldUsageScannerTests
{
    // 10 = Department (parent), 11 = Employee (child; f_6 -> Department), 12 = Task (child of Employee; f_6 -> Employee).
    private const long Dept = 10, Emp = 11, Task = 12;

    private static AppField F(long table, int fid, string type, string? settings = null, bool runtime = false) =>
        new()
        {
            Id = table * 1000 + fid, AppTableId = table, Fid = fid, TypeCode = type, Name = $"t{table}f{fid}", Settings = settings,
            MaterializeMode = runtime ? MaterializeModes.NotAllowed : MaterializeModes.Off
        };

    private static string Expr(string expression) => JsonSerializer.Serialize(new { Expression = expression });

    private static string Lookup(long parent, int sourceFid) =>
        JsonSerializer.Serialize(new { SourceTableId = parent, ReferenceFid = 6, SourceFid = sourceFid });

    private static string Summary(long child, int? target, FilterGroup? filter = null) =>
        JsonSerializer.Serialize(new
        {
            ChildTableId = child, ReferenceFid = 6, Function = "Sum", TargetFid = target,
            FilterTree = filter is null ? null : JsonSerializer.Serialize(filter)
        });

    private static FilterGroup Where(long fid, string op = "eq", string? mode = null, long? valueFid = null) =>
        new() { Nodes = [new FilterNode { Condition = new FilterCondition { FieldId = fid, Operator = op, Value = "x", ValueMode = mode, ValueFieldId = valueFid } }] };

    private static Report R(long id, long table, ReportDefinition d) =>
        new() { Id = id, AppTableId = table, Name = $"r{id}", Definition = JsonSerializer.Serialize(d) };

    private static ComputeSchema Schema(params AppField[] extra)
    {
        var fields = new List<AppField>
        {
            F(Dept, 6, "Text"), F(Dept, 7, "Number"),
            F(Emp, 6, "Reference"), F(Emp, 7, "Number"), F(Emp, 8, "User"), F(Emp, 9, "Text"),
            F(Task, 6, "Reference"), F(Task, 7, "Number"), F(Task, 8, "User")
        };
        fields.AddRange(extra);
        return new ComputeSchema(fields, new Dictionary<long, long> { [Dept] = 1, [Emp] = 1, [Task] = 1 }, new HashSet<long>());
    }

    // ── kinds ──────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Describe_FormulaOfTheViewerOnly_IsUserConstant()
    {
        var schema = Schema(F(Emp, 20, "Formula_Text", Expr("UserToEmail(User())"), runtime: true));

        var info = RuntimeFieldUsageScanner.Describe(schema, new FieldKey(Emp, 20));

        info.Kind.Should().Be(RuntimeFieldKind.UserConstant);
        info.ReadsUserDirectory.Should().BeTrue();
        info.ReadsTables.Should().BeEquivalentTo([Emp]);
    }

    [Fact]
    public void Describe_ViewerComparedToARecordField_IsUserPerRecord()
    {
        var schema = Schema(F(Emp, 20, "Formula_Bool", Expr("[t11f8] = User()"), runtime: true));

        RuntimeFieldUsageScanner.Describe(schema, new FieldKey(Emp, 20)).Kind.Should().Be(RuntimeFieldKind.UserPerRecord);
    }

    [Fact]
    public void Describe_SummaryWithCurrentUserCriteria_IsUserPerRecordAndReadsTheChildTable()
    {
        var schema = Schema(F(Dept, 20, "Summary", Summary(Emp, 7, Where(8, "isCurrentUser")), runtime: true));

        var info = RuntimeFieldUsageScanner.Describe(schema, new FieldKey(Dept, 20));

        info.Kind.Should().Be(RuntimeFieldKind.UserPerRecord);
        info.ReadsTables.Should().BeEquivalentTo([Dept, Emp]);
    }

    [Theory]
    [InlineData("Now()")]
    [InlineData("ToText(Now()) & UserToEmail(User())")]
    [InlineData("Rurl()")]
    public void Describe_NowOrRurl_IsVolatileEvenWithTheViewer(string expression)
    {
        var schema = Schema(F(Emp, 20, "Formula_Text", Expr(expression), runtime: true));

        RuntimeFieldUsageScanner.Describe(schema, new FieldKey(Emp, 20)).Kind.Should().Be(RuntimeFieldKind.Volatile);
    }

    [Fact]
    public void Describe_SummaryCriteriaAskingTheViewer_IsVolatile()
    {
        var schema = Schema(F(Dept, 20, "Summary", Summary(Emp, 7, Where(9, mode: "ask")), runtime: true));

        RuntimeFieldUsageScanner.Describe(schema, new FieldKey(Dept, 20)).Kind.Should().Be(RuntimeFieldKind.Volatile);
    }

    [Fact]
    public void Describe_LookupOfALookup_IsSharedAndReadsEveryTableOnThePath()
    {
        // Task.f20 = Employee.f20 (lookup) = Department.f6 (lookup): data only.
        var schema = Schema(
            F(Emp, 20, "Lookup", Lookup(Dept, 6), runtime: true),
            F(Task, 20, "Lookup", Lookup(Emp, 20), runtime: true));

        var info = RuntimeFieldUsageScanner.Describe(schema, new FieldKey(Task, 20));

        info.Kind.Should().Be(RuntimeFieldKind.Shared);
        info.ReadsTables.Should().BeEquivalentTo([Task, Emp, Dept]);
        info.ReadsUnlistedTables.Should().BeFalse();
    }

    [Fact]
    public void Describe_LookupOfAViewerFormula_IsUserPerRecord()
    {
        var schema = Schema(
            F(Dept, 20, "Formula_Text", Expr("[t10f6] & UserToName(User())"), runtime: true),
            F(Emp, 20, "Lookup", Lookup(Dept, 20), runtime: true));

        RuntimeFieldUsageScanner.Describe(schema, new FieldKey(Emp, 20)).Kind.Should().Be(RuntimeFieldKind.UserPerRecord);
    }

    [Fact]
    public void Describe_FormulaReadingAUserConstantFormula_StaysUserConstant()
    {
        var schema = Schema(
            F(Emp, 20, "Formula_Text", Expr("UserToEmail(User())"), runtime: true),
            F(Emp, 21, "Formula_Text", Expr("Upper([t11f20])"), runtime: true));

        RuntimeFieldUsageScanner.Describe(schema, new FieldKey(Emp, 21)).Kind.Should().Be(RuntimeFieldKind.UserConstant);
    }

    [Fact]
    public void Describe_GetRecords_ReadsUnlistedTables()
    {
        var schema = Schema(F(Emp, 20, "Formula_Number", Expr("SumValues(GetRecords(\"{3.GT.0}\"), 7)"), runtime: true));

        var info = RuntimeFieldUsageScanner.Describe(schema, new FieldKey(Emp, 20));

        info.Kind.Should().Be(RuntimeFieldKind.Shared);
        info.ReadsUnlistedTables.Should().BeTrue();
    }

    [Fact]
    public void Describe_Today_IsDaily()
    {
        var schema = Schema(F(Emp, 20, "Formula_Number", Expr("ToDays(Today() - [t11f1]) + GetFieldValues(1)"), runtime: true));

        RuntimeFieldUsageScanner.Describe(schema, new FieldKey(Emp, 20)).Daily.Should().BeTrue();
    }

    // ── usage: Group 1 / sorts / Group 2 ─────────────────────────────────────────────────────────────────

    private static readonly AppField RuntimeLookup = F(Emp, 20, "Lookup", Lookup(Dept, 6), runtime: true);
    private static readonly AppField StoredLookup = F(Emp, 21, "Lookup", Lookup(Dept, 7));

    [Fact]
    public void Scan_RuntimeFieldInFilterTree_IsGroup1()
    {
        var scan = RuntimeFieldUsageScanner.Scan(Schema(RuntimeLookup), [R(1, Emp, new ReportDefinition { FilterTree = Where(20) })]);

        scan.Group1.Should().ContainSingle();
        scan.Group1[0].Field.Key.Should().Be(new FieldKey(Emp, 20));
        scan.Group1[0].FilterReports.Should().BeEquivalentTo([1L]);
        scan.Group1[0].GroupReports.Should().BeEmpty();
    }

    [Fact]
    public void Scan_RuntimeFieldComparedToInAFilter_IsGroup1()
    {
        var scan = RuntimeFieldUsageScanner.Scan(Schema(RuntimeLookup),
            [R(1, Emp, new ReportDefinition { FilterTree = Where(9, mode: "field", valueFid: 20) })]);

        scan.IsGroup1(new FieldKey(Emp, 20)).Should().BeTrue();
    }

    [Fact]
    public void Scan_LegacyAndDynamicFilters_CountAsFilters()
    {
        var reports = new[]
        {
            R(1, Emp, new ReportDefinition { Filters = [new ReportFilter { FieldId = 20 }] }),
            R(2, Emp, new ReportDefinition { CustomDynamicFilterFields = [20] }),
            R(3, Emp, new ReportDefinition { CustomDynamicFilterItems = [new CustomDynamicFilterItem { FieldId = 20 }] })
        };

        var scan = RuntimeFieldUsageScanner.Scan(Schema(RuntimeLookup), reports);

        scan.Group1.Single().FilterReports.Should().BeEquivalentTo([1L, 2L, 3L]);
    }

    [Fact]
    public void Scan_EveryGroupByForm_CountsAsGroup()
    {
        var reports = new[]
        {
            R(1, Emp, new ReportDefinition { TableSortGroup = [new SortGroupLevel { FieldId = 20, IsGroup = true }] }),
            R(2, Emp, new ReportDefinition { GroupByFieldId = 20 }),
            R(3, Emp, new ReportDefinition { RowGroupLevels = [new RowGroupLevel { FieldId = 20 }] }),
            R(4, Emp, new ReportDefinition { Chart = new ChartConfig { SeriesFieldId = 20 } })
        };

        var scan = RuntimeFieldUsageScanner.Scan(Schema(RuntimeLookup), reports);

        scan.Group1.Single().GroupReports.Should().BeEquivalentTo([1L, 2L, 3L, 4L]);
        scan.RuntimeSorts.Should().BeEmpty("a group level is not a plain sort");
    }

    [Fact]
    public void Scan_RuntimeFieldOnlyInSort_IsNotGroup1ButListedAsASort()
    {
        var reports = new[]
        {
            R(1, Emp, new ReportDefinition { TableSortGroup = [new SortGroupLevel { FieldId = 20 }] }),
            R(2, Emp, new ReportDefinition { SortFields = [new SortSpec { FieldId = 20 }], SortFieldId = 20 })
        };

        var scan = RuntimeFieldUsageScanner.Scan(Schema(RuntimeLookup), reports);

        scan.Group1.Should().BeEmpty();
        scan.RuntimeSorts.Should().BeEquivalentTo([new RuntimeSortUse(1, new FieldKey(Emp, 20)), new RuntimeSortUse(2, new FieldKey(Emp, 20))]);
    }

    [Fact]
    public void Scan_RuntimeFieldOnlyAsAColumn_IsGroup2()
    {
        var scan = RuntimeFieldUsageScanner.Scan(Schema(RuntimeLookup), [R(1, Emp, new ReportDefinition { Columns = [20, 9] })]);

        scan.Group1.Should().BeEmpty();
        scan.RuntimeSorts.Should().BeEmpty();
    }

    [Fact]
    public void Scan_StoredOrPlainFieldsInFilters_AreIgnored()
    {
        var scan = RuntimeFieldUsageScanner.Scan(Schema(RuntimeLookup, StoredLookup),
            [R(1, Emp, new ReportDefinition { FilterTree = Where(21), GroupByFieldId = 9 })]);

        scan.Group1.Should().BeEmpty();
    }

    [Fact]
    public void Scan_FieldIdsAreResolvedOnTheReportsOwnTable()
    {
        // Fid 20 on Department is a plain field; the runtime field 20 lives on Employee.
        var scan = RuntimeFieldUsageScanner.Scan(Schema(RuntimeLookup, F(Dept, 20, "Text")),
            [R(1, Dept, new ReportDefinition { FilterTree = Where(20) })]);

        scan.Group1.Should().BeEmpty();
    }

    [Fact]
    public void Scan_RoleRecordFilter_MakesTheFieldGroup1()
    {
        var scan = RuntimeFieldUsageScanner.Scan(Schema(RuntimeLookup), [], [(Emp, Where(20))]);

        scan.Group1.Single().InRoleFilter.Should().BeTrue();
    }

    [Fact]
    public void Scan_NestedFilterGroups_AreWalked()
    {
        var nested = new FilterGroup { Nodes = [new FilterNode { Group = new FilterGroup { Nodes = [new FilterNode { Group = Where(20) }] } }] };

        var scan = RuntimeFieldUsageScanner.Scan(Schema(RuntimeLookup), [R(1, Emp, new ReportDefinition { FilterTree = nested })]);

        scan.IsGroup1(new FieldKey(Emp, 20)).Should().BeTrue();
    }

    [Fact]
    public void Scan_DeletedAndUnreadableReports_AreSkipped()
    {
        var deleted = R(1, Emp, new ReportDefinition { FilterTree = Where(20) });
        deleted.IsDeleted = true;
        var broken = new Report { Id = 2, AppTableId = Emp, Definition = "{not json" };

        var scan = RuntimeFieldUsageScanner.Scan(Schema(RuntimeLookup), [deleted, broken]);

        scan.Group1.Should().BeEmpty();
        scan.UnreadableReports.Should().BeEquivalentTo([2L]);
    }

    [Fact]
    public void Scan_OneFieldUsedByManyReports_IsListedOnceWithItsKind()
    {
        var viewer = F(Emp, 22, "Formula_Text", Expr("UserToEmail(User())"), runtime: true);
        var reports = new[]
        {
            R(1, Emp, new ReportDefinition { FilterTree = Where(22) }),
            R(2, Emp, new ReportDefinition { FilterTree = Where(22), GroupByFieldId = 20 })
        };

        var scan = RuntimeFieldUsageScanner.Scan(Schema(RuntimeLookup, viewer), reports);

        scan.Group1.Select(u => (u.Field.Key.Fid, u.Field.Kind)).Should().Equal(
            (20, RuntimeFieldKind.Shared), (22, RuntimeFieldKind.UserConstant));
        scan.Group1[1].FilterReports.Should().BeEquivalentTo([1L, 2L]);
    }
}
