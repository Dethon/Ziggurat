using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs;
using Mcp.Hosting;
using McpChannelSignalR.Attachments;
using McpChannelSignalR.Hubs;
using McpChannelSignalR.Services;
using McpChannelSignalR.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shouldly;
using Tests.Unit.McpChannelSignalR.Fixtures;

namespace Tests.Unit.McpChannelSignalR;

// A dictation ticket is space-scoped rather than topic-scoped and counts no slot: dictating
// produces composer text, so it must not force a conversation into existence the way picking a
// file does. The browser also learns the recording rules where it already learns the file rules.
public sealed class ChatHubDictationTests : IDisposable
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 8, 9, 12, 0, 0, TimeSpan.Zero));
    private readonly AttachmentSettings _attachmentSettings = new() { TicketTtlSeconds = 60 };
    private readonly DictationSettings _dictation = new()
    {
        MaxLength = TimeSpan.FromMinutes(3),
        MinLength = TimeSpan.FromMilliseconds(250)
    };

    private readonly AskedSpeech _speech = new();
    private readonly AttachmentTickets _tickets;
    private readonly StreamService _streamService;
    private readonly ChatHub _hub;

    public ChatHubDictationTests()
    {
        _tickets = new AttachmentTickets(_attachmentSettings, _time);
        var sessionService = new SessionService();
        _streamService = new StreamService(
            sessionService,
            new Mock<IThreadStateStore>().Object,
            new Mock<IPushNotificationService>().Object,
            TimeProvider.System,
            NullLogger<StreamService>.Instance);

        _hub = new ChatHub(
            sessionService,
            _streamService,
            approvalService: null!,
            new ChannelNotificationEmitter(new ChannelInbox(_time), DeliveryPolicy.Broadcast),
            new Mock<IAgentCatalog>().Object,
            new Mock<IThreadStateStore>().Object,
            pushSubscriptionStore: null!,
            new AttachmentService(
                _attachmentSettings,
                _tickets,
                new AttachmentStore(_attachmentSettings, new RetentionSettings(), new FakeConversationLiveness(), _time, NullLogger<AttachmentStore>.Instance),
                NullLogger<AttachmentService>.Instance),
            new Mock<IHubNotificationSender>().Object,
            new RetentionSettings(),
            _dictation, new VoiceModeSettings(), new SpeechAvailability(_speech, _time),
            HubParts.Turns(_streamService, new ChannelNotificationEmitter(new ChannelInbox(_time), DeliveryPolicy.Broadcast), new VouchingAccounts()),
            HubParts.News(_streamService, new Mock<IThreadStateStore>().Object, new Mock<IHubNotificationSender>().Object), new RecentSends(TimeProvider.System), new TopicBeginnings(TimeProvider.System),
            new HouseholdSpacesAccounts(),
            NullLogger<ChatHub>.Instance)
        {
            Context = new SignedInCaller()
        };
    }

    public void Dispose() => _streamService.Dispose();

    // No session and no topic: a dictation must be possible on a screen where no conversation has
    // been started yet, because the words land in the composer and not in a conversation. The upload
    // carries only the ticket, so the household its recording is heard for is the one the hub
    // verified when the ticket was asked for.
    [Fact]
    public void CreateDictationTicket_NeedsNoTopicAndResolvesForTheCallersSpaceAndHousehold()
    {
        var ticket = _hub.CreateDictationTicket();

        ticket.ExpiresAt.ShouldBe(_time.GetUtcNow().AddSeconds(_attachmentSettings.TicketTtlSeconds));
        _tickets.ResolveDictation(ticket.Token, "default").ShouldNotBeNull().TenantId.ShouldBe("home");
        _tickets.ResolveDictation(ticket.Token, "private").ShouldBeNull();
    }

    // Changing the cap or the floor must not need new JavaScript shipped, so the browser learns
    // both where it already learns the attachment rules.
    [Fact]
    public void GetAttachmentLimits_CarriesTheRecordingCapAndTheMisTapFloor()
    {
        var limits = _hub.GetAttachmentLimits();

        limits.MaxDictationMs.ShouldBe(180_000);
        limits.MinDictationMs.ShouldBe(250);
    }

    // Whisper and Kokoro are the household's own voice server's: the page asks whether its household
    // has them, so it offers no microphone that cannot work.
    [Fact]
    public async Task HasSpeech_IsWhetherTheCallersHouseholdsVoiceServerAnswers()
    {
        _speech.Has["home"] = true;

        (await _hub.HasSpeech()).ShouldBeTrue();
        _speech.Asked.ShouldBe(["home"]);
    }

    // Every page of a household asks as it opens and again whenever it is live again: the voice
    // server is asked once for all of them, and again once that answer is old enough to be wrong.
    [Fact]
    public async Task HasSpeech_AsksTheVoiceServerOnceForAWhile_ThenAgain()
    {
        (await _hub.HasSpeech()).ShouldBeFalse();
        _speech.Has["home"] = true;

        (await _hub.HasSpeech()).ShouldBeFalse();
        _time.Advance(SpeechAvailability.KeptFor);
        (await _hub.HasSpeech()).ShouldBeTrue();

        _speech.Asked.Count.ShouldBe(2);
    }

    // No answer in time says nothing of what the household has: a page told "none" by a voice server that was only
    // slow hid its microphone until it was next live again, and every page opened in the next half minute with it.
    [Fact]
    public async Task HasSpeech_WhileTheVoiceServerDoesNotSay_IsWhatItLastWas_AndAskedAgainAtOnce()
    {
        _speech.Has["home"] = null;
        (await _hub.HasSpeech()).ShouldBeTrue();

        _speech.Has["home"] = false;
        (await _hub.HasSpeech()).ShouldBeFalse();

        _time.Advance(SpeechAvailability.KeptFor);
        _speech.Has["home"] = null;
        (await _hub.HasSpeech()).ShouldBeFalse();

        _speech.Has["home"] = true;
        (await _hub.HasSpeech()).ShouldBeTrue();
    }

    private sealed class AskedSpeech : IHouseholdSpeech
    {
        public Dictionary<string, bool?> Has { get; } = [];
        public List<string?> Asked { get; } = [];

        public Task<bool?> IsAvailableAsync(string? household, CancellationToken ct)
        {
            Asked.Add(household);
            return Task.FromResult(household is not null && Has.TryGetValue(household, out var has) ? has : false);
        }
    }
}