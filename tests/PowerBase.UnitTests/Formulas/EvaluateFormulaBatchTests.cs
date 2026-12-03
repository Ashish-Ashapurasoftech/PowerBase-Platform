using FluentAssertions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas.Queries;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;
using PowerBase.Formula;

namespace PowerBase.UnitTests.Formulas;

/// <summary>
/// The batch evaluate (many expressions, one set of values, one request) must answer every expression exactly as the
/// single-expression evaluate answers it alone: the add/edit form swaps one for the other and nothing on screen may change.
/// </summary>
public class EvaluateFormulaBatchTests
{
    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly FormulaEngine _engine = new();
    private readonly IQueryContext _queryContext = Substitute.For<IQueryContext>();
    private readonly IFormulaRuntimeContext _runtime = Substitute.For<IFormulaRuntimeContext>();
    private readonly IRecordRepository _recordRepo = Substitute.For<IRecordRepository>();
    private readonly IAppRepository _appRepo = Substitute.For<IAppRepository>();
    private readonly IUserRepository _userRepo = Substitute.For<IUserRepository>();

    private static AppField Field(int fid, string name, string typeCode, string? settings = null) =>
        new() { Id = fid, Fid = fid, Name = name, TypeCode = typeCode, Settings = settings };

    private Guid SetupTable(params AppField[] fields)
    {
        var tableId = Guid.NewGuid();
        _tableRepo.GetByPublicIdAsync(tableId, Arg.Any<CancellationToken>())
            .Returns(new AppTable { Id = 5, AppId = 9, PublicId = tableId, Name = "T" });
        _fieldRepo.ListByTableAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(fields.ToList());
        _appRepo.GetPublicIdByIdAsync(9, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());
        return tableId;
    }

    private EvaluateFormulaQueryHandler Sut() =>
        new(_tableRepo, _fieldRepo, _engine, _queryContext, _runtime, _recordRepo, _appRepo, _userRepo);

    private static EvaluateFormulaBatchItem Item(string key, string expression, string? expectedType = null) => new(key, expression, expectedType);

    [Fact]
    public async Task Every_item_is_answered_exactly_as_the_single_evaluate_answers_it()
    {
        var tableId = SetupTable(Field(1, "Qty", "Number"), Field(2, "Name", "Text"), Field(3, "Done", "Boolean"));
        var values = new Dictionary<long, object?> { [1] = 7m, [2] = "Ada", [3] = true };
        var items = new[]
        {
            Item("a", "[Qty] * 3", "Number"),
            Item("b", "[Qty] > 5", "Bool"),
            Item("c", "[Name] & \"!\"", "Text"),
            Item("d", "[Nope] + 1", "Number"),          // does not compile: unknown field
            Item("e", "[Qty]", "Text"),                 // compiles, but the wrong type
            Item("f", "[Qty] + 1"),                     // no expected type
            Item("g", ""),                              // empty
            Item("h", "ToText([Qty]) = \"7\"", "Bool"),
        };
        var sut = Sut();

        var batch = await sut.HandleBatchAsync(new EvaluateFormulaBatchQuery(tableId, values, items));

        batch.Results.Should().HaveCount(items.Length);
        for (var i = 0; i < items.Length; i++)
        {
            var alone = await sut.HandleAsync(new EvaluateFormulaQuery(tableId, items[i].Expression, items[i].ExpectedType, values));
            var got = batch.Results[i];
            got.Key.Should().Be(items[i].Key);
            got.Failed.Should().BeFalse($"item {items[i].Key} was answerable");
            got.Valid.Should().Be(alone.Valid, $"item {items[i].Key}");
            got.ResultType.Should().Be(alone.ResultType, $"item {items[i].Key}");
            got.Value.Should().BeEquivalentTo(alone.Value, $"item {items[i].Key}");
            got.Diagnostics.Should().BeEquivalentTo(alone.Diagnostics, $"item {items[i].Key}");
        }
    }

    [Fact]
    public async Task The_same_values_are_used_for_every_item()
    {
        var tableId = SetupTable(Field(1, "Qty", "Number"));
        var values = new Dictionary<long, object?> { [1] = 4m };

        var batch = await Sut().HandleBatchAsync(new EvaluateFormulaBatchQuery(tableId, values,
            [Item("x", "[Qty] * 2", "Number"), Item("y", "[Qty] * 10", "Number")]));

        batch.Results.Select(r => r.Key).Should().Equal("x", "y");
        batch.Results.Select(r => r.Value).Should().Equal(8m, 40m);
    }

    [Fact]
    public async Task The_table_and_its_fields_are_read_once_for_the_whole_batch()
    {
        var tableId = SetupTable(Field(1, "Qty", "Number"));
        var items = Enumerable.Range(0, 25).Select(i => Item($"k{i}", $"[Qty] + {i}", "Number")).ToList();

        var batch = await Sut().HandleBatchAsync(new EvaluateFormulaBatchQuery(tableId, new Dictionary<long, object?> { [1] = 1m }, items));

        batch.Results.Should().HaveCount(25);
        await _tableRepo.Received(1).GetByPublicIdAsync(tableId, Arg.Any<CancellationToken>());
        await _fieldRepo.Received(1).ListByTableAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
        await _tableRepo.Received(1).ListAliasesByAppAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
        await _appRepo.Received(1).GetPublicIdByIdAsync(9, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_expression_that_appears_twice_is_answered_under_both_keys()
    {
        var tableId = SetupTable(Field(1, "Qty", "Number"));

        var batch = await Sut().HandleBatchAsync(new EvaluateFormulaBatchQuery(tableId, new Dictionary<long, object?> { [1] = 2m },
            [Item("first", "[Qty] * 5", "Number"), Item("other", "[Qty] * 6", "Number"), Item("second", "[Qty] * 5", "Number")]));

        batch.Results.Select(r => (r.Key, r.Value)).Should().Equal(("first", 10m), ("other", 12m), ("second", 10m));
    }

    [Fact]
    public async Task The_same_expression_with_a_different_expected_type_is_not_treated_as_a_repeat()
    {
        var tableId = SetupTable(Field(1, "Qty", "Number"));

        var batch = await Sut().HandleBatchAsync(new EvaluateFormulaBatchQuery(tableId, new Dictionary<long, object?> { [1] = 2m },
            [Item("number", "[Qty]", "Number"), Item("text", "[Qty]", "Text")]));

        batch.Results[0].Valid.Should().BeTrue();
        batch.Results[1].Valid.Should().BeFalse("a Number is not Text");
    }

    [Fact]
    public async Task An_empty_batch_answers_nothing_and_reads_nothing()
    {
        var tableId = SetupTable(Field(1, "Qty", "Number"));

        var batch = await Sut().HandleBatchAsync(new EvaluateFormulaBatchQuery(tableId, new Dictionary<long, object?>(), []));

        batch.Results.Should().BeEmpty();
        await _fieldRepo.DidNotReceiveWithAnyArgs().ListByTableAsync(default, default);
    }

    [Fact]
    public async Task A_batch_over_the_limit_is_refused()
    {
        var tableId = SetupTable(Field(1, "Qty", "Number"));
        var items = Enumerable.Range(0, EvaluateFormulaQueryHandler.MaxBatchItems + 1).Select(i => Item($"k{i}", "[Qty]", "Number")).ToList();

        var act = () => Sut().HandleBatchAsync(new EvaluateFormulaBatchQuery(tableId, new Dictionary<long, object?>(), items));

        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task A_batch_at_the_limit_is_answered()
    {
        var tableId = SetupTable(Field(1, "Qty", "Number"));
        var items = Enumerable.Range(0, EvaluateFormulaQueryHandler.MaxBatchItems).Select(i => Item($"k{i}", $"[Qty] + {i}", "Number")).ToList();

        var batch = await Sut().HandleBatchAsync(new EvaluateFormulaBatchQuery(tableId, new Dictionary<long, object?> { [1] = 1m }, items));

        batch.Results.Should().HaveCount(EvaluateFormulaQueryHandler.MaxBatchItems);
        batch.Results.Last().Value.Should().Be(1m + (EvaluateFormulaQueryHandler.MaxBatchItems - 1));
    }

    [Fact]
    public async Task An_item_that_cannot_be_answered_is_marked_failed_and_the_others_are_still_answered()
    {
        var tableId = SetupTable(Field(1, "Qty", "Number"));
        _queryContext.UserId.Returns(5L);
        // Resolving the user's name blows up: the single evaluate would answer this expression with an HTTP error.
        _userRepo.GetNamesByIdsAsync(Arg.Any<IEnumerable<long>>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("directory down"));

        var batch = await Sut().HandleBatchAsync(new EvaluateFormulaBatchQuery(tableId, new Dictionary<long, object?> { [1] = 3m },
            [Item("before", "[Qty] * 2", "Number"), Item("users", "ToUserList(User())", "UserList"), Item("after", "[Qty] * 4", "Number")]));

        batch.Results[0].Value.Should().Be(6m);
        batch.Results[1].Failed.Should().BeTrue();
        batch.Results[1].Valid.Should().BeFalse();
        batch.Results[1].Value.Should().BeNull();
        batch.Results[2].Value.Should().Be(12m);
        batch.Results[2].Failed.Should().BeFalse();
    }

    [Fact]
    public async Task A_cancelled_request_is_cancelled_not_reported_as_failed_items()
    {
        var tableId = SetupTable(Field(1, "Qty", "Number"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => Sut().HandleBatchAsync(
            new EvaluateFormulaBatchQuery(tableId, new Dictionary<long, object?> { [1] = 1m }, [Item("a", "[Qty]", "Number")]), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_user_list_result_shows_names_in_a_batch_too()
    {
        var tableId = SetupTable(Field(1, "Qty", "Number"));
        _queryContext.UserId.Returns(5L);
        _userRepo.GetNamesByIdsAsync(Arg.Any<IEnumerable<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, string> { [5] = "Hasim M" });

        var batch = await Sut().HandleBatchAsync(new EvaluateFormulaBatchQuery(tableId, new Dictionary<long, object?>(),
            [Item("u", "ToUserList(User())", "UserList")]));

        batch.Results[0].Value.Should().BeAssignableTo<IEnumerable<string>>().Which.Should().Equal("Hasim M");
    }
}
