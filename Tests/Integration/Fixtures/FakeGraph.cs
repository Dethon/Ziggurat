using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;

namespace Tests.Integration.Fixtures;

// Microsoft Graph's mail answered in process, as a personal account was seen to answer on 2026-12-31: changes newest first,
// 512 to a page at most, a changed message as what changed alone, one that left as @removed, and an id that survives a move
// only when the immutable one is asked for. Each mailbox is opened by the tokens it was given (Admit).
public sealed class FakeGraph : IAsyncDisposable
{
    private const int MostAPage = 512;

    private readonly ConcurrentDictionary<string, GraphMailbox> _tokens = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _asked = new();
    private WebApplication _app = null!;
    private int _port;

    public string Url => $"http://127.0.0.1:{_port}/v1.0/";

    // Every path asked for, in order.
    public IReadOnlyList<string> Asked => [.. _asked];

    // What the next requests are answered instead: how many of them, with which status and wait. Asked once `after` more
    // were served.
    public (int After, int Times, HttpStatusCode Status, int? RetryAfter) Failing { get; set; }

    // Answers wait for this.
    public Task Holding { get; set; } = Task.CompletedTask;

    public static async Task<FakeGraph> StartAsync()
    {
        var fake = new FakeGraph();
        (fake._port, fake._app) = await TestPort.StartWebAsync(port =>
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, port));
            var app = builder.Build();
            app.MapGet("/v1.0/me/mailFolders/delta", (HttpContext http, CancellationToken ct) => fake.AnswerAsync(http, fake.Folders, ct));
            app.MapGet("/v1.0/me/mailFolders/{folder}/messages/delta", (HttpContext http, string folder, CancellationToken ct) =>
                fake.AnswerAsync(http, mailbox => fake.Changes(http, mailbox, folder), ct));
            return app;
        });
        return fake;
    }

    public void Admit(string token, GraphMailbox mailbox) => _tokens[token] = mailbox;

    public void Refuse(string token) => _tokens.TryRemove(token, out _);

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        TestPort.Release(_port);
    }

    private async Task<IResult> AnswerAsync(HttpContext http, Func<GraphMailbox, IResult> served, CancellationToken ct)
    {
        _asked.Enqueue(http.Request.Path + http.Request.QueryString);
        await Holding.WaitAsync(ct);
        if (Failing is { Times: > 0 } failing)
        {
            if (failing.After > 0)
            {
                Failing = failing with { After = failing.After - 1 };
            }
            else
            {
                Failing = failing with { Times = failing.Times - 1 };
                if (failing.RetryAfter is { } wait)
                {
                    http.Response.Headers.RetryAfter = wait.ToString(CultureInfo.InvariantCulture);
                }

                return Error((int)failing.Status, "Failing");
            }
        }

        return _tokens.TryGetValue(http.Request.Headers.Authorization.ToString().Replace("Bearer ", ""), out var mailbox)
            ? served(mailbox)
            : Error(StatusCodes.Status401Unauthorized, "InvalidAuthenticationToken");
    }

    private IResult Folders(GraphMailbox mailbox) => Results.Json(new Dictionary<string, object?>
    {
        ["value"] = mailbox.Folders.Select(folder => new
        {
            id = folder.Id,
            displayName = folder.Name,
            parentFolderId = folder.ParentId ?? "the-root",
            wellKnownName = folder.WellKnownName
        }),
        ["@odata.deltaLink"] = $"{Url}me/mailFolders/delta?$deltatoken=folders"
    });

    private IResult Changes(HttpContext http, GraphMailbox mailbox, string folder)
    {
        var asked = QueryHelpers.ParseQuery(http.Request.QueryString.Value);
        var prefer = http.Request.Headers["Prefer"].ToString();
        if (mailbox.Folders.All(f => f.Id != folder))
        {
            return Error(StatusCodes.Status404NotFound, "ErrorItemNotFound");
        }

        // The size of a message cannot be asked of its changes.
        if (asked.ContainsKey("$expand"))
        {
            return Error(StatusCodes.Status400BadRequest, "BadRequest");
        }

        var size = prefer.Split("odata.maxpagesize=") is [_, var most, ..]
            ? Math.Min(int.Parse(most, CultureInfo.InvariantCulture), MostAPage)
            : 10;
        var immutable = prefer.Contains("IdType=\"ImmutableId\"", StringComparison.Ordinal);
        var page = asked.TryGetValue("$skiptoken", out var skip) ? mailbox.Next(skip.ToString(), size)
            : asked.TryGetValue("$deltatoken", out var since) ? mailbox.Since(folder, since.ToString(), size)
            : mailbox.Everything(folder, size);
        return page is null
            ? Error(StatusCodes.Status400BadRequest, "BadRequest")
            : Results.Json(new Dictionary<string, object?>
            {
                ["value"] = page.Value.Entries.Select(entry => immutable
                    ? entry
                    : entry.ToDictionary(p => p.Key, p => p.Key == "id" ? $"{folder}/{p.Value}" : p.Value)),
                [page.Value.IsLast ? "@odata.deltaLink" : "@odata.nextLink"] =
                    $"{Url}me/mailFolders/{folder}/messages/delta?${(page.Value.IsLast ? "deltatoken" : "skiptoken")}={page.Value.Token}"
            });
    }

    private static IResult Error(int status, string code) => Results.Json(new { error = new { code, message = "" } }, statusCode: status);
}

public sealed record GraphFolder(string Id, string Name, string? ParentId, string? WellKnownName);

// One mailbox, changed by a test as its person changes it in Outlook.
public sealed class GraphMailbox
{
    private readonly Lock _gate = new();
    private readonly List<GraphFolder> _folders =
    [
        new("f-inbox", "Bandeja de entrada", null, "inbox"),
        new("f-drafts", "Borradores", null, "drafts"),
        new("f-sent", "Elementos enviados", null, "sentitems"),
        new("f-archive", "Archivo", null, "archive"),
        new("f-junk", "Correo no deseado", null, "junkemail"),
        new("f-deleted", "Elementos eliminados", null, "deleteditems")
    ];
    private readonly Dictionary<string, Kept> _messages = new(StringComparer.Ordinal);
    private readonly List<(string Folder, string Id, string? Field)> _log = [];
    private readonly Dictionary<string, (IReadOnlyList<Dictionary<string, object?>> Left, int Since)> _pages = new(StringComparer.Ordinal);
    private int _epoch;
    private int _received;

    public IReadOnlyList<GraphFolder> Folders
    {
        get
        {
            lock (_gate)
            {
                return [.. _folders];
            }
        }
    }

    public string AddFolder(string name, string? parent = null)
    {
        lock (_gate)
        {
            var folder = new GraphFolder($"f-{_folders.Count}", name, parent, null);
            _folders.Add(folder);
            return folder.Id;
        }
    }

    public void RemoveFolder(string id)
    {
        lock (_gate)
        {
            _folders.RemoveAll(folder => folder.Id == id);
        }
    }

    public string Receive(
        string subject, DateTimeOffset at, string from = "Iberdrola <Facturas@iberdrola.example>", string folder = "f-inbox",
        string to = "Ana <ana@outlook.example>", string thread = "", bool read = false, bool attachments = false)
    {
        lock (_gate)
        {
            var id = $"m-{++_received}";
            _messages[id] = new Kept(folder, new Dictionary<string, object?>
            {
                ["id"] = id,
                ["parentFolderId"] = folder,
                ["conversationId"] = thread.Length == 0 ? $"thread of {id}" : thread,
                ["receivedDateTime"] = at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                ["from"] = Address(from),
                ["toRecipients"] = to.Split(", ", StringSplitOptions.RemoveEmptyEntries).Select(Address).ToArray(),
                ["ccRecipients"] = Array.Empty<object>(),
                ["subject"] = subject,
                ["isRead"] = read,
                ["flag"] = new { flagStatus = "notFlagged" },
                ["isDraft"] = folder == "f-drafts",
                ["hasAttachments"] = attachments,
                ["importance"] = "normal",
                ["categories"] = Array.Empty<string>()
            }, at);
            _log.Add((folder, id, null));
            return id;
        }
    }

    public void Mark(string id, bool read)
    {
        lock (_gate)
        {
            _messages[id].Fields["isRead"] = read;
            _log.Add((_messages[id].Folder, id, "isRead"));
        }
    }

    public void Move(string id, string folder)
    {
        lock (_gate)
        {
            var kept = _messages[id];
            _log.Add((kept.Folder, id, null));
            _messages[id] = kept with { Folder = folder };
            kept.Fields["parentFolderId"] = folder;
            _log.Add((folder, id, null));
        }
    }

    public void Erase(string id)
    {
        lock (_gate)
        {
            _log.Add((_messages[id].Folder, id, null));
            _messages.Remove(id);
        }
    }

    // Outlook forgets where everybody had read to.
    public void LoseCursors()
    {
        lock (_gate)
        {
            _epoch++;
            _pages.Clear();
        }
    }

    internal (IReadOnlyList<Dictionary<string, object?>> Entries, string Token, bool IsLast)? Everything(string folder, int size)
    {
        lock (_gate)
        {
            return Page([.. _messages.Values.Where(m => m.Folder == folder).OrderByDescending(m => m.At).Select(m => m.Fields)],
                _log.Count, size);
        }
    }

    internal (IReadOnlyList<Dictionary<string, object?>> Entries, string Token, bool IsLast)? Since(string folder, string token, int size)
    {
        lock (_gate)
        {
            if (token.Split('.') is not [var epoch, var at] || epoch != $"{_epoch}" || !int.TryParse(at, out var since))
            {
                return null;
            }

            var changed = _log.Skip(since).Where(entry => entry.Folder == folder).GroupBy(entry => entry.Id).Select(entries =>
                !_messages.TryGetValue(entries.Key, out var message) || message.Folder != folder
                    ? new Dictionary<string, object?> { ["id"] = entries.Key, ["@removed"] = new { reason = "deleted" } }
                    : entries.Any(entry => entry.Field is null)
                        ? message.Fields
                        : message.Fields.Where(field => field.Key is "id" or "parentFolderId" || entries.Any(e => e.Field == field.Key))
                            .ToDictionary());
            return Page([.. changed], _log.Count, size);
        }
    }

    internal (IReadOnlyList<Dictionary<string, object?>> Entries, string Token, bool IsLast)? Next(string token, int size)
    {
        lock (_gate)
        {
            return _pages.TryGetValue(token, out var page) ? Page(page.Left, page.Since, size) : null;
        }
    }

    private (IReadOnlyList<Dictionary<string, object?>>, string, bool) Page(
        IReadOnlyList<Dictionary<string, object?>> entries, int since, int size)
    {
        if (entries.Count <= size)
        {
            return (entries, $"{_epoch}.{since}", true);
        }

        var token = Guid.NewGuid().ToString("N");
        _pages[token] = ([.. entries.Skip(size)], since);
        return ([.. entries.Take(size)], token, false);
    }

    private static object Address(string written) => written.Split(" <") is [var name, var address]
        ? new { emailAddress = new { name, address = address.TrimEnd('>') } }
        : new { emailAddress = new { name = "", address = written } };

    private sealed record Kept(string Folder, Dictionary<string, object?> Fields, DateTimeOffset At);
}