using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Voice;

namespace Tests.Unit.Domain.Alerts;

// Every household's voice server as an alert sees it: what it was asked, answered as told.
internal sealed class AlertingVoices : IHouseholdVoices
{
    private readonly List<(string Household, AnnounceRequest Request)> _requests = [];
    private IReadOnlyList<string> _statuses = [AnnouncementOutcome.Started];

    public Exception? Throw { get; set; }
    public bool Wordless { get; set; }

    public IReadOnlyList<(string Household, AnnounceRequest Request)> Requests
    {
        get { lock (_requests) { return [.. _requests]; } }
    }

    // Each satellite's status, in order.
    public void Answers(params string[] statuses) => _statuses = statuses;

    public HouseholdVoice For(string tenantId) => new(new Announcer(this, tenantId), null!, null!);

    private sealed class Announcer(AlertingVoices voices, string household) : IInsistentAnnouncer
    {
        public Task<AnnounceResponse> StartAsync(AnnounceRequest request, CancellationToken ct)
        {
            lock (voices._requests)
            {
                voices._requests.Add((household, request));
            }

            return voices.Throw is { } thrown
                ? Task.FromException<AnnounceResponse>(thrown)
                : Task.FromResult(new AnnounceResponse
                {
                    AnnouncementId = "a1",
                    Satellites = [.. voices._statuses.Select((status, i) => new AnnouncementOutcome { Id = $"satellite-{i}", Status = status })],
                    Wordless = voices.Wordless
                });
        }
    }
}

// The agent's side of an alert on channels: what it was asked to ring, taken as told.
internal sealed class AlertingChannels : IChannelAlerts
{
    private readonly List<ChannelAlertNotification> _rung = [];

    public Func<ChannelAlertNotification, bool> Takes { get; set; } = _ => true;

    // Whether the last was to be kept for an agent that comes later.
    public bool Held { get; private set; }

    public IReadOnlyList<ChannelAlertNotification> Rung
    {
        get { lock (_rung) { return [.. _rung]; } }
    }

    public Task<bool> RingAsync(ChannelAlertNotification alert, bool held, CancellationToken ct)
    {
        lock (_rung)
        {
            _rung.Add(alert);
            Held = held;
        }

        return Task.FromResult(Takes(alert));
    }
}

// The agent asked to stop what rings on people's channels, with nothing ringing for anyone.
internal sealed class QuietChannels : IChannelAlertDismisser
{
    public Task<IReadOnlyList<DismissedAlert>?> DismissAsync(AlertDismissal asked, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<DismissedAlert>?>([]);
}