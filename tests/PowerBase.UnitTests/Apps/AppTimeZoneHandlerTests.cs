using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Apps.Commands.ChangeAppTimeZone;
using PowerBase.Application.Apps.Commands.UpdateApp;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;
using PowerBase.Domain.ValueObjects;

namespace PowerBase.UnitTests.Apps;

/// <summary>An app's zone changes only on purpose (admin, known zone, audited), and an ordinary save can never reset it.</summary>
public class AppTimeZoneHandlerTests
{
    private readonly IAppRepository _appRepo = Substitute.For<IAppRepository>();
    private readonly IAppAccessService _access = Substitute.For<IAppAccessService>();
    private readonly IAuditRepository _audit = Substitute.For<IAuditRepository>();
    private readonly Guid _appId = Guid.NewGuid();

    private App GivenApp(string zone, string? formatting = null)
    {
        var app = new App { Id = 7, PublicId = _appId, Name = "Sessions", TimeZoneId = zone, Formatting = formatting };
        _appRepo.GetByPublicIdAsync(_appId, Arg.Any<CancellationToken>()).Returns(app);
        _appRepo.UpdateTimeZoneAsync(_appId, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(1);
        _appRepo.UpdateAsync(_appId, Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(1);
        return app;
    }

    // A helper, not an inline lambda: JsonDocument.Parse has an optional argument, which an expression tree cannot hold.
    private static string? TimeZoneIn(string? json) => json is null ? null : JsonDocument.Parse(json).RootElement.GetProperty("timeZone").GetString();

    private ChangeAppTimeZoneCommandHandler Change() => new(_appRepo, _access, _audit);
    private UpdateAppCommandHandler Update() => new(_appRepo, _access, _audit);

    // ---- ChangeAppTimeZone ----

    [Fact]
    public async Task Change_NewZone_WritesTheIanaIdAndAuditsBeforeAndAfter()
    {
        GivenApp("America/New_York");

        var result = await Change().HandleAsync(new ChangeAppTimeZoneCommand(_appId, "Australia/Sydney"));

        result.Should().Be(new ChangeAppTimeZoneResult("Australia/Sydney", "America/New_York", Changed: true));
        await _appRepo.Received(1).UpdateTimeZoneAsync(_appId, "Australia/Sydney", Arg.Any<CancellationToken>());
        await _audit.Received(1).LogActivityAsync(
            AuditActions.Updated, AuditEntityTypes.App, _appId.ToString(),
            "Time zone changed from America/New_York to Australia/Sydney",
            7L,
            Arg.Is<string?>(s => TimeZoneIn(s) == "America/New_York"),
            Arg.Is<string?>(s => TimeZoneIn(s) == "Australia/Sydney"),
            Arg.Any<CancellationToken>(), Arg.Any<long?>(), Arg.Any<long?>());
    }

    [Fact]
    public async Task Change_QuickbaseLabel_IsStoredAsIana()
    {
        GivenApp("UTC");

        await Change().HandleAsync(new ChangeAppTimeZoneCommand(_appId, "(UTC-05:00) Eastern Time (US & Canada)"));

        await _appRepo.Received(1).UpdateTimeZoneAsync(_appId, "America/New_York", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Change_SameZone_WritesAndAuditsNothing()
    {
        GivenApp("Australia/Sydney");

        var result = await Change().HandleAsync(new ChangeAppTimeZoneCommand(_appId, "Australia/Sydney"));

        result.Changed.Should().BeFalse();
        await _appRepo.DidNotReceive().UpdateTimeZoneAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _audit.DidNotReceiveWithAnyArgs().LogActivityAsync(default!, default!, default!);
    }

    [Theory]
    [InlineData("Nowhere/Land")]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Change_UnknownZone_IsRejectedWithoutWriting(string zone)
    {
        GivenApp("UTC");

        await Change().Invoking(h => h.HandleAsync(new ChangeAppTimeZoneCommand(_appId, zone)))
            .Should().ThrowAsync<ValidationException>();

        await _appRepo.DidNotReceive().UpdateTimeZoneAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Change_NotAnAdministrator_IsRefusedBeforeAnythingIsRead()
    {
        _access.RequireAppRoleAsync(_appId, "Administrator", Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new UnauthorizedActionException("not an admin")));

        await Change().Invoking(h => h.HandleAsync(new ChangeAppTimeZoneCommand(_appId, "Australia/Sydney")))
            .Should().ThrowAsync<UnauthorizedActionException>();

        await _appRepo.DidNotReceiveWithAnyArgs().UpdateTimeZoneAsync(default, default!, default);
        await _appRepo.DidNotReceiveWithAnyArgs().GetByPublicIdAsync(default, default);
    }

    [Fact]
    public async Task Change_AppDeletedMeanwhile_IsNotFound()
    {
        GivenApp("UTC");
        _appRepo.UpdateTimeZoneAsync(_appId, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(0);

        await Change().Invoking(h => h.HandleAsync(new ChangeAppTimeZoneCommand(_appId, "Australia/Sydney")))
            .Should().ThrowAsync<NotFoundException>();
    }

    // ---- UpdateApp never resets the zone ----

    private static AppFormattingSettings ScreenFormatting(string zoneTheScreenSends) =>
        new() { Date = new DateFormatSettings { FormatString = "DD-MM-YYYY", TimeZone = zoneTheScreenSends } };

    private string SavedFormatting() =>
        (string)_appRepo.ReceivedCalls().Single(c => c.GetMethodInfo().Name == nameof(IAppRepository.UpdateAsync)).GetArguments()[5]!;

    [Theory]
    [InlineData("UTC")]            // the default a screen that does not know the field serializes
    [InlineData("Asia/Tokyo")]     // or anything else it sends
    public async Task Update_ScreenSavingFormatting_KeepsTheAppsZone(string zoneSent)
    {
        GivenApp("Australia/Sydney");

        await Update().HandleAsync(new UpdateAppCommand(_appId, "Sessions", null, null, null, ScreenFormatting(zoneSent), null));

        using var doc = JsonDocument.Parse(SavedFormatting());
        doc.RootElement.GetProperty("Date").GetProperty("TimeZone").GetString().Should().Be("Australia/Sydney");
        doc.RootElement.GetProperty("Date").GetProperty("FormatString").GetString().Should().Be("DD-MM-YYYY");
        await _appRepo.DidNotReceive().UpdateTimeZoneAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Update_ImportNamingAZone_AppliesItThroughTheZoneWrite()
    {
        GivenApp("UTC");

        await Update().HandleAsync(new UpdateAppCommand(_appId, "Sessions", null, null, null, ScreenFormatting("UTC"), null, false,
            TimeZoneId: "(UTC-05:00) Eastern Time (US & Canada)"));

        await _appRepo.Received(1).UpdateTimeZoneAsync(_appId, "America/New_York", Arg.Any<CancellationToken>());
        using var doc = JsonDocument.Parse(SavedFormatting());
        doc.RootElement.GetProperty("Date").GetProperty("TimeZone").GetString().Should().Be("America/New_York");
    }

    [Theory]
    [InlineData("Nowhere/Land")]
    [InlineData("America/New_York")]   // already the app's zone: nothing to write
    public async Task Update_ImportZoneUnknownOrUnchanged_LeavesTheZoneAlone(string imported)
    {
        GivenApp("America/New_York");

        await Update().HandleAsync(new UpdateAppCommand(_appId, "Sessions", null, null, null, ScreenFormatting("UTC"), null, false, TimeZoneId: imported));

        await _appRepo.DidNotReceive().UpdateTimeZoneAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        using var doc = JsonDocument.Parse(SavedFormatting());
        doc.RootElement.GetProperty("Date").GetProperty("TimeZone").GetString().Should().Be("America/New_York");
    }
}
