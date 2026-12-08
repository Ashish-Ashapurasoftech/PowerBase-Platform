using System;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PowerBase.API.Workers;
using Xunit;

namespace PowerBase.UnitTests.RuntimeCache;

/// <summary>The memory trimmer gives memory back when it is high and idle: never while a cache build runs, never in a loop.</summary>
public class MemoryTrimmerTests
{
    private sealed class World
    {
        public double Memory = 85;
        public double MemoryAfterTrim = 30;
        public int ActiveRanges;
        public int Trims;
        public DateTime Now = new(2026, 12, 1, 16, 0, 0, DateTimeKind.Utc);
    }

    private static MemoryTrimmer Trimmer(World w, MemoryTrimOptions? options = null) =>
        new(Options.Create(options ?? new MemoryTrimOptions()), NullLogger<MemoryTrimmer>.Instance,
            memoryPercent: () => w.Memory, activeBuildRanges: () => w.ActiveRanges,
            trim: () => { w.Trims++; w.Memory = w.MemoryAfterTrim; }, now: () => w.Now);

    [Fact]
    public void WhenMemoryIsHighAndNothingHeavyRuns_ItTrims()
    {
        var w = new World();

        Trimmer(w).Tick().Should().BeTrue();

        w.Trims.Should().Be(1);
    }

    [Fact]
    public void BelowTheThreshold_ItDoesNothing()
    {
        var w = new World { Memory = 45 };

        Trimmer(w).Tick().Should().BeFalse();

        w.Trims.Should().Be(0);
    }

    [Fact]
    public void WhileACacheBuildRangeRuns_ItNeverTrims_HoweverHighMemoryIs()
    {
        var w = new World { Memory = 95, ActiveRanges = 3 };

        Trimmer(w).Tick().Should().BeFalse();

        w.Trims.Should().Be(0);
    }

    [Fact]
    public void ItNeverTrimsTwiceWithinTheMinimumGap_AndTrimsAgainAfterIt()
    {
        var w = new World();
        var trimmer = Trimmer(w);
        trimmer.Tick().Should().BeTrue();

        w.Memory = 90;   // high again a minute later
        w.Now = w.Now.AddMinutes(1);
        trimmer.Tick().Should().BeFalse("a trim pauses the process: not in a loop");

        w.Now = w.Now.AddMinutes(2);
        trimmer.Tick().Should().BeTrue();
        w.Trims.Should().Be(2);
    }

    [Fact]
    public void WhenSwitchedOff_ItDoesNothing()
    {
        var w = new World();

        Trimmer(w, new MemoryTrimOptions { Enabled = false }).Tick().Should().BeFalse();

        w.Trims.Should().Be(0);
    }

    [Fact]
    public void WhenTheTrimFreesLittle_ItStillCountsAsATrim_ButIsNotRepeatedAtOnce()
    {
        // Live data (not freed memory the runtime kept): nothing to give back.
        var w = new World { Memory = 85, MemoryAfterTrim = 84 };
        var trimmer = Trimmer(w);

        trimmer.Tick().Should().BeTrue();
        trimmer.Tick().Should().BeFalse("it tried a moment ago");
        w.Trims.Should().Be(1);
    }
}
