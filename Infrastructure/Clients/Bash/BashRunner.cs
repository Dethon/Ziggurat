using System.ComponentModel;
using System.Diagnostics;
using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using Domain.Tools.Files;

namespace Infrastructure.Clients.Bash;

// The in-process runner: a child of the server, as the server's own user. The container runs the
// launcher-backed one instead (LauncherRunner); this stays for in-process hosts — the integration
// fixtures and the outpost — and both resolve and report the working directory the same way.
public class BashRunner(BashRunnerOptions options) : ICommandRunner, IKeptConversations
{
    // What a command's processes are known by once they have left its shell's tree.
    private const string StartedBy = "ZIGGURAT_COMMAND";
    private const int MaxKillPasses = 5;

    // The sandbox launcher's own (DRAIN_AFTER_KILL, sandbox-runtime/src/unit.rs), kept in step by hand.
    private static readonly TimeSpan _drainAfterKill = TimeSpan.FromSeconds(2);

    private readonly CommandCwd _cwd = new(options.ContainerRoot);

    public async Task<FsResult<FsExecResult>> RunAsync(
        string path, string command, int? timeoutSeconds, CommandSession? session, VfsBridgeGrant? bridge,
        CancellationToken ct)
    {
        // No launcher, so no mount at the names everybody uses: the conversation's own directories
        // are where its command runs, what it calls home and where it is told to keep temporary
        // files, as the file tools reach them.
        var own = session is not null && options.Directories is { } directories
            ? new ConversationDirectories(new PathJail(options.ContainerRoot), directories, session)
            : null;
        if (own is not null)
        {
            Directory.CreateDirectory(own.Workspace.Directory);
            Directory.CreateDirectory(own.Tmp.Directory);
        }

        if (!_cwd.Resolve(own?.OnDisk(path) ?? path).TryGetValue(out var cwd, out var unresolved))
        {
            return new FsResult<FsExecResult>.Err(unresolved);
        }

        var effectiveTimeout = TimeSpan.FromSeconds(CommandCwd.EffectiveTimeoutSeconds(options, timeoutSeconds));

        var psi = new ProcessStartInfo("bash")
        {
            ArgumentList = { "-lc", command },
            WorkingDirectory = cwd,
            // Given and closed at once: the server's own is the terminal an outpost's operator started it in.
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (options.Environment is { } environment)
        {
            psi.Environment.Clear();
            foreach (var (name, value) in environment)
            {
                psi.Environment[name] = value;
            }

            if (own is not null)
            {
                psi.Environment["HOME"] = own.Workspace.Directory;
                psi.Environment["TMPDIR"] = own.Tmp.Directory;
            }
        }

        var mark = Guid.NewGuid().ToString("N");
        psi.Environment[StartedBy] = mark;

        using var process = new Process { StartInfo = psi };
        var sw = Stopwatch.StartNew();
        process.Start();
        process.StandardInput.Close();
        using var standardOutput = process.StandardOutput;
        using var standardError = process.StandardError;

        using var reading = new CancellationTokenSource();
        var stdoutTask = ReadCappedAsync(standardOutput.BaseStream, options.OutputCapBytes, reading.Token);
        var stderrTask = ReadCappedAsync(standardError.BaseStream, options.OutputCapBytes, reading.Token);

        // The streams end the call, not the shell's exit: output something it left running still writes belongs to
        // the call, and the deadline still bounds it.
        var ended = Task.WhenAll(process.WaitForExitAsync(CancellationToken.None), stdoutTask, stderrTask);
        var timedOut = false;
        try
        {
            await ended.WaitAsync(effectiveTimeout, ct);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            timedOut = ex is TimeoutException;
            Kill(process, mark);
            // What the kill could not find may hold the streams open still, and is not waited for.
            await Task.WhenAny(ended, Task.Delay(_drainAfterKill, CancellationToken.None));
            await reading.CancelAsync();
            await ended;
            ct.ThrowIfCancellationRequested();
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        return new FsResult<FsExecResult>.Ok(new FsExecResult
        {
            Stdout = stdout.ToString(),
            Stderr = stderr.ToString(),
            ExitCode = timedOut ? -1 : process.ExitCode,
            TimedOut = timedOut,
            Truncated = stdout.Truncated || stderr.Truncated,
            DurationMs = sw.ElapsedMilliseconds,
            Cwd = own?.Spelled(_cwd.ToRootRelative(cwd)) ?? _cwd.ToRootRelative(cwd)
        });
    }

    // The shell's tree, and whatever has left it for a parent of its own: that still carries the mark in the
    // environment it was started with. Asked again until none is found, since one may start another meanwhile.
    private static void Kill(Process shell, string mark)
    {
        Try(() => shell.Kill(entireProcessTree: true));

        var marked = $"{StartedBy}={mark}";
        for (var pass = 0; pass < MaxKillPasses; pass++)
        {
            var left = Process.GetProcesses().Where(process => Carries(process.Id, marked)).ToList();
            if (left.Count == 0)
            {
                return;
            }

            left.ForEach(process => Try(process.Kill));
        }
    }

    // Another person's process does not say, and one that is gone has nothing to.
    private static bool Carries(int pid, string marked)
    {
        try
        {
            return File.ReadAllText($"/proc/{pid}/environ").Split('\0').Contains(marked);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void Try(Action kill)
    {
        try
        {
            kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException)
        {
            // Already gone.
        }
    }

    private static async Task<CappedOutput> ReadCappedAsync(Stream stream, int capBytes, CancellationToken ct)
    {
        var output = new CappedOutput(capBytes);
        var buffer = new byte[4096];
        try
        {
            while (await stream.ReadAsync(buffer, ct) is > 0 and var read)
            {
                output.Push(buffer.AsSpan(0, read));
            }
        }
        catch (OperationCanceledException)
        {
            // What was read by then is the answer.
        }

        return output;
    }

    // With no launcher there is no session to end: what a conversation has is its two directories,
    // and they are the server's own user's to list and remove.
    public Task<IReadOnlyList<KeptConversation>> ListAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<KeptConversation>>(
        [
            .. Kept().Where(Directory.Exists).SelectMany(Directory.EnumerateDirectories)
                .Select(directory => ConversationKey.TryRead(Path.GetFileName(directory))).OfType<ConversationKey>().Distinct()
                .Select(conversation => new KeptConversation(conversation))
        ]);

    public Task DropAsync(ConversationKey conversation, string? household, CancellationToken ct)
    {
        Kept().Select(store => Path.Combine(store, conversation.Segment)).Where(Directory.Exists).ToList()
            .ForEach(own => Directory.Delete(own, recursive: true));
        return Task.CompletedTask;
    }

    private string[] Kept() => options.Directories is { } directories ? [directories.Workspaces, directories.Tmps] : [];

    // Commands run as the server's own user, so whatever the file tools wrote is already theirs.
    public void Wrote(string fullPath)
    {
    }
}