using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Compute;
using PowerBase.Application.Reports;
using PowerBase.Application.RuntimeCache;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.RuntimeCache;

/// <summary>P7 of PLAN_Runtime_Field_Cache.md: when a report answers "preparing, please wait" — and that it never waits forever.</summary>
public class RuntimeReportReadinessTests
{
    private const long Table = 80, App = 1, Tenant = 17, User = 9;
    private static readonly DateTime Now = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    private readonly IMaterializedFieldState _materialized = Substitute.For<IMaterializedFieldState>();
    private readonly IRuntimeFieldCacheStore _store = Substitute.For<IRuntimeFieldCacheStore>();
    private readonly IRuntimeCacheQueue _queue = Substitute.For<IRuntimeCacheQueue>();

    private static readonly AppField Status = new()
    {
        Id = 1030, AppTableId = Table, Fid = 30, TypeCode = "Lookup", Name = "Status",
        Settings = JsonSerializer.Serialize(new { SourceTableId = 99, ReferenceFid = 6, SourceFid = 7, SourceTypeCode = "Text", ResultTypeCode = "Text" })
    };

    private static Report ReportFilteringOn(long fid) => new()
    {
        Id = 5, AppTableId = Table,
        Definition = JsonSerializer.Serialize(new ReportDefinition
        {
            FilterTree = new FilterGroup { Nodes = [new FilterNode { Condition = new FilterCondition { FieldId = fid, Operator = "eq", Value = "x" } }] }
        })
    };

    public RuntimeReportReadinessTests()
    {
        _store.IsEnabled.Returns(true);
        _materialized.RuntimeFieldIdsAsync(Arg.Any<CancellationToken>()).Returns(new HashSet<long> { Status.Id });
    }

    private Task<int?> Run(Report? report = null) => RuntimeReportReadiness.PreparingPercentAsync(report ?? ReportFilteringOn(30),
        new AppTable { Id = Table, AppId = App }, [Status], Tenant, User, _materialized, _store, _queue, default, Now);

    private void States(params (long Key, RuntimeCacheStatus Status)[] states)
    {
        var map = new Dictionary<(long, int), RuntimeCacheStatus>();
        foreach (var (key, status) in states) map[(key, 30)] = status;
        _store.StatesAsync(Table, Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>()).Returns(map);
    }

    [Fact]
    public async Task NotBuiltYet_QueuesTheWarmUpAndWaits()
    {
        States();

        (await Run()).Should().Be(0);

        _queue.Received(1).Enqueue(new RuntimeCacheJob(Tenant, User, App, ReportId: 5));   // a priority job for this report only
    }

    [Fact]
    public async Task AFilterOnALookupOfAReference_IsPreparedLikeAnyOtherCachedField()
    {
        // The Activity By Rep report's saved filter: a lookup whose result is a Reference. It used to be left out (no cacheable value type),
        // so the report never waited for it and read every record through the in-memory path.
        var related = new AppField
        {
            Id = 1020, AppTableId = Table, Fid = 20, TypeCode = "Lookup", Name = "Related group",
            Settings = JsonSerializer.Serialize(new { SourceTableId = 99, ReferenceFid = 6, SourceFid = 13, SourceTypeCode = "Lookup", ResultTypeCode = "Reference" })
        };
        _materialized.RuntimeFieldIdsAsync(Arg.Any<CancellationToken>()).Returns(new HashSet<long> { related.Id });
        _store.StatesAsync(Table, Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<(long, int), RuntimeCacheStatus>());

        var percent = await RuntimeReportReadiness.PreparingPercentAsync(ReportFilteringOn(20), new AppTable { Id = Table, AppId = App }, [related],
            Tenant, User, _materialized, _store, _queue, default, Now);

        percent.Should().Be(0);
        _queue.Received(1).Enqueue(new RuntimeCacheJob(Tenant, User, App, ReportId: 5));
    }

    [Fact]
    public async Task Building_Waits()
    {
        States((0, RuntimeCacheStatus.Building));
        _queue.LastQueuedUtc(Arg.Any<RuntimeCacheJob>()).Returns(Now.AddMinutes(-5));

        (await Run()).Should().Be(0);
    }

    [Theory]
    [InlineData(RuntimeCacheStatus.Ready)]
    [InlineData(RuntimeCacheStatus.Failed)]
    public async Task ReadyOrFailed_RunsNow(RuntimeCacheStatus status)
    {
        States((0, status));

        (await Run()).Should().BeNull();
    }

    [Fact]
    public async Task ReadyForThisUser_RunsNow()
    {
        States((User, RuntimeCacheStatus.Ready));

        (await Run()).Should().BeNull();
    }

    [Fact]
    public async Task QueuedLongAgoAndNothingBuilding_StopsWaiting()
    {
        States();
        _queue.LastQueuedUtc(Arg.Any<RuntimeCacheJob>()).Returns(Now.AddMinutes(-3));

        (await Run()).Should().BeNull("the warm-up was queued 3 minutes ago and no build started");
        _queue.DidNotReceive().Enqueue(Arg.Any<RuntimeCacheJob>());
    }

    [Fact]
    public async Task TheReportsJobIsRunning_KeepsWaiting_HoweverLongAgoItWasQueued()
    {
        States();   // nothing is Building yet: the job is still working out what to build, or is between two fields
        _queue.LastQueuedUtc(Arg.Any<RuntimeCacheJob>()).Returns(Now.AddMinutes(-45));
        _queue.IsRunning(new RuntimeCacheJob(Tenant, User, App, ReportId: 5)).Returns(true);

        (await Run()).Should().Be(0);
        _queue.DidNotReceive().Enqueue(Arg.Any<RuntimeCacheJob>());
    }

    [Fact]
    public async Task AnotherReportsJobRunning_DoesNotKeepThisReportWaiting()
    {
        States();
        _queue.LastQueuedUtc(Arg.Any<RuntimeCacheJob>()).Returns(Now.AddMinutes(-5));
        _queue.IsRunning(new RuntimeCacheJob(Tenant, User, App, ReportId: 6)).Returns(true);

        (await Run()).Should().BeNull();
    }

    [Fact]
    public async Task FieldOnlyShown_OrCacheOff_RunsNow()
    {
        (await Run(new Report { Id = 5, AppTableId = Table, Definition = JsonSerializer.Serialize(new ReportDefinition { Columns = [30] }) })).Should().BeNull();
        _store.IsEnabled.Returns(false);
        (await Run()).Should().BeNull();
    }
}
