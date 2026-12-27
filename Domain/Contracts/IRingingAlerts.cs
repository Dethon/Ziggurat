using Domain.DTOs.Channel;

namespace Domain.Contracts;

// The alerts the agent is ringing now, found by id when one is stopped on a satellite ringing the same one, and
// by whose they are when somebody asks for theirs to stop. A table that outlives every ring and is found by key is state,
// so it lives in Infrastructure (RingingAlerts); what a ring does is AlertRelay's.
public interface IRingingAlerts
{
    // What its being stopped elsewhere cancels, cancelled already when it is over: its stop may come first, over
    // another connection, and a copy of it later than its end. Null when the id rings already, since a second
    // ring of one alert is the same alert and is offered once.
    CancellationToken? Begin(ChannelAlertNotification alert);

    Task StopAsync(string alertId);

    // Every such one ringing, or that will once the satellites' time with it is up.
    Task<IReadOnlyList<ChannelAlertNotification>> StopAllAsync(Func<ChannelAlertNotification, bool> which);

    void End(string alertId);
}