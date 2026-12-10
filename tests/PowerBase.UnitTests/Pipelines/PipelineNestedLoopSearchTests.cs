using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Pipelines;
using PowerBase.Application.Records;
using PowerBase.Application.Reports;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.Pipelines;

/// <summary>
/// Loops inside loops over Search Records steps ("Recurring Task Creation (Core Service Only) Serenity Workflow":
/// Search Clients → Loop → Search Recurring → Loop → Create Task). A search inside a loop runs once per outer item and
/// each run must loop over its OWN results. The chunked (unlimited) search used to keep one workset per step ref, so from the
/// second outer item on the nested loop reopened the first item's finished workset and did nothing.
/// The workset repository here behaves like the SQL one (keyed by WorksetId, rows marked processed for good).
/// </summary>
public class PipelineNestedLoopSearchTests
{
    private static readonly Guid OuterTableId = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid InnerTableId = Guid.Parse("00000000-0000-0000-0000-0000000000b1");
    private static readonly Guid ThirdTableId = Guid.Parse("00000000-0000-0000-0000-0000000000c1");
    private static readonly Guid TargetTableId = Guid.Parse("00000000-0000-0000-0000-0000000000d1");

    /// <summary>Per-table rows; a single "eq" condition filters on f_{fid}; afterId/maxId/maxResults honoured like SQL.</summary>
    private sealed class TableSearchStub : IPipelineRecordSearchService, IKeysetPipelineRecordSearchService
    {
        public readonly Dictionary<long, List<Dictionary<string, object?>>> Rows = new();
        public readonly List<(long TableId, string? Filter)> Calls = new();
        public bool SupportsKeysetPaging => true;
        public Task<long> GetMaxRecordIdAsync(AppTable table, CancellationToken ct = default) =>
            Task.FromResult(Rows.TryGetValue(table.Id, out var rows) && rows.Count > 0 ? rows.Max(r => (long)r["Id"]!) : 0L);

        private IEnumerable<Dictionary<string, object?>> Match(AppTable table, FilterGroup? filter)
        {
            Calls.Add((table.Id, filter?.Nodes?.FirstOrDefault()?.Condition?.Value));
            var rows = Rows.TryGetValue(table.Id, out var r) ? r : new List<Dictionary<string, object?>>();
            var condition = filter?.Nodes?.Count == 1 ? filter.Nodes[0].Condition : null;
            return condition == null ? rows
                : rows.Where(row => string.Equals(Convert.ToString(row.GetValueOrDefault($"f_{condition.FieldId}")), condition.Value, StringComparison.Ordinal));
        }

        public async IAsyncEnumerable<IReadOnlyList<IReadOnlyDictionary<string, object?>>> SearchPagesAsync(
            AppTable table, IReadOnlyList<AppField> fields, int pageSize, FilterGroup? filterTree = null,
            long afterId = 0, long maxId = long.MaxValue, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            var rows = Match(table, filterTree).Where(r => (long)r["Id"]! > afterId && (long)r["Id"]! <= maxId).OrderBy(r => (long)r["Id"]!).ToList();
            foreach (var page in rows.Chunk(Math.Max(1, pageSize)))
            {
                await Task.Yield();
                yield return page.Select(r => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>(r)).ToList();
            }
        }

        public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> SearchAsync(AppTable table,
            IReadOnlyList<AppField> fields, int? maxResults = null, FilterGroup? filterTree = null,
            CancellationToken ct = default, int page = 1)
        {
            var rows = Match(table, filterTree).OrderBy(r => (long)r["Id"]!);
            var size = maxResults ?? int.MaxValue;
            var result = page > 1 && maxResults.HasValue ? rows.Skip((page - 1) * size).Take(size) : rows.Take(size);
            return Task.FromResult<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(
                result.Select(r => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>(r)).ToList());
        }

        public async IAsyncEnumerable<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ReadCopySnapshotAsync(
            AppTable table, IReadOnlyList<AppField> fields, FilterGroup? filterTree,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default) { await Task.CompletedTask; yield break; }
    }

    /// <summary>meta.PipelineSearchWorkset + its staged rows, as the SQL repository keeps them.</summary>
    private sealed class WorksetStore
    {
        public readonly Dictionary<Guid, PipelineSearchWorkset> Worksets = new();
        public readonly List<PipelineBulkEventRecord> Rows = new();
        private long _nextId;

        public void Attach(IPipelineRepository repo)
        {
            repo.GetOrCreateSearchWorksetAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var id = call.ArgAt<Guid>(0);
                    if (!Worksets.TryGetValue(id, out var w))
                        Worksets[id] = w = new PipelineSearchWorkset { WorksetId = id, RunMessageId = call.ArgAt<Guid>(1),
                            StepRefId = call.ArgAt<string>(2), SnapshotMaxRecordId = call.ArgAt<long>(3) };
                    return Clone(w);
                });
            repo.When(r => r.AppendSearchWorksetPageAsync(Arg.Any<PipelineSearchWorkset>(), Arg.Any<List<PipelineBulkEventRecord>>(), Arg.Any<long>(), Arg.Any<CancellationToken>()))
                .Do(call =>
                {
                    var w = Worksets[call.ArgAt<PipelineSearchWorkset>(0).WorksetId];
                    if (w.Status != "Discovering") throw new InvalidOperationException("checkpoint changed concurrently");
                    foreach (var row in call.ArgAt<List<PipelineBulkEventRecord>>(1))
                    {
                        if (Rows.Any(x => x.SearchWorksetId == row.SearchWorksetId && x.Ordinal == row.Ordinal))
                            throw new InvalidOperationException("UX_PipelineBulkEventRecord_SearchWorksetOrdinal violated");
                        row.Id = ++_nextId;
                        Rows.Add(row);
                    }
                    w.LastRecordId = call.ArgAt<long>(2);
                    w.DiscoveredCount += call.ArgAt<List<PipelineBulkEventRecord>>(1).Count;
                });
            repo.When(r => r.CompleteSearchWorksetDiscoveryAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()))
                .Do(call =>
                {
                    var w = Worksets[call.ArgAt<Guid>(0)];
                    if (w.Status == "Discovering") w.Status = w.DiscoveredCount == 0 ? "Completed" : "Ready";
                });
            repo.GetPendingSearchWorksetPageAsync(Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<CancellationToken>(), Arg.Any<long>())
                .Returns(call => (IReadOnlyList<PipelineBulkEventRecord>)Rows
                    .Where(r => r.SearchWorksetId == call.ArgAt<Guid>(0) && r.Processed is 0 or 2 && r.Ordinal > call.ArgAt<long>(3))
                    .OrderBy(r => r.Ordinal).Take(call.ArgAt<int>(1)).ToList());
            repo.When(r => r.MarkSearchWorksetRecordsProcessedAsync(Arg.Any<Guid>(), Arg.Any<List<long>>(), Arg.Any<byte>(), Arg.Any<CancellationToken>()))
                .Do(call =>
                {
                    foreach (var id in call.ArgAt<List<long>>(1))
                        Rows.Single(r => r.Id == id && r.SearchWorksetId == call.ArgAt<Guid>(0)).Processed = call.ArgAt<byte>(2);
                    var w = Worksets[call.ArgAt<Guid>(0)];
                    if (w.Status == "Ready" && !Rows.Any(r => r.SearchWorksetId == w.WorksetId && r.Processed is 0 or 2)) w.Status = "Completed";
                });
        }

        private static PipelineSearchWorkset Clone(PipelineSearchWorkset w) => new()
        {
            WorksetId = w.WorksetId, RunMessageId = w.RunMessageId, StepRefId = w.StepRefId, Status = w.Status,
            LastRecordId = w.LastRecordId, DiscoverySource = w.DiscoverySource, LastSearchCursor = w.LastSearchCursor,
            SnapshotMaxRecordId = w.SnapshotMaxRecordId, DiscoveredCount = w.DiscoveredCount
        };
    }

    /// <summary>How the loops run: classic (EnableLoopBatches off), batched one record at a time, or the production setting
    /// (appsettings.json: batches, bulk Create Record, 4 parallel workers).</summary>
    public enum LoopMode { Classic, BatchedSequential, Production }

    private readonly ServiceProvider _services;
    private readonly IPipelineRepository _pipelineRepo = Substitute.For<IPipelineRepository>();
    private readonly IRecordRepository _recordRepo = Substitute.For<IRecordRepository>();
    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly IPipelineStepIdempotencyRepository _idempotencyRepo = Substitute.For<IPipelineStepIdempotencyRepository>();
    private readonly PipelineExecutionOptions _options = new();
    private readonly TableSearchStub _search = new();
    private readonly WorksetStore _store = new();
    private readonly List<(long TableId, Dictionary<long, object?> Values)> _created = new();
    private readonly Guid _messageId = Guid.NewGuid();
    private readonly Dictionary<Guid, long> _recordIds = new();
    private long _nextRecordId;

    public PipelineNestedLoopSearchTests()
    {
        _store.Attach(_pipelineRepo);
        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>()).Returns((Guid.NewGuid(), 1L));
        _pipelineRepo.GetByIdAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new Pipeline { Id = 1, IsActive = true });

        // Durable step receipts, as audit.PipelineStepIdempotencyLog keeps them: a retried run replays finished steps.
        var receipts = new Dictionary<string, string>();
        string Key(Guid m, Guid s, byte[] h) => $"{m}:{s}:{Convert.ToHexString(h)}";
        _idempotencyRepo.GetByExecutionKeyAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<byte[]>(), Arg.Any<System.Data.IDbTransaction?>(), Arg.Any<CancellationToken>())
            .Returns(call => { lock (receipts) return receipts.GetValueOrDefault(Key(call.ArgAt<Guid>(0), call.ArgAt<Guid>(1), call.ArgAt<byte[]>(2))); });
        _idempotencyRepo.When(r => r.InsertAsync(Arg.Any<PipelineStepIdempotencyLog>(), Arg.Any<System.Data.IDbTransaction?>(), Arg.Any<CancellationToken>()))
            .Do(call => { var log = call.ArgAt<PipelineStepIdempotencyLog>(0); lock (receipts) receipts[Key(log.MessageId, log.StepPublicId, log.ExecutionPathHash)] = log.OutputJson; });
        _idempotencyRepo.When(r => r.InsertManyAsync(Arg.Any<IReadOnlyCollection<PipelineStepIdempotencyLog>>(), Arg.Any<System.Data.IDbTransaction?>(), Arg.Any<CancellationToken>()))
            .Do(call => { lock (receipts) foreach (var log in call.ArgAt<IReadOnlyCollection<PipelineStepIdempotencyLog>>(0))
                receipts[Key(log.MessageId, log.StepPublicId, log.ExecutionPathHash)] = log.OutputJson; });
        _idempotencyRepo.GetManyByExecutionKeysAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<IReadOnlyCollection<byte[]>>(), Arg.Any<System.Data.IDbTransaction?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                lock (receipts)
                    return (IReadOnlyDictionary<string, string>)call.ArgAt<IReadOnlyCollection<byte[]>>(2)
                        .Where(h => receipts.ContainsKey(Key(call.ArgAt<Guid>(0), call.ArgAt<Guid>(1), h)))
                        .ToDictionary(Convert.ToHexString, h => receipts[Key(call.ArgAt<Guid>(0), call.ArgAt<Guid>(1), h)]);
            });

        var tables = new Dictionary<Guid, long> { [OuterTableId] = 101, [InnerTableId] = 102, [ThirdTableId] = 103, [TargetTableId] = 104 };
        foreach (var (publicId, id) in tables)
        {
            _tableRepo.GetByPublicIdAsync(publicId, Arg.Any<CancellationToken>()).Returns(new AppTable { Id = id, PublicId = publicId });
            _fieldRepo.ListByTableAsync(id, Arg.Any<CancellationToken>()).Returns(new List<AppField>
            {
                new() { Id = id * 10 + 1, Fid = 1, Name = "Name", TypeCode = "Text" },
                new() { Id = id * 10 + 2, Fid = 2, Name = "Parent", TypeCode = "Text" },
                new() { Id = id * 10 + 3, Fid = 3, Name = "Extra", TypeCode = "Text" },
                new() { Id = id * 10 + 4, Fid = 4, Name = "Flag", TypeCode = "Text" },
                new() { Id = id * 10 + 5, Fid = 5, Name = "Amount", TypeCode = "Number" },
                new() { Id = id * 10 + 6, Fid = 6, Name = "Due", TypeCode = "Date" }
            });
        }
        // Record by record (CreateAsync) and in bulk (CreateManyAsync), as the loop decides.
        _recordRepo.CreateAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyDictionary<long, object?>>(),
                Arg.Any<System.Data.IDbTransaction?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>())
            .Returns(call =>
            {
                lock (_created) _created.Add((call.ArgAt<AppTable>(0).Id, new Dictionary<long, object?>(call.ArgAt<IReadOnlyDictionary<long, object?>>(2))));
                return Guid.NewGuid();
            });
        _recordRepo.CreateManyAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyList<IReadOnlyDictionary<long, object?>>>(),
                Arg.Any<System.Data.IDbTransaction>(), Arg.Any<CancellationToken>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>())
            .Returns(call =>
            {
                var ids = new List<Guid>();
                lock (_created)
                    foreach (var row in call.ArgAt<IReadOnlyList<IReadOnlyDictionary<long, object?>>>(2))
                    {
                        _created.Add((call.ArgAt<AppTable>(0).Id, new Dictionary<long, object?>(row)));
                        var id = Guid.NewGuid();
                        _recordIds[id] = ++_nextRecordId;
                        ids.Add(id);
                    }
                return (IReadOnlyList<Guid>)ids;
            });
        _recordRepo.GetActiveRecordIdsByPublicIdsAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<System.Data.IDbTransaction?>(), Arg.Any<CancellationToken>())
            .Returns(call => { lock (_created) return (IReadOnlyDictionary<Guid, long>)call.ArgAt<IReadOnlyCollection<Guid>>(1).ToDictionary(id => id, id => _recordIds[id]); });
        _recordRepo.GetBulkUpsertRowsByIdsAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<System.Data.IDbTransaction>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyDictionary<long, IReadOnlyDictionary<string, object?>>>(new Dictionary<long, IReadOnlyDictionary<string, object?>>()));

        var services = new ServiceCollection();
        services.AddSingleton(Options.Create(_options));
        services.AddSingleton(_pipelineRepo);
        services.AddSingleton(_recordRepo);
        services.AddSingleton(_tableRepo);
        services.AddSingleton(_fieldRepo);
        services.AddSingleton(_idempotencyRepo);
        services.AddSingleton<IPipelineRecordSearchService>(_search);
        services.AddSingleton<PipelineLoopWorkerPool>();
        services.AddScoped<IPipelineEngine, PipelineEngine>();
        services.AddScoped<IQueryContext>(_ =>
        {
            var query = Substitute.For<IQueryContext>();
            query.TenantId.Returns(42L);
            query.UserId.Returns(7L);
            return query;
        });
        services.AddScoped<ITenantUnitOfWork>(_ => Substitute.For<ITenantUnitOfWork>());
        services.AddSingleton(Substitute.For<IRecordWriteService>());
        services.AddSingleton(Substitute.For<IRelationshipRepository>());
        services.AddSingleton(Substitute.For<IEmailService>());
        services.AddSingleton(Substitute.For<IHttpClientFactory>());
        services.AddSingleton(Substitute.For<IFileStorageService>());
        services.AddSingleton(Substitute.For<ILogger<PipelineEngine>>());
        services.AddSingleton(Substitute.For<IPipelineTriggerInterceptor>());
        services.AddSingleton(Substitute.For<IPipelineAuditFormatter>());
        services.AddSingleton(Substitute.For<IAdminRepository>());
        services.AddSingleton(Substitute.For<ITenantRepository>());
        _services = services.BuildServiceProvider();
    }

    private void Use(LoopMode mode)
    {
        _options.EnableLoopBatches = mode != LoopMode.Classic;
        _options.BulkCreateRecordsInLoops = mode == LoopMode.Production;
        _options.LoopConcurrency = mode == LoopMode.Production ? 4 : 1;
        _options.LoopBatchSize = 100;
    }

    private void Seed(Guid table, params (string Name, string Parent, string Flag)[] rows)
    {
        var id = table == OuterTableId ? 101L : table == InnerTableId ? 102L : table == ThirdTableId ? 103L : 104L;
        var list = _search.Rows.TryGetValue(id, out var existing) ? existing : _search.Rows[id] = new();
        foreach (var row in rows)
        {
            var rid = (long)list.Count + 1;
            list.Add(new Dictionary<string, object?> { ["Id"] = rid, ["PublicId"] = Guid.NewGuid(), ["f_1"] = row.Name, ["f_2"] = row.Parent, ["f_4"] = row.Flag });
        }
    }

    private static PipelineStep Search(long id, string refId, Guid table, long? parent = null, string? branch = null, int order = 0,
        int? maxResults = null, string? filterValue = null) => new()
    {
        Id = id, PublicId = Guid.NewGuid(), PipelineId = 1, RefId = refId, Type = "query", Subtype = "search-records",
        ParentStepId = parent, ParentBranch = branch, DisplayOrder = order,
        ConfigJson = JsonSerializer.Serialize(new { TableId = table, MaxResults = maxResults,
            FilterField = filterValue == null ? "" : "fid_2", FilterValue = filterValue ?? "" })
    };

    private static PipelineStep Loop(long id, string refId, string over, long? parent = null, string? branch = null, int order = 0) => new()
    {
        Id = id, PublicId = Guid.NewGuid(), PipelineId = 1, RefId = refId, Type = "loop", Subtype = "for-each",
        ParentStepId = parent, ParentBranch = branch, DisplayOrder = order,
        ConfigJson = JsonSerializer.Serialize(new { LoopOverStepId = over })
    };

    private static PipelineStep Create(long id, string refId, long parent, string branch, int order, params (string Field, string Value)[] mappings) => new()
    {
        Id = id, PublicId = Guid.NewGuid(), PipelineId = 1, RefId = refId, Type = "action", Subtype = "create-record",
        ParentStepId = parent, ParentBranch = branch, DisplayOrder = order,
        ConfigJson = JsonSerializer.Serialize(new { TableId = TargetTableId,
            FieldMappings = mappings.Select(m => new { field = m.Field, value = m.Value }).ToList() })
    };

    private static PipelineStep Condition(long id, string refId, long parent, string branch, int order, string left, string op, string right) => new()
    {
        Id = id, PublicId = Guid.NewGuid(), PipelineId = 1, RefId = refId, Type = "condition", Subtype = "if-else",
        ParentStepId = parent, ParentBranch = branch, DisplayOrder = order,
        ConfigJson = JsonSerializer.Serialize(new { ruleGroups = new[] { new { logicalOp = "AND",
            rules = new[] { new { type = "rule", left, op, right } } } } })
    };

    private async Task RunAsync(List<PipelineStep> steps, bool withMessageId = true)
    {
        _pipelineRepo.GetStepsByPipelineIdAsync(1, Arg.Any<CancellationToken>()).Returns(steps);
        using var scope = _services.CreateScope();
        var engine = scope.ServiceProvider.GetRequiredService<IPipelineEngine>();
        await engine.ExecuteAsync(new PipelineExecutionTask { PipelineId = 1, TenantId = 1, TriggerEvent = "manual",
            TriggerPayloadJson = "{}", MessageId = withMessageId ? _messageId.ToString() : null }, CancellationToken.None);
    }

    private List<string> CreatedPairs() => _created.Where(c => c.TableId == 104)
        .Select(c => $"{c.Values.GetValueOrDefault(1)}|{c.Values.GetValueOrDefault(2)}").ToList();

    /// <summary>Exactly these records, each once. Parallel workers may write one batch's records in any order; the other modes
    /// write them in loop order.</summary>
    private static void AssertExactly(LoopMode mode, IReadOnlyList<string> actual, params string[] expected)
    {
        if (mode == LoopMode.Production) actual.Should().BeEquivalentTo(expected);
        else actual.Should().BeEquivalentTo(expected, o => o.WithStrictOrdering());
    }

    private void AssertWorksetsFinished()
    {
        var logged = EngineProblems();
        _store.Worksets.Values.Should().OnlyContain(w => w.Status == "Completed", logged);
        _store.Rows.Should().OnlyContain(r => r.Processed == 1, logged);
    }

    /// <summary>The warnings and errors the engine logged, for a failure message.</summary>
    private string EngineProblems()
    {
        var logger = _services.GetRequiredService<ILogger<PipelineEngine>>();
        return "engine logged: " + string.Join(" || ", logger.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == "Log" && c.GetArguments()[0] is LogLevel level && level >= LogLevel.Warning)
            .Select(c => $"{c.GetArguments()[2]} {(c.GetArguments()[3] as Exception)?.ToString()}"));
    }

    private static List<PipelineStep> SerenityShape(bool filterInnerByOuter, int? innerLimit = null, bool outerLimited = false) => new()
    {
        Search(1, "ref_a", OuterTableId, maxResults: outerLimited ? 100 : null),
        Loop(2, "ref_1", "ref_a", order: 1),
        Search(3, "ref_b", InnerTableId, 2, "children", 0, innerLimit, filterInnerByOuter ? "{{steps.ref_a.fid_1}}" : null),
        Loop(4, "ref_2", "ref_b", 2, "children", 1),
        Create(5, "ref_c", 4, "children", 0, ("fid_1", "{{steps.ref_a.fid_1}}"), ("fid_2", "{{steps.ref_b.fid_1}}"))
    };

    /// <summary>Clients → Loop → Recurring (searched per client) → Loop → Create: every client gets every one of its recurring rows.</summary>
    [Theory]
    [InlineData(LoopMode.Classic, false, null)]
    [InlineData(LoopMode.BatchedSequential, false, null)]
    [InlineData(LoopMode.Production, false, null)]
    [InlineData(LoopMode.Classic, true, null)]
    [InlineData(LoopMode.BatchedSequential, true, null)]
    [InlineData(LoopMode.Production, true, null)]
    [InlineData(LoopMode.Classic, false, 50)]   // inner search with a small limit: an in-memory list, not a workset
    [InlineData(LoopMode.Production, false, 50)]
    [InlineData(LoopMode.Production, true, 50)]
    public async Task NestedLoop_InnerSearchPerOuterItem_RunsForEveryOuterItem(LoopMode mode, bool outerLimited, int? innerLimit)
    {
        Use(mode);
        Seed(OuterTableId, ("C1", "", ""), ("C2", "", ""), ("C3", "", ""));
        Seed(InnerTableId, ("R1a", "C1", ""), ("R1b", "C1", ""), ("R2a", "C2", ""), ("R2b", "C2", ""), ("R2c", "C2", ""), ("R3a", "C3", ""));

        await RunAsync(SerenityShape(true, innerLimit, outerLimited));

        AssertExactly(mode, CreatedPairs(), "C1|R1a", "C1|R1b", "C2|R2a", "C2|R2b", "C2|R2c", "C3|R3a");
        if (innerLimit == null)
            _store.Worksets.Values.Count(w => w.StepRefId == "ref_b").Should().Be(3, "each outer item runs its own search");
        AssertWorksetsFinished();
    }

    /// <summary>The case reported on "Recurring Task Creation (Core Service Only) Serenity Workflow": Search Recurring is not
    /// filtered by the client, so every client loops over the same recurring rows — before the fix only the first client did.</summary>
    [Theory]
    [InlineData(LoopMode.Classic)]
    [InlineData(LoopMode.BatchedSequential)]
    [InlineData(LoopMode.Production)]
    public async Task NestedLoop_SameInnerResultsForEveryOuterItem_CreatesForEveryPair(LoopMode mode)
    {
        Use(mode);
        Seed(OuterTableId, ("C1", "", ""), ("C2", "", ""), ("C3", "", ""), ("C4", "", ""));
        Seed(InnerTableId, ("T1", "", ""), ("T2", "", ""));

        await RunAsync(SerenityShape(false));

        AssertExactly(mode, CreatedPairs(), "C1|T1", "C1|T2", "C2|T1", "C2|T2", "C3|T1", "C3|T2", "C4|T1", "C4|T2");
        AssertWorksetsFinished();
    }

    /// <summary>More outer and inner records than one loop batch (LoopBatchSize) and than one search page.</summary>
    [Theory]
    [InlineData(LoopMode.Classic)]
    [InlineData(LoopMode.BatchedSequential)]
    [InlineData(LoopMode.Production)]
    public async Task NestedLoop_MoreRecordsThanOneBatchAndPage_AllPairsCreatedOnce(LoopMode mode)
    {
        Use(mode);
        _options.LoopBatchSize = 7;
        _options.SearchRecordsPageSize = 5;
        Seed(OuterTableId, Enumerable.Range(1, 12).Select(i => ($"C{i}", "", "")).ToArray());
        Seed(InnerTableId, Enumerable.Range(1, 9).Select(i => ($"T{i}", "", "")).ToArray());

        await RunAsync(SerenityShape(false));

        var expected = Enumerable.Range(1, 12).SelectMany(c => Enumerable.Range(1, 9).Select(t => $"C{c}|T{t}")).ToArray();
        AssertExactly(mode, CreatedPairs(), expected);
        AssertWorksetsFinished();
    }

    /// <summary>Some outer items find nothing: their empty workset must not stop the later items' loops.</summary>
    [Theory]
    [InlineData(LoopMode.Classic)]
    [InlineData(LoopMode.Production)]
    public async Task NestedLoop_EmptyInnerSearchForSomeOuterItems_LaterItemsStillLoop(LoopMode mode)
    {
        Use(mode);
        Seed(OuterTableId, ("C1", "", ""), ("C2", "", ""), ("C3", "", ""), ("C4", "", ""));
        Seed(InnerTableId, ("R2", "C2", ""), ("R4a", "C4", ""), ("R4b", "C4", ""));

        await RunAsync(SerenityShape(true));

        AssertExactly(mode, CreatedPairs(), "C2|R2", "C4|R4a", "C4|R4b");
        AssertWorksetsFinished();
    }

    /// <summary>The outer search finds nothing: nothing inside runs, and the run still finishes.</summary>
    [Theory]
    [InlineData(LoopMode.Classic)]
    [InlineData(LoopMode.Production)]
    public async Task NestedLoop_EmptyOuterSearch_NothingCreated(LoopMode mode)
    {
        Use(mode);
        Seed(InnerTableId, ("T1", "", ""));

        await RunAsync(SerenityShape(false));

        CreatedPairs().Should().BeEmpty();
        _store.Worksets.Values.Where(w => w.StepRefId == "ref_b").Should().BeEmpty();
    }

    /// <summary>Three levels: Clients → Recurring → Types, each level searched per item of the level above.</summary>
    [Theory]
    [InlineData(LoopMode.Classic)]
    [InlineData(LoopMode.BatchedSequential)]
    [InlineData(LoopMode.Production)]
    public async Task TripleNestedLoop_EveryLevelRunsForEveryParentItem(LoopMode mode)
    {
        Use(mode);
        Seed(OuterTableId, ("C1", "", ""), ("C2", "", ""));
        Seed(InnerTableId, ("R1", "C1", ""), ("R2", "C1", ""), ("R3", "C2", ""));
        Seed(ThirdTableId, ("X1", "R1", ""), ("X2", "R1", ""), ("X3", "R2", ""), ("X4", "R3", ""), ("X5", "R3", ""));
        var steps = new List<PipelineStep>
        {
            Search(1, "ref_a", OuterTableId),
            Loop(2, "ref_1", "ref_a", order: 1),
            Search(3, "ref_b", InnerTableId, 2, "children", 0, filterValue: "{{steps.ref_a.fid_1}}"),
            Loop(4, "ref_2", "ref_b", 2, "children", 1),
            Search(5, "ref_x", ThirdTableId, 4, "children", 0, filterValue: "{{steps.ref_b.fid_1}}"),
            Loop(6, "ref_3", "ref_x", 4, "children", 1),
            Create(7, "ref_c", 6, "children", 0, ("fid_1", "{{steps.ref_a.fid_1}}"), ("fid_2", "{{steps.ref_b.fid_1}}"),
                ("fid_3", "{{steps.ref_x.fid_1}}"))
        };

        await RunAsync(steps);

        AssertExactly(mode, _created.Select(c => $"{c.Values[1]}|{c.Values[2]}|{c.Values[3]}").ToList(),
            "C1|R1|X1", "C1|R1|X2", "C1|R2|X3", "C2|R3|X4", "C2|R3|X5");
        _store.Worksets.Values.Count(w => w.StepRefId == "ref_x").Should().Be(3);
        AssertWorksetsFinished();
    }

    /// <summary>Search + loop inside a Condition inside the outer loop (the Serenity flow's "cores required > 0" branch),
    /// and a Condition inside the nested loop: both evaluated per item.</summary>
    [Theory]
    [InlineData(LoopMode.Classic)]
    [InlineData(LoopMode.BatchedSequential)]
    [InlineData(LoopMode.Production)]
    public async Task NestedLoop_InsideConditionAndWithConditionInside_EvaluatedPerItem(LoopMode mode)
    {
        Use(mode);
        Seed(OuterTableId, ("C1", "", "yes"), ("C2", "", "no"), ("C3", "", "yes"));
        Seed(InnerTableId, ("R1", "C1", "go"), ("R1x", "C1", "skip"), ("R2", "C2", "go"), ("R3", "C3", "go"), ("R3b", "C3", "go"));
        var steps = new List<PipelineStep>
        {
            Search(1, "ref_a", OuterTableId),
            Loop(2, "ref_1", "ref_a", order: 1),
            Condition(3, "ref_4", 2, "children", 0, "{{steps.ref_a.fid_4}}", "equals", "yes"),
            Search(4, "ref_b", InnerTableId, 3, "children", 0, filterValue: "{{steps.ref_a.fid_1}}"),
            Loop(5, "ref_2", "ref_b", 3, "children", 1),
            Condition(6, "ref_3", 5, "children", 0, "{{steps.ref_b.fid_4}}", "equals", "go"),
            Create(7, "ref_c", 6, "children", 0, ("fid_1", "{{steps.ref_a.fid_1}}"), ("fid_2", "{{steps.ref_b.fid_1}}"))
        };

        await RunAsync(steps);

        AssertExactly(mode, CreatedPairs(), "C1|R1", "C3|R3", "C3|R3b");
        _store.Worksets.Values.Count(w => w.StepRefId == "ref_b").Should().Be(2, "C2's condition is false, so it never searches");
        AssertWorksetsFinished();
    }

    /// <summary>The whole Serenity layout: two sibling nested loops inside the outer loop (Search Recurring loop, then a limited
    /// Search Tasks loop in a condition) plus a top-level search + loop after the outer loop (Search Reoccurring To Reset Date).</summary>
    [Theory]
    [InlineData(LoopMode.Classic)]
    [InlineData(LoopMode.BatchedSequential)]
    [InlineData(LoopMode.Production)]
    public async Task NestedLoop_TwoSiblingInnerLoopsAndTopLevelLoopAfter_AllRunFully(LoopMode mode)
    {
        Use(mode);
        Seed(OuterTableId, ("C1", "", "yes"), ("C2", "", "yes"), ("C3", "", "no"));
        Seed(InnerTableId, ("R1", "", ""), ("R2", "", ""));
        Seed(ThirdTableId, ("T1", "", ""), ("T2", "", ""), ("T3", "", ""), ("T4", "", ""), ("T5", "", ""));
        var steps = new List<PipelineStep>
        {
            Search(1, "ref_a", OuterTableId),
            Loop(2, "ref_1", "ref_a", order: 1),
            Search(3, "ref_b", InnerTableId, 2, "children", 0),
            Loop(4, "ref_2", "ref_b", 2, "children", 1),
            Create(5, "ref_c", 4, "children", 0, ("fid_1", "{{steps.ref_a.fid_1}}"), ("fid_2", "{{steps.ref_b.fid_1}}")),
            Condition(6, "ref_4", 2, "children", 2, "{{steps.ref_a.fid_4}}", "equals", "yes"),
            Search(7, "ref_f", ThirdTableId, 6, "children", 0, maxResults: 4),
            Loop(8, "ref_5", "ref_f", 6, "children", 1),
            Create(9, "ref_h", 8, "children", 0, ("fid_1", "{{steps.ref_a.fid_1}}"), ("fid_2", "{{steps.ref_f.fid_1}}")),
            Search(10, "ref_i", InnerTableId, order: 2),
            Loop(11, "ref_7", "ref_i", order: 3),
            Create(12, "ref_j", 11, "children", 0, ("fid_1", "top"), ("fid_2", "{{steps.ref_i.fid_1}}"))
        };

        await RunAsync(steps);

        AssertExactly(mode, CreatedPairs(),
            "C1|R1", "C1|R2", "C1|T1", "C1|T2", "C1|T3", "C1|T4",
            "C2|R1", "C2|R2", "C2|T1", "C2|T2", "C2|T3", "C2|T4",
            "C3|R1", "C3|R2",
            "top|R1", "top|R2");
        AssertWorksetsFinished();
    }

    /// <summary>Without a run message id the search is never chunked: nested loops still run for every item.</summary>
    [Theory]
    [InlineData(LoopMode.Classic)]
    [InlineData(LoopMode.Production)]
    public async Task NestedLoop_WithoutMessageId_InMemorySearchesStillNest(LoopMode mode)
    {
        Use(mode);
        Seed(OuterTableId, ("C1", "", ""), ("C2", "", ""));
        Seed(InnerTableId, ("R1", "", ""), ("R2", "", ""));

        await RunAsync(SerenityShape(false), withMessageId: false);

        AssertExactly(mode, CreatedPairs(), "C1|R1", "C1|R2", "C2|R1", "C2|R2");
        _store.Worksets.Should().BeEmpty();
    }

    /// <summary>A second attempt of the same run (a retry) finds the same worksets and receipts again: nothing is written twice.</summary>
    [Theory]
    [InlineData(LoopMode.Classic)]
    [InlineData(LoopMode.Production)]
    public async Task NestedLoop_RetryOfSameRun_ResumesSameWorksetsWithoutDuplicates(LoopMode mode)
    {
        Use(mode);
        Seed(OuterTableId, ("C1", "", ""), ("C2", "", ""));
        Seed(InnerTableId, ("R1", "", ""), ("R2", "", ""));
        var steps = SerenityShape(false);

        await RunAsync(steps);
        var worksetsAfterFirst = _store.Worksets.Keys.ToHashSet();
        await RunAsync(steps);

        _store.Worksets.Keys.Should().BeEquivalentTo(worksetsAfterFirst, "the same places in the same run map to the same worksets");
        AssertExactly(mode, CreatedPairs(), "C1|R1", "C1|R2", "C2|R1", "C2|R2");
    }

    /// <summary>A retry after the run stopped part way (rows of the second client's inner search still pending) finishes
    /// exactly the rows that were left.</summary>
    [Fact]
    public async Task NestedLoop_RetryAfterInterruption_FinishesOnlyWhatWasLeft()
    {
        Use(LoopMode.Classic);
        Seed(OuterTableId, ("C1", "", ""), ("C2", "", ""));
        Seed(InnerTableId, ("R1", "", ""), ("R2", "", ""), ("R3", "", ""));
        var steps = SerenityShape(false);
        var calls = 0;
        _recordRepo.CreateAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyDictionary<long, object?>>(),
                Arg.Any<System.Data.IDbTransaction?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>())
            .Returns(call =>
            {
                if (++calls == 5) throw new OperationCanceledException("worker stopped");
                lock (_created) _created.Add((call.ArgAt<AppTable>(0).Id, new Dictionary<long, object?>(call.ArgAt<IReadOnlyDictionary<long, object?>>(2))));
                return Guid.NewGuid();
            });

        var first = async () => await RunAsync(steps);
        await first.Should().ThrowAsync<OperationCanceledException>();
        CreatedPairs().Should().Equal("C1|R1", "C1|R2", "C1|R3", "C2|R1");

        await RunAsync(steps);

        CreatedPairs().Should().Equal("C1|R1", "C1|R2", "C1|R3", "C2|R1", "C2|R2", "C2|R3");
        AssertWorksetsFinished();
    }

    [Fact]
    public void WorksetId_TopLevelSearch_KeepsTheIdItHadBefore()
    {
        var messageId = Guid.NewGuid();
        var legacy = new Guid(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{messageId:N}:ref_a")).AsSpan(0, 16));

        PipelineEngine.CreateDeterministicWorksetId(messageId, "ref_a", "root/ref_a").Should().Be(legacy);
    }

    [Fact]
    public void WorksetId_SearchInsideLoop_DiffersPerIterationAndIsStable()
    {
        var messageId = Guid.NewGuid();
        var first = PipelineEngine.CreateDeterministicWorksetId(messageId, "ref_b", "root/ref_1/search_workset_1/ref_b");
        var second = PipelineEngine.CreateDeterministicWorksetId(messageId, "ref_b", "root/ref_1/search_workset_2/ref_b");
        var indexed = PipelineEngine.CreateDeterministicWorksetId(messageId, "ref_b", "root/ref_1/loop_index_1/ref_b");

        first.Should().NotBe(second);
        first.Should().NotBe(indexed);
        PipelineEngine.CreateDeterministicWorksetId(messageId, "ref_b", "root/ref_1/search_workset_1/ref_b").Should().Be(first);
        PipelineEngine.CreateDeterministicWorksetId(Guid.NewGuid(), "ref_b", "root/ref_1/search_workset_1/ref_b").Should().NotBe(first);
    }

    // ───────────── Conditions inside loops ─────────────
    // Every case runs in the three loop modes; each loop item takes exactly one branch.

    private static PipelineStep ConditionGroups(long id, string refId, long? parent, string? branch, int order, object[] ruleGroups) => new()
    {
        Id = id, PublicId = Guid.NewGuid(), PipelineId = 1, RefId = refId, Type = "condition", Subtype = "if-else",
        ParentStepId = parent, ParentBranch = branch, DisplayOrder = order,
        ConfigJson = JsonSerializer.Serialize(new { ruleGroups })
    };

    private static object R(string left, string op, string right = "") => new { type = "rule", left, op, right };
    /// <summary>One box of rules. The editor saves a new box with logicalOp "OR"; a box inside "Add group" has none.</summary>
    private static object Box(string? logicalOp, params object[] rules) => logicalOp == null ? new { rules } : new { logicalOp, rules };
    private static object Nested(params object[] boxes) => new { type = "nested", groups = boxes };

    private void SeedRow(Guid table, string name, string flag, decimal? amount = null, string? due = null, string parent = "")
    {
        Seed(table, (name, parent, flag));
        var id = table == OuterTableId ? 101L : table == InnerTableId ? 102L : table == ThirdTableId ? 103L : 104L;
        var row = _search.Rows[id][^1];
        row["f_5"] = amount;
        row["f_6"] = due;
    }

    /// <summary>Search → Loop → Condition → (yes: Create "name|yes") / (else: Create "name|no").</summary>
    private static List<PipelineStep> LoopWithCondition(params object[] ruleGroups) => new()
    {
        Search(1, "ref_a", OuterTableId),
        Loop(2, "ref_1", "ref_a", order: 1),
        ConditionGroups(3, "ref_3", 2, "children", 0, ruleGroups),
        Create(4, "ref_c", 3, "children", 0, ("fid_1", "{{steps.ref_a.fid_1}}"), ("fid_2", "yes")),
        Create(5, "ref_d", 3, "elseChildren", 0, ("fid_1", "{{steps.ref_a.fid_1}}"), ("fid_2", "no"))
    };

    private void SeedFourClients()
    {
        SeedRow(OuterTableId, "C1", "Active", 5, "2026-01-10");
        SeedRow(OuterTableId, "C2", "Active", 50, "2026-03-10");
        SeedRow(OuterTableId, "C3", "Inactive", 50, "2026-01-10");
        SeedRow(OuterTableId, "C4", "", null, null);
    }

    /// <summary>A box built in the editor: saved with logicalOp "OR", the user pressed "And" — the screen reads "Flag is Active and
    /// Amount &gt; 10". Before the fix the engine OR-ed it, so C1 (Active, 5) and C3 (Inactive, 50) wrongly took the yes branch.</summary>
    [Theory]
    [InlineData(LoopMode.Classic, "OR")]
    [InlineData(LoopMode.BatchedSequential, "OR")]
    [InlineData(LoopMode.Production, "OR")]
    [InlineData(LoopMode.Classic, "AND")]
    [InlineData(LoopMode.Production, "AND")]
    [InlineData(LoopMode.Classic, null)]
    [InlineData(LoopMode.Production, null)]
    public async Task Condition_RulesInOneBox_AreAndedWhateverLogicalOpWasSaved(LoopMode mode, string? logicalOp)
    {
        Use(mode);
        SeedFourClients();

        await RunAsync(LoopWithCondition(Box(logicalOp,
            R("{{steps.ref_a.fid_4}}", "equals", "Active"),
            R("{{steps.ref_a.fid_5}}", "greater_than", "10"))));

        AssertExactly(mode, CreatedPairs(), "C1|no", "C2|yes", "C3|no", "C4|no");
    }

    /// <summary>Two boxes ("Or" button): either box matching is enough.</summary>
    [Theory]
    [InlineData(LoopMode.Classic)]
    [InlineData(LoopMode.BatchedSequential)]
    [InlineData(LoopMode.Production)]
    public async Task Condition_TwoBoxes_AreOred(LoopMode mode)
    {
        Use(mode);
        SeedFourClients();

        await RunAsync(LoopWithCondition(
            Box("OR", R("{{steps.ref_a.fid_4}}", "equals", "Inactive")),
            Box("OR", R("{{steps.ref_a.fid_4}}", "equals", "Active"), R("{{steps.ref_a.fid_5}}", "less_than", "10"))));

        AssertExactly(mode, CreatedPairs(), "C1|yes", "C2|no", "C3|yes", "C4|no");
    }

    /// <summary>"Add group": Flag is Active and ((Amount ≥ 50 and Due before Feb) or Name is C1). The boxes inside a group carry no
    /// logicalOp; their rules are "and", the boxes "or".</summary>
    [Theory]
    [InlineData(LoopMode.Classic)]
    [InlineData(LoopMode.BatchedSequential)]
    [InlineData(LoopMode.Production)]
    public async Task Condition_NestedGroup_RulesAndedBoxesOred(LoopMode mode)
    {
        Use(mode);
        SeedFourClients();
        SeedRow(OuterTableId, "C5", "Active", 60, "2026-01-20");

        await RunAsync(LoopWithCondition(Box("OR",
            R("{{steps.ref_a.fid_4}}", "equals", "Active"),
            Nested(
                Box(null, R("{{steps.ref_a.fid_5}}", "greater_than_or_equals", "50"), R("{{steps.ref_a.fid_6}}", "is-before", "2026-02-01")),
                Box(null, R("{{steps.ref_a.fid_1}}", "equals", "C1"))))));

        // C2: Active, 50, but due in March → neither inner box. C3: Inactive. C5: Active, 60, January → first inner box.
        AssertExactly(mode, CreatedPairs(), "C1|yes", "C2|no", "C3|no", "C4|no", "C5|yes");
    }

    /// <summary>Operators on the loop item, each record taking the right branch (numbers compare as numbers: 5 &lt; 10 &lt; 50).</summary>
    [Theory]
    [InlineData(LoopMode.Classic, "fid_4", "not_equals", "Active", "C1|no,C2|no,C3|yes,C4|yes")]
    [InlineData(LoopMode.Production, "fid_4", "not_equals", "Active", "C1|no,C2|no,C3|yes,C4|yes")]
    [InlineData(LoopMode.Classic, "fid_4", "contains", "act", "C1|yes,C2|yes,C3|yes,C4|no")]
    [InlineData(LoopMode.Classic, "fid_4", "starts_with", "In", "C1|no,C2|no,C3|yes,C4|no")]
    [InlineData(LoopMode.Classic, "fid_4", "is_blank", "", "C1|no,C2|no,C3|no,C4|yes")]
    [InlineData(LoopMode.Production, "fid_4", "is_not_blank", "", "C1|yes,C2|yes,C3|yes,C4|no")]
    [InlineData(LoopMode.Classic, "fid_5", "greater_than", "9", "C1|no,C2|yes,C3|yes,C4|no")]
    [InlineData(LoopMode.BatchedSequential, "fid_5", "less_than_or_equals", "5", "C1|yes,C2|no,C3|no,C4|no")]
    [InlineData(LoopMode.Classic, "fid_5", "is_blank", "", "C1|no,C2|no,C3|no,C4|yes")]
    [InlineData(LoopMode.Classic, "fid_6", "is-after", "2026-02-01", "C1|no,C2|yes,C3|no,C4|no")]
    [InlineData(LoopMode.Production, "fid_6", "equals", "2026-01-10", "C1|yes,C2|no,C3|yes,C4|no")]
    public async Task Condition_Operators_PerLoopItem(LoopMode mode, string field, string op, string right, string expected)
    {
        Use(mode);
        SeedFourClients();

        await RunAsync(LoopWithCondition(Box("AND", R($"{{{{steps.ref_a.{field}}}}}", op, right))));

        AssertExactly(mode, CreatedPairs(), expected.Split(','));
    }

    /// <summary>Blank rules are ignored; a condition with nothing but blank rules takes the else branch for every item.</summary>
    [Theory]
    [InlineData(LoopMode.Classic)]
    [InlineData(LoopMode.Production)]
    public async Task Condition_BlankRules_IgnoredAndAllBlankTakesElse(LoopMode mode)
    {
        Use(mode);
        SeedFourClients();

        await RunAsync(LoopWithCondition(Box("OR", R("", "equals", ""), R("{{steps.ref_a.fid_4}}", "equals", "Inactive"), R("", "equals", ""))));
        AssertExactly(mode, CreatedPairs(), "C1|no", "C2|no", "C3|yes", "C4|no");

        _created.Clear();
        _store.Worksets.Clear();
        _store.Rows.Clear();
        await RunAsync(LoopWithCondition(Box("OR", R("", "equals", ""))));
        AssertExactly(mode, CreatedPairs(), "C1|no", "C2|no", "C3|no", "C4|no");
    }

    /// <summary>Outer item against inner item (a field on the right): Recurring rows whose Parent is the current client.</summary>
    [Theory]
    [InlineData(LoopMode.Classic)]
    [InlineData(LoopMode.BatchedSequential)]
    [InlineData(LoopMode.Production)]
    public async Task Condition_ComparesOuterAndInnerLoopItems(LoopMode mode)
    {
        Use(mode);
        Seed(OuterTableId, ("C1", "", "x"), ("C2", "", "x"), ("C3", "", "x"));
        Seed(InnerTableId, ("R1", "C1", ""), ("R2", "C2", ""), ("R3", "C1", ""), ("R4", "C9", ""));
        var steps = new List<PipelineStep>
        {
            Search(1, "ref_a", OuterTableId),
            Loop(2, "ref_1", "ref_a", order: 1),
            Search(3, "ref_b", InnerTableId, 2, "children", 0),
            Loop(4, "ref_2", "ref_b", 2, "children", 1),
            ConditionGroups(5, "ref_3", 4, "children", 0, new[] { Box("OR", R("{{steps.ref_b.fid_2}}", "equals", "{{steps.ref_a.fid_1}}")) }),
            Create(6, "ref_c", 5, "children", 0, ("fid_1", "{{steps.ref_a.fid_1}}"), ("fid_2", "{{steps.ref_b.fid_1}}"))
        };

        await RunAsync(steps);

        AssertExactly(mode, CreatedPairs(), "C1|R1", "C1|R3", "C2|R2");
        AssertWorksetsFinished();
    }

    /// <summary>Condition in a condition in a loop, with steps on both else branches and a loop inside an else branch.</summary>
    [Theory]
    [InlineData(LoopMode.Classic)]
    [InlineData(LoopMode.BatchedSequential)]
    [InlineData(LoopMode.Production)]
    public async Task Condition_NestedConditionsAndLoopInElseBranch(LoopMode mode)
    {
        Use(mode);
        SeedFourClients();
        Seed(InnerTableId, ("R1", "C3", ""), ("R2", "C4", ""), ("R3", "C3", ""));
        var steps = new List<PipelineStep>
        {
            Search(1, "ref_a", OuterTableId),
            Loop(2, "ref_1", "ref_a", order: 1),
            ConditionGroups(3, "ref_3", 2, "children", 0, new[] { Box("OR", R("{{steps.ref_a.fid_4}}", "equals", "Active")) }),
            // Active: big or small.
            ConditionGroups(4, "ref_4", 3, "children", 0, new[] { Box("OR", R("{{steps.ref_a.fid_5}}", "greater_than", "10")) }),
            Create(5, "ref_c", 4, "children", 0, ("fid_1", "{{steps.ref_a.fid_1}}"), ("fid_2", "big")),
            Create(6, "ref_d", 4, "elseChildren", 0, ("fid_1", "{{steps.ref_a.fid_1}}"), ("fid_2", "small")),
            // Not active: its recurring rows, looped inside the else branch.
            Search(7, "ref_b", InnerTableId, 3, "elseChildren", 0, filterValue: "{{steps.ref_a.fid_1}}"),
            Loop(8, "ref_2", "ref_b", 3, "elseChildren", 1),
            Create(9, "ref_e", 8, "children", 0, ("fid_1", "{{steps.ref_a.fid_1}}"), ("fid_2", "{{steps.ref_b.fid_1}}")),
            // After the condition, still in the loop: runs for every item.
            Create(10, "ref_f", 2, "children", 1, ("fid_1", "{{steps.ref_a.fid_1}}"), ("fid_2", "after"))
        };

        await RunAsync(steps);

        AssertExactly(mode, CreatedPairs(),
            "C1|small", "C1|after", "C2|big", "C2|after", "C3|R1", "C3|R3", "C3|after", "C4|R2", "C4|after");
        AssertWorksetsFinished();
    }

    /// <summary>A condition saved in the old single-rule shape (leftOperand / operator / rightOperand) still decides per item.</summary>
    [Theory]
    [InlineData(LoopMode.Classic)]
    [InlineData(LoopMode.Production)]
    public async Task Condition_LegacySingleRule_PerLoopItem(LoopMode mode)
    {
        Use(mode);
        SeedFourClients();
        var steps = LoopWithCondition();
        steps[2].ConfigJson = JsonSerializer.Serialize(new { leftOperand = "{{steps.ref_a.fid_4}}", @operator = "equals", rightOperand = "Inactive" });

        await RunAsync(steps);

        AssertExactly(mode, CreatedPairs(), "C1|no", "C2|no", "C3|yes", "C4|no");
    }

    /// <summary>An unknown logicalOp is refused, never guessed: nothing is created.</summary>
    [Fact]
    public async Task Condition_UnknownLogicalOp_FailsWithoutCreating()
    {
        Use(LoopMode.Classic);
        SeedFourClients();

        try { await RunAsync(LoopWithCondition(Box("XOR", R("{{steps.ref_a.fid_4}}", "equals", "Active")))); }
        catch (Exception) { /* the run reports the failed step */ }

        CreatedPairs().Should().BeEmpty();
    }

    /// <summary>The loop profile is shared by every loop on the host. Reading it while other loops add to it used to throw
    /// ArgumentException ("…greater than the available space…") from inside the Loop step and fail it at random under load.</summary>
    [Fact]
    public async Task LoopBatchProfile_SummaryWhileOtherLoopsWrite_NeverThrows()
    {
        using var stop = new CancellationTokenSource();
        var writers = Enumerable.Range(0, 4).Select(w => Task.Run(() =>
        {
            var n = 0;
            while (!stop.IsCancellationRequested)
            {
                long mark = 0;
                LoopBatchProfile.Phase($"phase-{w}-{n++ % 500}", ref mark);
                LoopBatchProfile.ExceptionTypes.AddOrUpdate($"type-{w}-{n % 300}", 1, (_, c) => c + 1);
                LoopBatchProfile.ExceptionStacks.TryAdd($"stack-{w}-{n % 300}", "x");
                if (n % 1000 == 0) LoopBatchProfile.Reset();
            }
        })).ToList();

        try
        {
            for (var i = 0; i < 3000; i++)
                LoopBatchProfile.Summary().Should().NotStartWith("unavailable");
        }
        finally
        {
            stop.Cancel();
            await Task.WhenAll(writers);
            LoopBatchProfile.Reset();
        }
    }

    // ───────────── Loops over a bulk trigger's records ─────────────

    private readonly List<PipelineBulkEventRecord> _bulk = new();

    /// <summary>meta.PipelineBulkEventRecord for this run's bulk event, as PipelineRepository reads and marks it.</summary>
    private void SeedBulkEvent(params string[] names)
    {
        foreach (var name in names)
            _bulk.Add(new PipelineBulkEventRecord { Id = 9000 + _bulk.Count + 1, BulkEventId = _messageId, Ordinal = _bulk.Count + 1,
                RecordPublicId = Guid.NewGuid(), EventType = "Added", AfterValuesJson = JsonSerializer.Serialize(new Dictionary<string, object?> { ["fid_1"] = name, ["fid_4"] = name.EndsWith("!") ? "rush" : "normal" }) });
        _pipelineRepo.GetBulkEventRecordsPreviewAsync(_messageId, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => { lock (_bulk) return (IReadOnlyList<PipelineBulkEventRecord>)_bulk.OrderBy(r => r.Ordinal).Take(call.ArgAt<int>(1)).ToList(); });
        _pipelineRepo.GetPendingBulkEventRecordsPageAsync(_messageId, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => { lock (_bulk) return (IReadOnlyList<PipelineBulkEventRecord>)_bulk.Where(r => r.Processed is 0 or 2).OrderBy(r => r.Ordinal)
                .Skip((call.ArgAt<int>(1) - 1) * call.ArgAt<int>(2)).Take(call.ArgAt<int>(2)).ToList(); });
        _pipelineRepo.GetBulkEventRecordsAfterOrdinalAsync(_messageId, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => { lock (_bulk) return (IReadOnlyList<PipelineBulkEventRecord>)_bulk.Where(r => r.Ordinal > call.ArgAt<int>(1)).OrderBy(r => r.Ordinal)
                .Take(call.ArgAt<int>(2)).ToList(); });
        _pipelineRepo.When(r => r.MarkBulkEventRecordsProcessedAsync(Arg.Any<List<long>>(), Arg.Any<byte>(), Arg.Any<System.Data.IDbTransaction?>(), Arg.Any<CancellationToken>()))
            .Do(call => { lock (_bulk) foreach (var id in call.ArgAt<List<long>>(0)) _bulk.Single(r => r.Id == id).Processed = call.ArgAt<byte>(1); });
    }

    private static PipelineStep BulkTrigger() => new()
    {
        Id = 100, PublicId = Guid.NewGuid(), PipelineId = 1, RefId = "ref_t", Type = "trigger", Subtype = "new-bulk-event", DisplayOrder = -1,
        ConfigJson = JsonSerializer.Serialize(new { TableId = ThirdTableId })
    };

    private async Task RunBulkAsync(List<PipelineStep> steps)
    {
        _pipelineRepo.GetStepsByPipelineIdAsync(1, Arg.Any<CancellationToken>()).Returns(steps);
        using var scope = _services.CreateScope();
        var engine = scope.ServiceProvider.GetRequiredService<IPipelineEngine>();
        await engine.ExecuteAsync(new PipelineExecutionTask { PipelineId = 1, TenantId = 1, TriggerEvent = "new-bulk-event",
            TriggerPayloadJson = JsonSerializer.Serialize(new { Count = _bulk.Count, TriggerStepRefId = "ref_t" }),
            MessageId = _messageId.ToString() }, CancellationToken.None);
    }

    private static string[] Pairs(IEnumerable<string> outer, IEnumerable<string> inner) =>
        outer.SelectMany(o => inner.Select(i => $"{o}|{i}")).ToArray();

    /// <summary>The usual layout: one Loop over the trigger records at the top. It checks every record off, as before.</summary>
    [Theory]
    [InlineData(LoopMode.Classic)]
    [InlineData(LoopMode.BatchedSequential)]
    [InlineData(LoopMode.Production)]
    public async Task BulkLoop_TopLevel_EveryRecordOnceAndCheckedOff(LoopMode mode)
    {
        Use(mode);
        SeedBulkEvent("O1", "O2", "O3");

        await RunBulkAsync(new()
        {
            BulkTrigger(),
            Loop(2, "ref_1", "ref_t", order: 1),
            Create(3, "ref_c", 2, "children", 0, ("fid_1", "{{steps.ref_t.fid_1}}"), ("fid_2", "top"))
        });

        AssertExactly(mode, CreatedPairs(), "O1|top", "O2|top", "O3|top");
        _bulk.Should().OnlyContain(r => r.Processed == 1, EngineProblems());
    }

    /// <summary>Search → Loop → Loop over the trigger records: every searched record gets every trigger record. Before the fix the
    /// inner loop checked the records off for the first outer item, and found none left for the others.</summary>
    [Theory]
    [InlineData(LoopMode.Classic)]
    [InlineData(LoopMode.BatchedSequential)]
    [InlineData(LoopMode.Production)]
    public async Task BulkLoop_InsideAnotherLoop_RunsForEveryOuterItem(LoopMode mode)
    {
        Use(mode);
        SeedBulkEvent("O1", "O2", "O3");
        Seed(OuterTableId, ("A1", "", ""), ("A2", "", ""), ("A3", "", ""), ("A4", "", ""));

        await RunBulkAsync(new()
        {
            BulkTrigger(),
            Search(1, "ref_a", OuterTableId, order: 1),
            Loop(2, "ref_1", "ref_a", order: 2),
            Loop(3, "ref_2", "ref_t", 2, "children", 0),
            Create(4, "ref_c", 3, "children", 0, ("fid_1", "{{steps.ref_a.fid_1}}"), ("fid_2", "{{steps.ref_t.fid_1}}"))
        });

        AssertExactly(mode, CreatedPairs(), Pairs(new[] { "A1", "A2", "A3", "A4" }, new[] { "O1", "O2", "O3" }));
        AssertWorksetsFinished();
    }

    /// <summary>Two loops over the same trigger records, one after the other: the second one sees every record too.</summary>
    [Theory]
    [InlineData(LoopMode.Classic)]
    [InlineData(LoopMode.BatchedSequential)]
    [InlineData(LoopMode.Production)]
    public async Task BulkLoop_TwoSiblingLoops_BothSeeEveryRecord(LoopMode mode)
    {
        Use(mode);
        SeedBulkEvent("O1", "O2", "O3");

        await RunBulkAsync(new()
        {
            BulkTrigger(),
            Loop(2, "ref_1", "ref_t", order: 1),
            Create(3, "ref_c", 2, "children", 0, ("fid_1", "{{steps.ref_t.fid_1}}"), ("fid_2", "first")),
            Loop(4, "ref_2", "ref_t", order: 2),
            Create(5, "ref_d", 4, "children", 0, ("fid_1", "{{steps.ref_t.fid_1}}"), ("fid_2", "second"))
        });

        var created = CreatedPairs();
        created.Where(p => p.EndsWith("|first")).Should().BeEquivalentTo("O1|first", "O2|first", "O3|first");
        created.Where(p => p.EndsWith("|second")).Should().BeEquivalentTo("O1|second", "O2|second", "O3|second");
        created.Should().HaveCount(6);
        _bulk.Should().OnlyContain(r => r.Processed == 1, "the first loop checks them off");
    }

    /// <summary>Loop → Condition → Loop over the trigger records, with a condition on each trigger record inside (yes / else).</summary>
    [Theory]
    [InlineData(LoopMode.Classic)]
    [InlineData(LoopMode.BatchedSequential)]
    [InlineData(LoopMode.Production)]
    public async Task BulkLoop_InsideConditionInsideLoop_WithConditionInside(LoopMode mode)
    {
        Use(mode);
        SeedBulkEvent("O1", "O2!", "O3");
        Seed(OuterTableId, ("A1", "", "yes"), ("A2", "", "no"), ("A3", "", "yes"));

        await RunBulkAsync(new()
        {
            BulkTrigger(),
            Search(1, "ref_a", OuterTableId, order: 1),
            Loop(2, "ref_1", "ref_a", order: 2),
            Condition(3, "ref_3", 2, "children", 0, "{{steps.ref_a.fid_4}}", "equals", "yes"),
            Loop(4, "ref_2", "ref_t", 3, "children", 0),
            Condition(5, "ref_4", 4, "children", 0, "{{steps.ref_t.fid_4}}", "equals", "rush"),
            Create(6, "ref_c", 5, "children", 0, ("fid_1", "{{steps.ref_a.fid_1}}"), ("fid_2", "rush {{steps.ref_t.fid_1}}")),
            Create(7, "ref_d", 5, "elseChildren", 0, ("fid_1", "{{steps.ref_a.fid_1}}"), ("fid_2", "{{steps.ref_t.fid_1}}"))
        });

        AssertExactly(mode, CreatedPairs(), "A1|O1", "A1|rush O2!", "A1|O3", "A3|O1", "A3|rush O2!", "A3|O3");
    }

    /// <summary>More trigger records and outer records than one batch / page.</summary>
    [Theory]
    [InlineData(LoopMode.Classic)]
    [InlineData(LoopMode.BatchedSequential)]
    [InlineData(LoopMode.Production)]
    public async Task BulkLoop_InsideAnotherLoop_MoreThanOneBatchAndPage(LoopMode mode)
    {
        Use(mode);
        _options.LoopBatchSize = 5;
        _options.BulkEventPageSize = 4;
        _options.SearchRecordsPageSize = 5;
        var orders = Enumerable.Range(1, 13).Select(i => $"O{i}").ToArray();
        var outer = Enumerable.Range(1, 7).Select(i => $"A{i}").ToArray();
        SeedBulkEvent(orders);
        Seed(OuterTableId, outer.Select(a => (a, "", "")).ToArray());

        await RunBulkAsync(new()
        {
            BulkTrigger(),
            Search(1, "ref_a", OuterTableId, order: 1),
            Loop(2, "ref_1", "ref_a", order: 2),
            Loop(3, "ref_2", "ref_t", 2, "children", 0),
            Create(4, "ref_c", 3, "children", 0, ("fid_1", "{{steps.ref_a.fid_1}}"), ("fid_2", "{{steps.ref_t.fid_1}}"))
        });

        AssertExactly(mode, CreatedPairs(), Pairs(outer, orders));
        AssertWorksetsFinished();
    }

    /// <summary>The top-level loop over the trigger records with a search loop inside, and the same records looped again inside it
    /// — the layout where one loop checks the records off while another reads them all.</summary>
    [Theory]
    [InlineData(LoopMode.Classic)]
    [InlineData(LoopMode.BatchedSequential)]
    [InlineData(LoopMode.Production)]
    public async Task BulkLoop_TopLevelAndNestedTogether_BothComplete(LoopMode mode)
    {
        Use(mode);
        SeedBulkEvent("O1", "O2");
        Seed(OuterTableId, ("A1", "", ""), ("A2", "", ""), ("A3", "", ""));

        await RunBulkAsync(new()
        {
            BulkTrigger(),
            Loop(2, "ref_1", "ref_t", order: 1),
            Create(3, "ref_c", 2, "children", 0, ("fid_1", "{{steps.ref_t.fid_1}}"), ("fid_2", "top")),
            Search(4, "ref_a", OuterTableId, order: 2),
            Loop(5, "ref_2", "ref_a", order: 3),
            Loop(6, "ref_3", "ref_t", 5, "children", 0),
            Create(7, "ref_d", 6, "children", 0, ("fid_1", "{{steps.ref_a.fid_1}}"), ("fid_2", "{{steps.ref_t.fid_1}}"))
        });

        var created = CreatedPairs();
        created.Where(p => p.EndsWith("|top")).Should().BeEquivalentTo("O1|top", "O2|top");
        created.Where(p => !p.EndsWith("|top")).Should().BeEquivalentTo(Pairs(new[] { "A1", "A2", "A3" }, new[] { "O1", "O2" }));
        _bulk.Should().OnlyContain(r => r.Processed == 1);
        AssertWorksetsFinished();
    }

    /// <summary>A run stopped part way (a deadlock, a restart) and retried creates each pair exactly once.</summary>
    [Theory]
    [InlineData(LoopMode.Classic)]
    [InlineData(LoopMode.BatchedSequential)]
    [InlineData(LoopMode.Production)]
    public async Task BulkLoop_InsideAnotherLoop_RetryAfterInterruption_NoDuplicates(LoopMode mode)
    {
        Use(mode);
        SeedBulkEvent("O1", "O2", "O3");
        Seed(OuterTableId, ("A1", "", ""), ("A2", "", ""), ("A3", "", ""));
        var steps = new List<PipelineStep>
        {
            BulkTrigger(),
            Search(1, "ref_a", OuterTableId, order: 1),
            Loop(2, "ref_1", "ref_a", order: 2),
            Loop(3, "ref_2", "ref_t", 2, "children", 0),
            Create(4, "ref_c", 3, "children", 0, ("fid_1", "{{steps.ref_a.fid_1}}"), ("fid_2", "{{steps.ref_t.fid_1}}"))
        };
        var writes = 0;
        void Interrupt()
        {
            // Production writes one batch (an outer item's 3 pairs) at a time: stop on the second write there, the fifth elsewhere.
            if (Interlocked.Increment(ref writes) == (mode == LoopMode.Production ? 2 : 5)) throw new OperationCanceledException("worker restarted");
        }
        _recordRepo.When(r => r.CreateAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyDictionary<long, object?>>(),
            Arg.Any<System.Data.IDbTransaction?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>())).Do(_ => Interrupt());
        _recordRepo.When(r => r.CreateManyAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyList<IReadOnlyDictionary<long, object?>>>(),
            Arg.Any<System.Data.IDbTransaction>(), Arg.Any<CancellationToken>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>())).Do(_ => Interrupt());

        try { await RunBulkAsync(steps); } catch (OperationCanceledException) { }
        CreatedPairs().Count.Should().BeLessThan(9, "the first attempt was interrupted");
        await RunBulkAsync(steps);

        AssertExactly(LoopMode.Production, CreatedPairs(), Pairs(new[] { "A1", "A2", "A3" }, new[] { "O1", "O2", "O3" }));
    }

    [Fact]
    public void IsPrimaryBulkEventLoop_OnlyTheFirstLoopNotInsideALoop()
    {
        var topFirst = Loop(2, "ref_1", "ref_t", order: 1);
        var condition = Condition(3, "ref_3", 9, "children", 0, "x", "equals", "y");
        var inCondition = Loop(4, "ref_2", "ref_t", 3, "children", 0);
        var outerSearchLoop = Loop(5, "ref_4", "ref_a", order: 3);
        var nested = Loop(6, "ref_5", "ref_t", 5, "children", 0);
        var siblingAfter = Loop(7, "ref_6", "ref_t", order: 4);
        condition.ParentStepId = null; condition.DisplayOrder = 2;
        var all = new List<PipelineStep> { BulkTrigger(), siblingAfter, nested, outerSearchLoop, inCondition, condition, topFirst };

        PipelineEngine.IsPrimaryBulkEventLoop(topFirst, all).Should().BeTrue();
        PipelineEngine.IsPrimaryBulkEventLoop(inCondition, all).Should().BeFalse();
        PipelineEngine.IsPrimaryBulkEventLoop(nested, all).Should().BeFalse();
        PipelineEngine.IsPrimaryBulkEventLoop(siblingAfter, all).Should().BeFalse();

        // Without the top-level one, the loop in the condition (still outside every loop) checks the records off.
        all.Remove(topFirst);
        PipelineEngine.IsPrimaryBulkEventLoop(inCondition, all).Should().BeTrue();
        PipelineEngine.IsPrimaryBulkEventLoop(nested, all).Should().BeFalse();
    }
}
