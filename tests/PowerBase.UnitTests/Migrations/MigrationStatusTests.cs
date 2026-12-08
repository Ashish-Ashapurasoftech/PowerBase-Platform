using System;
using System.Collections.Generic;
using FluentAssertions;
using PowerBase.Infrastructure.Migrations;
using Xunit;

namespace PowerBase.UnitTests.Migrations;

/// <summary>`migrate status` compares a migrations folder with dbo._migrations without running anything.</summary>
public class MigrationStatusTests
{
    private static HashSet<string> Applied(params string[] names) => new(names, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void Compute_EverythingApplied_IsCurrent()
    {
        var status = MigrationStatus.Compute(
            ["001_a.sql", "002_b.sql"], Applied("001_a.sql", "002_b.sql"), trackingTableExists: true);

        status.IsCurrent.Should().BeTrue();
        status.Pending.Should().BeEmpty();
        status.AppliedNotInFolder.Should().BeEmpty();
        status.Total.Should().Be(2);
    }

    [Fact]
    public void Compute_MissingScripts_ArePendingInRunnerOrder()
    {
        // Same number, different names (develop vs feature branch): the runner keys on the name, so both are separate scripts.
        var status = MigrationStatus.Compute(
            ["110_urlroot_trailing_slash.sql", "110_apps_on_utc.sql", "109_app_timezone.sql", "001_a.sql"],
            Applied("001_a.sql", "110_urlroot_trailing_slash.sql"),
            trackingTableExists: true);

        status.IsCurrent.Should().BeFalse();
        status.Pending.Should().Equal("109_app_timezone.sql", "110_apps_on_utc.sql");
    }

    [Fact]
    public void Compute_NeverMigratedDatabase_EverythingIsPending()
    {
        var status = MigrationStatus.Compute(["001_a.sql", "002_b.sql"], Applied(), trackingTableExists: false);

        status.TrackingTableExists.Should().BeFalse();
        status.Pending.Should().Equal("001_a.sql", "002_b.sql");
    }

    [Fact]
    public void Compute_AppliedFromAnotherBranch_IsReportedNotPending()
    {
        var status = MigrationStatus.Compute(
            ["001_a.sql"], Applied("001_a.sql", "109_app_timezone.sql"), trackingTableExists: true);

        status.IsCurrent.Should().BeTrue();
        status.AppliedNotInFolder.Should().Equal("109_app_timezone.sql");
    }

    [Fact]
    public void Compute_NamesMatchIgnoringCase()
    {
        // SQL Server's default collation is case-insensitive, so the runner treats these as the same script.
        var status = MigrationStatus.Compute(["001_A.sql"], Applied("001_a.SQL"), trackingTableExists: true);

        status.IsCurrent.Should().BeTrue();
        status.AppliedNotInFolder.Should().BeEmpty();
    }
}
