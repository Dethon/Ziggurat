using Domain.Channels;
using Domain.DTOs.FileSystem;

namespace Domain.Contracts;

public interface ICommandRunner
{
    // `session`: whose command this is and whose workspace it works in, null where the machine is
    // nobody's in particular (an outpost is one person's computer, not a conversation's). `bridge`: the call token the agent
    // minted for this exec, null where it minted none. Both said by every caller, so a new one
    // cannot run a command without deciding. A runner that keeps conversations apart and can serve
    // the other mounts to the command (the launcher's) refuses a command of no conversation and
    // serves the bridge; the in-process one ignores both.
    Task<FsResult<FsExecResult>> RunAsync(
        string path, string command, int? timeoutSeconds, CommandSession? session, VfsBridgeGrant? bridge,
        CancellationToken cancellationToken);

    // A path the server's own file tools just wrote, as a full container path. Where commands run
    // as a user other than the server's (the launcher's), it is handed to that user before the next
    // command, so a command may chmod what a file tool made; a runner with one user ignores it.
    void Wrote(string fullPath);
}