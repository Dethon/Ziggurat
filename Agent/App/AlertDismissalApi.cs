using Domain.DTOs.Channel;
using Domain.Monitor;

namespace Agent.App;

// What rings on people's channels, stopped at the word of whoever may: the timers server's to ask, whose ./dismiss
// is the one way a model silences an alert, whichever server raised it. That server is believed about who asks,
// which its verified call told it.
public static class AlertDismissalApi
{
    public static void MapAlertDismissal(this IEndpointRouteBuilder app, string timersCredential) =>
        app.MapGroup(AlertDismissal.Path).RequireSharedSecret(timersCredential).MapPost("", (AlertDismissal asked, AlertRelay relay) =>
            relay.DismissAsync(asked));
}