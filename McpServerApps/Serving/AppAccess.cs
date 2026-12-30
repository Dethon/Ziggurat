using Domain.Apps;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Mcp.Hosting;
using McpServerApps.Store;
using Microsoft.Extensions.Logging;

namespace McpServerApps.Serving;

// Who may open an app's origin and what it serves them, its reach already narrowed to what they are
// granted: the one judgment, of a person and their proof alone, with no request in it, so everything that
// acts for a viewer is held to what their page would be. The caller settles who the person is first, so
// nobody learns whether an app exists by asking.
//
// Who: its author; and the published origin, while the household shares the app as an app space, every
// member of the app's household — the household's spaces section's word, read on the viewer's own `apps`
// assertion, so an id another household names opens nothing. A disabled member holds no app session for
// long: disabling ends their sessions (EndedAppSessionsListener), and a renewal answers nobody. Whether the
// app is shared that cannot be read just now is Unchecked for anyone but its author, never closed nor open:
// an outage is no unsharing.
//
// What: the space sharing the app bounds what the published origin grants every viewer, its author too, to
// the reach an owner approved. The author's published origin is asked the section as well, but never closed
// by it: what cannot be read, or is refused, opens their own app under its whole manifest, which reaches
// nobody's data but theirs — but for its writes, which need an owner's approval while it is shared, so an
// approval not read grants none. Which of the two it was is the answer's (ApprovalReading), for a caller
// to hold it to more than a page does. The preview asks nothing of the section.
public sealed class AppAccess(BuiltAppStore store, WorkingCopies copies, IHouseholdConfiguration households, ILogger<AppAccess> logger)
{
    internal async Task<AppOpening> OfAsync(Account person, ViewerProof proof, AppOrigin origin, CancellationToken ct)
    {
        if (await store.FindAsync(origin.Id, ct) is not { } app)
        {
            return new AppOpening.Closed(Ended: true);
        }

        switch (await SharingAsync(person, proof, app, origin, ct))
        {
            case Sharing.Unchecked:
                return AppOpening.Unchecked.Instance;
            case Sharing.Open open when await ServedAsync(app, origin, open, ct) is { } served:
                return new AppOpening.Open(app, served, open.Approval);
            case Sharing.Closed { Ended: var ended }:
                return new AppOpening.Closed(ended);
            default:
                return new AppOpening.Closed(Ended: false);
        }
    }

    private async Task<Sharing> SharingAsync(
        Account person, ViewerProof proof, BuiltApp app, AppOrigin origin, CancellationToken ct)
    {
        var author = person == app.Author;
        if (author && origin.Preview)
        {
            return new Sharing.Open(null);
        }

        if (origin.Preview || person.TenantId != app.HouseholdId || proof is not ViewerProof.Assertion { Token: var assertion })
        {
            return author
                ? new Sharing.Open(null, ApprovalReading.Refused)
                : new Sharing.Closed(Ended: person.TenantId != app.HouseholdId);
        }

        switch (await AppSharing.OfAsync(CallHousehold.OfPerson(app.HouseholdId, assertion, households), app, ct))
        {
            case AppSharing.Read { SharedAs: var sharedAs }:
                return author || sharedAs is not null ? new Sharing.Open(sharedAs) : new Sharing.Closed(Ended: true);
            case AppSharing.Unreadable { Cause: var cause }:
                logger.LogWarning(cause, "Could not read household {Household}'s spaces for app {App}", app.HouseholdId, app.Id);
                return author ? new Sharing.Open(null, ApprovalReading.Unreadable) : Sharing.Unchecked.Instance;
            case AppSharing.Refused { Cause: var cause }:
                logger.LogWarning(cause, "The accounts service refused household {Household}'s spaces for app {App}", app.HouseholdId, app.Id);
                return author ? new Sharing.Open(null, ApprovalReading.Refused) : new Sharing.Closed(Ended: false);
            default:
                throw new InvalidOperationException("The spaces are read, unreadable or refused.");
        }
    }

    // What an origin serves: the served commit's root for the published app (nothing until the first
    // publish), its conversation's working files' for a preview, each with the manifest it was written with — the
    // published one's reach, while the app is shared, no more than an owner approved, so every policy,
    // read, write and ask on that origin is granted only that; an approval not read grants no writes.
    private async Task<ServedFiles?> ServedAsync(BuiltApp app, AppOrigin origin, Sharing.Open sharing, CancellationToken ct)
    {
        if (origin.Preview)
        {
            var repository = (await copies.SeenAsync(app, origin.Copy, ct)).Repository;
            var manifestFile = Path.Combine(repository.WorkTree, AppManifest.FileName);
            return File.Exists(manifestFile) && AppManifest.Parse(await File.ReadAllTextAsync(manifestFile, ct)) is
                AppManifestParse.Valid { Manifest: var manifest }
                ? new WorkingTreeFiles(manifest, repository)
                : null;
        }

        return app.PublishedCommit is { } commit && await store.PublishedManifestAsync(app, ct) is { } published
            ? new CommitFiles(sharing switch
            {
                { SharedAs: { } sharedAs } => Granted(published, sharedAs.Approved),
                { Approval: not ApprovalReading.Settled } => published with { Writes = [] },
                _ => published
            }, store.Repository(app), commit, app.PinnedAt(commit))
            : null;
    }

    private static AppManifest Granted(AppManifest manifest, AppReach? approved)
    {
        var granted = AppReach.Of(manifest).Within(approved);
        return manifest with { Reads = granted.Reads, Connect = granted.Connect, Asks = granted.Asks, Writes = granted.Writes };
    }

    private abstract record Sharing
    {
        // SharedAs: the app space sharing the app, none when it is not shared.
        public sealed record Open(HouseholdSpace? SharedAs, ApprovalReading Approval = ApprovalReading.Settled) : Sharing;

        public sealed record Closed(bool Ended) : Sharing;

        public sealed record Unchecked : Sharing
        {
            public static readonly Unchecked Instance = new();
        }
    }
}

// What a viewer is answered of an app's origin.
internal abstract record AppOpening
{
    // Served carries the manifest as this viewer is granted it. Anything but a settled approval is the
    // author's own published app alone.
    public sealed record Open(BuiltApp App, ServedFiles Served, ApprovalReading Approval) : AppOpening;

    // No such app, one this viewer may not open, or nothing served there now: one answer to a page. Ended is
    // what is known to be over, so what was kept for this viewer may go: the app was removed, is no longer
    // shared with them or is another household's. A read that was refused, or an app serving nothing just
    // now, has ended nothing.
    public sealed record Closed(bool Ended) : AppOpening;

    // Whether the app is shared with this viewer could not be read just now.
    public sealed record Unchecked : AppOpening
    {
        public static readonly Unchecked Instance = new();
    }
}

// How an opening came by its approval: read (or none needed, as for the preview), not readable just now, or
// a read the accounts service refused or that the viewer's proof could not ask for.
public enum ApprovalReading
{
    Settled,
    Unreadable,
    Refused
}