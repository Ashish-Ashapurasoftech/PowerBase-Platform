using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Apps.Commands.ChangeAppTimeZone;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Compute;
using PowerBase.Application.RuntimeCache;
using PowerBase.Domain.Entities;

namespace PowerBase.UnitTests.Apps;

/// <summary>
/// After an app's zone changes, the stored columns that were worked out in the old zone are sent back to be rebuilt, with whatever reads
/// them (decision D9): Quickbase leaves a <c>ToTimestamp(date, time)</c> result on the old instant until each record is saved, PowerBase
/// does not. A formula that never looks at the zone is left alone.
/// </summary>
public class AppTimeZoneRebuildTests
{
    private static AppField Formula(long id, string expression, string typeCode = "Formula_Number") => new()
    {
        Id = id, Fid = (int)id, AppTableId = 70, Name = $"F{id}", TypeCode = typeCode,
        Settings = $"{{\"resultType\":\"Number\",\"expression\":{System.Text.Json.JsonSerializer.Serialize(expression)}}}",
    };

    // ---- which fields depend on the zone ----

    [Theory]
    [InlineData("Hour([Start])", true)]
    [InlineData("ToTimestamp([Day], [Clock])", true)]
    [InlineData("ToDate([Stamp])", true)]
    [InlineData("NameOfDay([Stamp])", true)]
    [InlineData("WeekdayAdd([Day], 1)", true)]
    [InlineData("ToText([Stamp])", true)]
    [InlineData("Today() - [Due]", true)]
    [InlineData("today() - [Due]", true)]
    [InlineData("[Qty] * 2", false)]
    [InlineData("If([Qty] > 3, 1, 0)", false)]
    [InlineData("Sum([A], [B])", false)]
    [InlineData("", false)]
    public void Formula_IsZoneDependent_OnlyWhenItCallsAZoneFunction(string expression, bool expected) =>
        ZoneDependence.IsZoneDependent(Formula(1, expression)).Should().Be(expected);

    [Fact]
    public void FunctionNames_AreMatchedWhole_NotInsideAnotherName() =>
        ZoneDependence.ExpressionIsZoneDependent("[Hourly rate] * 2").Should().BeFalse("a field called Hourly rate is not a call to Hour()");

    [Fact]
    public void SummaryWithARelativeDateCriteria_IsZoneDependent_ButOneWithAFixedValueIsNot()
    {
        var relative = new AppField { Id = 2, TypeCode = "Summary", Settings = "{\"function\":\"Count\",\"filter\":{\"conditions\":[{\"valueMode\":\"today\"}]}}" };
        var fixedValue = new AppField { Id = 3, TypeCode = "Summary", Settings = "{\"function\":\"Count\",\"filter\":{\"conditions\":[{\"valueMode\":\"literal\"}]}}" };

        ZoneDependence.IsZoneDependent(relative).Should().BeTrue();
        ZoneDependence.IsZoneDependent(fixedValue).Should().BeFalse();
    }

    [Fact]
    public void FieldIds_AreOnlyTheDependentOnes_AndNeverADeletedField()
    {
        var deleted = Formula(4, "Hour([Start])");
        deleted.IsDeleted = true;

        ZoneDependence.FieldIds([Formula(1, "Hour([Start])"), Formula(2, "[Qty] * 2"), Formula(3, "ToDate([Stamp])"), deleted])
            .Should().BeEquivalentTo(new long[] { 1, 3 });
    }

    // ---- the zone change queues the rebuild ----

    private readonly IAppRepository _appRepo = Substitute.For<IAppRepository>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly IMaterializedFieldState _materialized = Substitute.For<IMaterializedFieldState>();
    private readonly IRuntimeFieldCacheStore _runtime = Substitute.For<IRuntimeFieldCacheStore>();
    private readonly Guid _appId = Guid.NewGuid();

    private ChangeAppTimeZoneCommandHandler Handler()
    {
        var app = new App { Id = 7, PublicId = _appId, Name = "Sessions", TimeZoneId = "America/New_York" };
        _appRepo.GetByPublicIdAsync(_appId, Arg.Any<CancellationToken>()).Returns(app);
        _appRepo.UpdateTimeZoneAsync(_appId, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(1);
        return new ChangeAppTimeZoneCommandHandler(_appRepo, Substitute.For<IAppAccessService>(), Substitute.For<IAuditRepository>(),
            _tableRepo, _fieldRepo, _materialized, _runtime);
    }

    [Fact]
    public async Task ChangingTheZone_InvalidatesTheDependentStoredColumns_AndNoOthers()
    {
        _fieldRepo.ListByAppAsync(7, Arg.Any<CancellationToken>()).Returns(new[]
        {
            Formula(11, "ToTimestamp([Day], ToTimeOfDay(\"11:59 PM\"))"), Formula(12, "[Qty] * 2"), Formula(13, "Hour([Start])"),
        });

        await Handler().HandleAsync(new ChangeAppTimeZoneCommand(_appId, "Australia/Sydney"));

        await _materialized.Received(1).InvalidateAsync(
            Arg.Is<IReadOnlyCollection<long>>(ids => ids.OrderBy(i => i).SequenceEqual(new long[] { 11, 13 })), null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ChangingTheZone_WithNothingDependent_QueuesNoRebuild()
    {
        _fieldRepo.ListByAppAsync(7, Arg.Any<CancellationToken>()).Returns(new[] { Formula(12, "[Qty] * 2") });

        await Handler().HandleAsync(new ChangeAppTimeZoneCommand(_appId, "Australia/Sydney"));

        await _materialized.DidNotReceiveWithAnyArgs().InvalidateAsync(default!, default, default);
    }

    [Fact]
    public async Task ChangingTheZone_MarksTheRuntimeCacheOfTheAppsTablesStale()
    {
        _fieldRepo.ListByAppAsync(7, Arg.Any<CancellationToken>()).Returns(Array.Empty<AppField>());
        _runtime.IsEnabled.Returns(true);
        _tableRepo.ListByAppAsync(7, Arg.Any<CancellationToken>()).Returns(new[] { new AppTable { Id = 70, AppId = 7 } });
        _runtime.FieldsReadingAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new[] { new RuntimeCachedField(0, 70, 9, 109, RuntimeCacheStatus.Ready) });

        await Handler().HandleAsync(new ChangeAppTimeZoneCommand(_appId, "Australia/Sydney"));

        await _runtime.Received(1).MarkStaleAsync(0, 70, 9, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ARebuildThatCannotBeQueued_DoesNotUndoOrFailTheZoneChange()
    {
        _fieldRepo.ListByAppAsync(7, Arg.Any<CancellationToken>()).Returns(Task.FromException<IReadOnlyList<AppField>>(new InvalidOperationException("db down")));

        var result = await Handler().HandleAsync(new ChangeAppTimeZoneCommand(_appId, "Australia/Sydney"));

        result.Changed.Should().BeTrue();
        await _appRepo.Received(1).UpdateTimeZoneAsync(_appId, "Australia/Sydney", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SameZone_QueuesNothing()
    {
        await Handler().HandleAsync(new ChangeAppTimeZoneCommand(_appId, "America/New_York"));

        await _fieldRepo.DidNotReceiveWithAnyArgs().ListByAppAsync(default, default);
    }
}
