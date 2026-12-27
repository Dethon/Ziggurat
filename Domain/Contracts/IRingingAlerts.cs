namespace Domain.Contracts;

// The alerts the agent is ringing now, found by id when one is stopped somewhere else: by the server
// that raised it, or on a satellite ringing the same one. A table that outlives every ring and is found
// by key is state, so it lives in Infrastructure (RingingAlerts); what a ring does is AlertRelay's.
public interface IRingingAlerts
{
    // What its being stopped elsewhere cancels, cancelled already when that came first; null when the id
    // rings already, since a second ring of one alert is the same alert and is offered once.
    CancellationToken? Begin(string alertId);

    // Of an id not ringing it is remembered for a moment: the alert may be on its way, over another
    // connection than its stop.
    Task StopAsync(string alertId);

    void End(string alertId);
}