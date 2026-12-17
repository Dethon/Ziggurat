using System.Text;
using DotNet.Testcontainers.Containers;

namespace Tests.E2E.Fixtures;

internal sealed partial class WebChatStack
{
    // Whole entries: a multi-line entry is one.
    public Task<IReadOnlyList<string>> AgentLogAsync() => LogOfAsync(_agent);

    public Task<IReadOnlyList<string>> ChannelLogAsync() => LogOfAsync(_mcpChannelSignalR);

    // Every request the stack's model was sent, in the order it was: what a turn asked of it is here alone.
    public IReadOnlyList<Tests.Integration.Fixtures.FakeOpenRouter.Request> ModelRequests => _model?.Requests ?? [];

    private static async Task<IReadOnlyList<string>> LogOfAsync(IContainer? container)
    {
        if (container is null)
        {
            return [];
        }

        var (stdout, stderr) = await container.GetLogsAsync(timestampsEnabled: false);
        var entries = new List<string>();
        foreach (var line in (stdout + stderr).Split('\n'))
        {
            if (entries.Count > 0 && (line.StartsWith(' ') || line.StartsWith('\t')))
            {
                entries[^1] += "\n" + line;
            }
            else if (line.Length > 0)
            {
                entries.Add(line);
            }
        }

        return entries;
    }

    // A file put into the vault, for a test whose model reads it. The vault is a tmpfs, which a copy
    // into the container never reaches (it writes the layer beneath), so the file is copied beside it
    // and copied in from inside (the staged copy is root's, which the server's user cannot remove).
    public async Task PutVaultFileAsync(string vaultPath, byte[] bytes)
    {
        if (_mcpVault is null)
        {
            throw new InvalidOperationException("The vault is not running.");
        }

        var inVault = $"/vault/{vaultPath.TrimStart('/')}";
        var staged = $"/tmp/vault-put-{Guid.NewGuid():N}";
        await _mcpVault.CopyAsync(bytes, staged);
        var moved = await _mcpVault.ExecAsync(
            ["sh", "-c", $"mkdir -p '{Path.GetDirectoryName(inVault)}' && cp '{staged}' '{inVault}'"]);
        if (moved.ExitCode != 0)
        {
            throw new InvalidOperationException($"Putting {inVault} into the vault failed: {moved.Stderr}");
        }
    }

    // Read inside its container: the stack keeps its Redis to itself.
    public async Task<string> RedisAsync(params string[] command)
    {
        if (_redis is null)
        {
            return "";
        }

        var result = await _redis.ExecAsync(["redis-cli", .. command]);
        return result.Stdout + result.Stderr;
    }

    // Testcontainers reports a readiness wait cut short as a bare TimeoutException naming no container.
    private static async Task ReadyAsync(IReadOnlyList<(string Name, Task Started, IContainer Container)> starts)
    {
        try
        {
            await Task.WhenAll(starts.Select(start => start.Started));
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
            var unready = starts.Where(start => !start.Started.IsCompletedSuccessfully).ToList();
            var said = await Task.WhenAll(unready.Select(async start => $"--- {start.Name} ({start.Container.State}):\n{await LogTailAsync(start.Container)}"));
            throw new TimeoutException(
                $"Never ready: {string.Join(", ", unready.Select(start => start.Name))}.\n{string.Join('\n', said)}", e);
        }
    }

    private static async Task<string> LogTailAsync(IContainer container)
    {
        try
        {
            var (stdout, stderr) = await container.GetLogsAsync();
            return string.Join('\n', (stdout + stderr).Split('\n').TakeLast(25));
        }
        catch (Exception e)
        {
            return e.Message;
        }
    }

    private async Task<string> CaddyDiagnosisAsync()
    {
        var said = new StringBuilder();
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            using var answer = await http.GetAsync($"http://127.0.0.1:{_caddyPort}/accounts/sign-in");
            var body = await answer.Content.ReadAsStringAsync();
            said.AppendLine($"From here: {(int)answer.StatusCode} {answer.Headers.Server} {body[..Math.Min(200, body.Length)]}");
        }
        catch (Exception e)
        {
            said.AppendLine($"From here: {e.GetType().Name} {e.Message}");
        }

        foreach (var (name, container) in new[] { ("caddy", _caddy), ("accounts", _accounts) })
        {
            try
            {
                if (name == "caddy" && container is not null)
                {
                    var inside = await container.ExecAsync(["wget", "-S", "-O-", "-T", "5", "http://localhost/accounts/sign-in"]);
                    said.AppendLine($"Inside caddy: exit {inside.ExitCode} {(inside.Stderr + inside.Stdout)[..Math.Min(600, (inside.Stderr + inside.Stdout).Length)]}");
                }

                var (stdout, stderr) = container is null ? ("", "") : await container.GetLogsAsync();
                said.AppendLine($"--- {name} ({container?.State}):\n{string.Join('\n', (stdout + stderr).Split('\n').TakeLast(25))}");
            }
            catch (Exception e)
            {
                said.AppendLine($"--- {name}: {e.Message}");
            }
        }

        return said.ToString();
    }
}