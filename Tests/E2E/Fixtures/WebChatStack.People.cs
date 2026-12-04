using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;
using Accounts.Store;
using Domain.DTOs.Channel;

namespace Tests.E2E.Fixtures;

internal sealed partial class WebChatStack
{
    // The account behind an index past the seeded ones is made on first asking: each command is a .NET
    // process started inside the container, about a second.
    public async Task<string> SessionForAsync(int userIndex) => (await SeededAsync(userIndex)).Session;

    public string ElsewhereHousehold { get; private set; } = "";

    // One of the pool, renamed through their own account page, or once the pool is spent made by the
    // service's commands as an operator would.
    public async Task<(string UserId, string Session)> PersonAsync(string name, string role, bool elsewhere = false)
    {
        var wanted = role == "owner" ? Role.Owner : Role.Member;
        if (_pool.TryGetValue((elsewhere, wanted), out var queue) && queue.TryDequeue(out var pooled))
        {
            await RenameAsync(pooled.Session, name);
            return (pooled.Account.UserId, pooled.Session);
        }

        if (elsewhere)
        {
            throw new InvalidOperationException(
                "the second household's pool is spent: raise PooledElsewhere, since the commands make people of the home alone");
        }

        var (_, created) = await AccountsAsync("create-user", "--name", name, "--role", role, "--sugary", "--webchat");
        var user = WhoWasMade().Match(created).Groups["user"].Value;
        var (_, session) = await AccountsAsync("mint-session", "--user", user);
        return (user, session.Trim());
    }

    private async Task RenameAsync(string session, string name)
    {
        using var client = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(WebChatUrl)
        };
        var cookies = $"{SessionCookieName}={session}";
        using var read = new HttpRequestMessage(HttpMethod.Get, "accounts/account");
        read.Headers.Add("Cookie", cookies);
        using var page = await client.SendAsync(read);
        page.EnsureSuccessStatusCode();
        var antiforgery = page.Headers.TryGetValues("Set-Cookie", out var set)
            ? string.Join("; ", set.Select(c => c.Split(';')[0]))
            : "";
        var field = AntiforgeryField().Match(await page.Content.ReadAsStringAsync());
        if (!field.Success)
        {
            throw new InvalidOperationException("the account page carried no antiforgery field");
        }

        using var save = new HttpRequestMessage(HttpMethod.Post, "accounts/account/profile")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["displayName"] = name,
                ["avatarUrl"] = "",
                [field.Groups["name"].Value] = WebUtility.HtmlDecode(field.Groups["value"].Value)
            })
        };
        save.Headers.Add("Cookie", antiforgery.Length > 0 ? $"{cookies}; {antiforgery}" : cookies);
        using var saved = await client.SendAsync(save);
        if (saved.StatusCode != HttpStatusCode.SeeOther)
        {
            // The page answers a fault with no body: what went wrong is in the service's log.
            var log = (await LogOfAsync(_accounts)).Where(e => e.StartsWith("fail:") || e.Contains("Exception")).TakeLast(5);
            throw new InvalidOperationException(
                $"renaming a pooled person answered {(int)saved.StatusCode}: {await saved.Content.ReadAsStringAsync()}\n" +
                string.Join("\n", log));
        }
    }

    private const string SessionCookieName = "ziggurat_session";

    [GeneratedRegex("""<input type="hidden" name="(?<name>[^"]+)" value="(?<value>[^"]*)">""")]
    private static partial Regex AntiforgeryField();

    // A failure is kept in the memoized task and reaches whichever test asks for that index.
    public void Prefetch(int userIndex) =>
        _ = SeededAsync(userIndex).ContinueWith(
            t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    // What a test that reaches an app past the proxy presents to act as that person.
    public async Task<Account> AccountForAsync(int userIndex) => (await SeededAsync(userIndex)).Account;

    private Task<Seeded> SeededAsync(int userIndex) =>
        _sessions.GetOrAdd(userIndex, index => new Lazy<Task<Seeded>>(() => SeedAsync(NameOf(index)))).Value;

    private sealed record Seeded(string Session, Account Account);

    private async Task<Seeded> SeedAsync(string name)
    {
        var (_, created) = await AccountsAsync("create-user", "--name", name, "--sugary", "--webchat");
        var made = WhoWasMade().Match(created);
        var account = new Account(made.Groups["household"].Value, made.Groups["user"].Value);
        var (_, session) = await AccountsAsync("mint-session", "--user", account.UserId);
        return new Seeded(session.Trim(), account);
    }

    // As the operator runs them: docker exec accounts dotnet Accounts.dll <verb>.
    public async Task<(int Exit, string Output)> AccountsAsync(params string[] args)
    {
        var queued = Stopwatch.StartNew();
        await _seeding.WaitAsync();
        E2ETrace.Write("accounts:queued", queued.Elapsed.TotalSeconds, args[0]);
        try
        {
            var result = await E2ETrace.TimeAsync($"accounts:{args[0]}", () => _accounts!.ExecAsync(["dotnet", "Accounts.dll", .. args]));
            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"accounts {string.Join(' ', args)} exited {result.ExitCode}: {result.Stdout}{result.Stderr}");
            }

            return ((int)result.ExitCode, result.Stdout);
        }
        finally
        {
            _seeding.Release();
        }
    }

    [GeneratedRegex(@"user (?<user>[0-9a-f]+), household (?<household>[0-9a-f]+)")]
    private static partial Regex WhoWasMade();
}