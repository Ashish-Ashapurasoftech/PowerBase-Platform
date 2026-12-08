using FluentAssertions;
using PowerBase.Application.Common.Configurations;
using PowerBase.Infrastructure.Services;

namespace PowerBase.UnitTests.Reports;

/// <summary>How many workers an automatic summary run may use: more while the database and this process have room, fewer while either is busy.</summary>
public class SummaryResourceMonitorTests
{
    private sealed class Sources
    {
        public double? DatabaseLoad;
        public double Cpu;
        public double Memory;
        public DateTime Now = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
        public int CpuReads;
    }

    private static SummaryResourceMonitor Monitor(Sources s, ReportSummaryOptions? options = null) =>
        new(options ?? new ReportSummaryOptions(), _ => s.DatabaseLoad, () => { s.CpuReads++; return s.Cpu; }, () => s.Now, () => s.Memory);

    private static int Ask(SummaryResourceMonitor monitor, Sources s, int max = 8, long tenant = 1, int afterSeconds = 2)
    {
        s.Now = s.Now.AddSeconds(afterSeconds);
        return monitor.AllowedWorkers(tenant, max);
    }

    [Fact]
    public void ItStartsWithTwoWorkers_AndNeverMoreThanTheCallerAllows()
    {
        var s = new Sources { DatabaseLoad = 10, Cpu = 10 };
        var monitor = Monitor(s);

        monitor.AllowedWorkers(1, 8).Should().Be(2);
        monitor.AllowedWorkers(2, 1).Should().Be(1, "one range at a time is all the caller can use");
    }

    [Fact]
    public void WithRoom_ItAddsOneWorkerEveryStep_UpToTheMaximum()
    {
        var s = new Sources { DatabaseLoad = 20, Cpu = 20 };
        var monitor = Monitor(s);
        monitor.AllowedWorkers(1, 4);

        var seen = Enumerable.Range(0, 5).Select(_ => Ask(monitor, s, max: 4)).ToList();

        seen.Should().Equal(3, 4, 4, 4, 4);
    }

    [Fact]
    public void BetweenTwoSteps_TheAnswerDoesNotChange_AndTheCpuIsNotReadAgain()
    {
        var s = new Sources { DatabaseLoad = 20, Cpu = 20 };
        var monitor = Monitor(s);
        monitor.AllowedWorkers(1, 8);
        var reads = s.CpuReads;

        var first = Ask(monitor, s, afterSeconds: 2);
        var again = Enumerable.Range(0, 5).Select(_ => Ask(monitor, s, afterSeconds: 0)).ToList();

        again.Should().OnlyContain(n => n == first);
        s.CpuReads.Should().Be(reads + 1, "one reading per step, however many workers ask");
    }

    [Fact]
    public void WhenTheDatabaseIsBusy_ItTakesAWorkerAwayEachStep_ButKeepsOne()
    {
        var s = new Sources { DatabaseLoad = 10, Cpu = 10 };
        var monitor = Monitor(s);
        monitor.AllowedWorkers(1, 8);
        for (var i = 0; i < 3; i++) Ask(monitor, s);          // grown to 5

        s.DatabaseLoad = 85;
        var seen = Enumerable.Range(0, 6).Select(_ => Ask(monitor, s)).ToList();

        seen.Should().Equal(4, 3, 2, 1, 1, 1);
    }

    [Fact]
    public void WhenTheApiProcessIsBusy_ItTakesAWorkerAway_EvenWithAQuietDatabase()
    {
        var s = new Sources { DatabaseLoad = 5, Cpu = 10 };
        var monitor = Monitor(s);
        monitor.AllowedWorkers(1, 8);
        Ask(monitor, s);                                       // 3

        s.Cpu = 90;

        Ask(monitor, s).Should().Be(2);
        Ask(monitor, s).Should().Be(1);
    }

    [Theory]
    [InlineData(65, 10)]   // database between "grow" and "back off": hold
    [InlineData(10, 65)]   // CPU within 15 points of its limit: hold
    public void BetweenGrowingAndBackingOff_TheNumberIsHeld(double databaseLoad, double cpu)
    {
        var s = new Sources { DatabaseLoad = 10, Cpu = 10 };
        var monitor = Monitor(s);
        monitor.AllowedWorkers(1, 8);
        var held = Ask(monitor, s);                            // 3

        s.DatabaseLoad = databaseLoad;
        s.Cpu = cpu;

        Enumerable.Range(0, 4).Select(_ => Ask(monitor, s)).Should().OnlyContain(n => n == held);
    }

    [Fact]
    public void WithoutALoadSignal_TheCpuAloneDecides()
    {
        var s = new Sources { DatabaseLoad = null, Cpu = 10 };
        var monitor = Monitor(s);
        monitor.AllowedWorkers(1, 8);

        Ask(monitor, s).Should().Be(3, "an unknown database load does not stop it from growing");

        s.Cpu = 80;
        Ask(monitor, s).Should().Be(2);
    }

    [Fact]
    public void EachTenantDatabaseHasItsOwnNumber()
    {
        var s = new Sources { DatabaseLoad = 10, Cpu = 10 };
        var monitor = Monitor(s);
        monitor.AllowedWorkers(1, 8);
        monitor.AllowedWorkers(2, 8);
        for (var i = 0; i < 3; i++) Ask(monitor, s, tenant: 1);

        monitor.AllowedWorkers(1, 8).Should().Be(5);
        monitor.AllowedWorkers(2, 8).Should().Be(3, "tenant 2 keeps its own number: it started from two and takes its first step only now");
    }

    [Fact]
    public void TheStepIsAtLeastOneSecond_EvenWhenSetToZero()
    {
        var s = new Sources { DatabaseLoad = 10, Cpu = 10 };
        var monitor = Monitor(s, new ReportSummaryOptions { AutoStepSeconds = 0 });
        monitor.AllowedWorkers(1, 8);

        Ask(monitor, s, afterSeconds: 0).Should().Be(2);
        Ask(monitor, s, afterSeconds: 1).Should().Be(3);
    }

    // ── Memory: a container out of memory is killed, so workers give way to it ───────────

    [Fact]
    public void WhenMemoryIsAtTheLimit_AWorkerIsTakenAwayAtEveryStep_AndNeverBelowOne()
    {
        var s = new Sources { DatabaseLoad = 10, Cpu = 10, Memory = 72 };   // the default limit is 70
        var monitor = Monitor(s);

        monitor.AllowedWorkers(1, 8).Should().Be(2);

        Ask(monitor, s).Should().Be(1);
        Ask(monitor, s).Should().Be(1);
    }

    [Fact]
    public void WithMemoryWithin10PointsOfTheLimit_NoWorkerIsAdded_EvenThoughTheLimitIsNotReached()
    {
        var s = new Sources { DatabaseLoad = 10, Cpu = 10, Memory = 65 };
        var monitor = Monitor(s);
        monitor.AllowedWorkers(1, 8);

        Ask(monitor, s).Should().Be(2);
        Ask(monitor, s).Should().Be(2);
    }

    [Fact]
    public void WithMemoryToSpare_WorkersAreAddedAsBefore()
    {
        var s = new Sources { DatabaseLoad = 10, Cpu = 10, Memory = 40 };
        var monitor = Monitor(s);
        monitor.AllowedWorkers(1, 8);

        Ask(monitor, s).Should().Be(3);
        Ask(monitor, s).Should().Be(4);
    }

    [Fact]
    public void NearlyOutOfMemory_ItFallsBackToOneWorkerAtOnce_NotOneStepAtATime()
    {
        var s = new Sources { DatabaseLoad = 10, Cpu = 10, Memory = 20 };
        var monitor = Monitor(s);
        monitor.AllowedWorkers(1, 8);
        Enumerable.Range(0, 4).Select(_ => Ask(monitor, s)).ToList().Last().Should().BeGreaterThan(3);

        s.Memory = 90;

        Ask(monitor, s).Should().Be(1);
    }
}
