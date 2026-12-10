using FluentAssertions;
using Xunit;
using NSubstitute;
using System.Reflection;
using System.Text.Json;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System;
using PowerBase.Application.Pipelines;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Common.Configurations;
using PowerBase.Domain.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using PowerBase.Application.Records;
using PowerBase.Application.Reports;
using PowerBase.Domain.Exceptions;

namespace PowerBase.UnitTests.Pipelines;

public class PipelineEngineTests
{
    private sealed class KeysetSearchStub : IPipelineRecordSearchService, IKeysetPipelineRecordSearchService
    {
        private readonly IReadOnlyList<IReadOnlyList<IReadOnlyDictionary<string, object?>>> _pages;
        public KeysetSearchStub(params IReadOnlyList<IReadOnlyDictionary<string, object?>>[] pages) => _pages = pages;
        public bool SupportsKeysetPaging => true;
        public Task<long> GetMaxRecordIdAsync(AppTable table, CancellationToken ct = default) => Task.FromResult(999L);
        public async IAsyncEnumerable<IReadOnlyList<IReadOnlyDictionary<string, object?>>> SearchPagesAsync(
            AppTable table, IReadOnlyList<AppField> fields, int pageSize, FilterGroup? filterTree = null,
            long afterId = 0, long maxId = long.MaxValue, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var page in _pages) { ct.ThrowIfCancellationRequested(); yield return page; await Task.Yield(); }
        }
        public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> SearchAsync(AppTable table,
            IReadOnlyList<AppField> fields, int? maxResults = null, FilterGroup? filterTree = null,
            CancellationToken ct = default, int page = 1) =>
            Task.FromResult<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(Array.Empty<IReadOnlyDictionary<string, object?>>());
        public async IAsyncEnumerable<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ReadCopySnapshotAsync(
            AppTable table, IReadOnlyList<AppField> fields, FilterGroup? filterTree,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default) { await Task.CompletedTask; yield break; }
    }

    private readonly PipelineEngine _engine;
    private readonly IPipelineRepository _pipelineRepo;
    private readonly IRecordRepository _recordRepo;
    private readonly IRecordWriteService _recordWriteService;
    private readonly IAppTableRepository _tableRepo;
    private readonly IAppFieldRepository _fieldRepo;
    private readonly PipelineExecutionOptions _execOptions;
    private readonly ILogger<PipelineEngine> _logger;
    private readonly IPipelineAuditFormatter _auditFormatter;
    private readonly IPipelineRecordSearchService _pipelineRecordSearchService;
    private readonly IPipelineApiRequestDispatcher _apiRequestDispatcher;
    private readonly ITenantRepository _tenantRepository;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IPipelineStepIdempotencyRepository _idempotencyRepo;

    public PipelineEngineTests()
    {
        _pipelineRepo = Substitute.For<IPipelineRepository>();
        _recordRepo = Substitute.For<IRecordRepository>();
        _recordWriteService = Substitute.For<IRecordWriteService>();
        _tableRepo = Substitute.For<IAppTableRepository>();
        _fieldRepo = Substitute.For<IAppFieldRepository>();
        _execOptions = new PipelineExecutionOptions();
        _logger = Substitute.For<ILogger<PipelineEngine>>();
        _auditFormatter = Substitute.For<IPipelineAuditFormatter>();
        _pipelineRecordSearchService = Substitute.For<IPipelineRecordSearchService>();
        _apiRequestDispatcher = Substitute.For<IPipelineApiRequestDispatcher>();
        _tenantRepository = Substitute.For<ITenantRepository>();
        _httpClientFactory = Substitute.For<IHttpClientFactory>();
        _httpClientFactory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient());
        _idempotencyRepo = Substitute.For<IPipelineStepIdempotencyRepository>();
        var serviceProvider = Substitute.For<IServiceProvider>();
        serviceProvider.GetService(typeof(IPipelineRecordSearchService)).Returns(_pipelineRecordSearchService);
        serviceProvider.GetService(typeof(IPipelineApiRequestDispatcher)).Returns(_apiRequestDispatcher);

        _engine = new PipelineEngine(
            _pipelineRepo,
            _recordRepo,
            _recordWriteService,
            _tableRepo,
            _fieldRepo,
            Substitute.For<IRelationshipRepository>(),
            Substitute.For<IEmailService>(),
            _httpClientFactory,
            Substitute.For<IFileStorageService>(),
            Options.Create(_execOptions),
            _logger,
            Substitute.For<IPipelineTriggerInterceptor>(),
            Substitute.For<ITenantUnitOfWork>(),
            _auditFormatter,
            Substitute.For<IQueryContext>(),
            Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            serviceProvider,
            Substitute.For<IAdminRepository>(),
            _tenantRepository,
            _idempotencyRepo
        );
    }

    private string InvokeEvaluateTokens(string? input, string payloadJson)
    {
        var method = typeof(PipelineEngine).GetMethod("EvaluateTokens", BindingFlags.NonPublic | BindingFlags.Instance);
        return (string)method!.Invoke(_engine, new object?[] { input, payloadJson, null, null })!;
    }

    private object? InvokeParseValueType(string valueStr, string typeCode)
    {
        var method = typeof(PipelineEngine).GetMethod("ParseValueType", BindingFlags.NonPublic | BindingFlags.Instance);
        return method!.Invoke(_engine, new object?[] { valueStr, typeCode, "Test field" });
    }

    [Fact]
    public async Task ExecuteAsync_PauseThenResume_ContinuesAtFollowingStep()
    {
        // This test is about releasing the job to the queue and resuming it; short pauses are otherwise waited out inline.
        _execOptions.PauseInlineMaxSeconds = 0;
        var messageId = Guid.NewGuid();
        PipelineRun? storedRun = null;
        var savedOutputs = new Dictionary<Guid, string>();
        var task = new PipelineExecutionTask
        {
            PipelineId = 1, TenantId = 1, TriggerEvent = "manual", TriggerPayloadJson = "{}",
            MessageId = messageId.ToString(), WorkerId = "pause-test-worker"
        };
        var preceding = new PipelineStep
        {
            Id = 3, PipelineId = 1, PublicId = Guid.NewGuid(), RefId = "preceding",
            Type = "trigger", Subtype = "schedule"
        };
        var pause = new PipelineStep
        {
            Id = 1, PipelineId = 1, PublicId = Guid.NewGuid(), RefId = "pause",
            Type = "action", Subtype = "pause", DisplayOrder = 1, ConfigJson = "{\"duration\":1,\"unit\":\"seconds\"}"
        };
        var following = new PipelineStep
        {
            Id = 2, PipelineId = 1, PublicId = Guid.NewGuid(), RefId = "following",
            Type = "trigger", Subtype = "schedule", DisplayOrder = 2
        };
        _pipelineRepo.GetRunByMessageIdAsync(messageId, Arg.Any<CancellationToken>()).Returns(_ => storedRun);
        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>())
            .Returns(call => { storedRun = call.Arg<PipelineRun>(); return (Guid.NewGuid(), 1L); });
        _pipelineRepo.ClaimWaitingRunAsync(messageId, "pause-test-worker", Arg.Any<CancellationToken>())
            .Returns(_ => { storedRun!.LockedBy = "pause-test-worker"; storedRun.Status = "Running"; return true; });
        _pipelineRepo.GetByIdAsync(1, Arg.Any<CancellationToken>())
            .Returns(new Pipeline { Id = 1, IsActive = true, IsDeleted = false });
        _pipelineRepo.GetStepsByPipelineIdAsync(1, Arg.Any<CancellationToken>())
            .Returns(new List<PipelineStep> { preceding, pause, following });
        _pipelineRepo.CreateRunAttemptAsync(Arg.Any<PipelineRunAttempt>(), Arg.Any<CancellationToken>()).Returns(1L);
        _pipelineRepo.CreateStepRunAsync(Arg.Any<PipelineStepRun>(), Arg.Any<CancellationToken>()).Returns(1L);
        _idempotencyRepo.GetByExecutionKeyAsync(messageId, Arg.Any<Guid>(), Arg.Any<byte[]>(), null, Arg.Any<CancellationToken>())
            .Returns(call => savedOutputs.GetValueOrDefault(call.ArgAt<Guid>(1)));
        _idempotencyRepo.When(x => x.InsertAsync(Arg.Any<PipelineStepIdempotencyLog>(), null, Arg.Any<CancellationToken>()))
            .Do(call => { var entry = call.Arg<PipelineStepIdempotencyLog>(); savedOutputs[entry.StepPublicId] = entry.OutputJson; });

        var wait = await Assert.ThrowsAsync<PipelineWaitException>(() => _engine.ExecuteAsync(task, CancellationToken.None));
        wait.ResumeDate.Should().BeAfter(DateTime.UtcNow);
        storedRun!.Status.Should().Be("Waiting");
        await _pipelineRepo.Received(1).CreateStepRunAsync(Arg.Is<PipelineStepRun>(x => x.StepId == 3), Arg.Any<CancellationToken>());
        await _pipelineRepo.DidNotReceive().CreateStepRunAsync(Arg.Is<PipelineStepRun>(x => x.StepId == 2), Arg.Any<CancellationToken>());

        // Simulate the queue waking after the stored resume date without sleeping in the test.
        savedOutputs[pause.PublicId] = JsonSerializer.Serialize(new { Status = "Waiting", ResumeDate = DateTime.UtcNow.AddSeconds(-1) });
        await _engine.ExecuteAsync(task, CancellationToken.None);
        storedRun.Status.Should().Be("Success");
        await _pipelineRepo.Received(1).CreateStepRunAsync(Arg.Is<PipelineStepRun>(x => x.StepId == 3), Arg.Any<CancellationToken>());
        await _pipelineRepo.Received(1).CreateStepRunAsync(Arg.Is<PipelineStepRun>(x => x.StepId == 2), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_ShortPause_IsWaitedOutInlineAndRunCompletesInOneAttempt()
    {
        var messageId = Guid.NewGuid();
        PipelineRun? storedRun = null;
        var savedOutputs = new Dictionary<Guid, string>();
        var task = new PipelineExecutionTask
        {
            PipelineId = 1, TenantId = 1, TriggerEvent = "manual", TriggerPayloadJson = "{}",
            MessageId = messageId.ToString(), WorkerId = "pause-test-worker"
        };
        var preceding = new PipelineStep
        {
            Id = 3, PipelineId = 1, PublicId = Guid.NewGuid(), RefId = "preceding",
            Type = "trigger", Subtype = "schedule"
        };
        var pause = new PipelineStep
        {
            Id = 1, PipelineId = 1, PublicId = Guid.NewGuid(), RefId = "pause",
            Type = "action", Subtype = "pause", DisplayOrder = 1, ConfigJson = "{\"duration\":1,\"unit\":\"seconds\"}"
        };
        var following = new PipelineStep
        {
            Id = 2, PipelineId = 1, PublicId = Guid.NewGuid(), RefId = "following",
            Type = "trigger", Subtype = "schedule", DisplayOrder = 2
        };
        _pipelineRepo.GetRunByMessageIdAsync(messageId, Arg.Any<CancellationToken>()).Returns(_ => storedRun);
        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>())
            .Returns(call => { storedRun = call.Arg<PipelineRun>(); return (Guid.NewGuid(), 1L); });
        _pipelineRepo.ClaimWaitingRunAsync(messageId, "pause-test-worker", Arg.Any<CancellationToken>())
            .Returns(_ => { storedRun!.LockedBy = "pause-test-worker"; storedRun.Status = "Running"; return true; });
        _pipelineRepo.GetByIdAsync(1, Arg.Any<CancellationToken>())
            .Returns(new Pipeline { Id = 1, IsActive = true, IsDeleted = false });
        _pipelineRepo.GetStepsByPipelineIdAsync(1, Arg.Any<CancellationToken>())
            .Returns(new List<PipelineStep> { preceding, pause, following });
        _pipelineRepo.CreateRunAttemptAsync(Arg.Any<PipelineRunAttempt>(), Arg.Any<CancellationToken>()).Returns(1L);
        _pipelineRepo.CreateStepRunAsync(Arg.Any<PipelineStepRun>(), Arg.Any<CancellationToken>()).Returns(1L);
        _idempotencyRepo.GetByExecutionKeyAsync(messageId, Arg.Any<Guid>(), Arg.Any<byte[]>(), null, Arg.Any<CancellationToken>())
            .Returns(call => savedOutputs.GetValueOrDefault(call.ArgAt<Guid>(1)));
        _idempotencyRepo.When(x => x.InsertAsync(Arg.Any<PipelineStepIdempotencyLog>(), null, Arg.Any<CancellationToken>()))
            .Do(call => { var entry = call.Arg<PipelineStepIdempotencyLog>(); savedOutputs[entry.StepPublicId] = entry.OutputJson; });

        var timer = System.Diagnostics.Stopwatch.StartNew();
        await _engine.ExecuteAsync(task, CancellationToken.None);   // no PipelineWaitException: the 1 s pause is waited out in place

        timer.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(900));
        storedRun!.Status.Should().Be("Success");
        await _pipelineRepo.Received(1).CreateStepRunAsync(Arg.Is<PipelineStepRun>(x => x.StepId == 2), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void EvaluateTokens_LegacyAndPrefixedFormat_ShouldResolve()
    {
        var payload = JsonSerializer.Serialize(new { fid_101 = "ValueA", fid_102 = 123 });

        InvokeEvaluateTokens("Test {{fid_101}}", payload).Should().Be("Test ValueA");
        InvokeEvaluateTokens("Test {{steps.trigger.fid_102}}", payload).Should().Be("Test 123");
    }

    [Fact]
    public void ParseValueType_Datatypes_ShouldResolveCorrectTypes()
    {
        InvokeParseValueType("true", "checkbox").Should().Be(true);
        InvokeParseValueType("1", "boolean").Should().Be(true);
        InvokeParseValueType("123.45", "numeric").Should().Be(123.45m);
        // A UTC timestamp is written as its UTC wall-clock time on every server (it used to move by the server's own offset).
        InvokeParseValueType("2026-08-06T18:00:00Z", "date_time").Should().Be(new DateTime(2026, 8, 6, 18, 0, 0));
        InvokeParseValueType("plain text", "text").Should().Be("plain text");
        InvokeParseValueType("123", "text").Should().Be("123");
        InvokeParseValueType("123", "Integer").Should().Be(123m);
        InvokeParseValueType("0", "Boolean").Should().Be(false);
        InvokeParseValueType("", "Number").Should().BeNull();
    }

    [Theory]
    [InlineData("Number")]
    [InlineData("Integer")]
    [InlineData("Currency")]
    [InlineData("Percent")]
    [InlineData("Rating")]
    [InlineData("Duration")]
    [InlineData("Date")]
    [InlineData("DateTime")]
    [InlineData("Time")]
    [InlineData("Boolean")]
    public void ParseValueType_InvalidValue_ThrowsCatchableValidationError(string typeCode)
    {
        var error = Assert.Throws<TargetInvocationException>(() => InvokeParseValueType("invalid", typeCode));
        var conversionError = Assert.IsType<FormatException>(error.InnerException);
        conversionError.Message.Should().Contain("Test field").And.Contain(typeCode);
        PipelineEngine.IsCatchablePipelineStepError(conversionError).Should().BeTrue();
    }

    [Fact]
    public async Task ExecuteAsync_SqlDeadlock_RetriesUpToConfiguredMaxAndThrows()
    {
        // Arrange
        _execOptions.SqlDeadlockMaxRetries = 3;
        var task = new PipelineExecutionTask
        {
            PipelineId = 1,
            TenantId = 1,
            TriggerEvent = "RecordAdded",
            TriggerPayloadJson = "{}"
        };

        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>())
            .Returns((Guid.NewGuid(), 1L));

        _pipelineRepo.GetStepsByPipelineIdAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(x => Task.FromException<IReadOnlyList<PipelineStep>>(new SqlException(1205)));

        // Act & Assert
        var act = () => _engine.ExecuteAsync(task, CancellationToken.None);
        await act.Should().ThrowAsync<SqlException>();

        // Verify it retried exactly 3 times
        await _pipelineRepo.Received(3).GetStepsByPipelineIdAsync(1, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_SqlDeadlock_SucceedsOnSubsequentAttempt()
    {
        // Arrange
        _execOptions.SqlDeadlockMaxRetries = 3;
        var task = new PipelineExecutionTask
        {
            PipelineId = 1,
            TenantId = 1,
            TriggerEvent = "RecordAdded",
            TriggerPayloadJson = "{}"
        };

        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>())
            .Returns((Guid.NewGuid(), 1L));

        int attempts = 0;
        _pipelineRepo.GetStepsByPipelineIdAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(x =>
            {
                attempts++;
                if (attempts < 3)
                {
                    return Task.FromException<IReadOnlyList<PipelineStep>>(new SqlException(1205));
                }
                IReadOnlyList<PipelineStep> stepsList = new List<PipelineStep>();
                return Task.FromResult(stepsList); // Succeed on 3rd attempt
            });

        // Act
        var act = () => _engine.ExecuteAsync(task, CancellationToken.None);
        await act.Should().NotThrowAsync();

        // Assert
        attempts.Should().Be(3);
        await _pipelineRepo.Received(3).GetStepsByPipelineIdAsync(1, Arg.Any<CancellationToken>());
    }

    [Fact]
    public void ResolvePath_NestedPathsAndArrays_ResolvesValuesCorrectly()
    {
        var payload = JsonSerializer.Serialize(new
        {
            trigger = new { fid_101 = "TriggerValue" },
            steps = new
            {
                ref_query = new
                {
                    records = new[]
                    {
                        new { RecordId = "Rec_123" }
                    }
                }
            }
        });

        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;

        var method = typeof(PipelineEngine).GetMethod("ResolvePath", BindingFlags.NonPublic | BindingFlags.Instance);
        
        var val1 = (string?)method!.Invoke(_engine, new object[] { root, "steps.ref_query.records[0].RecordId" });
        val1.Should().Be("Rec_123");

        var val2 = (string?)method!.Invoke(_engine, new object[] { root, "trigger.fid_101" });
        val2.Should().Be("TriggerValue");

        var val3 = (string?)method!.Invoke(_engine, new object[] { root, "steps.ref_query.records[1].RecordId" });
        val3.Should().BeNull(); // index out of bounds
    }

    [Fact]
    public void EvaluateTokens_MixedTriggerAndStepTokens_ResolvesCorrectly()
    {
        var payload = JsonSerializer.Serialize(new
        {
            fid_101 = "DirectTriggerField",
            trigger = new { fid_101 = "TriggerField" },
            steps = new
            {
                ref_query = new { records = new[] { new { RecordId = "Rec_123" } } }
            }
        });

        var input = "Direct: {{fid_101}}, Step: {{steps.ref_query.records[0].RecordId}}";
        InvokeEvaluateTokens(input, payload).Should().Be("Direct: DirectTriggerField, Step: Rec_123");
    }

    // Custom test exception simulating SqlException with deadlock Number 1205
    public class SqlException : Exception
    {
        public int Number { get; }
        public SqlException(int number) : base("Simulated SQL deadlock")
        {
            Number = number;
        }
    }

    [Fact]
    public async Task ExecuteAsync_ConditionTrue_RunsChildrenBranch()
    {
        // Arrange
        var task = new PipelineExecutionTask { PipelineId = 1, TenantId = 1, TriggerEvent = "RecordAdded", TriggerPayloadJson = "{}" };
        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>()).Returns((Guid.NewGuid(), 1L));
        _pipelineRepo.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(new Pipeline { Id = 1, IsActive = true, IsDeleted = false });

        var steps = new List<PipelineStep>
        {
            new()
            {
                Id = 999,
                Type = "trigger",
                Subtype = "new-event",
                IsDeleted = false
            },
            new()
            {
                Id = 1,
                PublicId = Guid.NewGuid(),
                RefId = "cond_1",
                Label = "Condition True",
                Type = "control",
                Subtype = "condition",
                ConfigJson = JsonSerializer.Serialize(new { LeftOperand = "New", Operator = "equals", RightOperand = "New" })
            },
            new()
            {
                Id = 2,
                ParentStepId = 1,
                ParentBranch = "children",
                PublicId = Guid.NewGuid(),
                RefId = "act_true",
                Label = "Create Record True Branch",
                Type = "action",
                Subtype = "create-record",
                ConfigJson = JsonSerializer.Serialize(new { TableId = Guid.NewGuid().ToString(), FieldMappings = new List<object>() })
            },
            new()
            {
                Id = 3,
                ParentStepId = 1,
                ParentBranch = "elsechildren",
                PublicId = Guid.NewGuid(),
                RefId = "act_false",
                Label = "Create Record False Branch",
                Type = "action",
                Subtype = "create-record",
                ConfigJson = JsonSerializer.Serialize(new { TableId = Guid.NewGuid().ToString(), FieldMappings = new List<object>() })
            }
        };

        _pipelineRepo.GetStepsByPipelineIdAsync(1, Arg.Any<CancellationToken>()).Returns(steps);
        _tableRepo.GetByPublicIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new AppTable { Id = 10 });
        _fieldRepo.ListByTableAsync(10, Arg.Any<CancellationToken>()).Returns(new List<AppField>());
        _recordRepo.CreateAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyDictionary<long, object?>>(), Arg.Is<System.Data.IDbTransaction?>(x => true), Arg.Any<CancellationToken>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>())
            .Returns(Guid.NewGuid());

        // Act
        await _engine.ExecuteAsync(task, CancellationToken.None);

        // Assert
        await _pipelineRepo.Received(1).CreateStepRunAsync(Arg.Is<PipelineStepRun>(sr => sr.StepId == 2), Arg.Any<CancellationToken>());
        await _pipelineRepo.DidNotReceive().CreateStepRunAsync(Arg.Is<PipelineStepRun>(sr => sr.StepId == 3), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_ConditionFalse_RunsElseChildrenBranch()
    {
        // Arrange
        var task = new PipelineExecutionTask { PipelineId = 1, TenantId = 1, TriggerEvent = "RecordAdded", TriggerPayloadJson = "{}" };
        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>()).Returns((Guid.NewGuid(), 1L));
        _pipelineRepo.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(new Pipeline { Id = 1, IsActive = true, IsDeleted = false });

        var steps = new List<PipelineStep>
        {
            new()
            {
                Id = 999,
                Type = "trigger",
                Subtype = "new-event",
                IsDeleted = false
            },
            new()
            {
                Id = 1,
                PublicId = Guid.NewGuid(),
                RefId = "cond_1",
                Label = "Condition False",
                Type = "control",
                Subtype = "condition",
                ConfigJson = JsonSerializer.Serialize(new { LeftOperand = "New", Operator = "equals", RightOperand = "Old" })
            },
            new()
            {
                Id = 2,
                ParentStepId = 1,
                ParentBranch = "children",
                PublicId = Guid.NewGuid(),
                RefId = "act_true",
                Label = "Create Record True Branch",
                Type = "action",
                Subtype = "create-record",
                ConfigJson = JsonSerializer.Serialize(new { TableId = Guid.NewGuid().ToString(), FieldMappings = new List<object>() })
            },
            new()
            {
                Id = 3,
                ParentStepId = 1,
                ParentBranch = "elsechildren",
                PublicId = Guid.NewGuid(),
                RefId = "act_false",
                Label = "Create Record False Branch",
                Type = "action",
                Subtype = "create-record",
                ConfigJson = JsonSerializer.Serialize(new { TableId = Guid.NewGuid().ToString(), FieldMappings = new List<object>() })
            }
        };

        _pipelineRepo.GetStepsByPipelineIdAsync(1, Arg.Any<CancellationToken>()).Returns(steps);
        _tableRepo.GetByPublicIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new AppTable { Id = 10 });
        _fieldRepo.ListByTableAsync(10, Arg.Any<CancellationToken>()).Returns(new List<AppField>());
        _recordRepo.CreateAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyDictionary<long, object?>>(), Arg.Is<System.Data.IDbTransaction?>(x => true), Arg.Any<CancellationToken>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>())
            .Returns(Guid.NewGuid());

        // Act
        await _engine.ExecuteAsync(task, CancellationToken.None);

        // Assert
        await _pipelineRepo.Received(1).CreateStepRunAsync(Arg.Is<PipelineStepRun>(sr => sr.StepId == 3), Arg.Any<CancellationToken>());
        await _pipelineRepo.DidNotReceive().CreateStepRunAsync(Arg.Is<PipelineStepRun>(sr => sr.StepId == 2), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_ConditionFalse_CamelCaseElseChildrenBranch_RunsElseBranch()
    {
        // Arrange
        var task = new PipelineExecutionTask { PipelineId = 1, TenantId = 1, TriggerEvent = "RecordAdded", TriggerPayloadJson = "{}" };
        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>()).Returns((Guid.NewGuid(), 1L));
        _pipelineRepo.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(new Pipeline { Id = 1, IsActive = true, IsDeleted = false });

        var steps = new List<PipelineStep>
        {
            new() { Id = 999, Type = "trigger", Subtype = "new-event", IsDeleted = false },
            new()
            {
                Id = 1,
                PublicId = Guid.NewGuid(),
                RefId = "cond_1",
                Label = "Condition False",
                Type = "condition",
                Subtype = "if-else",
                ConfigJson = JsonSerializer.Serialize(new { LeftOperand = "2", Operator = "greater-than", RightOperand = "3" })
            },
            new()
            {
                Id = 2,
                ParentStepId = 1,
                ParentBranch = "children",
                PublicId = Guid.NewGuid(),
                RefId = "act_true",
                Label = "Create Record True Branch",
                Type = "action",
                Subtype = "create-record",
                ConfigJson = JsonSerializer.Serialize(new { TableId = Guid.NewGuid().ToString(), FieldMappings = new List<object>() })
            },
            new()
            {
                Id = 3,
                ParentStepId = 1,
                ParentBranch = "elseChildren", // Saved as camelCase
                PublicId = Guid.NewGuid(),
                RefId = "act_false",
                Label = "Create Record False Branch",
                Type = "action",
                Subtype = "create-record",
                ConfigJson = JsonSerializer.Serialize(new { TableId = Guid.NewGuid().ToString(), FieldMappings = new List<object>() })
            }
        };

        _pipelineRepo.GetStepsByPipelineIdAsync(1, Arg.Any<CancellationToken>()).Returns(steps);
        _tableRepo.GetByPublicIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new AppTable { Id = 10 });
        _fieldRepo.ListByTableAsync(10, Arg.Any<CancellationToken>()).Returns(new List<AppField>());
        _recordRepo.CreateAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyDictionary<long, object?>>(), Arg.Is<System.Data.IDbTransaction?>(x => true), Arg.Any<CancellationToken>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>())
            .Returns(Guid.NewGuid());

        // Act
        await _engine.ExecuteAsync(task, CancellationToken.None);

        // Assert
        await _pipelineRepo.Received(1).CreateStepRunAsync(Arg.Is<PipelineStepRun>(sr => sr.StepId == 3), Arg.Any<CancellationToken>());
        await _pipelineRepo.DidNotReceive().CreateStepRunAsync(Arg.Is<PipelineStepRun>(sr => sr.StepId == 2), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void EvaluateTokens_NestedJsonObjectLookup_ResolvesCorrectly()
    {
        var payload = JsonSerializer.Serialize(new
        {
            steps = new
            {
                ref_1 = new
                {
                    item = new
                    {
                        name = "Alex",
                        address = new { city = "Mumbai" }
                    }
                }
            }
        });

        InvokeEvaluateTokens("Hello {{steps.ref_1.item.name}} from {{steps.ref_1.item.address.city}}", payload)
            .Should().Be("Hello Alex from Mumbai");
    }

    [Fact]
    public void EvaluateTokens_NullAndEmptyValues_ResolvesToEmpty()
    {
        var payload = JsonSerializer.Serialize(new
        {
            steps = new
            {
                ref_1 = new
                {
                    item = new
                    {
                        nullValue = (string?)null,
                        emptyValue = ""
                    }
                }
            }
        });

        InvokeEvaluateTokens("Null: {{steps.ref_1.item.nullValue}}, Empty: {{steps.ref_1.item.emptyValue}}", payload)
            .Should().Be("Null: , Empty: ");
    }

    [Fact]
    public void EvaluateTokens_CollectionIndexer_ResolvesCorrectly()
    {
        var payload = JsonSerializer.Serialize(new
        {
            steps = new
            {
                ref_query = new
                {
                    records = new[]
                    {
                        new { RecordId = "Rec_1" },
                        new { RecordId = "Rec_2" }
                    }
                }
            }
        });

        InvokeEvaluateTokens("First: {{steps.ref_query.records[0].RecordId}}, Second: {{steps.ref_query.records[1].RecordId}}", payload)
            .Should().Be("First: Rec_1, Second: Rec_2");
    }

    [Fact]
    public void EvaluateTokens_PropertyOfArrayOfObjects_JoinsEachItemsValue()
    {
        // Mapping a Create Record field straight to the webhook trigger's "Headers > Name" picker
        // entry produces a token like {{steps.trigger.headers.name}} with no index — since Headers
        // is an array (one {name, value} pair per request header), that must join every item's
        // name rather than leave the whole mapping unresolved.
        var payload = JsonSerializer.Serialize(new
        {
            steps = new
            {
                trigger = new
                {
                    headers = new[]
                    {
                        new { name = "Content-Type", value = "application/json" },
                        new { name = "Authorization", value = "Bearer abc" }
                    }
                }
            }
        });

        InvokeEvaluateTokens("{{steps.trigger.headers.name}}", payload).Should().Be("Content-Type, Authorization");
        InvokeEvaluateTokens("{{steps.trigger.headers.value}}", payload).Should().Be("application/json, Bearer abc");
        InvokeEvaluateTokens("{{steps.trigger.headers[1].name}}", payload).Should().Be("Authorization");
    }

    private bool InvokeEvaluateConditionOperator(string leftVal, string op, string rightVal)
    {
        var method = typeof(PipelineEngine).GetMethod("EvaluateConditionOperator", BindingFlags.NonPublic | BindingFlags.Instance);
        return (bool)method!.Invoke(_engine, new object[] { leftVal, op, rightVal })!;
    }

    [Fact]
    public void EvaluateConditionOperator_StringOperators_EvaluatesCorrectly()
    {
        InvokeEvaluateConditionOperator("Banana", "equals", "banana").Should().BeTrue();
        InvokeEvaluateConditionOperator("Banana", "contains", "an").Should().BeTrue();
        InvokeEvaluateConditionOperator("Banana", "starts_with", "ba").Should().BeTrue();
        InvokeEvaluateConditionOperator("Banana", "ends_with", "na").Should().BeTrue();
        InvokeEvaluateConditionOperator("  ", "is_blank", "").Should().BeTrue();
        InvokeEvaluateConditionOperator("text", "is_not_blank", "").Should().BeTrue();
    }

    [Fact]
    public void EvaluateConditionOperator_NumericOperators_EvaluatesCorrectly()
    {
        InvokeEvaluateConditionOperator("10", ">", "2").Should().BeTrue();
        InvokeEvaluateConditionOperator("2.5", "<=", "2.5").Should().BeTrue();
        InvokeEvaluateConditionOperator("5", "=", "5.0").Should().BeTrue();
    }

    [Fact]
    public void EvaluateConditionOperator_BooleanOperators_EvaluatesCorrectly()
    {
        InvokeEvaluateConditionOperator("true", "is_true", "").Should().BeTrue();
        InvokeEvaluateConditionOperator("1", "is_true", "").Should().BeTrue();
        InvokeEvaluateConditionOperator("false", "is_false", "").Should().BeTrue();
        InvokeEvaluateConditionOperator("0", "is_false", "").Should().BeTrue();
    }

    [Fact]
    public void EvaluateConditionOperator_DateTimeOperators_EvaluatesCorrectly()
    {
        InvokeEvaluateConditionOperator("2026-08-11T18:00:00Z", ">", "2026-08-10T18:00:00Z").Should().BeTrue();
        InvokeEvaluateConditionOperator("2026-08-11", "=", "2026-08-11T00:00:00Z").Should().BeTrue();
    }

    [Fact]
    public void EvaluateConditionOperator_InvalidInputs_ReturnsFalse()
    {
        // When one side is a valid number/date but the other side is invalid, it returns false (no string fallback)
        InvokeEvaluateConditionOperator("invalid-number", ">", "2").Should().BeFalse();
        InvokeEvaluateConditionOperator("invalid-date", "<", "2026-08-11").Should().BeFalse();
    }

    [Fact]
    public void EvaluateConditionOperator_PlainStringsWithOperators_FallsBackToStringCompare()
    {
        // When neither side is numeric or datetime, it falls back to string comparison
        InvokeEvaluateConditionOperator("banana", ">", "apple").Should().BeTrue();
    }

    [Fact]
    public void EvaluateTokens_NativeScribanFilters_ResolvesCorrectly()
    {
        var payload = JsonSerializer.Serialize(new
        {
            steps = new
            {
                ref_step = new
                {
                    value = "hello world",
                    amount = 120.50,
                    date_val = "2026-08-11T18:00:00Z"
                }
            }
        });

        // Test string filters (upcase, downcase, size)
        InvokeEvaluateTokens("{{ steps.ref_step.value | string.upcase }}", payload).Should().Be("HELLO WORLD");
        InvokeEvaluateTokens("{{ steps.ref_step.value | string.size }}", payload).Should().Be("11");

        // Test date format filter
        InvokeEvaluateTokens("{{ steps.ref_step.date_val | format_datetime \"yyyy-MM-dd\" }}", payload).Should().Be("2026-08-11");

        // Test Jinja-compatible custom filters (to_json, length)
        InvokeEvaluateTokens("{{ steps.ref_step.value | to_json }}", payload).Should().Be("\"hello world\"");
        InvokeEvaluateTokens("{{ steps.ref_step.value | length }}", payload).Should().Be("11");
    }

    [Fact]
    public async Task EvaluateConditionGroup_GroupedRulesAndRecursiveLogic_EvaluatesCorrectly()
    {
        var payload = JsonSerializer.Serialize(new
        {
            steps = new
            {
                ref_step = new
                {
                    status = "Approved",
                    category = "Software",
                    amount = 5000
                }
            }
        });

        // Class instance mapping: ConditionRuleGroup
        var groupType = typeof(PipelineEngine).GetNestedType("ConditionRuleGroup", BindingFlags.NonPublic);
        var nodeType = typeof(PipelineEngine).GetNestedType("ConditionRuleNode", BindingFlags.NonPublic);

        var groupInstance = Activator.CreateInstance(groupType!);
        groupType.GetProperty("LogicalOp")!.SetValue(groupInstance, "AND");

        var node1 = Activator.CreateInstance(nodeType!);
        nodeType.GetProperty("Type")!.SetValue(node1, "rule");
        nodeType.GetProperty("Left")!.SetValue(node1, "{{steps.ref_step.status}}");
        nodeType.GetProperty("Op")!.SetValue(node1, "equals");
        nodeType.GetProperty("Right")!.SetValue(node1, "Approved");

        var node2 = Activator.CreateInstance(nodeType!);
        nodeType.GetProperty("Type")!.SetValue(node2, "rule");
        nodeType.GetProperty("Left")!.SetValue(node2, "{{steps.ref_step.category}}");
        nodeType.GetProperty("Op")!.SetValue(node2, "equals");
        nodeType.GetProperty("Right")!.SetValue(node2, "Software");

        var listType = typeof(List<>).MakeGenericType(nodeType);
        var rulesList = Activator.CreateInstance(listType);
        listType.GetMethod("Add")!.Invoke(rulesList, new[] { node1 });
        listType.GetMethod("Add")!.Invoke(rulesList, new[] { node2 });

        groupType.GetProperty("Rules")!.SetValue(groupInstance, rulesList);

        var method = typeof(PipelineEngine).GetMethod("EvaluateConditionGroupAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        var task = (Task<bool>)method!.Invoke(_engine, new object?[] { groupInstance, payload, null, _fieldRepo, _tableRepo, null, new List<object>(), CancellationToken.None })!;
        var result = await task;

        result.Should().BeTrue();
    }

    [Fact]
    public void EvaluateTokens_LiquidCastingFilters_ResolvesCorrectly()
    {
        var payload = JsonSerializer.Serialize(new
        {
            steps = new
            {
                ref_step = new
                {
                    val_str = "45.67",
                    val_num = 12.34,
                    val_neg = -12.34,
                    val_bool = true,
                    val_bool_false = false
                }
            }
        });

        // Test string cast
        InvokeEvaluateTokens("{{ steps.ref_step.val_num | string }}", payload).Should().Be("12.34");
        InvokeEvaluateTokens("{{ steps.ref_step.val_bool | string }}", payload).Should().Be("True");

        // Test int cast (truncation)
        InvokeEvaluateTokens("{{ steps.ref_step.val_str | int }}", payload).Should().Be("45");
        InvokeEvaluateTokens("{{ steps.ref_step.val_num | int }}", payload).Should().Be("12");
        InvokeEvaluateTokens("{{ steps.ref_step.val_neg | int }}", payload).Should().Be("-12");
        InvokeEvaluateTokens("{{ steps.ref_step.val_bool | int }}", payload).Should().Be("1");
        InvokeEvaluateTokens("{{ steps.ref_step.val_bool_false | int }}", payload).Should().Be("0");

        // Test float cast
        InvokeEvaluateTokens("{{ steps.ref_step.val_str | float }}", payload).Should().Be("45.67");

        // Test chained filters
        InvokeEvaluateTokens("{{ steps.ref_step.val_num | string | length }}", payload).Should().Be("5");

        // Test that string namespace works (not shadowed)
        InvokeEvaluateTokens("{{ steps.ref_step.val_str | string.size }}", payload).Should().Be("5");
    }

    [Fact]
    public void FieldMapping_StringOrPrimitiveJsonConverter_ShouldDeserializeCorrectly()
    {
        var configJson = "{\"fieldMappings\": [{\"field\": \"fid_101\", \"value\": \"ABC\"}, {\"field\": \"fid_102\", \"value\": 123}, {\"field\": \"fid_103\", \"value\": true}, {\"field\": \"fid_104\", \"value\": null}]}";

        var method = typeof(PipelineEngine).GetNestedType("CreateRecordStepConfig", BindingFlags.NonPublic);
        var deserializeOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        
        var config = JsonSerializer.Deserialize(configJson, method!, deserializeOptions);
        config.Should().NotBeNull();

        var mappingsProp = method!.GetProperty("FieldMappings");
        var mappings = (System.Collections.IEnumerable)mappingsProp!.GetValue(config)!;
        
        var mappingList = new List<object>();
        foreach (var item in mappings)
        {
            mappingList.Add(item);
        }

        mappingList.Count.Should().Be(4);

        var valueProp = mappingList[0].GetType().GetProperty("Value");
        var fieldProp = mappingList[0].GetType().GetProperty("Field");

        fieldProp!.GetValue(mappingList[0]).Should().Be("fid_101");
        valueProp!.GetValue(mappingList[0]).Should().Be("ABC");

        fieldProp!.GetValue(mappingList[1]).Should().Be("fid_102");
        valueProp!.GetValue(mappingList[1]).Should().Be("123");

        fieldProp!.GetValue(mappingList[2]).Should().Be("fid_103");
        valueProp!.GetValue(mappingList[2]).Should().Be("true");

        fieldProp!.GetValue(mappingList[3]).Should().Be("fid_104");
        valueProp!.GetValue(mappingList[3]).Should().BeNull();
    }

    [Fact]
    public void FieldMapping_StringOrPrimitiveJsonConverter_ShouldThrowForComplexTypes()
    {
        var configJson = "{\"fieldMappings\": [{\"field\": \"fid_101\", \"value\": {\"nested\": 123}}]}";
        var method = typeof(PipelineEngine).GetNestedType("CreateRecordStepConfig", BindingFlags.NonPublic);
        var deserializeOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        var act = () => JsonSerializer.Deserialize(configJson, method!, deserializeOptions);
        act.Should().Throw<JsonException>().WithMessage("*Unsupported complex JSON token type*");
    }

    [Fact]
    public void EvaluateTokens_StepTriggerAndCustomRefFormat_ShouldResolveRealTriggerValues()
    {
        var payload = JsonSerializer.Serialize(new
        {
            steps = new
            {
                ref_trigger = new
                {
                    fid_6 = "Test Item",
                    fid_7 = 150
                }
            }
        });

        InvokeEvaluateTokens("{{steps.ref_trigger.fid_6}}", payload).Should().Be("Test Item");
        InvokeEvaluateTokens("{{steps.ref_trigger.fid_7}}", payload).Should().Be("150");
    }

    [Fact]
    public async Task ExecuteAsync_DeferredFormatting_ExecutesFormattingPostCommit()
    {
        // Arrange
        var task = new PipelineExecutionTask
        {
            PipelineId = 101,
            TenantId = 1,
            TriggerEvent = "new-event",
            TriggerPayloadJson = "{}"
        };

        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>())
            .Returns((Guid.NewGuid(), 1L));

        _pipelineRepo.GetByIdAsync(101, Arg.Any<CancellationToken>())
            .Returns(new Pipeline { IsActive = true, IsDeleted = false });

        var steps = new List<PipelineStep>
        {
            new() { Id = 1, Type = "trigger", Subtype = "new-event", RefId = "trg_1" }
        };
        _pipelineRepo.GetStepsByPipelineIdAsync(101, Arg.Any<CancellationToken>())
            .Returns(steps);

        // Act
        await _engine.ExecuteAsync(task, CancellationToken.None);

        // Assert
        // FormatStepRun must have been called (which happens in the finally block post-commit)
        _auditFormatter.Received(1).FormatStepRun(
            Arg.Any<PipelineStep>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<DateTime>(),
            Arg.Any<DateTime>()
        );
    }

    [Fact]
    public async Task ExecuteAsync_AFailedStepWithDetails_HandsTheDetailsToTheHistory_AndAnOrdinaryFailureStaysAsBefore()
    {
        var tableId = Guid.NewGuid();
        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>()).Returns((Guid.NewGuid(), 1L));
        _pipelineRepo.GetByIdAsync(101, Arg.Any<CancellationToken>()).Returns(new Pipeline { IsActive = true, IsDeleted = false });
        _pipelineRepo.GetStepsByPipelineIdAsync(101, Arg.Any<CancellationToken>()).Returns(new List<PipelineStep>
        {
            new() { Id = 1, Type = "trigger", Subtype = "new-event", RefId = "trg_1" },
            new() { Id = 2, PublicId = Guid.NewGuid(), Type = "action", Subtype = "create-record", RefId = "ref_2",
                ConfigJson = JsonSerializer.Serialize(new { tableId = tableId.ToString(), fieldMappings = Array.Empty<object>() }) }
        });
        var details = new Dictionary<string, object?> { ["InsertedCount"] = 5L, ["ErrorCount"] = 600L, ["FailedRecordPages"] = 3 };
        _tableRepo.GetByPublicIdAsync(tableId, Arg.Any<CancellationToken>())
            .Returns<PowerBase.Domain.Entities.AppTable>(_ => throw new PowerBase.Domain.Exceptions.PipelineNonRetryableException("Copy Records: 600 records could not be copied", details));
        var task = new PipelineExecutionTask { PipelineId = 101, TenantId = 1, TriggerEvent = "new-event", TriggerPayloadJson = "{}" };

        await _engine.Invoking(e => e.ExecuteAsync(task, CancellationToken.None)).Should().ThrowAsync<PowerBase.Domain.Exceptions.PipelineNonRetryableException>();

        string? failedOutput = null;
        foreach (var call in _auditFormatter.ReceivedCalls().Where(c => c.GetMethodInfo().Name == "FormatStepRun" && (string?)c.GetArguments()[3] == "Failed"))
            failedOutput = (string?)call.GetArguments()[2];
        failedOutput.Should().NotBeNull();
        using var parsed = JsonDocument.Parse(failedOutput!);
        parsed.RootElement.GetProperty("ErrorMessage").GetString().Should().Contain("600 records");
        parsed.RootElement.GetProperty("ExceptionType").GetString().Should().Be("PipelineNonRetryableException");
        parsed.RootElement.GetProperty("ErrorCount").GetInt64().Should().Be(600);        // the details travel with the failure
        parsed.RootElement.GetProperty("InsertedCount").GetInt64().Should().Be(5);
        parsed.RootElement.GetProperty("FailedRecordPages").GetInt32().Should().Be(3);

        // An ordinary failure carries no extra keys.
        _auditFormatter.ClearReceivedCalls();
        _tableRepo.GetByPublicIdAsync(tableId, Arg.Any<CancellationToken>())
            .Returns<PowerBase.Domain.Entities.AppTable>(_ => throw new PowerBase.Domain.Exceptions.PipelineNonRetryableException("plain failure"));
        await _engine.Invoking(e => e.ExecuteAsync(task, CancellationToken.None)).Should().ThrowAsync<PowerBase.Domain.Exceptions.PipelineNonRetryableException>();
        foreach (var call in _auditFormatter.ReceivedCalls().Where(c => c.GetMethodInfo().Name == "FormatStepRun" && (string?)c.GetArguments()[3] == "Failed"))
            failedOutput = (string?)call.GetArguments()[2];
        using var plain = JsonDocument.Parse(failedOutput!);
        plain.RootElement.GetProperty("ErrorMessage").GetString().Should().Contain("plain failure");
        plain.RootElement.TryGetProperty("ErrorCount", out _).Should().BeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_FormatterFailure_DoesNotInterruptSuccessfulPipeline()
    {
        // Arrange
        var task = new PipelineExecutionTask
        {
            PipelineId = 101,
            TenantId = 1,
            TriggerEvent = "new-event",
            TriggerPayloadJson = "{}"
        };

        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>())
            .Returns((Guid.NewGuid(), 1L));

        _pipelineRepo.GetByIdAsync(101, Arg.Any<CancellationToken>())
            .Returns(new Pipeline { IsActive = true, IsDeleted = false });

        var steps = new List<PipelineStep>
        {
            new() { Id = 1, Type = "trigger", Subtype = "new-event", RefId = "trg_1" }
        };
        _pipelineRepo.GetStepsByPipelineIdAsync(101, Arg.Any<CancellationToken>())
            .Returns(steps);

        // Setup formatter to throw exception
        _auditFormatter.When(x => x.FormatStepRun(
            Arg.Any<PipelineStep>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<DateTime>(),
            Arg.Any<DateTime>()))
            .Do(x => throw new Exception("Simulation formatting error"));

        // Act & Assert
        // Executing the pipeline must not throw, despite the formatting failure
        var act = () => _engine.ExecuteAsync(task, CancellationToken.None);
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public void EvaluateTokens_JsonElementAccessor_TranslatesPhysicalToStableKeys()
    {
        var payload = JsonSerializer.Serialize(new
        {
            steps = new
            {
                ref_search = new
                {
                    records = new[]
                    {
                        new Dictionary<string, object>
                        {
                            { "f_101", "Apple" },
                            { "fid_102", "Orange" }
                        }
                    }
                }
            }
        });

        InvokeEvaluateTokens("{{steps.ref_search.records[0].fid_101}} - {{steps.ref_search.records[0].f_102}}", payload)
            .Should().Be("Apple - Orange");
    }

    [Fact]
    public async Task ExecuteAsync_UnsupportedStepType_ThrowsNotSupportedException()
    {
        // Arrange
        var task = new PipelineExecutionTask { PipelineId = 1, TenantId = 1, TriggerEvent = "new-event", TriggerPayloadJson = "{}" };
        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>()).Returns((Guid.NewGuid(), 1L));
        _pipelineRepo.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(new Pipeline { Id = 1, IsActive = true, IsDeleted = false });

        var steps = new List<PipelineStep>
        {
            new() { Id = 999, Type = "trigger", Subtype = "new-event", IsDeleted = false },
            new() { Id = 1, PublicId = Guid.NewGuid(), RefId = "unsupported_step", Type = "unknown", Subtype = "unsupported-subtype" }
        };
        _pipelineRepo.GetStepsByPipelineIdAsync(1, Arg.Any<CancellationToken>()).Returns(steps);

        // Act & Assert
        var act = () => _engine.ExecuteAsync(task, CancellationToken.None);
        await act.Should().ThrowAsync<NotSupportedException>();
    }

    [Fact]
    public async Task ExecuteAsync_SearchLoopUpdate_ResolvesEachRecordPublicId()
    {
        var tableId = Guid.NewGuid();
        var recordIds = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var task = new PipelineExecutionTask { PipelineId = 1, TenantId = 1, TriggerEvent = "manual", TriggerPayloadJson = "{}" };
        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>()).Returns((Guid.NewGuid(), 1L));
        _pipelineRepo.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(new Pipeline { Id = 1, IsActive = true });
        _pipelineRepo.GetStepsByPipelineIdAsync(1, Arg.Any<CancellationToken>()).Returns(new List<PipelineStep>
        {
            new() { Id = 11, RefId = "ref_search", Type = "query", Subtype = "search-records",
                ConfigJson = JsonSerializer.Serialize(new { TableId = tableId }) },
            new() { Id = 12, RefId = "ref_loop", Type = "loop", Subtype = "for-each",
                ConfigJson = JsonSerializer.Serialize(new { LoopOverStepId = "ref_search" }) },
            new() { Id = 13, RefId = "ref_update", Type = "action", Subtype = "update-record", ParentStepId = 12, ParentBranch = "children",
                ConfigJson = JsonSerializer.Serialize(new { TableId = tableId, TargetRecordId = "{{steps.ref_loop.item.RecordPublicId}}",
                    FieldMappings = new[] { new { Field = "fid_6", Value = "Updated" } } }) }
        });
        var table = new AppTable { Id = 100, PublicId = tableId };
        var fields = new List<AppField> { new() { Id = 6, Fid = 6, Name = "Name", TypeCode = "TEXT" } };
        _tableRepo.GetByPublicIdAsync(tableId, Arg.Any<CancellationToken>()).Returns(table);
        _fieldRepo.ListByTableAsync(table.Id, Arg.Any<CancellationToken>()).Returns(fields);
        _pipelineRecordSearchService.SearchAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<int?>(), Arg.Any<FilterGroup>(), Arg.Any<CancellationToken>())
            .Returns(recordIds.Select(id => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?> { ["PublicId"] = id }).ToList());
        _recordWriteService.ApplyAsync(table, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<Guid>(),
            Arg.Any<IReadOnlyDictionary<long, object?>>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<System.Data.IDbTransaction?>(), Arg.Any<bool>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>()).Returns(new Dictionary<long, object?> { [6] = "Updated" });

        await _engine.ExecuteAsync(task, CancellationToken.None);

        foreach (var recordId in recordIds)
        {
            await _recordWriteService.Received(1).ApplyAsync(table, Arg.Any<IReadOnlyList<AppField>>(), recordId,
                Arg.Is<IReadOnlyDictionary<long, object?>>(values => (string)values[6]! == "Updated"),
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<System.Data.IDbTransaction?>(), Arg.Any<bool>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>());
        }
        await _pipelineRepo.Received().UpdateRunAsync(Arg.Is<PipelineRun>(r => r.Status == "Success"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_SearchRecordsAndLoopForEach_ExecutesCreateRecordForEachMatchedItem()
    {
        // Arrange
        var task = new PipelineExecutionTask { PipelineId = 1, TenantId = 1, TriggerEvent = "new-event", TriggerPayloadJson = "{}" };
        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>()).Returns((Guid.NewGuid(), 1L));
        _pipelineRepo.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(new Pipeline { Id = 1, IsActive = true, IsDeleted = false });

        var steps = new List<PipelineStep>
        {
            new() { Id = 10, Type = "trigger", Subtype = "new-event", RefId = "ref_trigger", IsDeleted = false },
            new() 
            { 
                Id = 11, 
                RefId = "ref_search", 
                Type = "query", 
                Subtype = "search-records", 
                ConfigJson = JsonSerializer.Serialize(new { TableId = Guid.NewGuid().ToString(), FilterField = "f_1", FilterValue = "test" }) 
            },
            new() 
            { 
                Id = 12, 
                RefId = "ref_loop", 
                Type = "loop", 
                Subtype = "for-each", 
                ConfigJson = JsonSerializer.Serialize(new { LoopOverStepId = "ref_search" }) 
            },
            new() 
            { 
                Id = 13, 
                ParentStepId = 12, 
                ParentBranch = "children", 
                RefId = "ref_create", 
                Type = "action", 
                Subtype = "create-record", 
                ConfigJson = JsonSerializer.Serialize(new { TableId = Guid.NewGuid().ToString(), FieldMappings = new List<object> { new { Field = "fid_2", Value = "{{steps.ref_loop.item.fid_1}}" } } }) 
            }
        };
        _pipelineRepo.GetStepsByPipelineIdAsync(1, Arg.Any<CancellationToken>()).Returns(steps);

        var table = new AppTable { Id = 100 };
        _tableRepo.GetByPublicIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(table);

        var fields = new List<AppField>
        {
            new() { Id = 1, Fid = 1, Name = "Name", TypeCode = "text" },
            new() { Id = 2, Fid = 2, Name = "Target", TypeCode = "text" }
        };
        _fieldRepo.ListByTableAsync(table.Id, Arg.Any<CancellationToken>()).Returns(fields);

        // We mock ListAsync to return 3 records
        var matchedRecords = new List<IReadOnlyDictionary<string, object?>>
        {
            new Dictionary<string, object?> { { "f_1", "Value1" } },
            new Dictionary<string, object?> { { "f_1", "Value2" } },
            new Dictionary<string, object?> { { "f_1", "Value3" } }
        };
        _pipelineRecordSearchService.SearchAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<int?>(), Arg.Any<FilterGroup>(), Arg.Any<CancellationToken>())
            .Returns(matchedRecords);

        // Act
        await _engine.ExecuteAsync(task, CancellationToken.None);

        // Assert: CreateAsync should have been called exactly 3 times
        await _recordRepo.Received(3).CreateAsync(
            table,
            Arg.Any<IReadOnlyList<AppField>>(),
            Arg.Any<IReadOnlyDictionary<long, object?>>(),
            Arg.Any<System.Data.IDbTransaction?>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>());
        await _recordRepo.Received(1).CreateAsync(table, Arg.Any<IReadOnlyList<AppField>>(), Arg.Is<IReadOnlyDictionary<long, object?>>(d => d.ContainsKey(2) && d[2] as string == "Value1"), Arg.Any<System.Data.IDbTransaction?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>());
        await _recordRepo.Received(1).CreateAsync(table, Arg.Any<IReadOnlyList<AppField>>(), Arg.Is<IReadOnlyDictionary<long, object?>>(d => d.ContainsKey(2) && d[2] as string == "Value2"), Arg.Any<System.Data.IDbTransaction?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>());
        await _recordRepo.Received(1).CreateAsync(table, Arg.Any<IReadOnlyList<AppField>>(), Arg.Is<IReadOnlyDictionary<long, object?>>(d => d.ContainsKey(2) && d[2] as string == "Value3"), Arg.Any<System.Data.IDbTransaction?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_LargeSearchLoop_StagesAndCheckpointsBoundedWorkset(bool hasExplicitLargeLimit)
    {
        if (hasExplicitLargeLimit) _execOptions.StreamSearchAboveRecords = 2;
        var messageId = Guid.NewGuid();
        var tableId = Guid.NewGuid();
        var publicIds = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var pages = new[]
        {
            (IReadOnlyList<IReadOnlyDictionary<string, object?>>)new[]
            {
                (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?> { ["Id"] = 1L, ["PublicId"] = publicIds[0], ["f_1"] = "one" },
                new Dictionary<string, object?> { ["Id"] = 2L, ["PublicId"] = publicIds[1], ["f_1"] = "two" }
            },
            (IReadOnlyList<IReadOnlyDictionary<string, object?>>)new[]
            {
                (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?> { ["Id"] = 3L, ["PublicId"] = publicIds[2], ["f_1"] = "three" }
            }
        };
        var search = new KeysetSearchStub(pages);
        typeof(PipelineEngine).GetField("_pipelineRecordSearchService", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(_engine, search);

        var task = new PipelineExecutionTask { PipelineId = 1, TenantId = 1, TriggerEvent = "manual",
            TriggerPayloadJson = "{}", MessageId = messageId.ToString() };
        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>()).Returns((Guid.NewGuid(), 1L));
        _pipelineRepo.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(new Pipeline { Id = 1, IsActive = true });
        _pipelineRepo.GetStepsByPipelineIdAsync(1, Arg.Any<CancellationToken>()).Returns(new List<PipelineStep>
        {
            new() { Id = 11, RefId = "search", Type = "query", Subtype = "search-records",
                ConfigJson = hasExplicitLargeLimit
                    ? JsonSerializer.Serialize(new { TableId = tableId, MaxResults = 3 })
                    : JsonSerializer.Serialize(new { TableId = tableId }) },
            new() { Id = 12, RefId = "loop", Type = "loop", Subtype = "for-each",
                ConfigJson = JsonSerializer.Serialize(new { LoopOverStepId = "search" }) }
        });
        var table = new AppTable { Id = 100, PublicId = tableId };
        _tableRepo.GetByPublicIdAsync(tableId, Arg.Any<CancellationToken>()).Returns(table);
        _fieldRepo.ListByTableAsync(100, Arg.Any<CancellationToken>()).Returns(new List<AppField>
            { new() { Id = 1, Fid = 1, Name = "Name", TypeCode = "text" } });

        var staged = new List<PipelineBulkEventRecord>();
        _pipelineRepo.GetOrCreateSearchWorksetAsync(Arg.Any<Guid>(), messageId, "search", 999, Arg.Any<CancellationToken>())
            .Returns(call => new PipelineSearchWorkset { WorksetId = call.ArgAt<Guid>(0), RunMessageId = messageId,
                StepRefId = "search", SnapshotMaxRecordId = 999 });
        _pipelineRepo.When(repo => repo.AppendSearchWorksetPageAsync(Arg.Any<PipelineSearchWorkset>(),
                Arg.Any<List<PipelineBulkEventRecord>>(), Arg.Any<long>(), Arg.Any<CancellationToken>()))
            .Do(call => staged.AddRange(call.ArgAt<List<PipelineBulkEventRecord>>(1)));
        _pipelineRepo.GetPendingSearchWorksetPageAsync(Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<CancellationToken>(), Arg.Any<long>())
            .Returns(_ => staged.Where(row => row.Processed == 0).Take(500).ToList());
        _pipelineRepo.When(repo => repo.MarkSearchWorksetRecordsProcessedAsync(Arg.Any<Guid>(),
                Arg.Any<List<long>>(), 1, Arg.Any<CancellationToken>()))
            .Do(call => { foreach (var id in call.ArgAt<List<long>>(1)) staged.Single(row => row.Id == id).Processed = 1; });
        var nextId = 0L;
        _pipelineRepo.When(repo => repo.AppendSearchWorksetPageAsync(Arg.Any<PipelineSearchWorkset>(),
                Arg.Any<List<PipelineBulkEventRecord>>(), Arg.Any<long>(), Arg.Any<CancellationToken>()))
            .Do(call => { foreach (var row in call.ArgAt<List<PipelineBulkEventRecord>>(1)) row.Id = ++nextId; });

        await _engine.ExecuteAsync(task, CancellationToken.None);

        staged.Should().HaveCount(3);
        staged.Should().OnlyContain(row => row.Processed == 1 && row.AfterValuesJson!.Contains("fid_1"));
        await _pipelineRepo.Received(2).AppendSearchWorksetPageAsync(Arg.Any<PipelineSearchWorkset>(),
            Arg.Any<List<PipelineBulkEventRecord>>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
        await _pipelineRepo.Received(3).MarkSearchWorksetRecordsProcessedAsync(Arg.Any<Guid>(),
            Arg.Any<List<long>>(), 1, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_LegacyDirectSourceExpressionInsideLoop_ResolvesCurrentIterationValuesViaFallback()
    {
        // Arrange
        var task = new PipelineExecutionTask { PipelineId = 1, TenantId = 1, TriggerEvent = "new-event", TriggerPayloadJson = "{}" };
        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>()).Returns((Guid.NewGuid(), 1L));
        _pipelineRepo.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(new Pipeline { Id = 1, IsActive = true, IsDeleted = false });

        var steps = new List<PipelineStep>
        {
            new() { Id = 10, Type = "trigger", Subtype = "new-event", RefId = "ref_trigger", IsDeleted = false },
            new() 
            { 
                Id = 11, 
                RefId = "ref_search", 
                Type = "query", 
                Subtype = "search-records", 
                ConfigJson = JsonSerializer.Serialize(new { TableId = Guid.NewGuid().ToString(), FilterField = "f_1", FilterValue = "test" }) 
            },
            new() 
            { 
                Id = 12, 
                RefId = "ref_loop", 
                Type = "loop", 
                Subtype = "for-each", 
                ConfigJson = JsonSerializer.Serialize(new { LoopOverStepId = "ref_search" }) 
            },
            new() 
            { 
                Id = 13, 
                ParentStepId = 12, 
                ParentBranch = "children", 
                RefId = "ref_create", 
                Type = "action", 
                Subtype = "create-record", 
                ConfigJson = JsonSerializer.Serialize(new { TableId = Guid.NewGuid().ToString(), FieldMappings = new List<object> { new { Field = "fid_2", Value = "{{steps.ref_search.fid_1}}" } } }) 
            }
        };
        _pipelineRepo.GetStepsByPipelineIdAsync(1, Arg.Any<CancellationToken>()).Returns(steps);

        var table = new AppTable { Id = 100 };
        _tableRepo.GetByPublicIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(table);

        var fields = new List<AppField>
        {
            new() { Id = 1, Fid = 1, Name = "Name", TypeCode = "text" },
            new() { Id = 2, Fid = 2, Name = "Target", TypeCode = "text" }
        };
        _fieldRepo.ListByTableAsync(table.Id, Arg.Any<CancellationToken>()).Returns(fields);

        var matchedRecords = new List<IReadOnlyDictionary<string, object?>>
        {
            new Dictionary<string, object?> { { "f_1", "Value1" } },
            new Dictionary<string, object?> { { "f_1", "Value2" } },
            new Dictionary<string, object?> { { "f_1", "Value3" } }
        };
        _pipelineRecordSearchService.SearchAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<int?>(), Arg.Any<FilterGroup>(), Arg.Any<CancellationToken>())
            .Returns(matchedRecords);

        // Act
        await _engine.ExecuteAsync(task, CancellationToken.None);

        // Assert: Legacy fallback maps steps.ref_search.fid_1 to steps.ref_loop.item.fid_1
        await _recordRepo.Received(1).CreateAsync(table, Arg.Any<IReadOnlyList<AppField>>(), Arg.Is<IReadOnlyDictionary<long, object?>>(d => d.ContainsKey(2) && d[2] as string == "Value1"), Arg.Any<System.Data.IDbTransaction?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>());
        await _recordRepo.Received(1).CreateAsync(table, Arg.Any<IReadOnlyList<AppField>>(), Arg.Is<IReadOnlyDictionary<long, object?>>(d => d.ContainsKey(2) && d[2] as string == "Value2"), Arg.Any<System.Data.IDbTransaction?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>());
        await _recordRepo.Received(1).CreateAsync(table, Arg.Any<IReadOnlyList<AppField>>(), Arg.Is<IReadOnlyDictionary<long, object?>>(d => d.ContainsKey(2) && d[2] as string == "Value3"), Arg.Any<System.Data.IDbTransaction?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>());
    }

    [Fact]
    public async Task ExecuteAsync_LegacyDirectSourceExpressionOutsideLoop_DoesNotResolveViaFallback()
    {
        // Arrange
        var task = new PipelineExecutionTask { PipelineId = 1, TenantId = 1, TriggerEvent = "new-event", TriggerPayloadJson = "{}" };
        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>()).Returns((Guid.NewGuid(), 1L));
        _pipelineRepo.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(new Pipeline { Id = 1, IsActive = true, IsDeleted = false });

        var steps = new List<PipelineStep>
        {
            new() { Id = 10, Type = "trigger", Subtype = "new-event", RefId = "ref_trigger", IsDeleted = false },
            new() 
            { 
                Id = 11, 
                RefId = "ref_search", 
                Type = "query", 
                Subtype = "search-records", 
                ConfigJson = JsonSerializer.Serialize(new { TableId = Guid.NewGuid().ToString(), FilterField = "f_1", FilterValue = "test" }) 
            },
            new() 
            { 
                Id = 13, 
                RefId = "ref_create", 
                Type = "action", 
                Subtype = "create-record", 
                ConfigJson = JsonSerializer.Serialize(new { TableId = Guid.NewGuid().ToString(), FieldMappings = new List<object> { new { Field = "fid_2", Value = "{{steps.ref_search.fid_1}}" } } }) 
            }
        };
        _pipelineRepo.GetStepsByPipelineIdAsync(1, Arg.Any<CancellationToken>()).Returns(steps);

        var table = new AppTable { Id = 100 };
        _tableRepo.GetByPublicIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(table);

        var fields = new List<AppField>
        {
            new() { Id = 1, Fid = 1, Name = "Name", TypeCode = "text" },
            new() { Id = 2, Fid = 2, Name = "Target", TypeCode = "text" }
        };
        _fieldRepo.ListByTableAsync(table.Id, Arg.Any<CancellationToken>()).Returns(fields);

        var matchedRecords = new List<IReadOnlyDictionary<string, object?>>
        {
            new Dictionary<string, object?> { { "f_1", "Value1" } }
        };
        _pipelineRecordSearchService.SearchAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<int?>(), Arg.Any<FilterGroup>(), Arg.Any<CancellationToken>())
            .Returns(matchedRecords);

        // Act
        await _engine.ExecuteAsync(task, CancellationToken.None);

        // Assert: Outside a loop, steps.ref_search.fid_1 remains unresolved (blank/null)
        await _recordRepo.Received(1).CreateAsync(table, Arg.Any<IReadOnlyList<AppField>>(), Arg.Is<IReadOnlyDictionary<long, object?>>(d => !d.ContainsKey(2) || d[2] == null || d[2] as string == ""), Arg.Any<System.Data.IDbTransaction?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>());
    }

    [Fact]
    public async Task ExecuteAsync_ExplicitCollectionAccessInsideLoop_RemainsUntouched()
    {
        // Arrange
        var task = new PipelineExecutionTask { PipelineId = 1, TenantId = 1, TriggerEvent = "new-event", TriggerPayloadJson = "{}" };
        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>()).Returns((Guid.NewGuid(), 1L));
        _pipelineRepo.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(new Pipeline { Id = 1, IsActive = true, IsDeleted = false });

        var steps = new List<PipelineStep>
        {
            new() { Id = 10, Type = "trigger", Subtype = "new-event", RefId = "ref_trigger", IsDeleted = false },
            new() 
            { 
                Id = 11, 
                RefId = "ref_search", 
                Type = "query", 
                Subtype = "search-records", 
                ConfigJson = JsonSerializer.Serialize(new { TableId = Guid.NewGuid().ToString(), FilterField = "f_1", FilterValue = "test" }) 
            },
            new() 
            { 
                Id = 12, 
                RefId = "ref_loop", 
                Type = "loop", 
                Subtype = "for-each", 
                ConfigJson = JsonSerializer.Serialize(new { LoopOverStepId = "ref_search" }) 
            },
            new() 
            { 
                Id = 13, 
                ParentStepId = 12, 
                ParentBranch = "children", 
                RefId = "ref_create", 
                Type = "action", 
                Subtype = "create-record", 
                ConfigJson = JsonSerializer.Serialize(new { TableId = Guid.NewGuid().ToString(), FieldMappings = new List<object> { new { Field = "fid_2", Value = "{{steps.ref_search.records[0].fid_1}}" } } }) 
            }
        };
        _pipelineRepo.GetStepsByPipelineIdAsync(1, Arg.Any<CancellationToken>()).Returns(steps);

        var table = new AppTable { Id = 100 };
        _tableRepo.GetByPublicIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(table);

        var fields = new List<AppField>
        {
            new() { Id = 1, Fid = 1, Name = "Name", TypeCode = "text" },
            new() { Id = 2, Fid = 2, Name = "Target", TypeCode = "text" }
        };
        _fieldRepo.ListByTableAsync(table.Id, Arg.Any<CancellationToken>()).Returns(fields);

        var matchedRecords = new List<IReadOnlyDictionary<string, object?>>
        {
            new Dictionary<string, object?> { { "f_1", "Value1" } },
            new Dictionary<string, object?> { { "f_1", "Value2" } }
        };
        _pipelineRecordSearchService.SearchAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<int?>(), Arg.Any<FilterGroup>(), Arg.Any<CancellationToken>())
            .Returns(matchedRecords);

        // Act
        await _engine.ExecuteAsync(task, CancellationToken.None);

        // Assert: Explicit array lookups map to record 0's value ("Value1") for all iterations
        await _recordRepo.Received(2).CreateAsync(
            table,
            Arg.Any<IReadOnlyList<AppField>>(),
            Arg.Is<IReadOnlyDictionary<long, object?>>(d => d.ContainsKey(2) && d[2] as string == "Value1"),
            Arg.Any<System.Data.IDbTransaction?>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>());
    }

    [Fact]
    public async Task ExecuteAsync_SearchRecordsUnlimited_CallsSearchServiceWithNullMaxResults()
    {
        // Arrange
        var task = new PipelineExecutionTask { PipelineId = 1, TenantId = 1, TriggerEvent = "new-event", TriggerPayloadJson = "{}" };
        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>()).Returns((Guid.NewGuid(), 1L));
        _pipelineRepo.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(new Pipeline { Id = 1, IsActive = true, IsDeleted = false });

        var steps = new List<PipelineStep>
        {
            new() { Id = 10, Type = "trigger", Subtype = "new-event", RefId = "ref_trigger", IsDeleted = false },
            new() 
            { 
                Id = 11, 
                RefId = "ref_search", 
                Type = "query", 
                Subtype = "search-records", 
                ConfigJson = JsonSerializer.Serialize(new { TableId = Guid.NewGuid().ToString(), FilterField = "f_1", FilterValue = "test", MaxResults = (int?)null }) 
            }
        };
        _pipelineRepo.GetStepsByPipelineIdAsync(1, Arg.Any<CancellationToken>()).Returns(steps);

        var table = new AppTable { Id = 100 };
        _tableRepo.GetByPublicIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(table);

        var fields = new List<AppField> { new() { Id = 1, Fid = 1, Name = "Name", TypeCode = "text" } };
        _fieldRepo.ListByTableAsync(table.Id, Arg.Any<CancellationToken>()).Returns(fields);

        // Act
        await _engine.ExecuteAsync(task, CancellationToken.None);

        // Assert: should query with null MaxResults
        await _pipelineRecordSearchService.Received(1).SearchAsync(
            table,
            Arg.Any<IReadOnlyList<AppField>>(),
            null,
            Arg.Any<FilterGroup>(),
            Arg.Any<CancellationToken>()
        );
    }

    [Fact]
    public async Task ExecuteAsync_SearchRecordsFinite_CallsSearchServiceWithFiniteMaxResults()
    {
        // Arrange
        var task = new PipelineExecutionTask { PipelineId = 1, TenantId = 1, TriggerEvent = "new-event", TriggerPayloadJson = "{}" };
        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>()).Returns((Guid.NewGuid(), 1L));
        _pipelineRepo.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(new Pipeline { Id = 1, IsActive = true, IsDeleted = false });

        var steps = new List<PipelineStep>
        {
            new() { Id = 10, Type = "trigger", Subtype = "new-event", RefId = "ref_trigger", IsDeleted = false },
            new() 
            { 
                Id = 11, 
                RefId = "ref_search", 
                Type = "query", 
                Subtype = "search-records", 
                ConfigJson = JsonSerializer.Serialize(new { TableId = Guid.NewGuid().ToString(), FilterField = "f_1", FilterValue = "test", MaxResults = 5 }) 
            }
        };
        _pipelineRepo.GetStepsByPipelineIdAsync(1, Arg.Any<CancellationToken>()).Returns(steps);

        var table = new AppTable { Id = 100 };
        _tableRepo.GetByPublicIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(table);

        var fields = new List<AppField> { new() { Id = 1, Fid = 1, Name = "Name", TypeCode = "text" } };
        _fieldRepo.ListByTableAsync(table.Id, Arg.Any<CancellationToken>()).Returns(fields);

        // Act
        await _engine.ExecuteAsync(task, CancellationToken.None);

        // Assert: should query with MaxResults = 5
        await _pipelineRecordSearchService.Received(1).SearchAsync(
            table,
            Arg.Any<IReadOnlyList<AppField>>(),
            5,
            Arg.Any<FilterGroup>(),
            Arg.Any<CancellationToken>()
        );
    }

    [Fact]
    public void SearchRecordsStepConfig_NullableIntJsonConverter_DeserializesCorrectly()
    {
        var configType = typeof(PipelineEngine).GetNestedType("SearchRecordsStepConfig", BindingFlags.NonPublic);
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        // 1. Unlimited with ""
        var config1 = JsonSerializer.Deserialize("{\"maxResults\": \"\"}", configType!, options);
        configType!.GetProperty("MaxResults")!.GetValue(config1).Should().BeNull();

        // 2. Unlimited with "unlimited"
        var config2 = JsonSerializer.Deserialize("{\"maxResults\": \"unlimited\"}", configType!, options);
        configType!.GetProperty("MaxResults")!.GetValue(config2).Should().BeNull();

        // 3. Unlimited with null
        var config3 = JsonSerializer.Deserialize("{\"maxResults\": null}", configType!, options);
        configType!.GetProperty("MaxResults")!.GetValue(config3).Should().BeNull();

        // 4. Unlimited with negative/zero
        var config4 = JsonSerializer.Deserialize("{\"maxResults\": -1}", configType!, options);
        configType!.GetProperty("MaxResults")!.GetValue(config4).Should().BeNull();

        // 5. Finite with number
        var config5 = JsonSerializer.Deserialize("{\"maxResults\": 5}", configType!, options);
        configType!.GetProperty("MaxResults")!.GetValue(config5).Should().Be(5);

        // 6. Finite with numeric string
        var config6 = JsonSerializer.Deserialize("{\"maxResults\": \"3\"}", configType!, options);
        configType!.GetProperty("MaxResults")!.GetValue(config6).Should().Be(3);
    }

    [Theory]
    [InlineData("0", "0")]
    [InlineData("15", "15")]
    [InlineData("-12.50", "-12.50")]
    [InlineData("true", "true")]
    [InlineData("false", "false")]
    public void TriggerFilterRule_ScalarJsonValues_DeserializeWithoutLosingTheirValue(string jsonValue, string expected)
    {
        var json = $"{{\"field\":\"fid_10\",\"operator\":\"is\",\"value\":{jsonValue}}}";

        var rule = JsonSerializer.Deserialize<TriggerFilterRule>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });

        rule.Should().NotBeNull();
        rule!.Value.Should().Be(expected);
    }

    [Fact]
    public void TriggerFilterRule_StringDateValue_DeserializesUnchanged()
    {
        const string date = "2026-09-24T00:00:00.000Z";
        var rule = JsonSerializer.Deserialize<TriggerFilterRule>(
            $"{{\"field\":\"fid_11\",\"operator\":\"is\",\"value\":\"{date}\"}}",
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        rule!.Value.Should().Be(date);
    }

    [Theory]
    [InlineData("DateTime", "is", "date_eq")]
    [InlineData("Date", "is-not", "date_ne")]
    [InlineData("Text", "ends-with", "endsWith")]
    public void SearchRecords_FilterOperators_MapWithFieldTypeSemantics(string typeCode, string uiOperator, string expectedDbOperator)
    {
        var fields = new List<AppField>
        {
            new() { Id = 10, Fid = 20, Name = "Value", TypeCode = typeCode }
        };
        var group = new TriggerFilterGroup
        {
            LogicalOp = "AND",
            Rules = [new TriggerFilterRule { Field = "fid_20", Operator = uiOperator, Value = "2026-09-24" }]
        };
        var method = typeof(PipelineEngine).GetMethod("MapTriggerFilterGroupToDbFilterGroup", BindingFlags.NonPublic | BindingFlags.Instance);

        var result = (FilterGroup)method!.Invoke(_engine, [group, fields, "{}", "path", new List<PipelineStep>(), null])!;

        var node = result.Nodes.Should().ContainSingle().Subject;
        SearchFilterNodes.WithoutBlank(node).Condition!.Operator.Should().Be(expectedDbOperator);
        // "is not" lets a blank record through, as the trigger filters do.
        SearchFilterNodes.IsOrBlank(node).Should().Be(expectedDbOperator == "date_ne");
    }

    [Fact]
    public async Task ExecuteAsync_MismatchTriggerEvent_ThrowsPipelineNonRetryableException()
    {
        // Arrange
        var task = new PipelineExecutionTask { PipelineId = 1, TenantId = 1, TriggerEvent = "schedule", TriggerPayloadJson = "{}" };
        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>()).Returns((Guid.NewGuid(), 1L));
        _pipelineRepo.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(new Pipeline { Id = 1, IsActive = true, IsDeleted = false });

        var steps = new List<PipelineStep>
        {
            new() { Id = 10, Type = "trigger", Subtype = "record-added", RefId = "ref_trigger", IsDeleted = false }
        };
        _pipelineRepo.GetStepsByPipelineIdAsync(1, Arg.Any<CancellationToken>()).Returns(steps);

        // Act & Assert
        var act = () => _engine.ExecuteAsync(task, CancellationToken.None);
        await act.Should().ThrowAsync<PowerBase.Domain.Exceptions.PipelineNonRetryableException>()
            .WithMessage("Schedule trigger event requires an active root-level schedule trigger step.");
    }

    [Fact]
    public async Task ExecuteAsync_SupportedSubtypesInEngine_ExecutesSuccessfully()
    {
        // Arrange
        var task = new PipelineExecutionTask { PipelineId = 1, TenantId = 1, TriggerEvent = "new-event", TriggerPayloadJson = "{\"trigger\":{\"fid_1\":\"val1\"}}" };
        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>()).Returns((Guid.NewGuid(), 1L));
        _pipelineRepo.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(new Pipeline { Id = 1, IsActive = true, IsDeleted = false });

        var steps = new List<PipelineStep>
        {
            new() { Id = 10, Type = "trigger", Subtype = "record-added", RefId = "ref_trigger", IsDeleted = false }
        };
        _pipelineRepo.GetStepsByPipelineIdAsync(1, Arg.Any<CancellationToken>()).Returns(steps);

        // Act
        await _engine.ExecuteAsync(task, CancellationToken.None);

        // Assert: It should execute without throwing NotSupportedException
        await _pipelineRepo.Received(1).CreateStepRunAsync(Arg.Is<PipelineStepRun>(sr => sr.StepId == 10 && sr.Status == "Success"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_PipelineScheduleTriggerEvent_ValidStructure_Succeeds()
    {
        // Arrange
        var task = new PipelineExecutionTask { PipelineId = 1, TenantId = 1, TriggerEvent = "pipeline_schedule", TriggerPayloadJson = "{}" };
        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>()).Returns((Guid.NewGuid(), 1L));
        _pipelineRepo.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(new Pipeline { Id = 1, IsActive = true, IsDeleted = false });

        var steps = new List<PipelineStep>
        {
            new() { Id = 10, Type = "query", Subtype = "search-records", RefId = "ref_search", IsDeleted = false, ConfigJson = $"{{\"TableId\":\"{Guid.NewGuid()}\"}}" }
        };
        _pipelineRepo.GetStepsByPipelineIdAsync(1, Arg.Any<CancellationToken>()).Returns(steps);
        
        var table = new AppTable { Id = 100 };
        _tableRepo.GetByPublicIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(table);
        _fieldRepo.ListByTableAsync(table.Id, Arg.Any<CancellationToken>()).Returns(new List<AppField>());

        // Act & Assert
        var act = () => _engine.ExecuteAsync(task, CancellationToken.None);
        await act.Should().NotThrowAsync();
    }

    [Theory]
    [InlineData("manual")]
    [InlineData("activation")]
    [InlineData("pipeline_schedule")]
    public async Task ExecuteAsync_MakeRequestAtStart_RunsForSupportedOnDemandEvents(string triggerEvent)
    {
        var connectionPublicId = Guid.NewGuid();
        var task = new PipelineExecutionTask { PipelineId = 1, TenantId = 1, TriggerEvent = triggerEvent, TriggerPayloadJson = "{}" };
        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>()).Returns((Guid.NewGuid(), 1L));
        _pipelineRepo.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(new Pipeline { Id = 1, IsActive = true, IsDeleted = false, CreatedBy = 42 });
        _tenantRepository.GetTenantForUserAsync(connectionPublicId, 42, Arg.Any<CancellationToken>()).Returns(new Tenant());
        _pipelineRepo.GetStepsByPipelineIdAsync(1, Arg.Any<CancellationToken>()).Returns(new List<PipelineStep>
        {
            new()
            {
                Id = 10,
                PipelineId = 1,
                PublicId = Guid.NewGuid(),
                RefId = "ref_request",
                Type = "action",
                Subtype = "make-request",
                IsDeleted = false,
                IsValidated = true,
                ConfigJson = JsonSerializer.Serialize(new
                {
                    requestMode = "quickbase",
                    connectionPublicId,
                    url = "/api/records",
                    method = "GET"
                })
            }
        });
        _apiRequestDispatcher.SendAsync(Arg.Any<HttpRequestMessage>(), Arg.Any<IServiceProvider>(), Arg.Any<CancellationToken>())
            .Returns(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{\"records\":[]}", System.Text.Encoding.UTF8, "application/json")
            });

        await _engine.ExecuteAsync(task, CancellationToken.None);

        await _apiRequestDispatcher.Received(1).SendAsync(
            Arg.Is<HttpRequestMessage>(request => request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/api/records"),
            Arg.Any<IServiceProvider>(),
            Arg.Any<CancellationToken>());
        await _pipelineRepo.Received().UpdateRunAsync(Arg.Is<PipelineRun>(run => run.Status == "Success"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_MakeRequest_ExposesSentParametersAndLearnsResponseFieldNames()
    {
        var connectionPublicId = Guid.NewGuid();
        var task = new PipelineExecutionTask { PipelineId = 1, TenantId = 1, TriggerEvent = "manual", TriggerPayloadJson = "{}" };
        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>()).Returns((Guid.NewGuid(), 1L));
        _pipelineRepo.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(new Pipeline { Id = 1, IsActive = true, IsDeleted = false, CreatedBy = 42 });
        _tenantRepository.GetTenantForUserAsync(connectionPublicId, 42, Arg.Any<CancellationToken>()).Returns(new Tenant());
        _pipelineRepo.UpdateStepConfigJsonAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<byte[]>(), Arg.Any<CancellationToken>()).Returns(true);
        _pipelineRepo.GetStepsByPipelineIdAsync(1, Arg.Any<CancellationToken>()).Returns(new List<PipelineStep>
        {
            new() { Id = 10, PipelineId = 1, PublicId = Guid.NewGuid(), RefId = "ref_request", Type = "action", Subtype = "make-request",
                IsValidated = true, DisplayOrder = 0, RowVersion = new byte[] { 1 },
                ConfigJson = JsonSerializer.Serialize(new { requestMode = "quickbase", connectionPublicId, url = "/api/records?page=2", method = "POST", body = "{\"name\":\"Ann\"}" }) },
            new() { Id = 11, PipelineId = 1, PublicId = Guid.NewGuid(), RefId = "ref_echo", Type = "action", Subtype = "make-request",
                IsValidated = true, DisplayOrder = 1, RowVersion = new byte[] { 2 },
                ConfigJson = JsonSerializer.Serialize(new { requestMode = "quickbase", connectionPublicId, url = "/api/echo", method = "POST",
                    body = "{{steps.ref_request._metadata.body_params.name}}|{{steps.ref_request._metadata.url_params.page}}|{{steps.ref_request.total}}" }) }
        });
        var sentBodies = new List<string>();
        _apiRequestDispatcher.SendAsync(Arg.Any<HttpRequestMessage>(), Arg.Any<IServiceProvider>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.Arg<HttpRequestMessage>();
                sentBodies.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"total\":7,\"items\":[]}", System.Text.Encoding.UTF8, "application/json")
                };
            });

        await _engine.ExecuteAsync(task, CancellationToken.None);

        sentBodies.Should().HaveCount(2);
        sentBodies[1].Should().Be("Ann|2|7");
        await _pipelineRepo.Received().UpdateStepConfigJsonAsync(10,
            Arg.Is<string>(json => json.Contains("sampleResponseKeys") && json.Contains("\"total\"") && json.Contains("\"items\"")),
            Arg.Any<byte[]>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PipelineCreateRecord_UsesActiveRecordLookup()
    {
        // Arrange
        var task = new PipelineExecutionTask { PipelineId = 1, TenantId = 1, TriggerEvent = "new-event", TriggerPayloadJson = "{}" };
        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>()).Returns((Guid.NewGuid(), 1L));
        _pipelineRepo.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(new Pipeline { Id = 1, IsActive = true, IsDeleted = false });

        var recordPublicId = Guid.NewGuid();
        var steps = new List<PipelineStep>
        {
            new() { Id = 999, Type = "trigger", Subtype = "new-event", IsDeleted = false },
            new()
            {
                Id = 2,
                PublicId = Guid.NewGuid(),
                RefId = "act_create",
                Type = "action",
                Subtype = "create-record",
                ConfigJson = JsonSerializer.Serialize(new { TableId = Guid.NewGuid().ToString(), FieldMappings = new List<object>() })
            }
        };

        _pipelineRepo.GetStepsByPipelineIdAsync(1, Arg.Any<CancellationToken>()).Returns(steps);
        _tableRepo.GetByPublicIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new AppTable { Id = 10 });
        _fieldRepo.ListByTableAsync(10, Arg.Any<CancellationToken>()).Returns(new List<AppField>());
        
        _recordRepo.CreateAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyDictionary<long, object?>>(), Arg.Any<System.Data.IDbTransaction>(), Arg.Any<CancellationToken>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>())
            .Returns(recordPublicId);

        _recordRepo.GetActiveRecordIdByPublicIdAsync(Arg.Any<AppTable>(), recordPublicId, Arg.Any<System.Data.IDbTransaction>(), Arg.Any<CancellationToken>())
            .Returns(42L);

        // Act
        await _engine.ExecuteAsync(task, CancellationToken.None);

        // Assert
        await _recordRepo.Received(1).GetActiveRecordIdByPublicIdAsync(Arg.Any<AppTable>(), recordPublicId, Arg.Any<System.Data.IDbTransaction>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PipelineBulkCreate_UsesActiveRecordLookup()
    {
        // Arrange
        var task = new PipelineExecutionTask { PipelineId = 1, TenantId = 1, TriggerEvent = "new-event", TriggerPayloadJson = "{}" };
        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>()).Returns((Guid.NewGuid(), 1L));
        _pipelineRepo.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(new Pipeline { Id = 1, IsActive = true, IsDeleted = false });

        var tablePublicId = Guid.NewGuid();
        var steps = new List<PipelineStep>
        {
            new() { Id = 999, Type = "trigger", Subtype = "new-event", IsDeleted = false },
            new()
            {
                Id = 1,
                PublicId = Guid.NewGuid(),
                RefId = "ref_prep",
                Type = "action",
                Subtype = "prepare-bulk-upsert",
                ConfigJson = JsonSerializer.Serialize(new { TableLabel = tablePublicId.ToString(), MergeKeyFid = "fid_10" })
            },
            new()
            {
                Id = 2,
                PublicId = Guid.NewGuid(),
                RefId = "ref_add",
                Type = "action",
                Subtype = "add-bulk-upsert-row",
                ConfigJson = JsonSerializer.Serialize(new { ParentUpsertStepRefId = "steps.ref_prep", FieldMappings = new[] { new { Field = "fid_10", Value = "Bob" } } })
            },
            new()
            {
                Id = 3,
                PublicId = Guid.NewGuid(),
                RefId = "ref_commit",
                Type = "action",
                Subtype = "commit-upsert",
                ConfigJson = JsonSerializer.Serialize(new { ParentUpsertStepRefId = "steps.ref_prep" })
            }
        };

        _pipelineRepo.GetStepsByPipelineIdAsync(1, Arg.Any<CancellationToken>()).Returns(steps);
        _tableRepo.GetByPublicIdAsync(tablePublicId, Arg.Any<CancellationToken>()).Returns(new AppTable { Id = 10, PublicId = tablePublicId });
        
        var fields = new List<AppField>
        {
            new() { Id = 10, Fid = 10, Name = "Name", TypeCode = "Text" },
            new() { Id = 3, Fid = 3, Name = "Record ID#", TypeCode = "RecordId" }
        };
        _fieldRepo.ListByTableAsync(10, Arg.Any<CancellationToken>()).Returns(fields);

        var recordPublicId = Guid.NewGuid();
        _recordRepo.CreateAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyDictionary<long, object?>>(), Arg.Any<System.Data.IDbTransaction>(), Arg.Any<CancellationToken>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>())
            .Returns(recordPublicId);

        var expectedDict = new Dictionary<Guid, long> { [recordPublicId] = 42L };
        _recordRepo.GetActiveRecordIdsByPublicIdsAsync(Arg.Any<AppTable>(), Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Contains(recordPublicId)), Arg.Any<System.Data.IDbTransaction>(), Arg.Any<CancellationToken>())
            .Returns(expectedDict);

        // Act
        await _engine.ExecuteAsync(task, CancellationToken.None);

        // Assert
        await _recordRepo.Received(1).GetActiveRecordIdsByPublicIdsAsync(Arg.Any<AppTable>(), Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Contains(recordPublicId)), Arg.Any<System.Data.IDbTransaction>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RecursiveOnNewEvent_CreateRecord_RemainsWorking()
    {
        // Arrange
        var task = new PipelineExecutionTask { PipelineId = 1, TenantId = 1, TriggerEvent = "new-event", TriggerPayloadJson = "{}" };
        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>()).Returns((Guid.NewGuid(), 1L));
        _pipelineRepo.GetByIdAsync(1, Arg.Any<CancellationToken>()).Returns(new Pipeline { Id = 1, IsActive = true, IsDeleted = false });

        var recordPublicId = Guid.NewGuid();
        var steps = new List<PipelineStep>
        {
            new() { Id = 999, Type = "trigger", Subtype = "new-event", IsDeleted = false }
        };

        _pipelineRepo.GetStepsByPipelineIdAsync(1, Arg.Any<CancellationToken>()).Returns(steps);

        // Act
        var act = () => _engine.ExecuteAsync(task, CancellationToken.None);

        // Assert
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task TwoConcurrentPipelineCreates_SameTable_NoDeadlockRegression()
    {
        // Arrange
        var task1 = new PipelineExecutionTask { PipelineId = 1, TenantId = 1, TriggerEvent = "new-event", TriggerPayloadJson = "{}" };
        var task2 = new PipelineExecutionTask { PipelineId = 2, TenantId = 1, TriggerEvent = "new-event", TriggerPayloadJson = "{}" };

        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>()).Returns((Guid.NewGuid(), 1L));
        _pipelineRepo.GetByIdAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new Pipeline { Id = 1, IsActive = true, IsDeleted = false });

        var steps = new List<PipelineStep>
        {
            new() { Id = 999, Type = "trigger", Subtype = "new-event", IsDeleted = false }
        };
        _pipelineRepo.GetStepsByPipelineIdAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(steps);

        // Act
        var t1 = _engine.ExecuteAsync(task1, CancellationToken.None);
        var t2 = _engine.ExecuteAsync(task2, CancellationToken.None);

        var act = () => Task.WhenAll(t1, t2);

        // Assert
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task SearchRecords_CrossTenant_UsesTargetTenantSearchService()
    {
        // Arrange
        var pipelineRepo = Substitute.For<IPipelineRepository>();
        var recordRepo = Substitute.For<IRecordRepository>();
        var writeService = Substitute.For<IRecordWriteService>();
        var tableRepo = Substitute.For<IAppTableRepository>();
        var fieldRepo = Substitute.For<IAppFieldRepository>();
        var adminRepo = Substitute.For<IAdminRepository>();
        var tenantRepo = Substitute.For<ITenantRepository>();

        var parentQueryContext = Substitute.For<IQueryContext>();
        parentQueryContext.TenantId.Returns(6L);
        parentQueryContext.UserId.Returns(999L);

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var serviceProvider = Substitute.For<IServiceProvider>();
        var childQueryContext = Substitute.For<IQueryContext>();
        var targetSearchService = Substitute.For<IPipelineRecordSearchService>();

        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(serviceProvider);
        serviceProvider.GetService(typeof(IQueryContext)).Returns(childQueryContext);
        serviceProvider.GetService(typeof(ITenantRepository)).Returns(tenantRepo);
        
        // Target scoped services
        serviceProvider.GetService(typeof(IRecordRepository)).Returns(recordRepo);
        serviceProvider.GetService(typeof(IAppTableRepository)).Returns(tableRepo);
        serviceProvider.GetService(typeof(IAppFieldRepository)).Returns(fieldRepo);
        serviceProvider.GetService(typeof(IRecordWriteService)).Returns(writeService);
        serviceProvider.GetService(typeof(IPipelineTriggerInterceptor)).Returns(Substitute.For<IPipelineTriggerInterceptor>());
        serviceProvider.GetService(typeof(ITenantUnitOfWork)).Returns(Substitute.For<ITenantUnitOfWork>());
        serviceProvider.GetService(typeof(IPipelineStepIdempotencyRepository)).Returns(Substitute.For<IPipelineStepIdempotencyRepository>());
        serviceProvider.GetService(typeof(IFileStorageService)).Returns(Substitute.For<IFileStorageService>());
        serviceProvider.GetService(typeof(IPipelineRecordSearchService)).Returns(targetSearchService);

        var connectionGuid = Guid.NewGuid();
        adminRepo.GetTenantIdByPublicIdAsync(connectionGuid, Arg.Any<CancellationToken>()).Returns(8L);
        tenantRepo.IsActiveMemberAsync(999L, Arg.Any<CancellationToken>()).Returns(true);

        var table = new AppTable { Id = 1, PublicId = Guid.NewGuid() };
        tableRepo.GetByPublicIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(table);
        fieldRepo.ListByTableAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new List<AppField>());

        var outerSearchService = Substitute.For<IPipelineRecordSearchService>();
        var outerServiceProvider = Substitute.For<IServiceProvider>();
        outerServiceProvider.GetService(typeof(IPipelineRecordSearchService)).Returns(outerSearchService);

        var engine = new PipelineEngine(
            pipelineRepo,
            recordRepo,
            writeService,
            tableRepo,
            fieldRepo,
            Substitute.For<IRelationshipRepository>(),
            Substitute.For<IEmailService>(),
            Substitute.For<IHttpClientFactory>(),
            Substitute.For<IFileStorageService>(),
            Options.Create(new PipelineExecutionOptions()),
            Substitute.For<ILogger<PipelineEngine>>(),
            Substitute.For<IPipelineTriggerInterceptor>(),
            Substitute.For<ITenantUnitOfWork>(),
            Substitute.For<IPipelineAuditFormatter>(),
            parentQueryContext,
            scopeFactory,
            outerServiceProvider,
            adminRepo,
            tenantRepo,
            Substitute.For<IPipelineStepIdempotencyRepository>()
        );

        var step = new PipelineStep
        {
            Type = "query",
            Subtype = "search-records",
            ConfigJson = JsonSerializer.Serialize(new { connectionPublicId = connectionGuid.ToString(), tableId = Guid.NewGuid().ToString() })
        };

        var contextDict = new Dictionary<string, object> { { "_CreatedBy", 999L } };

        // Act
        var method = typeof(PipelineEngine).GetMethod("ExecuteStepAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        var task = (Task<string>)method!.Invoke(engine, new object[] { step, "{}", contextDict, new List<PipelineStep>(), new Dictionary<string, object>(), 1L, new PipelineStepRun(), new List<PipelineEngine.RawStepAuditSnapshot>(), "step_1", CancellationToken.None })!;
        await task;

        // Assert: Dynamic target tenant search service was called, outer/owner was NOT
        await targetSearchService.Received(1).SearchAsync(table, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<int?>(), Arg.Any<FilterGroup>(), Arg.Any<CancellationToken>());
        await outerSearchService.DidNotReceive().SearchAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<int?>(), Arg.Any<FilterGroup>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SearchRecords_SameTenant_RemainsOwnerScoped()
    {
        // Arrange
        var pipelineRepo = Substitute.For<IPipelineRepository>();
        var recordRepo = Substitute.For<IRecordRepository>();
        var writeService = Substitute.For<IRecordWriteService>();
        var tableRepo = Substitute.For<IAppTableRepository>();
        var fieldRepo = Substitute.For<IAppFieldRepository>();
        var adminRepo = Substitute.For<IAdminRepository>();
        var tenantRepo = Substitute.For<ITenantRepository>();

        var parentQueryContext = Substitute.For<IQueryContext>();
        parentQueryContext.TenantId.Returns(6L);
        parentQueryContext.UserId.Returns(999L);

        var table = new AppTable { Id = 1, PublicId = Guid.NewGuid() };
        tableRepo.GetByPublicIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(table);
        fieldRepo.ListByTableAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new List<AppField>());

        var outerSearchService = Substitute.For<IPipelineRecordSearchService>();
        var outerServiceProvider = Substitute.For<IServiceProvider>();
        outerServiceProvider.GetService(typeof(IPipelineRecordSearchService)).Returns(outerSearchService);

        var engine = new PipelineEngine(
            pipelineRepo,
            recordRepo,
            writeService,
            tableRepo,
            fieldRepo,
            Substitute.For<IRelationshipRepository>(),
            Substitute.For<IEmailService>(),
            Substitute.For<IHttpClientFactory>(),
            Substitute.For<IFileStorageService>(),
            Options.Create(new PipelineExecutionOptions()),
            Substitute.For<ILogger<PipelineEngine>>(),
            Substitute.For<IPipelineTriggerInterceptor>(),
            Substitute.For<ITenantUnitOfWork>(),
            Substitute.For<IPipelineAuditFormatter>(),
            parentQueryContext,
            Substitute.For<IServiceScopeFactory>(),
            outerServiceProvider,
            adminRepo,
            tenantRepo,
            Substitute.For<IPipelineStepIdempotencyRepository>()
        );

        var step = new PipelineStep
        {
            Type = "query",
            Subtype = "search-records",
            // No connectionPublicId = same tenant / owner scope
            ConfigJson = JsonSerializer.Serialize(new { tableId = Guid.NewGuid().ToString() })
        };

        var contextDict = new Dictionary<string, object> { { "_CreatedBy", 999L } };

        // Act
        var method = typeof(PipelineEngine).GetMethod("ExecuteStepAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        var task = (Task<string>)method!.Invoke(engine, new object[] { step, "{}", contextDict, new List<PipelineStep>(), new Dictionary<string, object>(), 1L, new PipelineStepRun(), new List<PipelineEngine.RawStepAuditSnapshot>(), "step_1", CancellationToken.None })!;
        await task;

        // Assert: Outer/owner search service was called
        await outerSearchService.Received(1).SearchAsync(table, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<int?>(), Arg.Any<FilterGroup>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SearchThenCreate_MultiTenantScopesRemainIsolated()
    {
        // Arrange
        var pipelineRepo = Substitute.For<IPipelineRepository>();
        var adminRepo = Substitute.For<IAdminRepository>();
        var tenantRepo = Substitute.For<ITenantRepository>();

        var parentQueryContext = Substitute.For<IQueryContext>();
        parentQueryContext.TenantId.Returns(6L);
        parentQueryContext.UserId.Returns(999L);

        // Connections setup: connection8 resolves to Tenant 8, connection9 resolves to Tenant 9
        var connGuid8 = Guid.NewGuid();
        var connGuid9 = Guid.NewGuid();
        adminRepo.GetTenantIdByPublicIdAsync(connGuid8, Arg.Any<CancellationToken>()).Returns(8L);
        adminRepo.GetTenantIdByPublicIdAsync(connGuid9, Arg.Any<CancellationToken>()).Returns(9L);
        tenantRepo.IsActiveMemberAsync(999L, Arg.Any<CancellationToken>()).Returns(true);

        // Mock scope resolution for Tenant 8 and Tenant 9
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        
        var scope8 = Substitute.For<IServiceScope>();
        var serviceProvider8 = Substitute.For<IServiceProvider>();
        var queryContext8 = Substitute.For<IQueryContext>();
        var searchService8 = Substitute.For<IPipelineRecordSearchService>();
        var recordRepo8 = Substitute.For<IRecordRepository>();
        var tableRepo8 = Substitute.For<IAppTableRepository>();
        var fieldRepo8 = Substitute.For<IAppFieldRepository>();
        var writeService8 = Substitute.For<IRecordWriteService>();

        scope8.ServiceProvider.Returns(serviceProvider8);
        serviceProvider8.GetService(typeof(IQueryContext)).Returns(queryContext8);
        serviceProvider8.GetService(typeof(ITenantRepository)).Returns(tenantRepo);
        serviceProvider8.GetService(typeof(IPipelineRecordSearchService)).Returns(searchService8);
        serviceProvider8.GetService(typeof(IRecordRepository)).Returns(recordRepo8);
        serviceProvider8.GetService(typeof(IAppTableRepository)).Returns(tableRepo8);
        serviceProvider8.GetService(typeof(IAppFieldRepository)).Returns(fieldRepo8);
        serviceProvider8.GetService(typeof(IRecordWriteService)).Returns(writeService8);
        serviceProvider8.GetService(typeof(IPipelineTriggerInterceptor)).Returns(Substitute.For<IPipelineTriggerInterceptor>());
        serviceProvider8.GetService(typeof(ITenantUnitOfWork)).Returns(Substitute.For<ITenantUnitOfWork>());
        serviceProvider8.GetService(typeof(IPipelineStepIdempotencyRepository)).Returns(Substitute.For<IPipelineStepIdempotencyRepository>());
        serviceProvider8.GetService(typeof(IFileStorageService)).Returns(Substitute.For<IFileStorageService>());

        var scope9 = Substitute.For<IServiceScope>();
        var serviceProvider9 = Substitute.For<IServiceProvider>();
        var queryContext9 = Substitute.For<IQueryContext>();
        var recordRepo9 = Substitute.For<IRecordRepository>();
        var tableRepo9 = Substitute.For<IAppTableRepository>();
        var fieldRepo9 = Substitute.For<IAppFieldRepository>();
        var writeService9 = Substitute.For<IRecordWriteService>();

        scope9.ServiceProvider.Returns(serviceProvider9);
        serviceProvider9.GetService(typeof(IQueryContext)).Returns(queryContext9);
        serviceProvider9.GetService(typeof(ITenantRepository)).Returns(tenantRepo);
        serviceProvider9.GetService(typeof(IRecordRepository)).Returns(recordRepo9);
        serviceProvider9.GetService(typeof(IAppTableRepository)).Returns(tableRepo9);
        serviceProvider9.GetService(typeof(IAppFieldRepository)).Returns(fieldRepo9);
        serviceProvider9.GetService(typeof(IRecordWriteService)).Returns(writeService9);
        serviceProvider9.GetService(typeof(IPipelineTriggerInterceptor)).Returns(Substitute.For<IPipelineTriggerInterceptor>());
        serviceProvider9.GetService(typeof(ITenantUnitOfWork)).Returns(Substitute.For<ITenantUnitOfWork>());
        serviceProvider9.GetService(typeof(IPipelineStepIdempotencyRepository)).Returns(Substitute.For<IPipelineStepIdempotencyRepository>());
        serviceProvider9.GetService(typeof(IFileStorageService)).Returns(Substitute.For<IFileStorageService>());
        serviceProvider9.GetService(typeof(IPipelineRecordSearchService)).Returns(Substitute.For<IPipelineRecordSearchService>());

        // Return scope8 then scope9
        scopeFactory.CreateScope().Returns(scope8, scope9);

        // Mocks for tables
        var table8 = new AppTable { Id = 80, PublicId = Guid.NewGuid() };
        var table9 = new AppTable { Id = 90, PublicId = Guid.NewGuid() };
        tableRepo8.GetByPublicIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(table8);
        tableRepo9.GetByPublicIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(table9);
        fieldRepo8.ListByTableAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new List<AppField>());
        fieldRepo9.ListByTableAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new List<AppField>());

        var outerServiceProvider = Substitute.For<IServiceProvider>();

        var engine = new PipelineEngine(
            pipelineRepo,
            Substitute.For<IRecordRepository>(),
            Substitute.For<IRecordWriteService>(),
            Substitute.For<IAppTableRepository>(),
            Substitute.For<IAppFieldRepository>(),
            Substitute.For<IRelationshipRepository>(),
            Substitute.For<IEmailService>(),
            Substitute.For<IHttpClientFactory>(),
            Substitute.For<IFileStorageService>(),
            Options.Create(new PipelineExecutionOptions()),
            Substitute.For<ILogger<PipelineEngine>>(),
            Substitute.For<IPipelineTriggerInterceptor>(),
            Substitute.For<ITenantUnitOfWork>(),
            Substitute.For<IPipelineAuditFormatter>(),
            parentQueryContext,
            scopeFactory,
            outerServiceProvider,
            adminRepo,
            tenantRepo,
            Substitute.For<IPipelineStepIdempotencyRepository>()
        );

        // Execute Step 1 (Search Tenant 8)
        var step1 = new PipelineStep
        {
            Type = "query",
            Subtype = "search-records",
            ConfigJson = JsonSerializer.Serialize(new { connectionPublicId = connGuid8.ToString(), tableId = Guid.NewGuid().ToString() })
        };
        var contextDict = new Dictionary<string, object> { { "_CreatedBy", 999L } };

        var method = typeof(PipelineEngine).GetMethod("ExecuteStepAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        await (Task<string>)method!.Invoke(engine, new object[] { step1, "{}", contextDict, new List<PipelineStep>(), new Dictionary<string, object>(), 1L, new PipelineStepRun(), new List<PipelineEngine.RawStepAuditSnapshot>(), "step_1", CancellationToken.None })!;

        // Execute Step 2 (Create Tenant 9)
        var step2 = new PipelineStep
        {
            Type = "action",
            Subtype = "create-record",
            ConfigJson = JsonSerializer.Serialize(new { connectionPublicId = connGuid9.ToString(), tableId = Guid.NewGuid().ToString() })
        };
        await (Task<string>)method!.Invoke(engine, new object[] { step2, "{}", contextDict, new List<PipelineStep>(), new Dictionary<string, object>(), 1L, new PipelineStepRun(), new List<PipelineEngine.RawStepAuditSnapshot>(), "step_2", CancellationToken.None })!;

        // Assert: Verify isolation. Step 1 used Tenant 8 search service. Step 2 did NOT. Step 2 created on Tenant 9 repository.
        await searchService8.Received(1).SearchAsync(table8, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<int?>(), Arg.Any<FilterGroup>(), Arg.Any<CancellationToken>());
        await recordRepo9.Received(1).CreateAsync(table9, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyDictionary<long, object?>>(), Arg.Any<System.Data.IDbTransaction?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>());
    }

    [Fact]
    public async Task SearchRecords_ConnectionResolutionFailure_FailsClosed()
    {
        // Arrange
        var pipelineRepo = Substitute.For<IPipelineRepository>();
        var adminRepo = Substitute.For<IAdminRepository>();
        var tenantRepo = Substitute.For<ITenantRepository>();

        var parentQueryContext = Substitute.For<IQueryContext>();
        parentQueryContext.TenantId.Returns(6L);
        parentQueryContext.UserId.Returns(999L);

        var connectionGuid = Guid.NewGuid();
        // Return null for target tenant -> connection resolution fails
        adminRepo.GetTenantIdByPublicIdAsync(connectionGuid, Arg.Any<CancellationToken>()).Returns((long?)null);

        var outerSearchService = Substitute.For<IPipelineRecordSearchService>();
        var outerServiceProvider = Substitute.For<IServiceProvider>();
        outerServiceProvider.GetService(typeof(IPipelineRecordSearchService)).Returns(outerSearchService);

        var engine = new PipelineEngine(
            pipelineRepo,
            Substitute.For<IRecordRepository>(),
            Substitute.For<IRecordWriteService>(),
            Substitute.For<IAppTableRepository>(),
            Substitute.For<IAppFieldRepository>(),
            Substitute.For<IRelationshipRepository>(),
            Substitute.For<IEmailService>(),
            Substitute.For<IHttpClientFactory>(),
            Substitute.For<IFileStorageService>(),
            Options.Create(new PipelineExecutionOptions()),
            Substitute.For<ILogger<PipelineEngine>>(),
            Substitute.For<IPipelineTriggerInterceptor>(),
            Substitute.For<ITenantUnitOfWork>(),
            Substitute.For<IPipelineAuditFormatter>(),
            parentQueryContext,
            Substitute.For<IServiceScopeFactory>(),
            outerServiceProvider,
            adminRepo,
            tenantRepo,
            Substitute.For<IPipelineStepIdempotencyRepository>()
        );

        var step = new PipelineStep
        {
            Type = "query",
            Subtype = "search-records",
            ConfigJson = JsonSerializer.Serialize(new { connectionPublicId = connectionGuid.ToString(), tableId = Guid.NewGuid().ToString() })
        };

        var contextDict = new Dictionary<string, object> { { "_CreatedBy", 999L } };

        // Act & Assert: Must fail closed, throwing KeyNotFoundException or other error, and never query
        var method = typeof(PipelineEngine).GetMethod("ExecuteStepAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        var act = () => (Task<string>)method!.Invoke(engine, new object[] { step, "{}", contextDict, new List<PipelineStep>(), new Dictionary<string, object>(), 1L, new PipelineStepRun(), new List<PipelineEngine.RawStepAuditSnapshot>(), "step_1", CancellationToken.None })!;
        
        await act.Should().ThrowAsync<Exception>();
        await outerSearchService.DidNotReceive().SearchAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<int?>(), Arg.Any<FilterGroup>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SearchRecords_TargetMetadataAndDatabaseTenantMustMatch()
    {
        // Arrange
        var pipelineRepo = Substitute.For<IPipelineRepository>();
        var recordRepo = Substitute.For<IRecordRepository>();
        var tableRepo = Substitute.For<IAppTableRepository>();
        var fieldRepo = Substitute.For<IAppFieldRepository>();
        var adminRepo = Substitute.For<IAdminRepository>();
        var tenantRepo = Substitute.For<ITenantRepository>();
        var writeService = Substitute.For<IRecordWriteService>();

        var parentQueryContext = Substitute.For<IQueryContext>();
        parentQueryContext.TenantId.Returns(6L);
        parentQueryContext.UserId.Returns(999L);

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var serviceProvider = Substitute.For<IServiceProvider>();
        var childQueryContext = Substitute.For<IQueryContext>();
        
        // Mock query execution to ensure the resolved search service matches target tenant DB
        var targetSearchService = Substitute.For<IPipelineRecordSearchService>();

        scopeFactory.CreateScope().Returns(scope);
        scope.ServiceProvider.Returns(serviceProvider);
        serviceProvider.GetService(typeof(IQueryContext)).Returns(childQueryContext);
        serviceProvider.GetService(typeof(ITenantRepository)).Returns(tenantRepo);
        
        serviceProvider.GetService(typeof(IRecordRepository)).Returns(recordRepo);
        serviceProvider.GetService(typeof(IAppTableRepository)).Returns(tableRepo);
        serviceProvider.GetService(typeof(IAppFieldRepository)).Returns(fieldRepo);
        serviceProvider.GetService(typeof(IRecordWriteService)).Returns(writeService);
        serviceProvider.GetService(typeof(IPipelineTriggerInterceptor)).Returns(Substitute.For<IPipelineTriggerInterceptor>());
        serviceProvider.GetService(typeof(ITenantUnitOfWork)).Returns(Substitute.For<ITenantUnitOfWork>());
        serviceProvider.GetService(typeof(IPipelineStepIdempotencyRepository)).Returns(Substitute.For<IPipelineStepIdempotencyRepository>());
        serviceProvider.GetService(typeof(IFileStorageService)).Returns(Substitute.For<IFileStorageService>());
        serviceProvider.GetService(typeof(IPipelineRecordSearchService)).Returns(targetSearchService);

        var connectionGuid = Guid.NewGuid();
        adminRepo.GetTenantIdByPublicIdAsync(connectionGuid, Arg.Any<CancellationToken>()).Returns(8L);
        tenantRepo.IsActiveMemberAsync(999L, Arg.Any<CancellationToken>()).Returns(true);

        var table = new AppTable { Id = 1, PublicId = Guid.NewGuid() };
        tableRepo.GetByPublicIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(table);
        fieldRepo.ListByTableAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new List<AppField>());

        var engine = new PipelineEngine(
            pipelineRepo,
            recordRepo,
            writeService,
            tableRepo,
            fieldRepo,
            Substitute.For<IRelationshipRepository>(),
            Substitute.For<IEmailService>(),
            Substitute.For<IHttpClientFactory>(),
            Substitute.For<IFileStorageService>(),
            Options.Create(new PipelineExecutionOptions()),
            Substitute.For<ILogger<PipelineEngine>>(),
            Substitute.For<IPipelineTriggerInterceptor>(),
            Substitute.For<ITenantUnitOfWork>(),
            Substitute.For<IPipelineAuditFormatter>(),
            parentQueryContext,
            scopeFactory,
            Substitute.For<IServiceProvider>(),
            adminRepo,
            tenantRepo,
            Substitute.For<IPipelineStepIdempotencyRepository>()
        );

        var step = new PipelineStep
        {
            Type = "query",
            Subtype = "search-records",
            ConfigJson = JsonSerializer.Serialize(new { connectionPublicId = connectionGuid.ToString(), tableId = Guid.NewGuid().ToString() })
        };

        var contextDict = new Dictionary<string, object> { { "_CreatedBy", 999L } };

        // Act
        var method = typeof(PipelineEngine).GetMethod("ExecuteStepAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        await (Task<string>)method!.Invoke(engine, new object[] { step, "{}", contextDict, new List<PipelineStep>(), new Dictionary<string, object>(), 1L, new PipelineStepRun(), new List<PipelineEngine.RawStepAuditSnapshot>(), "step_1", CancellationToken.None })!;

        // Assert: verify child query context received TenantId = 8, matching the target search service database tenant
        childQueryContext.Received(1).SetTenantId(8L);
        await targetSearchService.Received(1).SearchAsync(table, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<int?>(), Arg.Any<FilterGroup>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void ResolvePipelineField_FidToken_UsesStableFidOnly()
    {
        var fields = new List<AppField>
        {
            new() { Id = 3, Fid = 15, Name = "FieldA" },
            new() { Id = 27, Fid = 3, Name = "FieldB" }
        };

        var method = typeof(PipelineEngine).GetMethod("ResolvePipelineField", BindingFlags.NonPublic | BindingFlags.Static);
        
        var resolved = (AppField)method!.Invoke(null, new object[] { "fid_3", fields })!;
        resolved.Should().NotBeNull();
        resolved.Fid.Should().Be(3);
        resolved.Id.Should().Be(27);
        resolved.Name.Should().Be("FieldB");
    }

    [Fact]
    public void ResolvePipelineField_FidToken_DoesNotMatchDatabaseId()
    {
        var fields = new List<AppField>
        {
            new() { Id = 3, Fid = 15, Name = "FieldA" },
            new() { Id = 27, Fid = 4, Name = "FieldB" }
        };

        var method = typeof(PipelineEngine).GetMethod("ResolvePipelineField", BindingFlags.NonPublic | BindingFlags.Static);
        
        var act = () => method!.Invoke(null, new object[] { "fid_3", fields });
        var exc = act.Should().Throw<TargetInvocationException>();
        exc.Which.InnerException.Should().BeOfType<PowerBase.Domain.Exceptions.PipelineNonRetryableException>();
    }

    [Fact]
    public void ResolvePipelineField_MissingFid_FailsClosed()
    {
        var fields = new List<AppField>
        {
            new() { Id = 1, Fid = 10, Name = "FieldA" }
        };

        var method = typeof(PipelineEngine).GetMethod("ResolvePipelineField", BindingFlags.NonPublic | BindingFlags.Static);
        
        var act = () => method!.Invoke(null, new object[] { "fid_99", fields });
        var exc = act.Should().Throw<TargetInvocationException>();
        exc.Which.InnerException.Should().BeOfType<PowerBase.Domain.Exceptions.PipelineNonRetryableException>();
    }

    [Fact]
    public async Task SearchRecords_CrossTenant_RecordId_UsesStableFid()
    {
        // Arrange
        var fields = new List<AppField>
        {
            new() { Id = 1, Fid = 3, Name = "S_recordId", TypeCode = "Number", IsSystem = true, PhysicalColumnName = "Id" },
            new() { Id = 2, Fid = 1, Name = "S_dateCreated", TypeCode = "DateTime", IsSystem = true, PhysicalColumnName = "CreatedOn" }
        };

        var table = new AppTable { Id = 10, PublicId = Guid.NewGuid() };
        _tableRepo.GetByPublicIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(table);
        _fieldRepo.ListByTableAsync(10, Arg.Any<CancellationToken>()).Returns(fields);

        var config = new
        {
            tableId = table.PublicId.ToString(),
            filterField = "fid_3",
            filterValue = "14"
        };

        var step = new PipelineStep
        {
            Id = 268,
            Type = "query",
            Subtype = "search-records",
            ConfigJson = JsonSerializer.Serialize(config)
        };

        FilterGroup? capturedFilterTree = null;
        _pipelineRecordSearchService.SearchAsync(table, fields, Arg.Any<int?>(), Arg.Any<FilterGroup>(), Arg.Any<CancellationToken>())
            .Returns(x =>
            {
                capturedFilterTree = x.ArgAt<FilterGroup>(3);
                return Task.FromResult<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(new List<IReadOnlyDictionary<string, object?>>());
            });

        // Act
        var method = typeof(PipelineEngine).GetMethod("ExecuteStepWithServicesAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        await (Task<string>)method!.Invoke(_engine, new object[] {
            step, "{}", new Dictionary<string, object>(), new List<PipelineStep>(), new Dictionary<string, object>(), 1L, new PipelineStepRun(), new List<PipelineEngine.RawStepAuditSnapshot>(), "step_1",
            _recordRepo, _tableRepo, _fieldRepo, _recordWriteService, Substitute.For<IPipelineTriggerInterceptor>(), Substitute.For<ITenantUnitOfWork>(), Substitute.For<IPipelineStepIdempotencyRepository>(), Substitute.For<IFileStorageService>(), _pipelineRecordSearchService, CancellationToken.None
        })!;

        // Assert
        capturedFilterTree.Should().NotBeNull();
        var node = capturedFilterTree.Nodes.Should().ContainSingle().Subject;
        node.Condition.Should().NotBeNull();
        node.Condition!.FieldId.Should().Be(3); // Stable Fid, not AppField.Id == 1
        node.Condition!.Value.Should().Be("14");
    }

    [Theory]
    [InlineData("is", "and", "gte", "lt")]
    [InlineData("is-not", "or", "lt", "gte")]
    public void SearchRecords_RelativeDate_MapsCalendarWindow(string op, string logic, string startOp, string endOp)
    {
        var fields = new List<AppField> { new() { Id = 22, Fid = 1, Name = "CreatedOn", TypeCode = "DATETIME" } };
        var rule = new TriggerFilterGroup { Rules = new List<TriggerFilterRule> { new() { Field = "fid_1", Operator = op, Value = "@relative-date|today|0|Asia/Kolkata" } } };
        var method = typeof(PipelineEngine).GetMethod("MapTriggerFilterGroupToDbFilterGroup", BindingFlags.NonPublic | BindingFlags.Instance);
        var result = (FilterGroup)method!.Invoke(_engine, new object?[] { rule, fields, "{}", "path", new List<PipelineStep>(), null })!;
        SearchFilterNodes.IsOrBlank(result.Nodes.Single()).Should().Be(op == "is-not");
        var window = SearchFilterNodes.WithoutBlank(result.Nodes.Single()).Group!;
        window.Logic.Should().Be(logic);
        window.Nodes[0].Condition!.Operator.Should().Be(startOp);
        window.Nodes[1].Condition!.Operator.Should().Be(endOp);
        window.Nodes[0].Condition!.Value.Should().NotContain("@relative-date");
        var start = DateTime.Parse(window.Nodes[0].Condition!.Value!);
        var end = DateTime.Parse(window.Nodes[1].Condition!.Value!);
        (end - start).TotalHours.Should().Be(24);
    }

    [Theory]
    [InlineData("between", "and", "date_gte", "date_lte", "MM-DD-YYYY", "01-10-2026", "01-20-2026")]
    [InlineData("between", "and", "date_gte", "date_lte", "DD-MM-YYYY", "10-01-2026", "20-01-2026")]
    [InlineData("not-between", "or", "date_lt", "date_gt", "MM-DD-YYYY", "01-10-2026", "01-20-2026")]
    public void SearchRecords_Between_MapsBothEndsInTheAppFormat(string op, string logic, string startOp, string endOp, string format, string start, string end)
    {
        var fields = new List<AppField> { new() { Id = 22, Fid = 8, Name = "DOB", TypeCode = "Date" } };
        var group = new TriggerFilterGroup { Rules = new List<TriggerFilterRule>
        {
            new() { Field = "fid_8", Operator = op, Value = start, ValueEnd = end, FormatString = format }
        } };
        var method = typeof(PipelineEngine).GetMethod("MapTriggerFilterGroupToDbFilterGroup", BindingFlags.NonPublic | BindingFlags.Instance);
        var result = (FilterGroup)method!.Invoke(_engine, new object?[] { group, fields, "{}", "path", new List<PipelineStep>(), null })!;

        var range = result.Nodes.Single().Group!;
        range.Logic.Should().Be(logic);
        var text = System.Text.Json.JsonSerializer.Serialize(range);
        // Both ends are compared as 10 and 20 January 2026, whichever order the app writes dates in.
        text.Should().Contain("2026-01-10").And.Contain("2026-01-20");
        range.Nodes[0].Condition!.Operator.Should().Be(startOp);
        range.Nodes[0].Condition!.Value.Should().Be("2026-01-10");
        range.Nodes[1].Condition!.Operator.Should().Be(endOp);
        range.Nodes[1].Condition!.Value.Should().Be("2026-01-20");
        if (op == "not-between") range.Nodes[2].Condition!.Operator.Should().Be("isEmpty"); // a blank date is not in the range
        else range.Nodes.Should().HaveCount(2);
    }

    [Theory]
    [InlineData("is-after", "DD-MM-YYYY", "31-12-2020", "2020-12-31")]
    [InlineData("is", "MM-DD-YYYY", "12-31-2020", "2020-12-31")]
    [InlineData("is-on-or-before", "YYYY-MM-DD", "2020-12-31", "2020-12-31")]
    public void SearchRecords_DateRule_ReadsATypedDateInTheAppFormat(string op, string format, string value, string expected)
    {
        var fields = new List<AppField> { new() { Id = 22, Fid = 8, Name = "DOB", TypeCode = "Date" } };
        var group = new TriggerFilterGroup { Rules = new List<TriggerFilterRule> { new() { Field = "fid_8", Operator = op, Value = value, FormatString = format } } };
        var method = typeof(PipelineEngine).GetMethod("MapTriggerFilterGroupToDbFilterGroup", BindingFlags.NonPublic | BindingFlags.Instance);
        var result = (FilterGroup)method!.Invoke(_engine, new object?[] { group, fields, "{}", "path", new List<PipelineStep>(), null })!;
        System.Text.Json.JsonSerializer.Serialize(result).Should().Contain(expected);
    }

    [Fact]
    public void SearchRecords_AdvancedFilter_UsesStableFid()
    {
        // Arrange
        var fields = new List<AppField>
        {
            new() { Id = 1, Fid = 3, Name = "S_recordId", TypeCode = "Number", IsSystem = true, PhysicalColumnName = "Id" },
            new() { Id = 2, Fid = 1, Name = "S_dateCreated", TypeCode = "DateTime", IsSystem = true, PhysicalColumnName = "CreatedOn" }
        };

        var triggerFilterGroup = new TriggerFilterGroup
        {
            LogicalOp = "AND",
            Rules = new List<TriggerFilterRule>
            {
                new() { Field = "fid_3", Operator = "greater_than", Value = "14" }
            }
        };

        var method = typeof(PipelineEngine).GetMethod("MapTriggerFilterGroupToDbFilterGroup", BindingFlags.NonPublic | BindingFlags.Instance);
        
        // Act
        var result = (FilterGroup)method!.Invoke(_engine, new object?[] { triggerFilterGroup, fields, "{}", "path", new List<PipelineStep>(), null })!;

        // Assert
        result.Should().NotBeNull();
        var node = result.Nodes.Should().ContainSingle().Subject;
        node.Condition.Should().NotBeNull();
        node.Condition!.FieldId.Should().Be(3); // Stable Fid
        node.Condition!.Operator.Should().Be("gt");
        node.Condition!.Value.Should().Be("14");
    }

    [Fact]
    public async Task CreateRecord_PublishesPersistedDefaultsAndBlankFieldsToTrigger()
    {
        var table = new AppTable { Id = 10, PublicId = Guid.NewGuid() };
        var fields = new List<AppField> {
            new() { Id = 60, Fid = 6, Name = "Default", TypeCode = "text", PhysicalColumnName = "f_6" },
            new() { Id = 70, Fid = 7, Name = "Blank", TypeCode = "text", PhysicalColumnName = "f_7" }
        };
        _tableRepo.GetByPublicIdAsync(table.PublicId, Arg.Any<CancellationToken>()).Returns(table);
        _fieldRepo.ListByTableAsync(10, Arg.Any<CancellationToken>()).Returns(fields);
        var publicId = Guid.NewGuid();
        var uow = Substitute.For<ITenantUnitOfWork>();
        var transaction = Substitute.For<System.Data.IDbTransaction>();
        uow.Transaction.Returns(transaction);
        _recordRepo.CreateAsync(table, fields, Arg.Any<IReadOnlyDictionary<long, object?>>(), transaction, Arg.Any<CancellationToken>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>()).Returns(publicId);
        _recordRepo.GetActiveRecordIdByPublicIdAsync(table, publicId, transaction, Arg.Any<CancellationToken>()).Returns(19L);
        _recordRepo.GetBulkUpsertRowsByIdsAsync(table, fields, Arg.Any<IReadOnlyCollection<long>>(), transaction, Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, object?>> {
                [19] = new Dictionary<string, object?> { ["f_6"] = "Saved default", ["f_7"] = null }
            });
        var interceptor = Substitute.For<IPipelineTriggerInterceptor>();
        var step = new PipelineStep { Type = "action", Subtype = "create-record",
            ConfigJson = JsonSerializer.Serialize(new { tableId = table.PublicId.ToString() }) };
        var method = typeof(PipelineEngine).GetMethod("ExecuteStepWithServicesAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task<string>)method.Invoke(_engine, new object[] {
            step, "{}", new Dictionary<string, object>(), new List<PipelineStep>(), new Dictionary<string, object>(), 1L,
            new PipelineStepRun(), new List<PipelineEngine.RawStepAuditSnapshot>(), "root/create",
            _recordRepo, _tableRepo, _fieldRepo, _recordWriteService, interceptor, uow, _idempotencyRepo,
            Substitute.For<IFileStorageService>(), _pipelineRecordSearchService, CancellationToken.None
        })!;
        await interceptor.Received(1).InterceptAsync(table, fields, publicId,
            Arg.Is<IReadOnlyDictionary<long, object?>>(values => Equals(values[6], "Saved default") && values.ContainsKey(7) && values[7] == null),
            "record-added", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CreateRecord_CrossTenant_TargetField_UsesStableFid()
    {
        // Arrange
        var fields = new List<AppField>
        {
            new() { Id = 3, Fid = 15, Name = "FieldA", TypeCode = "text" },
            new() { Id = 27, Fid = 3, Name = "FieldB", TypeCode = "text" }
        };

        var table = new AppTable { Id = 10, PublicId = Guid.NewGuid() };
        _tableRepo.GetByPublicIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(table);
        _fieldRepo.ListByTableAsync(10, Arg.Any<CancellationToken>()).Returns(fields);

        var config = new
        {
            tableId = table.PublicId.ToString(),
            fieldMappings = new[]
            {
                new { field = "fid_3", value = "MappedValue" }
            }
        };

        var step = new PipelineStep
        {
            Id = 1,
            Type = "action",
            Subtype = "create-record",
            ConfigJson = JsonSerializer.Serialize(config)
        };

        IReadOnlyDictionary<long, object?>? capturedValues = null;
        _recordRepo.CreateAsync(table, fields, Arg.Any<IReadOnlyDictionary<long, object?>>(), Arg.Any<System.Data.IDbTransaction?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>())
            .Returns(x =>
            {
                capturedValues = new Dictionary<long, object?>(x.ArgAt<IReadOnlyDictionary<long, object?>>(2));
                return Task.FromResult(Guid.NewGuid());
            });

        // Act
        var method = typeof(PipelineEngine).GetMethod("ExecuteStepWithServicesAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        await (Task<string>)method!.Invoke(_engine, new object[] {
            step, "{}", new Dictionary<string, object>(), new List<PipelineStep>(), new Dictionary<string, object>(), 1L, new PipelineStepRun(), new List<PipelineEngine.RawStepAuditSnapshot>(), "step_1",
            _recordRepo, _tableRepo, _fieldRepo, _recordWriteService, Substitute.For<IPipelineTriggerInterceptor>(), Substitute.For<ITenantUnitOfWork>(), Substitute.For<IPipelineStepIdempotencyRepository>(), Substitute.For<IFileStorageService>(), _pipelineRecordSearchService, CancellationToken.None
        })!;

        // Assert
        capturedValues.Should().NotBeNull();
        capturedValues!.ContainsKey(3).Should().BeTrue(); // Target Fid = 3 (FieldB)
        capturedValues!.ContainsKey(15).Should().BeFalse(); // Target Fid = 15 (FieldA) should not be mapped
        capturedValues[3].Should().Be("MappedValue");
    }

    [Fact]
    public async Task UpdateRecord_CrossTenant_TargetField_UsesStableFid()
    {
        // Arrange
        var fields = new List<AppField>
        {
            new() { Id = 3, Fid = 15, Name = "FieldA", TypeCode = "text" },
            new() { Id = 27, Fid = 3, Name = "FieldB", TypeCode = "text" }
        };

        var table = new AppTable { Id = 10, PublicId = Guid.NewGuid() };
        _tableRepo.GetByPublicIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(table);
        _fieldRepo.ListByTableAsync(10, Arg.Any<CancellationToken>()).Returns(fields);

        var config = new
        {
            tableId = table.PublicId.ToString(),
            targetRecordId = Guid.NewGuid().ToString(),
            fieldMappings = new[]
            {
                new { field = "fid_3", value = "UpdatedValue" }
            }
        };

        var step = new PipelineStep
        {
            Id = 1,
            Type = "action",
            Subtype = "update-record",
            ConfigJson = JsonSerializer.Serialize(config)
        };

        IReadOnlyDictionary<long, object?>? capturedValues = null;
        _recordWriteService.ApplyAsync(table, fields, Arg.Any<Guid>(), Arg.Any<IReadOnlyDictionary<long, object?>>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<System.Data.IDbTransaction?>(), Arg.Any<bool>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>())
            .Returns(x =>
            {
                capturedValues = new Dictionary<long, object?>(x.ArgAt<IReadOnlyDictionary<long, object?>>(3));
                return Task.FromResult<IReadOnlyDictionary<long, object?>>(new Dictionary<long, object?>());
            });

        // Act
        var method = typeof(PipelineEngine).GetMethod("ExecuteStepWithServicesAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        await (Task<string>)method!.Invoke(_engine, new object[] {
            step, "{}", new Dictionary<string, object>(), new List<PipelineStep>(), new Dictionary<string, object>(), 1L, new PipelineStepRun(), new List<PipelineEngine.RawStepAuditSnapshot>(), "step_1",
            _recordRepo, _tableRepo, _fieldRepo, _recordWriteService, Substitute.For<IPipelineTriggerInterceptor>(), Substitute.For<ITenantUnitOfWork>(), Substitute.For<IPipelineStepIdempotencyRepository>(), Substitute.For<IFileStorageService>(), _pipelineRecordSearchService, CancellationToken.None
        })!;

        // Assert
        capturedValues.Should().NotBeNull();
        capturedValues!.ContainsKey(3).Should().BeTrue(); // Target Fid = 3 (FieldB)
        capturedValues!.ContainsKey(15).Should().BeFalse(); // Target Fid = 15 (FieldA) should not be updated
        capturedValues[3].Should().Be("UpdatedValue");
    }

    [Fact]
    public async Task CommitUpsert_MergeField_UsesStableFid()
    {
        // Arrange
        var fields = new List<AppField>
        {
            new() { Id = 3, Fid = 15, Name = "FieldA", TypeCode = "text" },
            new() { Id = 27, Fid = 3, Name = "FieldB", TypeCode = "text" }
        };

        var table = new AppTable { Id = 10, PublicId = Guid.NewGuid() };
        _tableRepo.GetByPublicIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(table);
        _fieldRepo.ListByTableAsync(10, Arg.Any<CancellationToken>()).Returns(fields);

        var step = new PipelineStep
        {
            Id = 1,
            Type = "action",
            Subtype = "commit-upsert",
            ConfigJson = JsonSerializer.Serialize(new { parentUpsertStepRefId = "parent_ref" })
        };

        var parentSession = new PipelineEngine.BulkUpsertSession
        {
            TableLabel = table.PublicId.ToString(),
            MergeKeyFid = "fid_3",
            Rows = new List<Dictionary<long, object?>>
            {
                new() { { 3, "MergeKeyValue" } } // Fid = 3 has value
            }
        };

        _recordRepo.GetBulkUpsertRowsByColumnValuesAsync(table, fields, Arg.Any<string>(), Arg.Any<IReadOnlyCollection<object>>(), Arg.Any<System.Data.IDbTransaction>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<object, IReadOnlyDictionary<string, object?>>());

        var contextDict = new Dictionary<string, object>();
        var sessions = new Dictionary<string, PipelineEngine.BulkUpsertSession>
        {
            { "parent_ref", parentSession }
        };
        contextDict["_bulkUpsertSessions"] = sessions;

        // Act
        var method = typeof(PipelineEngine).GetMethod("ExecuteStepWithServicesAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        await (Task<string>)method!.Invoke(_engine, new object[] {
            step, "{}", contextDict, new List<PipelineStep>(), new Dictionary<string, object>(), 1L, new PipelineStepRun(), new List<PipelineEngine.RawStepAuditSnapshot>(), "step_1",
            _recordRepo, _tableRepo, _fieldRepo, _recordWriteService, Substitute.For<IPipelineTriggerInterceptor>(), Substitute.For<ITenantUnitOfWork>(), Substitute.For<IPipelineStepIdempotencyRepository>(), Substitute.For<IFileStorageService>(), _pipelineRecordSearchService, CancellationToken.None
        })!;

        // Assert
        await _recordRepo.Received(1).GetBulkUpsertRowsByColumnValuesAsync(
            table,
            fields,
            "f_3", // Physical column for stable Fid = 3 (whereas Id = 3 has Fid = 15 -> f_15)
            Arg.Is<IReadOnlyCollection<object>>(c => c.Contains("MergeKeyValue")),
            Arg.Any<System.Data.IDbTransaction>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Condition_ProductionIdentity_IfElseSubtype_DispatchesAndEvaluates()
    {
        // Arrange
        var step = new PipelineStep
        {
            Id = 100,
            Type = "condition",
            Subtype = "if-else",
            ConfigJson = JsonSerializer.Serialize(new
            {
                leftOperand = "10",
                @operator = "equals",
                rightOperand = "10"
            })
        };

        var method = typeof(PipelineEngine).GetMethod("ExecuteStepWithServicesAsync", BindingFlags.NonPublic | BindingFlags.Instance);

        // Act
        var resultJson = await (Task<string>)method!.Invoke(_engine, new object[] {
            step, "{}", new Dictionary<string, object>(), new List<PipelineStep> { step }, new Dictionary<string, object>(), 1L, new PipelineStepRun(), new List<PipelineEngine.RawStepAuditSnapshot>(), "step_1",
            _recordRepo, _tableRepo, _fieldRepo, _recordWriteService, Substitute.For<IPipelineTriggerInterceptor>(), Substitute.For<ITenantUnitOfWork>(), Substitute.For<IPipelineStepIdempotencyRepository>(), Substitute.For<IFileStorageService>(), _pipelineRecordSearchService, CancellationToken.None
        })!;

        // Assert
        resultJson.Should().Contain("\"Matched\":true");
        resultJson.Should().Contain("\"EvaluatedBranch\":\"children\"");
    }

    [Fact]
    public async Task Condition_ActionIfElse_DoesNotDispatchAsCondition()
    {
        // Arrange
        var step = new PipelineStep
        {
            Id = 101,
            Type = "action",
            Subtype = "if-else",
            ConfigJson = "{}"
        };

        var method = typeof(PipelineEngine).GetMethod("ExecuteStepWithServicesAsync", BindingFlags.NonPublic | BindingFlags.Instance);

        // Act
        Func<Task> act = async () =>
        {
            var task = (Task<string>)method!.Invoke(_engine, new object[] {
                step, "{}", new Dictionary<string, object>(), new List<PipelineStep> { step }, new Dictionary<string, object>(), 1L, new PipelineStepRun(), new List<PipelineEngine.RawStepAuditSnapshot>(), "step_1",
                _recordRepo, _tableRepo, _fieldRepo, _recordWriteService, Substitute.For<IPipelineTriggerInterceptor>(), Substitute.For<ITenantUnitOfWork>(), Substitute.For<IPipelineStepIdempotencyRepository>(), Substitute.For<IFileStorageService>(), _pipelineRecordSearchService, CancellationToken.None
            })!;
            await task;
        };

        // Assert
        await act.Should().ThrowAsync<NotSupportedException>().WithMessage("*not supported by the execution engine*");
    }

    [Fact]
    public async Task Condition_InsideLoop_TypedOperands_ResolvesMetadataFromCollectionSource()
    {
        // Arrange: Search step -> Loop step -> Condition step inside Loop
        var tableGuid = Guid.NewGuid();
        var searchStep = new PipelineStep
        {
            Id = 1,
            RefId = "ref_search",
            Type = "query",
            Subtype = "search-records",
            ConfigJson = JsonSerializer.Serialize(new { tableId = tableGuid.ToString() })
        };

        var loopStep = new PipelineStep
        {
            Id = 2,
            RefId = "ref_loop",
            Type = "loop",
            Subtype = "for-each",
            ConfigJson = JsonSerializer.Serialize(new { loopOverStepId = "ref_search" })
        };

        var conditionStep = new PipelineStep
        {
            Id = 3,
            RefId = "ref_condition",
            Type = "condition",
            Subtype = "if-else",
            ConfigJson = JsonSerializer.Serialize(new
            {
                leftOperand = "{{steps.ref_loop.item.fid_5}}",
                @operator = "greater-than",
                rightOperand = "2"
            })
        };

        var allSteps = new List<PipelineStep> { searchStep, loopStep, conditionStep };

        var table = new AppTable { Id = 10, PublicId = tableGuid, Name = "TestTable" };
        var fields = new List<AppField>
        {
            new() { Id = 50, Fid = 5, Name = "Amount", TypeCode = "NUMERIC" }
        };

        _tableRepo.GetByPublicIdAsync(tableGuid, Arg.Any<CancellationToken>()).Returns(table);
        _fieldRepo.ListByTableAsync(10, Arg.Any<CancellationToken>()).Returns(fields);

        // Payload has loop item with fid_5 = "10"
        // Under string comparison, "10" < "2", but under NUMERIC category 10 > 2 (Matched = true)
        var payloadJson = JsonSerializer.Serialize(new
        {
            steps = new Dictionary<string, object>
            {
                { "ref_loop", new Dictionary<string, object> { { "item", new Dictionary<string, object> { { "fid_5", "10" } } } } }
            }
        });

        var method = typeof(PipelineEngine).GetMethod("ExecuteStepWithServicesAsync", BindingFlags.NonPublic | BindingFlags.Instance);

        // Act
        var resultJson = await (Task<string>)method!.Invoke(_engine, new object[] {
            conditionStep, payloadJson, new Dictionary<string, object>(), allSteps, new Dictionary<string, object>(), 1L, new PipelineStepRun(), new List<PipelineEngine.RawStepAuditSnapshot>(), "step_root/ref_loop/loop_index_0",
            _recordRepo, _tableRepo, _fieldRepo, _recordWriteService, Substitute.For<IPipelineTriggerInterceptor>(), Substitute.For<ITenantUnitOfWork>(), Substitute.For<IPipelineStepIdempotencyRepository>(), Substitute.For<IFileStorageService>(), _pipelineRecordSearchService, CancellationToken.None
        })!;

        // Assert: 10 > 2 under NUMERIC category evaluates to Matched = true
        resultJson.Should().Contain("\"Matched\":true");
    }

    [Fact]
    public async Task Condition_InsideLoop_ReferenceToTheLoopedStep_ReadsTheCurrentItem()
    {
        // The editor (and the QBL import) writes a field of the looped step inside the loop as {{steps.<looped step>.fid_N}};
        // the engine reads it from the current item ({{steps.<loop>.item.fid_N}}).
        var tableGuid = Guid.NewGuid();
        var searchStep = new PipelineStep
        {
            Id = 1,
            RefId = "ref_search",
            Type = "query",
            Subtype = "search-records",
            ConfigJson = JsonSerializer.Serialize(new { tableId = tableGuid.ToString() })
        };

        var loopStep = new PipelineStep
        {
            Id = 2,
            RefId = "ref_loop",
            Type = "loop",
            Subtype = "for-each",
            ConfigJson = JsonSerializer.Serialize(new { loopOverStepId = "ref_search" })
        };

        var conditionStep = new PipelineStep
        {
            Id = 3,
            RefId = "ref_condition",
            Type = "condition",
            Subtype = "if-else",
            ConfigJson = JsonSerializer.Serialize(new
            {
                leftOperand = "{{steps.ref_search.fid_5}}",
                @operator = "greater-than",
                rightOperand = "2"
            })
        };

        var allSteps = new List<PipelineStep> { searchStep, loopStep, conditionStep };

        var table = new AppTable { Id = 10, PublicId = tableGuid, Name = "TestTable" };
        var fields = new List<AppField>
        {
            new() { Id = 50, Fid = 5, Name = "Amount", TypeCode = "NUMERIC" }
        };

        _tableRepo.GetByPublicIdAsync(tableGuid, Arg.Any<CancellationToken>()).Returns(table);
        _fieldRepo.ListByTableAsync(10, Arg.Any<CancellationToken>()).Returns(fields);

        // Payload has loop item with fid_5 = "10"
        // Under string comparison, "10" < "2", but under NUMERIC category 10 > 2 (Matched = true)
        var payloadJson = JsonSerializer.Serialize(new
        {
            steps = new Dictionary<string, object>
            {
                { "ref_loop", new Dictionary<string, object> { { "item", new Dictionary<string, object> { { "fid_5", "10" } } } } }
            }
        });

        var method = typeof(PipelineEngine).GetMethod("ExecuteStepWithServicesAsync", BindingFlags.NonPublic | BindingFlags.Instance);

        // Act
        var resultJson = await (Task<string>)method!.Invoke(_engine, new object[] {
            conditionStep, payloadJson, new Dictionary<string, object>(), allSteps, new Dictionary<string, object>(), 1L, new PipelineStepRun(), new List<PipelineEngine.RawStepAuditSnapshot>(), "step_root/ref_loop/loop_index_0",
            _recordRepo, _tableRepo, _fieldRepo, _recordWriteService, Substitute.For<IPipelineTriggerInterceptor>(), Substitute.For<ITenantUnitOfWork>(), Substitute.For<IPipelineStepIdempotencyRepository>(), Substitute.For<IFileStorageService>(), _pipelineRecordSearchService, CancellationToken.None
        })!;

        // Assert: 10 > 2 under NUMERIC category evaluates to Matched = true
        resultJson.Should().Contain("\"Matched\":true");
    }

    [Fact]
    public async Task Condition_UnresolvableToken_FailsClosedWithoutTextFallback()
    {
        // Arrange
        var conditionStep = new PipelineStep
        {
            Id = 3,
            RefId = "ref_condition",
            Type = "condition",
            Subtype = "if-else",
            ConfigJson = JsonSerializer.Serialize(new
            {
                leftOperand = "{{steps.ref_nonexistent.fid_1}}",
                @operator = "equals",
                rightOperand = "test"
            })
        };

        var method = typeof(PipelineEngine).GetMethod("ExecuteStepWithServicesAsync", BindingFlags.NonPublic | BindingFlags.Instance);

        // Act
        Func<Task> act = async () =>
        {
            var task = (Task<string>)method!.Invoke(_engine, new object[] {
                conditionStep, "{}", new Dictionary<string, object>(), new List<PipelineStep> { conditionStep }, new Dictionary<string, object>(), 1L, new PipelineStepRun(), new List<PipelineEngine.RawStepAuditSnapshot>(), "step_1",
                _recordRepo, _tableRepo, _fieldRepo, _recordWriteService, Substitute.For<IPipelineTriggerInterceptor>(), Substitute.For<ITenantUnitOfWork>(), Substitute.For<IPipelineStepIdempotencyRepository>(), Substitute.For<IFileStorageService>(), _pipelineRecordSearchService, CancellationToken.None
            })!;
            await task;
        };

        // Assert: Unresolvable token throws PipelineStepException (fails closed), does NOT fall back to TEXT
        await act.Should().ThrowAsync<PowerBase.Domain.Exceptions.PipelineStepException>().WithMessage("*Failed to resolve dynamic token*");
    }

    [Fact]
    public void EvaluateTokens_LoopTokenRewrite_ShouldProduceCanonicalStepsPrefix()
    {
        var allSteps = new List<PipelineStep>
        {
            new() { Id = 100, RefId = "ref_search", Type = "query", Subtype = "search-records" },
            new() { Id = 200, RefId = "ref_loop", Type = "loop", Subtype = "for-each", ConfigJson = JsonSerializer.Serialize(new { loopOverStepId = "ref_search" }) }
        };

        var payload = JsonSerializer.Serialize(new
        {
            steps = new
            {
                ref_loop = new
                {
                    item = new { fid_7 = 4 }
                }
            }
        });

        var method = typeof(PipelineEngine).GetMethod("EvaluateTokens", BindingFlags.NonPublic | BindingFlags.Instance);

        // Test input without steps. prefix
        var val1 = (string)method!.Invoke(_engine, new object?[] { "{{ref_search.fid_7}}", payload, "main/ref_search/ref_loop/loop_index_0", allSteps })!;
        val1.Should().Be("4");

        // Test input WITH steps. prefix
        var val2 = (string)method!.Invoke(_engine, new object?[] { "{{steps.ref_search.fid_7}}", payload, "main/ref_search/ref_loop/loop_index_0", allSteps })!;
        val2.Should().Be("4");
    }

    [Fact]
    public void EvaluateTokens_QuickbaseMetadata_ReadsTriggerSearchAndLoopMetadata()
    {
        var allSteps = new List<PipelineStep>
        {
            new() { Id = 1, RefId = "ref_aa", Type = "trigger", Subtype = "new-event" },
            new() { Id = 100, RefId = "ref_search", Type = "query", Subtype = "search-records" },
            new() { Id = 200, RefId = "ref_loop", Type = "loop", Subtype = "for-each", ConfigJson = JsonSerializer.Serialize(new { loopOverStepId = "ref_search" }) }
        };
        var payload = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["steps"] = new Dictionary<string, object>
            {
                ["ref_aa"] = new Dictionary<string, object?>
                {
                    ["fid_6"] = "Ronak",
                    ["_metadata"] = new Dictionary<string, object?>
                    {
                        ["context"] = new Dictionary<string, object?> { ["app_name"] = "HCBS QA", ["realm_host"] = "localhost" },
                        ["record"] = new Dictionary<string, object?> { ["action"] = PipelineEngine.QuickbaseRecordAction("Added"),
                            // powerflowextraRd: the record before the change (Quickbase Record → Previous record).
                            ["previous"] = new Dictionary<string, object?> { ["fid_6"] = "Ronak Old", ["fid_7"] = null } },
                        ["struct"] = new Dictionary<string, object?> { ["fid_7"] = new Dictionary<string, object?> { ["qb_field_id"] = 7, ["qb_field_type"] = "EMAIL" } }
                    }
                },
                ["ref_search"] = new Dictionary<string, object?> { ["count"] = 3, ["_metadata"] = PipelineEngine.SearchMetadata(3) },
                ["ref_loop"] = new Dictionary<string, object?> { ["index"] = 2, ["item"] = new Dictionary<string, object?> { ["fid_7"] = "x" } }
            }
        });
        var method = typeof(PipelineEngine).GetMethod("EvaluateTokens", BindingFlags.NonPublic | BindingFlags.Instance)!;
        string Eval(string input, string? path = null) => (string)method.Invoke(_engine, new object?[] { input, payload, path, allSteps })!;

        Eval("{{steps.ref_aa._metadata.context.app_name}}").Should().Be("HCBS QA");
        Eval("{{steps.ref_aa._metadata.record.action}}").Should().Be("Add");
        Eval("{{steps.ref_aa.fid_6}} was {{steps.ref_aa._metadata.record.previous.fid_6}}").Should().Be("Ronak was Ronak Old");
        // powerflowextraRd: a field with no previous value (an added record) reads as empty, not as a failed step.
        Eval("[{{steps.ref_aa._metadata.record.previous.fid_7}}]").Should().Be("[]");
        Eval("{{steps.ref_aa._metadata.struct.fid_7.qb_field_id}}|{{steps.ref_aa._metadata.struct.fid_7.qb_field_type}}").Should().Be("7|EMAIL");
        Eval("{{steps.ref_search._metadata.batch.size}}").Should().Be("3");
        Eval("{{steps.ref_search._metadata.loop.index}}|{{steps.ref_search._metadata.batch.size}}", "main/ref_search/ref_loop/loop_index_2").Should().Be("2|3");
        PipelineEngine.QuickbaseRecordAction("Modified").Should().Be("Replace");
        PipelineEngine.QuickbaseRecordAction("Deleted").Should().Be("Delete");
    }

    [Fact]
    public void BulkTriggerMetadata_HasTheRecordTriggerContext_AnEmptyRecord_AndTheBatchSize()
    {
        // Quickbase's bulk trigger Metadata (live run, Test app, 2026-12-10): context as a record trigger's, record action empty, batch.size = n.
        var recordTrigger = new Dictionary<string, object?>
        {
            ["context"] = new Dictionary<string, object?> { ["app_name"] = "Test", ["table_name"] = "PB Parity All Types" },
            ["record"] = new Dictionary<string, object?> { ["action"] = "Add", ["previous"] = new Dictionary<string, object?>() },
            ["struct"] = new Dictionary<string, object?> { ["fid_6"] = new Dictionary<string, object?> { ["qb_field_id"] = 6 } }
        };

        var bulk = PipelineEngine.BulkTriggerMetadata(recordTrigger, 2);

        bulk["context"].Should().BeSameAs(recordTrigger["context"]);
        bulk["struct"].Should().BeSameAs(recordTrigger["struct"]);
        var record = (Dictionary<string, object?>)bulk["record"]!;
        record["action"].Should().BeNull();
        ((Dictionary<string, object?>)record["previous"]!).Should().ContainKey("fid_6").WhoseValue.Should().BeNull();
        ((Dictionary<string, object?>)bulk["batch"]!)["size"].Should().Be(2);
        // The record trigger's own Metadata is left as it was.
        recordTrigger["record"].Should().NotBeNull();
        recordTrigger.ContainsKey("batch").Should().BeFalse();
    }

    [Fact]
    public void EvaluateTokens_LegacyMakeRequestFieldPath_UsesActualResponseProperty()
    {
        var request = new PipelineStep { RefId = "ref_request", Type = "action", Subtype = "make-request" };
        var payload = JsonSerializer.Serialize(new { steps = new { ref_request = new { address = new { city = "Surat" } } } });
        var method = typeof(PipelineEngine).GetMethod("EvaluateTokens", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var result = (string)method.Invoke(_engine, new object?[] {
            "{{steps.ref_request.fid_address.city}}", payload, null, new List<PipelineStep> { request }
        })!;
        result.Should().Be("Surat");
        var canonical = (string)method.Invoke(_engine, new object?[] {
            "{{steps.ref_request.address.city}}", payload, null, new List<PipelineStep> { request }
        })!;
        canonical.Should().Be("Surat");
    }

    [Theory]
    [InlineData("[1,2]", 2)]
    [InlineData("{\"data\":[{\"id\":1},{\"id\":2}]}", 2)]
    [InlineData("{\"items\":[1,2,3]}", 3)]
    [InlineData("{\"customRows\":[1]}", 1)]
    public void Loop_CanIterateMakeRequestArrayResponses(string responseJson, int expectedCount)
    {
        using var response = JsonDocument.Parse(responseJson);
        var method = typeof(PipelineEngine).GetMethod("GetLoopCollection", BindingFlags.NonPublic | BindingFlags.Instance)!;

        var items = Assert.IsAssignableFrom<IEnumerable<object>>(method.Invoke(_engine, new object?[] { response.RootElement.Clone() }));

        items.Should().HaveCount(expectedCount);
    }

    [Theory]
    [InlineData("number", "42.5")]
    [InlineData("numericText", "42.5")]
    public void EvaluateTokens_MakeRequestNumericOutput_CanBeWrittenToNumber(string property, string expected)
    {
        var request = new PipelineStep { RefId = "ref_request", Type = "action", Subtype = "make-request" };
        var payload = "{\"steps\":{\"ref_request\":{\"number\":42.5,\"numericText\":\"42.5\"}}}";
        var evaluate = typeof(PipelineEngine).GetMethod("EvaluateTokens", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var resolved = (string)evaluate.Invoke(_engine, new object?[] {
            "{{steps.ref_request." + property + "}}", payload, null, new List<PipelineStep> { request }
        })!;
        resolved.Should().Be(expected);
        InvokeParseValueType(resolved, "Number").Should().Be(42.5m);
    }

    [Theory]
    [InlineData("create-record")]
    [InlineData("update-record")]
    public async Task RecordAction_UsesNumericMakeRequestValueAndOmitsBlankMapping(string subtype)
    {
        var table = new AppTable { Id = 10, PublicId = Guid.NewGuid() };
        var fields = new List<AppField> {
            new() { Id = 11, Fid = 6, Name = "c_number", Label = "Number", TypeCode = "Number" },
            new() { Id = 12, Fid = 7, Name = "c_optional", Label = "Optional", TypeCode = "Text" }
        };
        _tableRepo.GetByPublicIdAsync(table.PublicId, Arg.Any<CancellationToken>()).Returns(table);
        _fieldRepo.ListByTableAsync(table.Id, Arg.Any<CancellationToken>()).Returns(fields);
        var recordId = Guid.NewGuid();
        var step = new PipelineStep { Id = 1, PublicId = Guid.NewGuid(), Type = "action", Subtype = subtype,
            ConfigJson = JsonSerializer.Serialize(new { tableId = table.PublicId, targetRecordId = recordId,
                fieldMappings = new[] { new { field = "fid_6", value = "{{steps.ref_request.number}}" },
                    new { field = "fid_7", value = "{{steps.ref_request.optional}}" } } }) };
        var request = new PipelineStep { RefId = "ref_request", Type = "action", Subtype = "make-request" };
        var payload = "{\"steps\":{\"ref_request\":{\"number\":42.5,\"optional\":\"\"}}}";
        IReadOnlyDictionary<long, object?>? written = null;
        _recordRepo.CreateAsync(table, fields, Arg.Any<IReadOnlyDictionary<long, object?>>(), Arg.Any<System.Data.IDbTransaction?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>())
            .Returns(call => { written = call.ArgAt<IReadOnlyDictionary<long, object?>>(2); return Task.FromResult(recordId); });
        _recordWriteService.ApplyAsync(table, fields, recordId, Arg.Any<IReadOnlyDictionary<long, object?>>(),
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<System.Data.IDbTransaction?>(),
                Arg.Any<bool>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>())
            .Returns(call => { written = call.ArgAt<IReadOnlyDictionary<long, object?>>(3);
                return Task.FromResult<IReadOnlyDictionary<long, object?>>(new Dictionary<long, object?>()); });
        var method = typeof(PipelineEngine).GetMethod("ExecuteStepWithServicesAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task<string>)method.Invoke(_engine, new object[] {
            step, payload, new Dictionary<string, object>(), new List<PipelineStep> { request, step }, new Dictionary<string, object>(),
            1L, new PipelineStepRun(), new List<PipelineEngine.RawStepAuditSnapshot>(), "root/ref_action",
            _recordRepo, _tableRepo, _fieldRepo, _recordWriteService, Substitute.For<IPipelineTriggerInterceptor>(),
            Substitute.For<ITenantUnitOfWork>(), Substitute.For<IPipelineStepIdempotencyRepository>(),
            Substitute.For<IFileStorageService>(), _pipelineRecordSearchService, CancellationToken.None
        })!;
        written.Should().NotBeNull();
        written![6].Should().Be(42.5m);
        written.Should().NotContainKey(7);
    }

    [Fact]
    public void RecordAction_InvalidNumericMapping_IdentifiesSourceWithoutLeakingValue()
    {
        var field = new AppField { Fid = 6, Name = "c_number", Label = "Number", TypeCode = "Number" };
        var method = typeof(PipelineEngine).GetMethod("ParseRecordMappingValue", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var error = Assert.Throws<TargetInvocationException>(() => method.Invoke(_engine,
            new object?[] { "private-invalid-text", field, "{{steps.ref_request.number}}" }));
        var format = Assert.IsType<PipelineMappingException>(error.InnerException);
        // Worded as Quickbase does, by the field's name in snake case, without the mapped value.
        format.Message.Should().Be("Validation error: in field **number**: not a valid number");
        format.Message.Should().NotContain("c_number").And.NotContain("private-invalid-text");
        PipelineEngine.IsCatchablePipelineStepError(format).Should().BeTrue();
    }

    [Fact]
    public void RecordAction_DateMapping_UsesTheSuppliedAppDateFormat()
    {
        var field = new AppField { Fid = 6, Name = "event_date", Label = "Event date", TypeCode = "DATE" };
        var method = typeof(PipelineEngine).GetMethod("ParseRecordMappingValueWithFormat", BindingFlags.NonPublic | BindingFlags.Instance)!;

        var parsed = method.Invoke(_engine, new object?[] { "05-04-2026", field, "05-04-2026", "DD-MM-YYYY" });

        parsed.Should().Be(new DateTime(2026, 4, 5));
    }

    [Fact]
    public void RecordAction_DateTimeMapping_AcceptsCanonicalPickerValue()
    {
        var field = new AppField { Fid = 6, Name = "starts_at", Label = "Starts at", TypeCode = "DATE_TIME" };
        var method = typeof(PipelineEngine).GetMethod("ParseRecordMappingValueWithFormat", BindingFlags.NonPublic | BindingFlags.Instance)!;

        var parsed = method.Invoke(_engine, new object?[] { "2026-04-05T15:45:12", field, "2026-04-05T15:45:12", "DD-MM-YYYY" });

        parsed.Should().Be(new DateTime(2026, 4, 5, 15, 45, 12));
    }

    [Fact]
    public void RecordAction_PhoneFormattedValue_MustNotBeCoercedToNumber()
    {
        var field = new AppField { Fid = 6, Name = "c_number", Label = "Number", TypeCode = "Number" };
        var method = typeof(PipelineEngine).GetMethod("ParseRecordMappingValue", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var error = Assert.Throws<TargetInvocationException>(() => method.Invoke(_engine,
            new object?[] { "1-770-736", field, "{{steps.ref_request.phone}}" }));
        var format = Assert.IsType<PipelineMappingException>(error.InnerException);
        format.Message.Should().Be("Validation error: in field **number**: not a valid number");
    }

    [Fact]
    public void EvaluateTokens_LegacyMakeRequestPrefix_DoesNotChangeRecordFieldReferences()
    {
        var record = new PipelineStep { RefId = "ref_record", Type = "query", Subtype = "search-records" };
        var payload = JsonSerializer.Serialize(new { steps = new { ref_record = new { address = new { city = "Surat" } } } });
        var method = typeof(PipelineEngine).GetMethod("EvaluateTokens", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Action act = () => method.Invoke(_engine, new object?[] {
            "{{steps.ref_record.fid_address.city}}", payload, null, new List<PipelineStep> { record }
        });
        act.Should().Throw<TargetInvocationException>()
            .WithInnerException<PowerBase.Domain.Exceptions.PipelineStepException>();
    }

    [Fact]
    public async Task ResolveRuleTypeCategoryAsync_DynamicTokensWithOrWithoutStepsPrefix_ShouldResolveNumber()
    {
        var searchStep = new PipelineStep
        {
            Id = 100,
            RefId = "ref_search",
            Type = "query",
            Subtype = "search-records",
            ConfigJson = JsonSerializer.Serialize(new { tableId = Guid.NewGuid().ToString() })
        };

        var table = new AppTable { Id = 10 };
        var field = new AppField { Id = 1, Fid = 7, Name = "price", TypeCode = "numeric" };

        _tableRepo.GetByPublicIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(table);
        _fieldRepo.ListByTableAsync(10, Arg.Any<CancellationToken>()).Returns(new List<AppField> { field });

        var method = typeof(PipelineEngine).GetMethod("ResolveRuleTypeCategoryAsync", BindingFlags.NonPublic | BindingFlags.Instance);

        // Test token without steps. prefix
        var cat1Task = (Task<string>)method!.Invoke(_engine, new object?[] { "{{ref_search.fid_7}}", "{}", new List<PipelineStep> { searchStep }, _fieldRepo, _tableRepo, CancellationToken.None })!;
        var cat1 = await cat1Task;
        cat1.Should().Be("NUMBER");

        // Test token with steps. prefix
        var cat2Task = (Task<string>)method!.Invoke(_engine, new object?[] { "{{steps.ref_search.fid_7}}", "{}", new List<PipelineStep> { searchStep }, _fieldRepo, _tableRepo, CancellationToken.None })!;
        var cat2 = await cat2Task;
        cat2.Should().Be("NUMBER");
    }

    [Fact]
    public void EvaluateTokens_UnresolvedDynamicToken_ShouldThrowPipelineStepException()
    {
        var payload = JsonSerializer.Serialize(new { steps = new { ref_1 = new { fid_1 = 10 } } });
        var method = typeof(PipelineEngine).GetMethod("EvaluateTokens", BindingFlags.NonPublic | BindingFlags.Instance);

        Action act = () => method!.Invoke(_engine, new object?[] { "{{steps.ref_missing.fid_999}}", payload, null, null });
        act.Should().Throw<TargetInvocationException>()
           .WithInnerException<PowerBase.Domain.Exceptions.PipelineStepException>()
           .WithMessage("*Failed to resolve dynamic token*");
    }

    [Fact]
    public void EvaluateTokens_StaticText_ShouldRemainValid()
    {
        var payload = JsonSerializer.Serialize(new { steps = new { ref_1 = new { fid_1 = 10 } } });
        var method = typeof(PipelineEngine).GetMethod("EvaluateTokens", BindingFlags.NonPublic | BindingFlags.Instance);

        var res = (string)method!.Invoke(_engine, new object?[] { "Ronak", payload, null, null })!;
        res.Should().Be("Ronak");
    }

    [Fact]
    public void EvaluateConditionOperator_NumericSemanticsRegression_ShouldPass()
    {
        InvokeEvaluateConditionOperator("1", ">", "3").Should().BeFalse();
        InvokeEvaluateConditionOperator("2", ">", "3").Should().BeFalse();
        InvokeEvaluateConditionOperator("3", ">", "3").Should().BeFalse();
        InvokeEvaluateConditionOperator("4", ">", "3").Should().BeTrue();
        InvokeEvaluateConditionOperator("5", ">", "3").Should().BeTrue();
        InvokeEvaluateConditionOperator("6", ">", "3").Should().BeTrue();
        InvokeEvaluateConditionOperator("10", ">", "3").Should().BeTrue();
        InvokeEvaluateConditionOperator("20", ">", "100").Should().BeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_CanonicalFidContract_SearchRecords_Loop_Condition_ExecutesCorrectly()
    {
        // Tests the full canonical FID contract:
        // 1. Record ID# (Fid 3, physical column "Id") -> output fid_3
        // 2. User Number field Age (Fid 15, physical column "f_15") -> output fid_15
        // 3. User Decimal field Amount (Fid 6, physical column "f_6") -> output fid_6
        // 4. Loop iterates over Search Records
        // 5. Condition compares {{steps.ref_search.fid_3}} == "5", {{steps.ref_search.fid_15}} == "25", {{steps.ref_search.fid_6}} == "100.5"
        // 6. Action executes EXACTLY ONCE for Record ID 5

        var task = new PipelineExecutionTask { PipelineId = 200, TenantId = 1, TriggerEvent = "RecordAdded", TriggerPayloadJson = "{}" };
        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>()).Returns((Guid.NewGuid(), 1L));
        _pipelineRepo.GetByIdAsync(200, Arg.Any<CancellationToken>()).Returns(new Pipeline { Id = 200, IsActive = true, IsDeleted = false });

        var searchTableId = Guid.NewGuid();
        var targetTableId = Guid.NewGuid();

        var steps = new List<PipelineStep>
        {
            new() { Id = 1, Type = "trigger", Subtype = "new-event", RefId = "trg_1" },
            new()
            {
                Id = 2,
                RefId = "ref_search",
                Label = "Search Records",
                Type = "query",
                Subtype = "search-records",
                ConfigJson = JsonSerializer.Serialize(new { TableId = searchTableId.ToString() })
            },
            new()
            {
                Id = 3,
                RefId = "ref_loop",
                Label = "Loop Over Records",
                Type = "loop",
                Subtype = "for-each",
                ConfigJson = JsonSerializer.Serialize(new { LoopOverStepId = "ref_search" })
            },
            new()
            {
                Id = 4,
                ParentStepId = 3,
                ParentBranch = "children",
                RefId = "ref_cond",
                Label = "Check if Record ID is 5 and Age is 25 and Amount is 100.5",
                Type = "control",
                Subtype = "condition",
                ConfigJson = JsonSerializer.Serialize(new {
                    RuleGroups = new[] {
                        new {
                            LogicalOp = "AND",
                            Rules = new[] {
                                new { Left = "{{steps.ref_search.fid_3}}", Op = "equals", Right = "5" },
                                new { Left = "{{steps.ref_search.fid_15}}", Op = "equals", Right = "25" },
                                new { Left = "{{steps.ref_search.fid_6}}", Op = "equals", Right = "100.5" }
                            }
                        }
                    }
                })
            },
            new()
            {
                Id = 5,
                ParentStepId = 4,
                ParentBranch = "children",
                RefId = "ref_act_true",
                Label = "Create Record Under True Branch",
                Type = "action",
                Subtype = "create-record",
                ConfigJson = JsonSerializer.Serialize(new { TableId = targetTableId.ToString(), FieldMappings = new List<object>() })
            }
        };

        _pipelineRepo.GetStepsByPipelineIdAsync(200, Arg.Any<CancellationToken>()).Returns(steps);

        var searchTable = new AppTable { Id = 10, PublicId = searchTableId, Name = "SourceTable" };
        var targetTable = new AppTable { Id = 20, PublicId = targetTableId, Name = "TargetTable" };
        _tableRepo.GetByPublicIdAsync(searchTableId, Arg.Any<CancellationToken>()).Returns(searchTable);
        _tableRepo.GetByPublicIdAsync(targetTableId, Arg.Any<CancellationToken>()).Returns(targetTable);

        var recordIdField = new AppField { Id = 30, AppTableId = 10, Fid = 3, Name = "s_record_id_", Label = "Record ID#", TypeCode = "INTEGER", IsSystem = true, PhysicalColumnName = "Id" };
        var ageField = new AppField { Id = 31, AppTableId = 10, Fid = 15, Name = "age", Label = "Age", TypeCode = "NUMBER", IsSystem = false, PhysicalColumnName = "f_15" };
        var amountField = new AppField { Id = 32, AppTableId = 10, Fid = 6, Name = "amount", Label = "Amount", TypeCode = "CURRENCY", IsSystem = false, PhysicalColumnName = "f_6" };
        _fieldRepo.ListByTableAsync(10, Arg.Any<CancellationToken>()).Returns(new List<AppField> { recordIdField, ageField, amountField });
        _fieldRepo.ListByTableAsync(20, Arg.Any<CancellationToken>()).Returns(new List<AppField>());

        var searchResultRecords = new List<IReadOnlyDictionary<string, object?>>
        {
            new Dictionary<string, object?> { ["Id"] = 3L, ["f_15"] = 20, ["f_6"] = 50.0m },
            new Dictionary<string, object?> { ["Id"] = 5L, ["f_15"] = 25, ["f_6"] = 100.5m },
            new Dictionary<string, object?> { ["Id"] = 8L, ["f_15"] = 30, ["f_6"] = 200.0m }
        };

        _pipelineRecordSearchService.SearchAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<int?>(), Arg.Any<FilterGroup?>(), Arg.Any<CancellationToken>())
            .Returns(searchResultRecords);

        _recordRepo.CreateAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyDictionary<long, object?>>(), Arg.Any<System.Data.IDbTransaction?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>())
            .Returns(Guid.NewGuid());

        // Act
        await _engine.ExecuteAsync(task, CancellationToken.None);

        // Assert
        // Step 5 (Create Record) must have executed EXACTLY ONCE (for item with Record ID# = 5, Age = 25, Amount = 100.5)
        await _recordRepo.Received(1).CreateAsync(
            Arg.Is<AppTable>(t => t.Id == 20),
            Arg.Any<IReadOnlyList<AppField>>(),
            Arg.Any<IReadOnlyDictionary<long, object?>>(),
            Arg.Any<System.Data.IDbTransaction?>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>());
    }

    [Theory]
    [InlineData("DD-MM-YYYY", 1)] // 01-02-2021 = 1 Feb: only 15 Mar is after it
    [InlineData("MM-DD-YYYY", 2)] // 01-02-2021 = 2 Jan: 15 Jan and 15 Mar are after it
    public async Task ExecuteAsync_ConditionTypedDate_IsReadInAppDateFormat(string format, int expectedCreates)
    {
        var task = new PipelineExecutionTask { PipelineId = 201, TenantId = 1, TriggerEvent = "RecordAdded", TriggerPayloadJson = "{}" };
        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>()).Returns((Guid.NewGuid(), 1L));
        _pipelineRepo.GetByIdAsync(201, Arg.Any<CancellationToken>()).Returns(new Pipeline { Id = 201, IsActive = true, IsDeleted = false });

        var searchTableId = Guid.NewGuid();
        var targetTableId = Guid.NewGuid();
        var steps = new List<PipelineStep>
        {
            new() { Id = 1, Type = "trigger", Subtype = "new-event", RefId = "trg_1" },
            new() { Id = 2, RefId = "ref_search", Label = "Search Records", Type = "query", Subtype = "search-records",
                ConfigJson = JsonSerializer.Serialize(new { TableId = searchTableId.ToString() }) },
            new() { Id = 3, RefId = "ref_loop", Label = "Loop", Type = "loop", Subtype = "for-each",
                ConfigJson = JsonSerializer.Serialize(new { LoopOverStepId = "ref_search" }) },
            new() { Id = 4, ParentStepId = 3, ParentBranch = "children", RefId = "ref_cond", Label = "Date after", Type = "control", Subtype = "condition",
                ConfigJson = JsonSerializer.Serialize(new { RuleGroups = new[] { new { LogicalOp = "AND", Rules = new[] {
                    new { Left = "{{steps.ref_search.fid_7}}", Op = "after", Right = "01-02-2021", FormatString = format } } } } }) },
            new() { Id = 5, ParentStepId = 4, ParentBranch = "children", RefId = "ref_act_true", Label = "Create", Type = "action", Subtype = "create-record",
                ConfigJson = JsonSerializer.Serialize(new { TableId = targetTableId.ToString(), FieldMappings = new List<object>() }) }
        };
        _pipelineRepo.GetStepsByPipelineIdAsync(201, Arg.Any<CancellationToken>()).Returns(steps);

        _tableRepo.GetByPublicIdAsync(searchTableId, Arg.Any<CancellationToken>()).Returns(new AppTable { Id = 10, PublicId = searchTableId, Name = "Source" });
        _tableRepo.GetByPublicIdAsync(targetTableId, Arg.Any<CancellationToken>()).Returns(new AppTable { Id = 20, PublicId = targetTableId, Name = "Target" });
        var dateField = new AppField { Id = 33, AppTableId = 10, Fid = 7, Name = "due", Label = "Due", TypeCode = "DATE", PhysicalColumnName = "f_7" };
        _fieldRepo.ListByTableAsync(10, Arg.Any<CancellationToken>()).Returns(new List<AppField> { dateField });
        _fieldRepo.ListByTableAsync(20, Arg.Any<CancellationToken>()).Returns(new List<AppField>());

        _pipelineRecordSearchService.SearchAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<int?>(), Arg.Any<FilterGroup?>(), Arg.Any<CancellationToken>())
            .Returns(new List<IReadOnlyDictionary<string, object?>>
            {
                new Dictionary<string, object?> { ["Id"] = 1L, ["f_7"] = new DateTime(2020, 12, 31) },
                new Dictionary<string, object?> { ["Id"] = 2L, ["f_7"] = new DateTime(2021, 1, 15) },
                new Dictionary<string, object?> { ["Id"] = 3L, ["f_7"] = new DateTime(2021, 3, 15) }
            });
        _recordRepo.CreateAsync(Arg.Any<AppTable>(), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyDictionary<long, object?>>(), Arg.Any<System.Data.IDbTransaction?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>())
            .Returns(Guid.NewGuid());

        await _engine.ExecuteAsync(task, CancellationToken.None);

        await _recordRepo.Received(expectedCreates).CreateAsync(
            Arg.Is<AppTable>(t => t.Id == 20), Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<IReadOnlyDictionary<long, object?>>(),
            Arg.Any<System.Data.IDbTransaction?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>());
    }

    [Fact]
    public void EvaluateTokens_UnprefixedStepRef_ShouldResolveCorrectly()
    {
        var payload = JsonSerializer.Serialize(new
        {
            steps = new
            {
                ref_9356 = new { fid_6 = "ignore" }
            }
        });

        InvokeEvaluateTokens("{{ref_9356.fid_6}}", payload).Should().Be("ignore");
    }

    [Fact]
    public void EvaluateTokens_CanonicalStepsRef_ShouldRemainUnchanged()
    {
        var payload = JsonSerializer.Serialize(new
        {
            steps = new
            {
                ref_9356 = new { fid_6 = "ignore" }
            }
        });

        InvokeEvaluateTokens("{{steps.ref_9356.fid_6}}", payload).Should().Be("ignore");
    }

    [Fact]
    public void EvaluateTokens_UnknownTopLevelToken_ShouldStillFail()
    {
        var payload = JsonSerializer.Serialize(new
        {
            steps = new
            {
                ref_9356 = new { fid_6 = "ignore" }
            }
        });

        Action act = () => InvokeEvaluateTokens("{{unknown_ref.fid_6}}", payload);
        act.Should().Throw<TargetInvocationException>()
           .WithInnerException<PowerBase.Domain.Exceptions.PipelineStepException>()
           .WithMessage("*Failed to resolve dynamic token*");
    }

    [Fact]
    public async Task ExecuteAsync_ConditionTrue_TriggerFieldMatch_ExecutesTrueBranchAndUpdateRecord()
    {
        var targetRecordGuid = Guid.NewGuid();
        var tableGuid = Guid.NewGuid();

        var triggerPayload = JsonSerializer.Serialize(new
        {
            TriggerStepRefId = "ref_9356",
            RecordPublicId = targetRecordGuid.ToString(),
            SelectedFieldValues = new { fid_6 = "ignore" }
        });

        var task = new PipelineExecutionTask
        {
            PipelineId = 301,
            TenantId = 1,
            TriggerEvent = "new-event",
            TriggerPayloadJson = triggerPayload
        };

        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>()).Returns((Guid.NewGuid(), 1L));
        _pipelineRepo.GetByIdAsync(301, Arg.Any<CancellationToken>()).Returns(new Pipeline { Id = 301, IsActive = true, IsDeleted = false });

        var steps = new List<PipelineStep>
        {
            new() { Id = 1, Type = "trigger", Subtype = "new-event", RefId = "ref_9356" },
            new()
            {
                Id = 2,
                RefId = "ref_cond",
                Label = "Check Name",
                Type = "condition",
                Subtype = "if-else",
                ConfigJson = JsonSerializer.Serialize(new
                {
                    RuleGroups = new[] {
                        new {
                            LogicalOp = "AND",
                            Rules = new[] {
                                new { Left = "{{ref_9356.fid_6}}", Op = "equals", Right = "ignore" }
                            }
                        }
                    }
                })
            },
            new()
            {
                Id = 3,
                ParentStepId = 2,
                ParentBranch = "children",
                RefId = "ref_update_true",
                Label = "Update Name to IF",
                Type = "action",
                Subtype = "update-record",
                ConfigJson = JsonSerializer.Serialize(new
                {
                    TableId = tableGuid.ToString(),
                    TargetRecordId = "{{steps.ref_9356.RecordPublicId}}",
                    FieldMappings = new[] { new { Field = "fid_6", Value = "if" } }
                })
            },
            new()
            {
                Id = 4,
                ParentStepId = 2,
                ParentBranch = "elsechildren",
                RefId = "ref_update_false",
                Label = "Update Name to ELSE",
                Type = "action",
                Subtype = "update-record",
                ConfigJson = JsonSerializer.Serialize(new
                {
                    TableId = tableGuid.ToString(),
                    TargetRecordId = "{{steps.ref_9356.RecordPublicId}}",
                    FieldMappings = new[] { new { Field = "fid_6", Value = "else" } }
                })
            }
        };

        _pipelineRepo.GetStepsByPipelineIdAsync(301, Arg.Any<CancellationToken>()).Returns(steps);

        var table = new AppTable { Id = 50, PublicId = tableGuid, Name = "TestTable" };
        _tableRepo.GetByPublicIdAsync(tableGuid, Arg.Any<CancellationToken>()).Returns(table);

        var nameField = new AppField { Id = 6, AppTableId = 50, Fid = 6, Name = "Name", Label = "Name", TypeCode = "TEXT" };
        _fieldRepo.ListByTableAsync(50, Arg.Any<CancellationToken>()).Returns(new List<AppField> { nameField });

        _recordWriteService.ApplyAsync(
            table, Arg.Any<IReadOnlyList<AppField>>(), targetRecordGuid,
            Arg.Any<IReadOnlyDictionary<long, object?>>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>(), Arg.Any<System.Data.IDbTransaction?>(), Arg.Any<bool>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>())
            .Returns(new Dictionary<long, object?> { [6] = "updated" });

        // Act
        await _engine.ExecuteAsync(task, CancellationToken.None);

        // Assert: True branch (step 3) executed, Else branch (step 4) did NOT execute
        await _pipelineRepo.Received(1).CreateStepRunAsync(Arg.Is<PipelineStepRun>(sr => sr.StepId == 3), Arg.Any<CancellationToken>());
        await _pipelineRepo.DidNotReceive().CreateStepRunAsync(Arg.Is<PipelineStepRun>(sr => sr.StepId == 4), Arg.Any<CancellationToken>());

        // Verify ApplyAsync updated fid_6 = "if"
        await _recordWriteService.Received(1).ApplyAsync(
            table,
            Arg.Any<IReadOnlyList<AppField>>(),
            targetRecordGuid,
            Arg.Is<IReadOnlyDictionary<long, object?>>(dict => dict.ContainsKey(6) && (string)dict[6]! == "if"),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<System.Data.IDbTransaction?>(),
            Arg.Any<bool>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>());
    }

    [Fact]
    public async Task ExecuteAsync_ConditionFalse_TriggerFieldMismatch_ExecutesElseBranchAndUpdateRecord()
    {
        var targetRecordGuid = Guid.NewGuid();
        var tableGuid = Guid.NewGuid();

        var triggerPayload = JsonSerializer.Serialize(new
        {
            TriggerStepRefId = "ref_9356",
            RecordPublicId = targetRecordGuid.ToString(),
            SelectedFieldValues = new { fid_6 = "abc" }
        });

        var task = new PipelineExecutionTask
        {
            PipelineId = 302,
            TenantId = 1,
            TriggerEvent = "new-event",
            TriggerPayloadJson = triggerPayload
        };

        _pipelineRepo.CreateRunAsync(Arg.Any<PipelineRun>(), Arg.Any<CancellationToken>()).Returns((Guid.NewGuid(), 1L));
        _pipelineRepo.GetByIdAsync(302, Arg.Any<CancellationToken>()).Returns(new Pipeline { Id = 302, IsActive = true, IsDeleted = false });

        var steps = new List<PipelineStep>
        {
            new() { Id = 1, Type = "trigger", Subtype = "new-event", RefId = "ref_9356" },
            new()
            {
                Id = 2,
                RefId = "ref_cond",
                Label = "Check Name",
                Type = "condition",
                Subtype = "if-else",
                ConfigJson = JsonSerializer.Serialize(new
                {
                    RuleGroups = new[] {
                        new {
                            LogicalOp = "AND",
                            Rules = new[] {
                                new { Left = "{{ref_9356.fid_6}}", Op = "equals", Right = "ignore" }
                            }
                        }
                    }
                })
            },
            new()
            {
                Id = 3,
                ParentStepId = 2,
                ParentBranch = "children",
                RefId = "ref_update_true",
                Label = "Update Name to IF",
                Type = "action",
                Subtype = "update-record",
                ConfigJson = JsonSerializer.Serialize(new
                {
                    TableId = tableGuid.ToString(),
                    TargetRecordId = "{{steps.ref_9356.RecordPublicId}}",
                    FieldMappings = new[] { new { Field = "fid_6", Value = "if" } }
                })
            },
            new()
            {
                Id = 4,
                ParentStepId = 2,
                ParentBranch = "elsechildren",
                RefId = "ref_update_false",
                Label = "Update Name to ELSE",
                Type = "action",
                Subtype = "update-record",
                ConfigJson = JsonSerializer.Serialize(new
                {
                    TableId = tableGuid.ToString(),
                    TargetRecordId = "{{steps.ref_9356.RecordPublicId}}",
                    FieldMappings = new[] { new { Field = "fid_6", Value = "else" } }
                })
            }
        };

        _pipelineRepo.GetStepsByPipelineIdAsync(302, Arg.Any<CancellationToken>()).Returns(steps);

        var table = new AppTable { Id = 50, PublicId = tableGuid, Name = "TestTable" };
        _tableRepo.GetByPublicIdAsync(tableGuid, Arg.Any<CancellationToken>()).Returns(table);

        var nameField = new AppField { Id = 6, AppTableId = 50, Fid = 6, Name = "Name", Label = "Name", TypeCode = "TEXT" };
        _fieldRepo.ListByTableAsync(50, Arg.Any<CancellationToken>()).Returns(new List<AppField> { nameField });

        _recordWriteService.ApplyAsync(
            table, Arg.Any<IReadOnlyList<AppField>>(), targetRecordGuid,
            Arg.Any<IReadOnlyDictionary<long, object?>>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>(), Arg.Any<System.Data.IDbTransaction?>(), Arg.Any<bool>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>())
            .Returns(new Dictionary<long, object?> { [6] = "updated" });

        // Act
        await _engine.ExecuteAsync(task, CancellationToken.None);

        // Assert: Else branch (step 4) executed, True branch (step 3) did NOT execute
        await _pipelineRepo.Received(1).CreateStepRunAsync(Arg.Is<PipelineStepRun>(sr => sr.StepId == 4), Arg.Any<CancellationToken>());
        await _pipelineRepo.DidNotReceive().CreateStepRunAsync(Arg.Is<PipelineStepRun>(sr => sr.StepId == 3), Arg.Any<CancellationToken>());

        // Verify ApplyAsync updated fid_6 = "else"
        await _recordWriteService.Received(1).ApplyAsync(
            table,
            Arg.Any<IReadOnlyList<AppField>>(),
            targetRecordGuid,
            Arg.Is<IReadOnlyDictionary<long, object?>>(dict => dict.ContainsKey(6) && (string)dict[6]! == "else"),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<System.Data.IDbTransaction?>(),
            Arg.Any<bool>(), Arg.Any<Action<PowerBase.Application.Common.Models.SearchIndexMessage>?>());
    }

    // ---- Formula values ("<>" on a step value) ----

    private static string FormulaValue(string expression, params (string Token, string Type)[] fields) =>
        PipelineFormulaValue.Create(new PipelineFormulaValue.Definition(expression, fields.Select(f => new PipelineFormulaValue.Field(f.Token, f.Type)).ToList()));

    private string EvaluateValue(string value, string payloadJson) =>
        (string)typeof(PipelineEngine).GetMethod("EvaluateTokens", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(_engine, new object?[] { value, payloadJson, null, null })!;

    [Fact]
    public void Formula_Value_ReadsEarlierStepFieldsWithTheirTypes()
    {
        var payload = """{"steps":{"ref_aa":{"fid_3":42,"fid_20":"Ann","fid_1":"2026-01-15"}}}""";

        EvaluateValue(FormulaValue("\"CST000\" & ToText([{{steps.ref_aa.fid_3}}])", ("{{steps.ref_aa.fid_3}}", "number")), payload).Should().Be("CST00042");
        EvaluateValue(FormulaValue("[{{steps.ref_aa.fid_3}}] * 2", ("{{steps.ref_aa.fid_3}}", "number")), payload).Should().Be("84");
        EvaluateValue(FormulaValue("[{{steps.ref_aa.fid_20}}] & \"!\"", ("{{steps.ref_aa.fid_20}}", "text")), payload).Should().Be("Ann!");
        EvaluateValue(FormulaValue("AdjustMonth([{{steps.ref_aa.fid_1}}], 1)", ("{{steps.ref_aa.fid_1}}", "date")), payload).Should().Be("2026-02-15");
    }

    [Fact]
    public void Formula_Value_AFieldWithNoValue_IsBlankInTheFormula()
    {
        var payload = """{"steps":{"ref_aa":{"fid_20":""}}}""";

        EvaluateValue(FormulaValue("If([{{steps.ref_aa.fid_20}}] = \"\", \"none\", [{{steps.ref_aa.fid_20}}])", ("{{steps.ref_aa.fid_20}}", "text")), payload)
            .Should().Be("none");
    }

    [Fact]
    public void Formula_Value_OrdinaryValues_AreUnchanged()
    {
        var payload = """{"steps":{"ref_aa":{"fid_20":"Ann"}}}""";

        EvaluateValue("Hello {{steps.ref_aa.fid_20}}", payload).Should().Be("Hello Ann");
        EvaluateValue("@formula is just text", payload).Should().Be("@formula is just text");
    }

    [Fact]
    public async Task Formula_ConditionRight_IsComparedAsAValue_NotAsAnotherStepsField()
    {
        var step = new PipelineStep
        {
            Id = 100, RefId = "ref_cond", Type = "condition", Subtype = "if-else",
            ConfigJson = JsonSerializer.Serialize(new
            {
                ruleGroups = new[]
                {
                    new
                    {
                        logicalOp = "AND",
                        rules = new[]
                        {
                            new { type = "rule", left = "CST00042", op = "equals",
                                  right = FormulaValue("\"CST000\" & ToText([{{steps.ref_aa.fid_3}}])", ("{{steps.ref_aa.fid_3}}", "number")) },
                        },
                    },
                },
            }),
        };
        var payload = """{"steps":{"ref_aa":{"fid_3":42,"fid_20":"CST00042"}}}""";
        var method = typeof(PipelineEngine).GetMethod("ExecuteStepWithServicesAsync", BindingFlags.NonPublic | BindingFlags.Instance);

        var resultJson = await (Task<string>)method!.Invoke(_engine, new object[] {
            step, payload, new Dictionary<string, object>(), new List<PipelineStep> { step }, new Dictionary<string, object>(), 1L, new PipelineStepRun(), new List<PipelineEngine.RawStepAuditSnapshot>(), "step_1",
            _recordRepo, _tableRepo, _fieldRepo, _recordWriteService, Substitute.For<IPipelineTriggerInterceptor>(), Substitute.For<ITenantUnitOfWork>(), Substitute.For<IPipelineStepIdempotencyRepository>(), Substitute.For<IFileStorageService>(), _pipelineRecordSearchService, CancellationToken.None
        })!;

        resultJson.Should().Contain("\"Matched\":true");
    }

    [Fact]
    public void Formula_StepSave_RefusesAValidatedStepWithABrokenFormula_AndKeepsAGoodOne()
    {
        var good = JsonSerializer.Serialize(new { fieldMappings = new[] { new { field = "fid_6", value = FormulaValue("\"A\" & \"B\"") } } });
        var broken = JsonSerializer.Serialize(new { fieldMappings = new[] { new { field = "fid_6", value = FormulaValue("ToText(") } } });

        FluentActions.Invoking(() => PipelineFormulaValue.ValidateStepConfig(good, "Create Record", new PowerBase.Formula.FormulaEngine())).Should().NotThrow();
        FluentActions.Invoking(() => PipelineFormulaValue.ValidateStepConfig("""{"x":"plain {{steps.ref_aa.fid_1}}"}""", "S", new PowerBase.Formula.FormulaEngine())).Should().NotThrow();
        FluentActions.Invoking(() => PipelineFormulaValue.ValidateStepConfig(broken, "Create Record", new PowerBase.Formula.FormulaEngine()))
            .Should().Throw<ValidationException>();
    }

    [Fact]
    public void Formula_ValidateWhileTyping_UsesTheEditorsFieldNames()
    {
        var handler = new PowerBase.Application.Pipelines.Queries.ValidatePipelineFormula.ValidatePipelineFormulaHandler(new PowerBase.Formula.FormulaEngine());
        var fields = new List<PowerBase.Application.Pipelines.Queries.ValidatePipelineFormula.PipelineFormulaCheckField> { new("On New Event › Record ID#", "number") };

        var ok = handler.Handle(new("\"CST000\" & ToText([On New Event › Record ID#])", fields));
        ok.Valid.Should().BeTrue();
        ok.ResultType.Should().Be("Text");

        var unknown = handler.Handle(new("[Nope] & \"x\"", fields));
        unknown.Valid.Should().BeFalse();
        unknown.Diagnostics.Should().NotBeEmpty();
        unknown.Diagnostics[0].Start.Should().Be(0, "the error points at the text the editor shows");
    }
}
