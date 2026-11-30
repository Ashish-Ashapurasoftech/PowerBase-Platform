using FluentAssertions;
using NSubstitute;
using NSubstitute.Core;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Application.Reports;
using PowerBase.Domain.Entities;

namespace PowerBase.UnitTests.Reports;

/// <summary>
/// Through the real summary loop with fake repositories: what the loop hands to the record reader, the relational projector and the
/// formula projector is worked out from the report, whatever shape the table has, and the groups come out the same.
/// </summary>
public class InMemorySummarizerPruningTests
{
    private static AppField F(int fid, string type, string? settings = null, bool system = false) =>
        new() { Id = fid, Fid = fid, Name = $"F{fid}", TypeCode = type, Settings = settings, IsSystem = system };

    private sealed record Calls(IReadOnlyList<AppField> Read, IReadOnlyList<AppField> Projected, IReadOnlyList<AppField> Formulas);

    private static async Task<(IReadOnlyList<IReadOnlyDictionary<string, object?>> Result, Calls Calls)> RunAsync(
        List<AppField> allFields, AppField groupBy, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
        IReadOnlyDictionary<long, object?>? computedPerRow = null)
    {
        var repo = Substitute.For<IRecordRepository>();
        repo.ListBatchAfterIdAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<long>(), Arg.Any<int>(),
                Arg.Any<FilterGroup?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlySet<long>?>())
            .Returns(Task.FromResult<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(rows));

        var relational = Substitute.For<IRelationalProjector>();
        relational.ProjectAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult<IReadOnlyList<IReadOnlyDictionary<long, object?>>>(
                ci.ArgAt<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(2).Select(_ => computedPerRow ?? new Dictionary<long, object?>()).ToList()));

        var formulas = Substitute.For<IFormulaProjector>();
        formulas.ProjectAsync(Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(),
                Arg.Any<IReadOnlyList<IReadOnlyDictionary<long, object?>>?>(), Arg.Any<AppTable?>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.ArgAt<IReadOnlyList<IReadOnlyDictionary<long, object?>>>(2)));

        var result = await InMemorySummarizer.SummarizeAsync(
            repo, relational, formulas, new AppTable { Id = 1, AppId = 1 },
            [(groupBy, "EqualValues")], [], allFields, filterTree: null, restrictToCreatedBy: null,
            seriesField: null, seriesMode: "EqualValues", sort: null, CancellationToken.None);

        var read = (IReadOnlyList<AppField>)repo.ReceivedCalls().Single(c => c.GetMethodInfo().Name == nameof(IRecordRepository.ListBatchAfterIdAsync)).GetArguments()[1]!;
        var projected = (IReadOnlyList<AppField>)relational.ReceivedCalls().Single().GetArguments()[1]!;
        var formulaFields = (IReadOnlyList<AppField>)formulas.ReceivedCalls().Single(c => c.GetMethodInfo().Name == nameof(IFormulaProjector.ProjectAsync)).GetArguments()[0]!;
        return (result, new Calls(read, projected, formulaFields));
    }

    private static Dictionary<string, object?> Row(long id, string? text = null, long? reference = null) =>
        new() { ["Id"] = id, ["f_20"] = text, ["f_30"] = reference };

    [Fact]
    public async Task GroupByAStoredField_ReadsAndProjectsOnlyWhatItNeeds_AndTheGroupsAreTheSame()
    {
        List<AppField> fields =
        [
            F(1, "DateTime", system: true),
            F(20, "Text"),                                                              // the group field
            F(21, "Text"),                                                              // stored, unused
            F(30, "Reference"),                                                         // unused
            F(31, "Lookup", "{\"sourceTableId\":5,\"referenceFid\":30,\"sourceFid\":6}"), // unused
            F(32, "Summary", "{\"childTableId\":9,\"referenceFid\":2,\"function\":\"Count\"}"), // unused
            F(33, "Formula_Text", "{\"expression\":\"1\"}"),                            // unused
        ];

        var (result, calls) = await RunAsync(fields, fields.Single(f => f.Fid == 20), [Row(1, "A"), Row(2, "A"), Row(3, "B")]);

        calls.Read.Select(f => f.Fid!.Value).Should().BeEquivalentTo(new[] { 1, 20 });
        calls.Projected.Select(f => f.Fid!.Value).Should().BeEquivalentTo(new[] { 1, 20, 21, 33 });   // no reference, lookup or summary
        calls.Formulas.Select(f => f.Fid!.Value).Should().BeEquivalentTo(new[] { 1, 20, 21, 30, 31, 32 }); // no unused formula
        result.Should().HaveCount(2);
        result.Single(r => (string?)r["GroupValue0"] == "A")["Count"].Should().Be(2L);
        result.Single(r => (string?)r["GroupValue0"] == "B")["Count"].Should().Be(1L);
    }

    [Fact]
    public async Task GroupByALookup_ReadsItsReferenceColumn_AndProjectsOnlyThatLookup()
    {
        // A differently shaped table: two references, each with a lookup; the report groups by one lookup.
        List<AppField> fields =
        [
            F(1, "DateTime", system: true),
            F(30, "Reference"),
            F(31, "Lookup", "{\"sourceTableId\":5,\"referenceFid\":30,\"sourceFid\":6}"),
            F(40, "Reference"),
            F(41, "Lookup", "{\"sourceTableId\":6,\"referenceFid\":40,\"sourceFid\":7}"),
            F(50, "Text"),
        ];

        var (result, calls) = await RunAsync(fields, fields.Single(f => f.Fid == 31),
            [Row(1, reference: 7), Row(2, reference: 7)], computedPerRow: new Dictionary<long, object?> { [31] = "Group X" });

        calls.Read.Select(f => f.Fid!.Value).Should().BeEquivalentTo(new[] { 1, 30, 31 });
        calls.Projected.Select(f => f.Fid!.Value).Should().BeEquivalentTo(new[] { 1, 31, 50 });
        result.Should().ContainSingle().Which["Count"].Should().Be(2L);
        result.Single()["GroupValue0"].Should().Be("Group X");
    }
}
