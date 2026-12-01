using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Compute;
using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Application.Reports;
using PowerBase.Application.RuntimeCache;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.RuntimeCache;

/// <summary>P5 of PLAN_Runtime_Field_Cache.md: cached value forms, the SQL stand-in, and the builder.</summary>
public class RuntimeFieldCacheTests
{
    private static AppField Formula(int fid, string type, string expression, long table = 80) => new()
    {
        Id = 5000 + fid, AppTableId = table, Fid = fid, TypeCode = type, Name = $"F{fid}",
        Settings = JsonSerializer.Serialize(new { Expression = expression })
    };

    // ── values ─────────────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Number", "ValueNum")]
    [InlineData("Boolean", "ValueNum")]
    [InlineData("Date", "ValueDate")]
    [InlineData("DateTime", "ValueDate")]
    [InlineData("Text", "ValueText")]
    [InlineData("MultiSelect", "ValueText")]
    [InlineData("Address", null)]
    [InlineData(null, null)]
    public void Column_ByValueType(string? valueType, string? column) => RuntimeCacheValues.Column(valueType).Should().Be(column);

    [Fact]
    public void ToValue_ConvertsToTheColumnsForm()
    {
        RuntimeCacheValues.ToValue(1, true, "ValueNum").Num.Should().Be(1m);
        RuntimeCacheValues.ToValue(1, 12.5, "ValueNum").Num.Should().Be(12.5m);
        RuntimeCacheValues.ToValue(1, new DateTime(2026, 12, 1), "ValueDate").Date.Should().Be(new DateTime(2026, 12, 1));
        RuntimeCacheValues.ToValue(1, new[] { "a", "b" }, "ValueText").Text.Should().Be("a;b");
        RuntimeCacheValues.ToValue(1, new string('x', 500), "ValueText").Text.Should().HaveLength(450);
        RuntimeCacheValues.ToValue(1, "", "ValueText").Text.Should().BeNull();
        RuntimeCacheValues.ToValue(7, null, "ValueNum").Should().Be(new RuntimeCacheValue(7, null, null, null));
    }

    // ── stand-in ───────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void StandIn_ReadsTheCacheThroughASubqueryOnTheRowsId()
    {
        var s = RuntimeCacheValues.StandIn(Formula(14, "Formula_Number", "[F1] * 2"), cacheKey: 42)!;

        s.TypeCode.Should().Be("Number");
        s.IsSystem.Should().BeTrue();
        s.Settings.Should().BeNull();
        s.PhysicalColumnName.Should().Be(
            "(SELECT rfv.ValueNum FROM rt.RuntimeFieldValue rfv WHERE rfv.CacheKey = 42 AND rfv.TableId = 80 AND rfv.Fid = 14 AND rfv.RecordId = Id)");
        RuntimeCacheValues.IsStandIn(s).Should().BeTrue();
    }

    [Fact]
    public void Substitute_ReplacesOnlyReadyFields()
    {
        var fields = new List<AppField> { Formula(14, "Formula_Number", "1"), Formula(15, "Formula_Text", "\"a\"") };

        var result = RuntimeCacheValues.Substitute(fields, new Dictionary<int, long> { [15] = 0 });

        result[0].Should().BeSameAs(fields[0]);
        RuntimeCacheValues.IsStandIn(result[1]).Should().BeTrue();
        RuntimeCacheValues.Substitute(fields, new Dictionary<int, long>()).Should().BeSameAs(fields);
    }


    [Fact]
    public void ForSummary_SwapsReadyRowGroupsSeriesAndFields()
    {
        var grouped = Formula(14, "Formula_Text", "\"a\"");
        var plain = new AppField { Id = 1, AppTableId = 80, Fid = 1, TypeCode = "Text", Name = "F1" };
        var sql = new SummarySqlFields([plain, grouped], [(grouped, "EqualValues")], grouped);

        var result = RuntimeCacheValues.ForSummary(sql, new Dictionary<int, long> { [14] = 0 });

        RuntimeCacheValues.IsStandIn(result.RowGroups[0].Field).Should().BeTrue();
        result.RowGroups[0].Mode.Should().Be("EqualValues");
        RuntimeCacheValues.IsStandIn(result.Series!).Should().BeTrue();
        result.Fields[0].Should().BeSameAs(plain);
        RuntimeCacheValues.IsStandIn(result.Fields[1]).Should().BeTrue();
    }
    // ── builder ────────────────────────────────────────────────────────────────────────────────────────

    private readonly IRecordRepository _records = Substitute.For<IRecordRepository>();
    private readonly IRelationalProjector _relational = Substitute.For<IRelationalProjector>();
    private readonly IFormulaProjector _formulas = Substitute.For<IFormulaProjector>();
    private readonly IRuntimeFieldCacheStore _store = Substitute.For<IRuntimeFieldCacheStore>();

    private RuntimeCacheBuilder Builder(bool enabled = true, int batchSize = 100) => new(
        Substitute.For<IAppTableRepository>(), Substitute.For<IAppFieldRepository>(), Substitute.For<IReportRepository>(), _records,
        _relational, _formulas, Substitute.For<IMaterializedFieldState>(), _store,
        Options.Create(new RuntimeCacheOptions { Enabled = enabled, BatchSize = batchSize }), NullLogger<RuntimeCacheBuilder>.Instance);

    [Fact]
    public async Task BuildFieldAsync_WorksOutEveryRecordInBatchesAndMarksItReady()
    {
        var table = new AppTable { Id = 80, AppId = 1 };
        var field = Formula(14, "Formula_Number", "[F1] * 2");
        var fields = new List<AppField> { new() { Id = 1, AppTableId = 80, Fid = 1, TypeCode = "Number", Name = "F1" }, field };
        IReadOnlyDictionary<string, object?> Row(long id) => new Dictionary<string, object?> { ["Id"] = id, ["f_1"] = (decimal)id };
        var batch1 = Enumerable.Range(1, 100).Select(i => Row(i)).ToList();
        var batch2 = Enumerable.Range(101, 50).Select(i => Row(i)).ToList();
        _store.TryStartAsync(0, 80, 14, field.Id, Arg.Any<CancellationToken>()).Returns(true);
        _records.ListBatchAfterIdAsync(table, Arg.Any<IReadOnlyList<AppField>>(), 0, 100, Arg.Any<FilterGroup?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>(),
            Arg.Any<IReadOnlySet<long>?>(), Arg.Any<long?>()).Returns(batch1);
        _records.ListBatchAfterIdAsync(table, Arg.Any<IReadOnlyList<AppField>>(), 100, 100, Arg.Any<FilterGroup?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>(),
            Arg.Any<IReadOnlySet<long>?>(), Arg.Any<long?>()).Returns(batch2);
        _relational.ProjectAsync(table, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(), Arg.Any<CancellationToken>())
            .Returns(ci => ci.ArgAt<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(2).Select(_ => (IReadOnlyDictionary<long, object?>)new Dictionary<long, object?>()).ToList());
        _formulas.GetFormulaDependencies(Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IEnumerable<long>>()).Returns(new HashSet<long> { 1 });
        _formulas.Project(Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(),
                Arg.Any<IReadOnlyList<IReadOnlyDictionary<long, object?>>?>(), Arg.Any<AppTable?>())
            .Returns(ci => ci.ArgAt<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(1)
                .Select(r => (IReadOnlyDictionary<long, object?>)new Dictionary<long, object?> { [14] = (decimal)r["f_1"]! * 2 }).ToList());
        var written = new List<RuntimeCacheValue>();
        _store.WriteAsync(0, 80, 14, Arg.Do<IReadOnlyList<RuntimeCacheValue>>(written.AddRange), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var ok = await Builder().BuildFieldAsync(table, fields, field, cacheKey: 0);

        ok.Should().BeTrue();
        written.Should().HaveCount(150);
        written.Single(v => v.RecordId == 120).Num.Should().Be(240m);
        await _store.Received(1).FinishAsync(0, 80, 14, true, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BuildFieldAsync_AnotherBuilderHasIt_DoesNothing()
    {
        var field = Formula(14, "Formula_Number", "1");
        _store.TryStartAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(false);

        (await Builder().BuildFieldAsync(new AppTable { Id = 80 }, [field], field, 0)).Should().BeFalse();

        await _store.DidNotReceive().FinishAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BuildFieldAsync_ReadFails_MarksItFailed()
    {
        var table = new AppTable { Id = 80 };
        var field = Formula(14, "Formula_Number", "1");
        _store.TryStartAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(true);
        _records.ListBatchAfterIdAsync(table, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<FilterGroup?>(), Arg.Any<long?>(),
            Arg.Any<CancellationToken>(), Arg.Any<IReadOnlySet<long>?>(), Arg.Any<long?>())
            .Returns<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(_ => throw new InvalidOperationException("boom"));

        (await Builder().BuildFieldAsync(table, [field], field, 0)).Should().BeFalse();

        await _store.Received(1).FinishAsync(0, 80, 14, false, "boom", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WarmAppAsync_CacheSwitchedOff_DoesNothing() =>
        (await Builder(enabled: false).WarmAppAsync(1, 9)).Should().Be(0);

    // ── P6: data update → cache update ─────────────────────────────────────────────────────────────────

    private const long Child = 81, Parent = 80;

    private static AppField LookupField() => new()
    {
        Id = 7020, AppTableId = Child, Fid = 20, TypeCode = "Lookup", Name = "Parent name",
        Settings = JsonSerializer.Serialize(new { SourceTableId = Parent, ReferenceFid = 6, SourceFid = 7, SourceTypeCode = "Text", ResultTypeCode = "Text" })
    };

    private static AppField SummaryField() => new()
    {
        Id = 7021, AppTableId = Parent, Fid = 21, TypeCode = "Summary", Name = "Child count",
        Settings = JsonSerializer.Serialize(new { ChildTableId = Child, ReferenceFid = 6, Function = "Count", ResultTypeCode = "Number" })
    };

    [Fact]
    public async Task AffectedIds_SameTableChange_IsTheChangedRecords()
    {
        var ids = await Builder().AffectedIdsAsync(new AppTable { Id = Child }, LookupField(), [new(1, Child, 5, null), new(2, Child, 6, null)], default);

        ids.Should().BeEquivalentTo([5L, 6L]);
    }

    [Fact]
    public async Task AffectedIds_ParentChangeForALookup_IsItsChildren()
    {
        _store.IdsWhereAsync(Child, 6, Arg.Is<IReadOnlyCollection<long>>(v => v.SequenceEqual(new[] { 100L })), Arg.Any<CancellationToken>())
            .Returns(new List<long> { 5, 9 });

        var ids = await Builder().AffectedIdsAsync(new AppTable { Id = Child }, LookupField(), [new(1, Parent, 100, null)], default);

        ids.Should().BeEquivalentTo([5L, 9L]);
    }

    [Fact]
    public async Task AffectedIds_ChildChangeForASummary_IsItsParentsNowAndBeforeAMove()
    {
        _store.ColumnValuesAsync(Child, 6, Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>()).Returns(new List<long> { 100 });

        var ids = await Builder().AffectedIdsAsync(new AppTable { Id = Parent }, SummaryField(),
            [new(1, Child, 5, new Dictionary<int, long?> { [6] = 200 })], default);

        ids.Should().BeEquivalentTo([100L, 200L]);
    }

    [Fact]
    public async Task AffectedIds_WholeTableChangeOrDeeperChain_MeansRebuild()
    {
        (await Builder().AffectedIdsAsync(new AppTable { Id = Child }, LookupField(), [new(1, Child, null, null)], default)).Should().BeNull();
        (await Builder().AffectedIdsAsync(new AppTable { Id = Child }, LookupField(), [new(1, 999, 3, null)], default)).Should().BeNull();
    }

    [Fact]
    public async Task Refresh_RecomputesTheAffectedRecordsAndRemovesTheChanges()
    {
        var table = new AppTable { Id = Child };
        var field = LookupField();
        var fields = new List<AppField> { new() { Id = 7006, AppTableId = Child, Fid = 6, TypeCode = "Reference", Name = "Ref" }, field };
        var tables = Substitute.For<IAppTableRepository>();
        var fieldRepo = Substitute.For<IAppFieldRepository>();
        tables.GetByIdAsync(Child, Arg.Any<CancellationToken>()).Returns(table);
        fieldRepo.ListByTableAsync(Child, Arg.Any<CancellationToken>()).Returns(fields);
        _store.PendingChangesAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new List<RuntimeCacheChange> { new(11, Child, 5, null), new(12, Child, 6, null) });
        _store.FieldsReadingAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new List<RuntimeCachedField> { new(0, Child, 20, field.Id, RuntimeCacheStatus.Ready) });
        // Record 6 was deleted: only 5 comes back.
        _records.GetRowsByIdsAsync(table, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, object?>> { [5] = new Dictionary<string, object?> { ["Id"] = 5L } });
        _relational.ProjectAsync(table, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(), Arg.Any<CancellationToken>())
            .Returns(ci => ci.ArgAt<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(2).Select(_ => (IReadOnlyDictionary<long, object?>)new Dictionary<long, object?>()).ToList());
        _formulas.Project(Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(),
                Arg.Any<IReadOnlyList<IReadOnlyDictionary<long, object?>>?>(), Arg.Any<AppTable?>())
            .Returns(ci => ci.ArgAt<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(1)
                .Select(_ => (IReadOnlyDictionary<long, object?>)new Dictionary<long, object?> { [20] = "Acme" }).ToList());
        var builder = new RuntimeCacheBuilder(tables, fieldRepo, Substitute.For<IReportRepository>(), _records, _relational, _formulas,
            Substitute.For<IMaterializedFieldState>(), _store, Options.Create(new RuntimeCacheOptions { Enabled = true }), NullLogger<RuntimeCacheBuilder>.Instance);

        (await builder.RefreshAsync()).Should().Be(2);

        await _store.Received(1).ReplaceAsync(0, Child, 20,
            Arg.Is<IReadOnlyCollection<long>>(ids => ids.OrderBy(i => i).SequenceEqual(new[] { 5L, 6L })),
            Arg.Is<IReadOnlyList<RuntimeCacheValue>>(v => v.Count == 1 && v[0].RecordId == 5 && v[0].Text == "Acme"), Arg.Any<CancellationToken>());
        await _store.Received(1).DeleteChangesAsync(Arg.Is<IReadOnlyCollection<long>>(ids => ids.OrderBy(i => i).SequenceEqual(new[] { 11L, 12L })), Arg.Any<CancellationToken>());
        await _store.DidNotReceive().MarkStaleAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Refresh_PerUserValue_IsMarkedStaleNotRecomputed()
    {
        var tables = Substitute.For<IAppTableRepository>();
        tables.GetByIdAsync(Child, Arg.Any<CancellationToken>()).Returns(new AppTable { Id = Child });
        var fieldRepo = Substitute.For<IAppFieldRepository>();
        fieldRepo.ListByTableAsync(Child, Arg.Any<CancellationToken>()).Returns(new List<AppField> { LookupField() });
        _store.PendingChangesAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new List<RuntimeCacheChange> { new(11, Child, 5, null) });
        _store.FieldsReadingAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new List<RuntimeCachedField> { new(42, Child, 20, 7020, RuntimeCacheStatus.Ready) });
        var builder = new RuntimeCacheBuilder(tables, fieldRepo, Substitute.For<IReportRepository>(), _records, _relational, _formulas,
            Substitute.For<IMaterializedFieldState>(), _store, Options.Create(new RuntimeCacheOptions { Enabled = true }), NullLogger<RuntimeCacheBuilder>.Instance);

        await builder.RefreshAsync();

        await _store.Received(1).MarkStaleAsync(42, Child, 20, Arg.Any<CancellationToken>());
        await _store.DidNotReceive().ReplaceAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<IReadOnlyCollection<long>>(),
            Arg.Any<IReadOnlyList<RuntimeCacheValue>>(), Arg.Any<CancellationToken>());
        await _store.DidNotReceive().TryStartAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }
}
