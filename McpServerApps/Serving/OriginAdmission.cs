using Domain.Apps;
using McpServerApps.Store;
using Microsoft.AspNetCore.Http;

namespace McpServerApps.Serving;

// Who is asking and what of the origin they may have, settled the one way for a page and for every call one makes:
// the viewer before whether the app is there, so nobody learns whether an app exists by asking (AppViewers); then
// whether this viewer may open it and what the origin serves them (AppAccess). How each outcome is answered is the
// caller's.
public sealed class OriginAdmission(AppViewers viewers, AppAccess access)
{
    internal async Task<Admission> OfAsync(HttpRequest request, AppOrigin origin, CancellationToken ct)
    {
        var viewer = await viewers.ViewerAsync(request, origin, ct);
        if (viewer is not AppViewer.Person { Session: var session })
        {
            return viewer == AppViewer.Unchecked ? Admission.ViewerUnchecked.Instance : Admission.Nobody.Instance;
        }

        return await access.OfAsync(session.Person, session.Proof, origin, ct) switch
        {
            AppOpening.Open open => new Admission.Open(session, open.App, open.Served, open.Approval),
            AppOpening.Unchecked => Admission.AccessUnchecked.Instance,
            _ => Admission.Closed.Instance
        };
    }
}

internal abstract record Admission
{
    public sealed record Open(AppSession Session, BuiltApp App, ServedFiles Served, ApprovalReading Approval) : Admission;

    // Who is asking could not be checked just now.
    public sealed record ViewerUnchecked : Admission
    {
        public static readonly ViewerUnchecked Instance = new();
    }

    // No app session on this origin.
    public sealed record Nobody : Admission
    {
        public static readonly Nobody Instance = new();
    }

    // No such app, one this viewer may not open, or nothing served there yet: the one 404.
    public sealed record Closed : Admission
    {
        public static readonly Closed Instance = new();
    }

    // Whether the app is shared with this viewer could not be read just now.
    public sealed record AccessUnchecked : Admission
    {
        public static readonly AccessUnchecked Instance = new();
    }
}