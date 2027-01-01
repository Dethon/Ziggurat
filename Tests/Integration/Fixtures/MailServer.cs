using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Mail;
using Domain.Tools.Mail.Vfs;
using Infrastructure.Agents;
using Infrastructure.Agents.Mcp;
using Mcp.Hosting;
using McpServerMail.Modules;
using McpServerMail.Settings;
using McpServerMail.Store;
using McpServerMail.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using Tests.Integration.McpServers;
using Tests.Unit;

namespace Tests.Integration.Fixtures;

// The mail server booted through its shipped module, on an index of its own, with Outlook and the accounts service stood
// in for. Its upkeep's loop is left out: a test makes a pass itself (CopyAsync), and what a question brings up to date is
// the server's own.
public sealed class MailServer : IAsyncDisposable
{
    public static readonly Account Ana = new("household-home", "user-ana");
    public static readonly Account Bruno = new("household-home", "user-bruno");
    public static readonly Account Neighbour = new("household-next-door", "user-neighbour");

    private static readonly Lazy<Task<byte[]>> _template = new(MigrateTemplateAsync);

    private readonly Func<Func<MailSettings, MailSettings>?, Task<RunningServer>> _boot;
    private readonly string _directory;
    private RunningServer _server;

    private MailServer(
        RunningServer server, Func<Func<MailSettings, MailSettings>?, Task<RunningServer>> boot, FakeGraph graph, StandInLinks links, ShiftedClock clock,
        CapturingLoggerProvider logs, string directory)
    {
        (_server, _boot, Graph, Links, Clock, Logs, _directory) = (server, boot, graph, links, clock, logs, directory);
    }

    public FakeGraph Graph { get; }
    public StandInLinks Links { get; }
    public ShiftedClock Clock { get; }
    internal CapturingLoggerProvider Logs { get; }

    public static async Task<MailServer> StartAsync(
        Func<MailSettings, MailSettings>? configure = null, IReadOnlyDictionary<string, string>? zones = null)
    {
        var directory = ServerDirectory.New("mail");
        Directory.CreateDirectory(directory);
        var graph = await FakeGraph.StartAsync();
        var links = new StandInLinks(graph);
        var clock = new ShiftedClock();
        // What a deployment writes, and whatever this server itself would say with its level turned down.
        var logs = new CapturingLoggerProvider((category, level) =>
            level >= LogLevel.Information || category.StartsWith(nameof(McpServerMail), StringComparison.Ordinal));
        var settings = SettingsIn(directory, graph);
        settings = configure?.Invoke(settings) ?? settings;
        await File.WriteAllBytesAsync(settings.DatabasePath, await _template.Value);
        Task<RunningServer> bootAsync(Func<MailSettings, MailSettings>? changed) => InMemoryMcpServer.StartAsync(collection =>
        {
            Configure(collection, changed?.Invoke(settings) ?? settings, links, clock, zones);
            collection.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        });
        return new MailServer(await bootAsync(null), bootAsync, graph, links, clock, logs, directory);
    }

    public static MailSettings SettingsIn(string directory, FakeGraph graph) => new()
    {
        DatabasePath = Path.Combine(directory, "mail.db"),
        Mcp = McpTestSecret.Gate,
        Outlook = new OutlookSettings { GraphUrl = graph.Url },
        // Whoever links one here is asked about in the same moment.
        Upkeep = new UpkeepSettings { LinkedAge = TimeSpan.Zero }
    };

    // Its own module, then what there is here instead of an accounts service.
    public static void Configure(
        IServiceCollection services, MailSettings settings, StandInLinks links, TimeProvider clock, IReadOnlyDictionary<string, string>? zones = null)
    {
        services.ConfigureMail(settings);
        services.Replace(ServiceDescriptor.Singleton<ILinkedMailboxes>(links));
        services.Replace(ServiceDescriptor.Singleton(clock));
        services.Replace(ServiceDescriptor.Singleton<IHouseholdConfiguration>(new EveryHouseholdIn(
            TimeZoneInfo.FindSystemTimeZoneById("Europe/Madrid"),
            zones: zones?.ToDictionary(z => z.Key, z => TimeZoneInfo.FindSystemTimeZoneById(z.Value)))));
        services.ConfigureDbContext<MailDbContext>(options =>
            options.ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)));
        services.Remove(services.Single(d =>
            d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(MailUpkeepLoop)));
    }

    // Ended and begun again, on the index it had.
    public async Task RestartAsync(Func<MailSettings, MailSettings>? configure = null)
    {
        await _server.DisposeAsync();
        _server = await _boot(configure);
    }

    public string Endpoint => _server.Endpoint;

    // The mounts as a session finds them.
    public async Task<IVirtualFileSystemRegistry> MountsAsync()
    {
        var registry = new VirtualFileSystemRegistry();
        await Discovery.MountAsync(registry, _server.Client);
        return registry;
    }

    // The mount as the agent holds it.
    internal IFileSystemBackend Mount => new McpFileSystemBackend(_server.Client, MailFileSystem.Name, advertisedOperations: null);

    public T Service<T>() where T : notnull => _server.App.Services.GetRequiredService<T>();

    // Every mailbox linked now, copied to its end.
    public Task CopyAsync() => Service<MailUpkeep>().PassAsync(CancellationToken.None);

    // Everything the index holds, whosever it is.
    public async Task<(int Mailboxes, int Folders, int Messages)> KeptAsync()
    {
        await using var db = await Service<IDbContextFactory<MailDbContext>>().CreateDbContextAsync();
        return (await db.Mailboxes.IgnoreQueryFilters().CountAsync(), await db.Folders.IgnoreQueryFilters().CountAsync(),
            await db.Messages.IgnoreQueryFilters().CountAsync());
    }

    // Every file of the server's own, as text.
    public async Task<IReadOnlyList<string>> KeptOnDiskAsync()
    {
        while (true)
        {
            try
            {
                return await Task.WhenAll(Directory.GetFiles(_directory, "*", SearchOption.AllDirectories).Select(async file =>
                {
                    await using var open = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(open, Encoding.UTF8);
                    return await reader.ReadToEndAsync();
                }));
            }
            catch (FileNotFoundException)
            {
                // SQLite put its log into the database and removed it since the files were listed: that has it all now.
            }
        }
    }

    public Task<JsonNode> GlobAsync(string path, string pattern, Account? person = null) =>
        CallAsync("fs_glob", new() { ["basePath"] = path, ["pattern"] = pattern }, TurnOf(person ?? Ana));

    public async Task<IReadOnlyList<string>> ListAsync(string path, string pattern, Account? person = null)
    {
        var answer = await GlobAsync(path, pattern, person);
        return answer["entries"] is { } entries
            ? [.. entries.AsArray().Select(entry => entry!.GetValue<string>())]
            : throw new InvalidOperationException($"glob failed: {answer.ToJsonString()}");
    }

    public Task<JsonNode> InfoAsync(string path, Account? person = null) =>
        CallAsync("fs_info", new() { ["path"] = path }, TurnOf(person ?? Ana));

    public Task<JsonNode> QueryAsync(string sql, Account? person = null) =>
        CallAsync("fs_query", new() { ["path"] = "/", ["sql"] = sql }, TurnOf(person ?? Ana));

    public async Task<IReadOnlyList<string>> RowsAsync(string sql, Account? person = null)
    {
        var answer = await QueryAsync(sql, person);
        return answer["rows"] is { } rows
            ? [.. rows.AsArray().Select(row => string.Join(" | ", row!.AsArray().Select(cell => cell?.ToString() ?? "")))]
            : throw new InvalidOperationException($"query failed: {answer.ToJsonString()}");
    }

    // A whole text file, as it is written.
    public async Task<string> TextAsync(string path) => Encoding.UTF8.GetString(await BytesAsync(path));

    public Task<JsonNode> ReadAsync(string path, Account? person = null) =>
        CallAsync("fs_read", new() { ["path"] = path }, TurnOf(person ?? Ana));

    public Task<JsonNode> SearchAsync(
        string words, string? directory = null, string? file = null, bool regex = false, string? filePattern = null, int maxResults = 50,
        bool filesOnly = false) =>
        CallAsync("fs_search", new()
        {
            ["query"] = words, ["regex"] = regex, ["path"] = file, ["directoryPath"] = directory, ["filePattern"] = filePattern,
            ["maxResults"] = maxResults, ["contextLines"] = 0, ["outputMode"] = filesOnly ? "FilesOnly" : "Content"
        }, TurnOf(Ana));

    // One action file run in a mailbox's directory.
    public Task<JsonNode> ExecAsync(string command, string path = "/outlook", Account? person = null, int? timeout = null) =>
        CallAsync("fs_exec", new() { ["path"] = path, ["command"] = command, ["timeoutSeconds"] = timeout }, TurnOf(person ?? Ana));

    // What it answered, where it did as it was told.
    public async Task<JsonNode> RunAsync(string command)
    {
        var ran = await ExecAsync(command);
        return ran["exitCode"]?.GetValue<int>() == 0
            ? JsonNode.Parse(ran["stdout"]!.GetValue<string>())!
            : throw new InvalidOperationException(ran.ToJsonString());
    }

    public Task<JsonNode> MoveAsync(string from, string to) => CallAsync("fs_move", new()
    {
        ["sourcePath"] = from, ["destinationPath"] = to, ["overwrite"] = false, ["createDirectories"] = true
    }, TurnOf(Ana));

    // Many at once, as the agent's move has the mount make it: `to` is under folders/.
    public Task<JsonNode> MoveManyAsync(string to, string? where = null, string[]? patterns = null, string from = "/outlook/folders") =>
        CallAsync("fs_move_matching", new()
        {
            ["sourcePath"] = from, ["destinationPath"] = $"/outlook/folders/{to}", ["patterns"] = patterns ?? [], ["where"] = where
        }, TurnOf(Ana));

    public Task<JsonNode> MakeFolderAsync(string path) =>
        CallAsync("fs_make_directory", new() { ["path"] = $"/outlook/folders/{path}/" }, TurnOf(Ana));

    // The command that puts back what an answer says was done.
    public static string UndoIn(JsonNode answer) =>
        answer["note"]!.GetValue<string>() is var note ? note[note.IndexOf("./undo", StringComparison.Ordinal)..].Split(" in ")[0] : "";

    public Task<JsonNode> RemoveAsync(string path) => CallAsync("fs_delete", new() { ["path"] = path }, TurnOf(Ana));

    // The directory of the one message whose subject has these words.
    public async Task<string> DirectoryAsync(string subject)
    {
        var rows = await RowsAsync($"select path from messages where subject like '%{subject}%'");
        return rows.Single()["/mail".Length..];
    }

    public async Task<byte[]> BytesAsync(string path)
    {
        var bytes = new List<byte>();
        for (var ended = false; !ended;)
        {
            var part = await CallAsync("fs_blob_read", new() { ["path"] = path, ["offset"] = bytes.Count }, TurnOf(Ana));
            bytes.AddRange(Convert.FromBase64String(
                part["contentBase64"]?.GetValue<string>() ?? throw new InvalidOperationException(part.ToJsonString())));
            ended = part["eof"]!.GetValue<bool>();
        }

        return [.. bytes];
    }

    public async Task<JsonNode> CallAsync(string tool, Dictionary<string, object?> arguments, ConversationContext? turn)
    {
        var result = await _server.Client.CallToolAsync(new CallToolRequestParams
        {
            Name = tool,
            Arguments = arguments.ToDictionary(a => a.Key, a => JsonSerializer.SerializeToElement(a.Value)),
            Meta = turn is null
                ? null
                : new JsonObject
                {
                    [ChannelProtocol.ConversationContextMetaKey] = JsonSerializer.SerializeToNode(turn, ChannelProtocol.SerializerOptions)
                }
        });
        return JsonNode.Parse(string.Join("", result.Content.OfType<TextContentBlock>().Select(c => c.Text)))!;
    }

    public static ConversationContext TurnOf(Account person) => new(
        "jonas", "conversation-1", person.UserId, new ReplyTarget("signalr", "conversation-1"),
        Principal: new Principal("signalr", person.UserId, person));

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        await Graph.DisposeAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, recursive: true);
    }

    private static async Task<byte[]> MigrateTemplateAsync()
    {
        var directory = ServerDirectory.New("mail");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "mail.db");
        try
        {
            await using (var services = new ServiceCollection()
                             .AddDbContextFactory<MailDbContext>(options => options.UseSqlite($"Data Source={path}"))
                             .BuildServiceProvider())
            {
                await MailDatabase.MigrateAsync(services.GetRequiredService<IDbContextFactory<MailDbContext>>(), CancellationToken.None);
            }

            SqliteConnection.ClearAllPools();
            return await File.ReadAllBytesAsync(path);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }
}

// The machine's time, and as much later as a test says.
// It never steps back, as the machine's own may: what was read a moment ago would be due again, and take the failure a
// test left for something else.
public sealed class ShiftedClock : TimeProvider
{
    private readonly DateTimeOffset _began = System.GetUtcNow();
    private readonly long _since = System.GetTimestamp();
    private long _later;

    public override DateTimeOffset GetUtcNow() => _began + System.GetElapsedTime(_since) + TimeSpan.FromTicks(Interlocked.Read(ref _later));

    public void Advance(TimeSpan by) => Interlocked.Add(ref _later, by.Ticks);
}

// The accounts service's part: who linked what, and a token that opens it.
public sealed class StandInLinks(FakeGraph graph) : ILinkedMailboxes
{
    private readonly Lock _gate = new();
    private readonly List<LinkedMailbox> _linked = [];
    private readonly Dictionary<string, GraphMailbox> _mailboxes = new(StringComparer.Ordinal);
    private MailboxRefusal? _refusing;

    public bool Away { get; set; }

    // The tokens lent open nothing at Outlook.
    public bool LendsNothingThatOpens { get; set; }

    public int Lent { get; private set; }

    public string LastToken { get; private set; } = "";

    public MailboxAccessQuery? LastQuery { get; private set; }

    // No mailbox is lent a way into any more.
    public void Refuse(MailboxRefusal? reason) => _refusing = reason;

    public (LinkedMailbox Link, GraphMailbox Mailbox) Link(
        Account person, string address = "ana@outlook.example", GraphMailbox? mailbox = null)
    {
        lock (_gate)
        {
            var link = new LinkedMailbox($"link-{_mailboxes.Count + 1}", person.TenantId, person.UserId, MailProviders.Outlook, address);
            _linked.Add(link);
            return (link, _mailboxes[link.Id] = mailbox ?? new GraphMailbox());
        }
    }

    public void Unlink(LinkedMailbox link)
    {
        lock (_gate)
        {
            _linked.RemoveAll(l => l.Id == link.Id);
        }
    }

    public void Change(LinkedMailbox link)
    {
        lock (_gate)
        {
            _linked[_linked.FindIndex(l => l.Id == link.Id)] = link;
        }
    }

    public Task<IReadOnlyList<LinkedMailbox>> AllAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            return Away ? throw AccountsAway.Failure() : Task.FromResult<IReadOnlyList<LinkedMailbox>>([.. _linked]);
        }
    }

    public Task<MailboxAccess> AccessAsync(MailboxAccessQuery query, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_refusing is { } reason)
            {
                throw new MailboxRefusedException(reason);
            }

            LastQuery = query;
            var link = _linked.Single(l =>
                l.Id == query.MailboxId && l.UserId == query.UserId && l.HouseholdId == query.HouseholdId);
            LastToken = $"token-{++Lent}-of-{link.Id}";
            if (!LendsNothingThatOpens)
            {
                graph.Admit(LastToken, _mailboxes[link.Id]);
            }

            return Task.FromResult(new MailboxAccess(link.Provider) { Token = new MailboxToken(LastToken, 3599) });
        }
    }
}