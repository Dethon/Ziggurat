using Domain.DTOs.Channel;
using McpServerApps.Checks;

namespace McpServerApps.Store;

// An app's files as one conversation sees them, with what its checks saw of them: its own working copy's, or, where it
// has none, the shared ones (WorkingCopies says which).
public sealed record WorkingFiles(AppRepository Repository, string ChecksDirectory, string PassesFile, WorkingCopy? Copy = null)
{
    // What the last check of these files saw.
    public string LatestCheck => Path.Combine(ChecksDirectory, AppChecks.LatestDirectory);
}

// A conversation's own working files of a published app, as they are kept beside them.
public sealed record WorkingCopy
{
    // What the conversation's preview is addressed by and another conversation names it by (WorkingCopyName).
    public required string Name { get; init; }

    public required ConversationRef Conversation { get; init; }

    // The served commit these files were made from, or last updated to. Another one served since is somebody else's
    // work, which a publish of these files would take away.
    public required string Base { get; init; }

    // The files the last update left conflict marks in, by their path from the app's root.
    public IReadOnlyList<string> Marked { get; init; } = [];
}