using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using PowerBase.API.Controllers;
using PowerBase.API.Pipelines;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Pipelines.Outlook;
using PowerBase.Domain.Entities;
using PowerBase.Infrastructure.Persistence;
using Xunit;

namespace PowerBase.UnitTests.Pipelines;

/// <summary>
/// Outlook "New Email" is pushed by Graph change notifications (Quickbase's microsoft-outlook webhook starts the run within
/// ~2 s, live 2026-12-02); the minute check stays as the fallback.
/// </summary>
public class OutlookNewEmailWebhookTests
{
    private const string SECRET = "test-secret";
    private static readonly Guid StepId = Guid.Parse("df317c2e-db33-438d-9170-89eaaac1322f");

    [Fact]
    public void ClientState_RoundTrips_AndFitsGraphLimit()
    {
        var state = OutlookNewEmailSubscriptions.ClientState(40022, StepId, SECRET);

        state.Length.Should().BeLessThanOrEqualTo(128);
        OutlookNewEmailSubscriptions.Read(state, SECRET).Should().Be((40022L, StepId));
    }

    [Theory]
    [InlineData("other-secret")]
    public void ClientState_SignedWithAnotherSecret_IsRejected(string secret)
    {
        var state = OutlookNewEmailSubscriptions.ClientState(40022, StepId, secret);
        OutlookNewEmailSubscriptions.Read(state, SECRET).Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("40022.df317c2edb33438d917089eaaac1322f.AAAAAAAAAAAAAAAAAAAAAAAA")]
    public void ClientState_ForgedOrMalformed_IsRejected(string? state) =>
        OutlookNewEmailSubscriptions.Read(state, SECRET).Should().BeNull();

    [Fact]
    public void ClientState_OtherTenantWithSameSignature_IsRejected()
    {
        var parts = OutlookNewEmailSubscriptions.ClientState(40022, StepId, SECRET).Split('.');
        OutlookNewEmailSubscriptions.Read($"1.{parts[1]}.{parts[2]}", SECRET).Should().BeNull();
    }

    [Theory]
    [InlineData(null, null, "me/mailFolders('inbox')/messages")]
    [InlineData("", "AQMk-folder", "me/mailFolders('AQMk-folder')/messages")]
    [InlineData(" shared@x.com ", "", "users/shared@x.com/mailFolders('inbox')/messages")]
    public void Resource_IsTheTriggerFolder(string? mailbox, string? folder, string expected) =>
        OutlookNewEmailSubscriptions.Resource(mailbox, folder).Should().Be(expected);

    [Fact]
    public void SameSubscription_MatchesGraphListingCasingAndQuotes()
    {
        var listed = new OutlookSubscription("s1", "me/mailFolders(\"inbox\")/messages", "https://x.test/pipelines/outlook/notifications", DateTimeOffset.UtcNow);
        OutlookNewEmailSubscriptions.SameSubscription(listed, "me/mailFolders('inbox')/messages", "https://X.test/pipelines/outlook/notifications").Should().BeTrue();
        OutlookNewEmailSubscriptions.SameSubscription(listed, "me/mailFolders('sent')/messages", "https://x.test/pipelines/outlook/notifications").Should().BeFalse();
        OutlookNewEmailSubscriptions.SameSubscription(listed, "me/mailFolders('inbox')/messages", "https://other.test/hook").Should().BeFalse();
    }

    [Fact]
    public void Targets_KeepsOnlySignedNotifications_Once()
    {
        var valid = OutlookNewEmailSubscriptions.ClientState(40022, StepId, SECRET);
        var body = $$"""
            {"value":[
              {"subscriptionId":"a","clientState":"{{valid}}","changeType":"created"},
              {"subscriptionId":"a","clientState":"{{valid}}","changeType":"created"},
              {"subscriptionId":"b","clientState":"forged","changeType":"created"},
              {"subscriptionId":"c","changeType":"created"}
            ]}
            """;

        PipelineOutlookNotificationsController.Targets(body, SECRET).Should().Equal((40022L, StepId));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"value\":{}}")]
    public void Targets_BadBody_IsIgnored(string body) =>
        PipelineOutlookNotificationsController.Targets(body, SECRET).Should().BeEmpty();

    // ---- subscription upkeep ----

    private static OutlookNewEmailTriggerWorker Worker(string? notificationUrl) => new(
        Substitute.For<IControlConnectionFactory>(), Substitute.For<IServiceProvider>(), Substitute.For<ILogger<OutlookNewEmailTriggerWorker>>(),
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Microsoft:NotificationUrl"] = notificationUrl, ["Microsoft:ClientSecret"] = SECRET
        }).Build());

    private static PipelineStep Step() => new() { Id = 7, PublicId = StepId, RefId = "ref_1" };
    private const string HOOK = "https://hook.test/pipelines/outlook/notifications";
    private static readonly string StepHook = $"{HOOK}?trigger={StepId:N}";

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("http://localhost:5159/pipelines/outlook/notifications")]
    public async Task Ensure_WithoutPublicHttpsUrl_DoesNotSubscribe(string? url)
    {
        var mail = Substitute.For<IOutlookMailClient>();
        await Worker(url).EnsureSubscriptionAsync(mail, "t", 40022, Step(), null, "F", CancellationToken.None);
        mail.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Ensure_NoSubscription_CreatesOneForTheFolderWithSignedState()
    {
        var mail = Substitute.For<IOutlookMailClient>();
        mail.ListSubscriptionsAsync("t", Arg.Any<CancellationToken>()).Returns(Array.Empty<OutlookSubscription>());
        mail.CreateSubscriptionAsync("t", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new OutlookSubscription("new", "me/mailFolders('F')/messages", HOOK, DateTimeOffset.UtcNow.AddDays(2)));
        var worker = Worker(HOOK);

        await worker.EnsureSubscriptionAsync(mail, "t", 40022, Step(), null, "F", CancellationToken.None);
        await worker.EnsureSubscriptionAsync(mail, "t", 40022, Step(), null, "F", CancellationToken.None);

        await mail.Received(1).CreateSubscriptionAsync("t", "me/mailFolders('F')/messages", StepHook,
            OutlookNewEmailSubscriptions.ClientState(40022, StepId, SECRET), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        await mail.Received(1).ListSubscriptionsAsync("t", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Ensure_AfterRestart_ReusesGraphsSubscriptionInsteadOfAddingAnother()
    {
        var mail = Substitute.For<IOutlookMailClient>();
        mail.ListSubscriptionsAsync("t", Arg.Any<CancellationToken>()).Returns(new[]
        {
            new OutlookSubscription("old", "me/mailFolders('F')/messages", StepHook, DateTimeOffset.UtcNow.AddHours(1))
        });
        mail.RenewSubscriptionAsync("t", "old", Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new OutlookSubscription("old", "me/mailFolders('F')/messages", HOOK, DateTimeOffset.UtcNow.AddDays(2)));

        await Worker(HOOK).EnsureSubscriptionAsync(mail, "t", 40022, Step(), null, "F", CancellationToken.None);

        await mail.Received(1).RenewSubscriptionAsync("t", "old", Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        await mail.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default!, default!, default!, default!, default, default);
    }

    [Fact]
    public async Task Ensure_OtherTriggerOnSameFolder_GetsItsOwnSubscription()
    {
        var mail = Substitute.For<IOutlookMailClient>();
        mail.ListSubscriptionsAsync("t", Arg.Any<CancellationToken>()).Returns(new[]
        {
            new OutlookSubscription("other", "me/mailFolders('F')/messages", $"{HOOK}?trigger={Guid.NewGuid():N}", DateTimeOffset.UtcNow.AddDays(1))
        });
        mail.CreateSubscriptionAsync("t", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new OutlookSubscription("mine", "me/mailFolders('F')/messages", StepHook, DateTimeOffset.UtcNow.AddDays(2)));

        await Worker(HOOK).EnsureSubscriptionAsync(mail, "t", 40022, Step(), null, "F", CancellationToken.None);

        await mail.DidNotReceive().RenewSubscriptionAsync("t", "other", Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        await mail.Received(1).CreateSubscriptionAsync("t", "me/mailFolders('F')/messages", StepHook,
            OutlookNewEmailSubscriptions.ClientState(40022, StepId, SECRET), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Ensure_FolderChanged_SubscribesTheNewFolder()
    {
        var mail = Substitute.For<IOutlookMailClient>();
        mail.ListSubscriptionsAsync("t", Arg.Any<CancellationToken>()).Returns(Array.Empty<OutlookSubscription>());
        mail.CreateSubscriptionAsync("t", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(call => new OutlookSubscription("s", call.ArgAt<string>(1), HOOK, DateTimeOffset.UtcNow.AddDays(2)));
        var worker = Worker(HOOK);

        await worker.EnsureSubscriptionAsync(mail, "t", 40022, Step(), null, "F", CancellationToken.None);
        await worker.EnsureSubscriptionAsync(mail, "t", 40022, Step(), null, "G", CancellationToken.None);

        await mail.Received(1).CreateSubscriptionAsync("t", "me/mailFolders('G')/messages", StepHook, Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Ensure_GraphFails_LeavesTheMinuteCheck_AndRetriesNextTime()
    {
        var mail = Substitute.For<IOutlookMailClient>();
        mail.ListSubscriptionsAsync("t", Arg.Any<CancellationToken>()).Throws(new OutlookRemoteException("Remote service reported an error: nope"));
        var worker = Worker(HOOK);

        var act = () => worker.EnsureSubscriptionAsync(mail, "t", 40022, Step(), null, "F", CancellationToken.None);

        await act.Should().NotThrowAsync();
        await act.Should().NotThrowAsync();
        await mail.Received(2).ListSubscriptionsAsync("t", Arg.Any<CancellationToken>());
    }

    // ---- the check itself ----

    private static System.Text.Json.Nodes.JsonObject Message(string id, string received) => new()
    {
        ["id"] = id, ["subject"] = "Order Inquiry " + id, ["receivedDateTime"] = received
    };

    private static (IServiceProvider Services, IPipelineExecutionQueue Queue, IOutlookMailClient Mail, IPipelineRepository Pipelines) CheckServices(
        PipelineStep step, params System.Text.Json.Nodes.JsonObject[] messages)
    {
        var pipelines = Substitute.For<IPipelineRepository>();
        pipelines.GetActiveRootTriggerStepsAsync(OutlookStepTypes.NEW_EMAIL, Arg.Any<CancellationToken>()).Returns(new[] { step });
        pipelines.GetByIdAsync(step.PipelineId, Arg.Any<CancellationToken>()).Returns(new Pipeline { Id = step.PipelineId, IsActive = true, CreatedBy = 5 });
        var tokens = Substitute.For<IOutlookAccountTokens>();
        tokens.GetAccessTokenAsync(Arg.Any<Guid>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns("t");
        var mail = Substitute.For<IOutlookMailClient>();
        mail.ListNewMessagesAsync("t", null, "F", Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(messages);
        var queue = Substitute.For<IPipelineExecutionQueue>();
        var services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(IPipelineRepository)).Returns(pipelines);
        services.GetService(typeof(IOutlookAccountTokens)).Returns(tokens);
        services.GetService(typeof(IOutlookMailClient)).Returns(mail);
        services.GetService(typeof(IPipelineExecutionQueue)).Returns(queue);
        return (services, queue, mail, pipelines);
    }

    private static PipelineStep ActiveStep() => new()
    {
        Id = 7, PublicId = StepId, RefId = "ref_1", PipelineId = 3, LastTriggeredOn = new DateTime(2026, 12, 2, 10, 24, 4, DateTimeKind.Utc),
        ConfigJson = """{"outlookConnectionId":"1896579e-3110-4ae2-848b-d800f75b2c3f","folderId":"F","filterGroups":[{"logicalOp":"AND","rules":[{"type":"rule","field":"subject","operator":"starts-with","value":"Order Inquiry","logicalOp":"AND"}]}]}"""
    };

    [Fact]
    public async Task Check_EmailAtTheStartingPointChangedSince_DoesNotBlockNewerEmails()
    {
        // Live 2026-12-02: the email received at LastTriggeredOn is listed again ("ge") with a newer last_modified_date_time;
        // the queue reports a payload collision for it and the check used to stop there, so no later email ever started a run.
        var (services, queue, _, _) = CheckServices(ActiveStep(), Message("old", "2026-12-02T10:24:04Z"), Message("new", "2026-12-02T10:35:00Z"));
        queue.When(q => q.QueueTask(Arg.Is<PipelineExecutionTask>(t => t.TriggerPayloadJson!.Contains("\"old\""))))
            .Do(_ => throw new PowerBase.Infrastructure.Pipelines.MessageCollisionException(Guid.NewGuid()));

        await Worker(null).CheckStepAsync(services, 40022, ActiveStep(), CancellationToken.None);

        queue.Received(1).QueueTask(Arg.Is<PipelineExecutionTask>(t => t.TriggerPayloadJson!.Contains("\"new\"")));
    }

    [Fact]
    public async Task Check_EmailTheFiltersReject_StillStartsARun_LikeQuickbaseDiscards()
    {
        var message = Message("x", "2026-12-02T10:35:00Z");
        message["subject"] = "Discard test";
        var (services, queue, _, _) = CheckServices(ActiveStep(), message);

        await Worker(null).CheckStepAsync(services, 40022, ActiveStep(), CancellationToken.None);

        queue.Received(1).QueueTask(Arg.Is<PipelineExecutionTask>(t =>
            t.TriggerEvent == OutlookStepTypes.NEW_EMAIL && t.TriggerPayloadJson!.Contains("Discard test")));
    }

    [Fact]
    public async Task Ensure_NearExpiry_RenewsTheHeldSubscription()
    {
        var mail = Substitute.For<IOutlookMailClient>();
        mail.ListSubscriptionsAsync("t", Arg.Any<CancellationToken>()).Returns(Array.Empty<OutlookSubscription>());
        mail.CreateSubscriptionAsync("t", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new OutlookSubscription("s", "me/mailFolders('F')/messages", HOOK, DateTimeOffset.UtcNow.AddHours(1)));
        mail.RenewSubscriptionAsync("t", "s", Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new OutlookSubscription("s", "me/mailFolders('F')/messages", HOOK, DateTimeOffset.UtcNow.AddDays(2)));
        var worker = Worker(HOOK);

        await worker.EnsureSubscriptionAsync(mail, "t", 40022, Step(), null, "F", CancellationToken.None);
        await worker.EnsureSubscriptionAsync(mail, "t", 40022, Step(), null, "F", CancellationToken.None);

        await mail.Received(1).RenewSubscriptionAsync("t", "s", Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }
}
