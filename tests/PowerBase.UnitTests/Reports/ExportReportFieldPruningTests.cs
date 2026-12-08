using System.Text;
using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using NSubstitute.Core;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Application.Reports;
using PowerBase.Application.Reports.Queries.ExportReport;
using PowerBase.Domain.Entities;
using PowerBase.Formula;

namespace PowerBase.UnitTests.Reports;

/// <summary>
/// An export holds the report's columns and nothing else, so every record it reads (a page of the plain-SQL path, a batch of the
/// streaming path behind a calculated filter) must read and work out only those columns, what the filter and sort read, and what their
/// formulas read in turn — not every column, lookup, summary and formula of the table.
/// </summary>
public class ExportReportFieldPruningTests
{
    private readonly AppTable _table = new() { Id = 17, PublicId = Guid.NewGuid(), Name = "Orders" };

    private static AppField Stored(int fid, string name) =>
        new() { Id = fid, Fid = fid, Name = name, TypeCode = "Text", PhysicalColumnName = $"f_{fid}" };

    private static AppField Formula(int fid, string name, string expression) =>
        new() { Id = fid, Fid = fid, Name = name, TypeCode = "Formula_Text", Settings = $"{{\"expression\":{JsonSerializer.Serialize(expression)}}}" };

    // The report shows Name (6) and Label (7); Note (8), Other (9), Shout (10) and ParentName (20) are in the table but not in the file.
    private readonly AppField _name = Stored(6, "Name");
    private readonly AppField _note = Stored(8, "Note");
    private readonly AppField _other = Stored(9, "Other");
    private readonly AppField _label = Formula(7, "Label", "[Name] & \"x\"");
    private readonly AppField _shout = Formula(10, "Shout", "[Note] & \"!\"");
    private readonly AppField _parentName = new()
    {
        Id = 20, Fid = 20, Name = "ParentName", TypeCode = "Lookup",
        Settings = """{"relationshipId":7,"referenceFid":9,"sourceTableId":5,"sourceFid":21,"sourceTypeCode":"Text","resultTypeCode":"Text","displayAsLinkToParent":false}""",
    };

    private static IReadOnlyDictionary<string, object?> Row(long id, string name, string note, string other) =>
        new Dictionary<string, object?> { ["Id"] = id, ["PublicId"] = Guid.NewGuid(), ["f_6"] = name, ["f_8"] = note, ["f_9"] = other };

    private (ExportReportQueryHandler Handler, IRecordRepository Records, IRelationalProjector Relational, Guid ReportId) Setup(ReportDefinition definition)
    {
        var all = new List<AppField> { _name, _note, _other, _label, _shout, _parentName };
        var reportRepo = Substitute.For<IReportRepository>();
        var tableRepo = Substitute.For<IAppTableRepository>();
        var fieldRepo = Substitute.For<IAppFieldRepository>();
        var records = Substitute.For<IRecordRepository>();
        var enforcer = Substitute.For<IRolePermissionEnforcer>();
        var relational = Substitute.For<IRelationalProjector>();
        var report = new Report { PublicId = Guid.NewGuid(), AppTableId = _table.Id, Name = "Orders", ReportType = "Table", Definition = JsonSerializer.Serialize(definition) };
        reportRepo.GetByPublicIdAsync(report.PublicId).Returns(report);
        tableRepo.GetByIdAsync(_table.Id).Returns(_table);
        fieldRepo.ListByTableAsync(_table.Id).Returns(all);
        enforcer.GetTableAccessAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(new TableAccessContext { Unrestricted = false, ViewScope = PowerBase.Domain.Constants.RecordScopes.AllRecords, VisibleFields = all });

        var tableRows = new List<IReadOnlyDictionary<string, object?>> { Row(1, "a1", "n1", "o1"), Row(2, "b2", "n2", "o2"), Row(3, "a3", "n3", "o3") };
        // A read returns only the columns it was asked for (plus Id and PublicId), as the repository does.
        IReadOnlyList<IReadOnlyDictionary<string, object?>> Read(IReadOnlyList<AppField> asked) => tableRows
            .Select(r => (IReadOnlyDictionary<string, object?>)r.Where(kv => kv.Key is "Id" or "PublicId" || asked.Any(f => f.PhysicalColumnName == kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value)).ToList();
        records.ListAsync(default!, default!, default, default, default, default, default, default, default).ReturnsForAnyArgs(
            ci => Task.FromResult(Read(ci.ArgAt<IReadOnlyList<AppField>>(1))));
        records.ListBatchAfterIdAsync(default!, default!, default, default, default, default, default, default, default).ReturnsForAnyArgs(
            ci => Task.FromResult<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(ci.ArgAt<long>(2) == 0 ? Read(ci.ArgAt<IReadOnlyList<AppField>>(1)) : []));
        relational.ProjectAsync(default!, default!, default!, default).ReturnsForAnyArgs(
            ci => Task.FromResult<IReadOnlyList<IReadOnlyDictionary<long, object?>>>(
                ci.ArgAt<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(2).Select(_ => (IReadOnlyDictionary<long, object?>)new Dictionary<long, object?>()).ToList()));

        var runtime = Substitute.For<IFormulaRuntimeContext>();
        runtime.UrlRoot.Returns(string.Empty);
        var projector = new FormulaProjector(new FormulaEngine(), Substitute.For<IQueryContext>(), runtime,
            Substitute.For<IAppTableRepository>(), Substitute.For<IAppFieldRepository>(), Substitute.For<IRecordRepository>(), Substitute.For<IAppRepository>());
        var handler = new ExportReportQueryHandler(reportRepo, tableRepo, fieldRepo, records, enforcer, Substitute.For<IUserRepository>(), projector, relational,
            Substitute.For<IAzureSearchService>(), Substitute.For<IQueryContext>());
        return (handler, records, relational, report.PublicId);
    }

    private static IReadOnlyList<AppField> FieldsOf(ICall call) => (IReadOnlyList<AppField>)call.GetArguments()[1]!;

    [Fact]
    public async Task A_plain_export_reads_and_works_out_only_the_columns_of_the_file()
    {
        var (handler, records, relational, reportId) = Setup(new ReportDefinition { Columns = [6, 7] });

        var result = await handler.HandleAsync(new ExportReportQuery(reportId, "csv"));

        var csv = Encoding.UTF8.GetString(result.Content).Replace("\r\n", "\n").TrimEnd().Split('\n');
        csv.Should().Equal("Name,Label", "a1,a1x", "b2,b2x", "a3,a3x");

        // Name is read (the column shown, and what Label reads); Note, Other and the unrelated lookup are not.
        var read = records.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(IRecordRepository.ListAsync)).Select(FieldsOf).Single();
        read.Select(f => f.Fid).Should().Contain(6).And.NotContain([8, 9]);
        // No lookup query is run for a lookup the file does not show.
        var projected = relational.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(IRelationalProjector.ProjectAsync)).Select(FieldsOf).Single();
        projected.Should().NotContain(f => f.Fid == 20);
    }

    [Fact]
    public async Task An_export_streamed_behind_a_calculated_filter_reads_only_what_the_file_and_the_filter_need()
    {
        // Label contains "a": the formula has no column, so every record streams past and the formula is tested on each.
        var filter = new FilterGroup { Logic = "and", Nodes = [new FilterNode { Condition = new FilterCondition { FieldId = 7, Operator = "contains", Value = "a" } }] };
        var (handler, records, relational, reportId) = Setup(new ReportDefinition { Columns = [6], FilterTree = filter });

        var result = await handler.HandleAsync(new ExportReportQuery(reportId, "csv"));

        var csv = Encoding.UTF8.GetString(result.Content).Replace("\r\n", "\n").TrimEnd().Split('\n');
        csv.Should().Equal("Name", "a1", "a3");                       // the rows whose Label holds an "a"

        var read = records.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(IRecordRepository.ListBatchAfterIdAsync)).Select(FieldsOf).First();
        read.Select(f => f.Fid).Should().Contain(6).And.NotContain([8, 9]);
        var projected = relational.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(IRelationalProjector.ProjectAsync)).Select(FieldsOf).First();
        projected.Should().NotContain(f => f.Fid == 20);
    }
}
