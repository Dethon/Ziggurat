using Domain.DTOs.Channel;
using Domain.Monitor;

namespace Agent.App;

// What rings for a person on their channels, stopped at their word: the timers server's to ask, whose ./dismiss is
// the one way a model silences an alert, whichever server raised it. That server is believed about who the person
// is, which its verified call told it.
public static class AlertDismissalApi
{
    public static void MapAlertDismissal(this IEndpointRouteBuilder app, string timersCredential) =>
        app.MapGroup(AlertDismissal.Path).RequireSharedSecret(timersCredential).MapPost("", (Account person, AlertRelay relay) =>
            relay.DismissAsync(person));
}