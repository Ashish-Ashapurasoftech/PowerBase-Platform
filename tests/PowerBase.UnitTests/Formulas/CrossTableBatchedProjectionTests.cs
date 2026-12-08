using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using NSubstitute.Core;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Reports;
using PowerBase.Domain.Entities;
using PowerBase.Formula;
using PowerBase.Formula.Querying;

namespace PowerBase.UnitTests.Formulas;

/// <summary>
/// A formula that reads another table (GetRecords, GetRecordByUniqueField, GetRecord, GetFieldValues, SumValues) used to cost one blocking
/// query per row per call, under a budget of 500 per batch: the rest of a bigger batch silently got empty values. A batch is now
/// evaluated in a recording pass, every request it noted is run at once (identical ones once, reads by record id as one query, the rest
/// side by side and reading only the columns they filter on), and the batch is evaluated again with the answers — the same values,
/// whatever the batch size.
/// </summary>
public class CrossTableBatchedProjectionTests
{
    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly IRecordRepository _recordRepo = Substitute.For<IRecordRepository>();
    private readonly Guid _itemsGuid = Guid.NewGuid();
    private readonly AppTable _orders = new() { Id = 5, PublicId = Guid.NewGuid(), Name = "Orders", AppId = 1 };
    private readonly AppTable _items;

    // Items: Qty (7) is what the formulas read; Name (8) is what they look a row up by; Note (9) is in the table and in no formula.
    private static readonly AppField Qty = new() { Id = 7, Fid = 7, Name = "Qty", TypeCode = "Number", PhysicalColumnName = "f_7" };
    private static readonly AppField Name = new() { Id = 8, Fid = 8, Name = "Name", TypeCode = "Text", PhysicalColumnName = "f_8" };
    private static readonly AppField Note = new() { Id = 9, Fid = 9, Name = "Note", TypeCode = "Text", PhysicalColumnName = "f_9" };

    // Orders: Code (6) names an item ("k17" is item 17); RowNo (11) is an item's record id.
    private static readonly AppField Code = new() { Id = 6, Fid = 6, Name = "Code", TypeCode = "Text", PhysicalColumnName = "f_6", AppTableId = 5 };
    private static readonly AppField RowNo = new() { Id = 11, Fid = 11, Name = "RowNo", TypeCode = "Number", PhysicalColumnName = "f_11", AppTableId = 5 };

    public CrossTableBatchedProjectionTests()
    {
        _items = new AppTable { Id = 9, PublicId = _itemsGuid, Name = "Items", AppId = 1 };
        _tableRepo.GetByPublicIdAsync(_itemsGuid, Arg.Any<CancellationToken>()).Returns(_items);
        _fieldRepo.ListByTableAsync(9, Arg.Any<CancellationToken>()).Returns(new List<AppField> { Qty, Name, Note });

        // Item n has the name "k{n}", the record id 1000 + n and Qty n + 1.
        _recordRepo.ListAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<FilterGroup?>(),
                Arg.Any<IReadOnlyList<SortSpec>?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlySet<long>?>())
            .Returns(call =>
            {
                var value = call.ArgAt<FilterGroup?>(4)!.Nodes[0].Condition!.Value;
                IReadOnlyList<IReadOnlyDictionary<string, object?>> rows = value.StartsWith('k') && int.TryParse(value[1..], out var n)
                    ? [new Dictionary<string, object?> { ["Id"] = 1000L + n }]
                    : [];
                return Task.FromResult(rows);
            });
        _recordRepo.GetRowsByIdsAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<IReadOnlyDictionary<long, IReadOnlyDictionary<string, object?>>>(
                call.ArgAt<IReadOnlyCollection<long>>(2).ToDictionary(
                    id => id, id => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?> { ["Id"] = id, ["f_7"] = (decimal)(id - 1000 + 1) })));
    }

    private FormulaProjector Projector()
    {
        var qc = Substitute.For<IQueryContext>();
        qc.UserId.Returns(0L);
        var runtime = Substitute.For<IFormulaRuntimeContext>();
        runtime.UrlRoot.Returns(string.Empty);
        return new FormulaProjector(new FormulaEngine(), qc, runtime, _tableRepo, _fieldRepo, _recordRepo, Substitute.For<IAppRepository>());
    }

    private static AppField NumberFormula(int fid, string expression) => new()
    {
        Id = fid, Fid = fid, Name = $"C_{fid}", TypeCode = "Formula_Number", AppTableId = 5,
        Settings = JsonSerializer.Serialize(new { expression }),
    };

    private static List<IReadOnlyDictionary<string, object?>> OrderRows(int count, Func<int, int> itemOf) =>
        Enumerable.Range(0, count)
            .Select(i => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
                { ["Id"] = (long)(i + 1), ["f_6"] = $"k{itemOf(i)}", ["f_11"] = (decimal)(1000 + itemOf(i)) })
            .ToList();

    private IEnumerable<ICall> Calls(string method) => _recordRepo.ReceivedCalls().Where(c => c.GetMethodInfo().Name == method);

    [Fact]
    public void A_batch_past_the_old_500_query_budget_gets_every_rows_real_value_in_a_few_waits()
    {
        // Each of 1,200 rows looks up its own item (1,200 distinct keys) and sums its Qty: two chained calls per row, far past 500.
        var formula = NumberFormula(30, $"SumValues(GetRecordByUniqueField(\"{_itemsGuid}\", 8, [Code]), 7)");
        var projector = Projector();

        var result = projector.Project([Code, RowNo, formula], OrderRows(1200, i => i), null, _orders);

        result.Select(r => r[30]).Should().Equal(Enumerable.Range(0, 1200).Select(i => (object)(decimal)(i + 1)));
        projector.CrossTableBudgetExhausted.Should().BeFalse();
        projector.CrossTableIncomplete.Should().BeFalse();
        // The reads by record id (the Qty of every record found) are one query, not 1,200.
        Calls(nameof(IRecordRepository.GetRowsByIdsAsync)).Should().ContainSingle();
    }

    [Fact]
    public void Each_query_reads_only_the_columns_it_filters_on_and_the_ids_and_values_it_returns()
    {
        var formula = NumberFormula(30, $"SumValues(GetRecordByUniqueField(\"{_itemsGuid}\", 8, [Code]), 7)");

        Projector().Project([Code, RowNo, formula], OrderRows(20, i => i), null, _orders);

        // The lookup by Name reads Name only: not Qty, not Note.
        foreach (var call in Calls(nameof(IRecordRepository.ListAsync)))
        {
            var fids = ((IReadOnlyList<AppField>)call.GetArguments()[1]!).Select(f => f.Fid).ToList();
            fids.Should().Contain(8).And.NotContain([7, 9]);
        }
        // The values are read for Qty only.
        var read = Calls(nameof(IRecordRepository.GetRowsByIdsAsync)).Select(c => ((IReadOnlyList<AppField>)c.GetArguments()[1]!).Select(f => f.Fid).ToList()).Single();
        read.Should().Contain(7).And.NotContain([8, 9]);
    }

    [Fact]
    public void Rows_asking_the_same_question_share_one_query()
    {
        // 1,000 rows, five distinct items.
        var formula = NumberFormula(30, $"SumValues(GetRecordByUniqueField(\"{_itemsGuid}\", 8, [Code]), 7)");
        var projector = Projector();

        var result = projector.Project([Code, RowNo, formula], OrderRows(1000, i => i % 5), null, _orders);

        result.Select((r, i) => (decimal)r[30]!).Should().Equal(Enumerable.Range(0, 1000).Select(i => (decimal)(i % 5 + 1)));
        Calls(nameof(IRecordRepository.ListAsync)).Should().HaveCount(5);
        Calls(nameof(IRecordRepository.GetRowsByIdsAsync)).Should().ContainSingle();
    }

    [Fact]
    public void Whether_records_exist_is_one_query_over_every_id_of_the_batch()
    {
        // Only even record ids exist.
        _recordRepo.GetRowsByIdsAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<IReadOnlyDictionary<long, IReadOnlyDictionary<string, object?>>>(
                call.ArgAt<IReadOnlyCollection<long>>(2).Where(id => id % 2 == 0).ToDictionary(
                    id => id, id => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?> { ["Id"] = id })));
        var formula = NumberFormula(31, $"Count(GetRecord(\"{_itemsGuid}\", [RowNo]))");
        var projector = Projector();

        var result = projector.Project([Code, RowNo, formula], OrderRows(900, i => i), null, _orders);

        result.Select(r => (decimal)r[31]!).Should().Equal(Enumerable.Range(0, 900).Select(i => (1000 + i) % 2 == 0 ? 1m : 0m));
        projector.CrossTableIncomplete.Should().BeFalse();
        Calls(nameof(IRecordRepository.GetRowsByIdsAsync)).Should().ContainSingle();
        Calls(nameof(IRecordRepository.ExistsAsync)).Should().BeEmpty();
    }

    [Fact]
    public void A_batch_with_no_cross_table_call_is_evaluated_once_and_asks_nothing()
    {
        var formula = NumberFormula(32, "[RowNo] + 1");
        var projector = Projector();

        var result = projector.Project([Code, RowNo, formula], OrderRows(10, i => i), null, _orders);

        result.Select(r => (decimal)r[32]!).Should().Equal(Enumerable.Range(0, 10).Select(i => (decimal)(1001 + i)));
        _recordRepo.ReceivedCalls().Should().BeEmpty();
    }

    // ── the context's own protocol ────────────────────────────────────────────

    private CrossTableQueryContext Batched() => new(_tableRepo, _fieldRepo, _recordRepo, currentTable: null, batched: true);

    [Fact]
    public void A_recording_pass_answers_with_placeholders_and_notes_the_requests_then_execute_gives_the_real_answers()
    {
        var ctx = Batched();
        var id = _itemsGuid.ToString();

        ctx.BeginRecording();
        ctx.FindRecordByField(id, 8, "k3").Should().BeNull("a placeholder while recording");
        ctx.RecordExists(id, 1003).Should().BeFalse();
        ctx.PlaceholderServed.Should().BeTrue();
        ctx.HasPending.Should().BeTrue();
        _recordRepo.ReceivedCalls().Should().BeEmpty("nothing is asked while recording");

        ctx.ExecutePending().Should().BeTrue();
        ctx.HasPending.Should().BeFalse();
        ctx.ResetPlaceholderFlag();

        ctx.FindRecordByField(id, 8, "k3").Should().Be(1003);
        ctx.RecordExists(id, 1003).Should().BeTrue();
        ctx.PlaceholderServed.Should().BeFalse("both answers were in hand");
        ctx.HasPending.Should().BeFalse();
    }

    [Fact]
    public void Outside_a_recording_pass_a_call_is_asked_on_its_own_once_and_remembered()
    {
        var ctx = Batched();
        var id = _itemsGuid.ToString();

        ctx.FindRecordByField(id, 8, "k3").Should().Be(1003);
        ctx.FindRecordByField(id, 8, "k3").Should().Be(1003);

        Calls(nameof(IRecordRepository.ListAsync)).Should().ContainSingle();
    }

    [Fact]
    public void A_context_that_is_not_batched_asks_every_time_as_before()
    {
        var ctx = new CrossTableQueryContext(_tableRepo, _fieldRepo, _recordRepo, currentTable: null);
        var id = _itemsGuid.ToString();

        ctx.FindRecordByField(id, 8, "k3").Should().Be(1003);
        ctx.FindRecordByField(id, 8, "k3").Should().Be(1003);

        // Every column of the table is read, as ever, and nothing is remembered: a rule that checks for a duplicate must see the record
        // the previous row of the same import has just written.
        var calls = Calls(nameof(IRecordRepository.ListAsync)).ToList();
        calls.Should().HaveCount(2);
        ((IReadOnlyList<AppField>)calls[0].GetArguments()[1]!).Select(f => f.Fid).Should().Contain([7, 8, 9]);
    }
}
