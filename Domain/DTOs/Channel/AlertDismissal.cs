namespace Domain.DTOs.Channel;

// The agent's internal route that stops what rings for one person on their channels, asked by the timers server
// for its ./dismiss: the person, answered with the alerts that were stopped. Under /internal, which the proxy
// never routes, behind the credential the agent dials that server with.
public static class AlertDismissal
{
    public const string Path = "/internal/alerts/dismiss";
}