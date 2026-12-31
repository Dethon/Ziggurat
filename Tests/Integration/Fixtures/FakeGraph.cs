using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Tests.Integration.Fixtures;

// Microsoft Graph's mail answered in process, as a personal account was seen to answer on 2026-12-31: changes newest first,
// 512 to a page at most, a changed message as what changed alone, one that left as @removed, and an id that survives a move
// only when the immutable one is asked for. A change asked for nothing back is answered with nothing (204). A search answers the newest 275 and says nothing of there being more, and the size
// of an attachment counts more than its bytes. Each mailbox is opened by the tokens it was given (Admit).
public sealed class FakeGraph : IAsyncDisposable
{
    private const int MostAPage = 512;
    private const int MostFound = 275;

    private readonly ConcurrentDictionary<string, GraphMailbox> _tokens = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _asked = new();
    private readonly ConcurrentQueue<int> _batches = new();
    private readonly ConcurrentDictionary<string, Upload> _uploads = new(StringComparer.Ordinal);
    private WebApplication _app = null!;
    private int _port;
    private readonly Lock _underGate = new();
    private int _under;

    public string Url => $"http://127.0.0.1:{_port}/v1.0/";

    // Every address asked for, in order, on its own or inside a batch.
    public IReadOnlyList<string> Asked => [.. _asked];

    // The most requests there were at once.
    public int MostAtOnce { get; private set; }

    // How many calls each batch held.
    public IReadOnlyList<int> Batches => [.. _batches];

    // What the next requests are answered instead: how many of them, with which status and wait. Asked once `after` more
    // were served.
    public (int After, int Times, HttpStatusCode Status, int? RetryAfter) Failing { get; set; }

    // The next batches are put off whole, none of their calls run.
    public (int Times, int RetryAfter) RefusingBatches { get; set; }

    // The next parts of a file are half taken, and answered to come later.
    public int UploadsPutOff { get; set; }

    // Whatever is asked to be changed is not, and answered so.
    public HttpStatusCode? FailingChanges { get; set; }

    // The next change to an address with this in it is made, and answered as if nobody knew.
    public string? LosingAnswersTo { get; set; }

    // The next requests that change something do change it, and their answers are lost on the way.
    public int LosingAnswers { get; set; }

    // What was asked is done and its answer waits for this.
    public Task HoldingAnswers { get; set; } = Task.CompletedTask;

    // Requests wait for this before anything is done.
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
            app.Use(async (_, next) =>
            {
                lock (fake._underGate)
                {
                    fake.MostAtOnce = Math.Max(fake.MostAtOnce, ++fake._under);
                }

                try
                {
                    await next();
                }
                finally
                {
                    lock (fake._underGate)
                    {
                        fake._under--;
                    }
                }
            });
            app.MapMethods("/upload/{session}", ["GET", "PUT"],
                (string session, HttpContext http, CancellationToken ct) => fake.UploadAsync(session, http, ct));
            app.MapMethods("/v1.0/{**rest}", ["GET", "POST", "PATCH", "DELETE"],
                (HttpContext http, CancellationToken ct) => fake.AnswerAsync(http, ct));
            app.MapPost("/v1.0/$batch", (HttpContext http, CancellationToken ct) => fake.AnswerBatchAsync(http, ct));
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

    private async Task<IResult> AnswerAsync(HttpContext http, CancellationToken ct)
    {
        await Holding.WaitAsync(ct);
        var method = http.Request.Method;
        var asked = method is "GET" or "DELETE" || http.Request.ContentLength is 0 ? null : await http.Request.ReadFromJsonAsync<JsonObject>(ct);
        var answer = Serve(MailboxOf(http), method, http.Request.Path + http.Request.QueryString, http.Request.Headers["Prefer"].ToString(), asked,
            http.Request.Headers.IfMatch.ToString());
        await HoldingAnswers.WaitAsync(ct);
        return Written(http, answer, isChange: method != "GET");
    }

    // Its calls in turn where each waits for the one before, one that failed leaving the next not run. Those that wait for
    // none run side by side, and Outlook puts off all but about four of them. The answers come in no order worth keeping.
    private async Task<IResult> AnswerBatchAsync(HttpContext http, CancellationToken ct)
    {
        await Holding.WaitAsync(ct);
        if (RefusingBatches is { Times: > 0 } refusing)
        {
            RefusingBatches = refusing with { Times = refusing.Times - 1 };
            return Written(http, Error(StatusCodes.Status429TooManyRequests, "TooManyRequests", refusing.RetryAfter));
        }

        if (MailboxOf(http) is not { } mailbox)
        {
            return Written(http, Error(StatusCodes.Status401Unauthorized, "InvalidAuthenticationToken"));
        }

        var calls = (await http.Request.ReadFromJsonAsync<JsonObject>(ct))!["requests"]!.AsArray().Select(call => call!).ToList();
        _batches.Enqueue(calls.Count);
        if (calls.Count > 20)
        {
            return Written(http, Error(StatusCodes.Status400BadRequest, "BadRequest"));
        }

        var statuses = new Dictionary<string, int>(StringComparer.Ordinal);
        var sideBySide = 0;
        var answers = new List<object>();
        foreach (var call in calls)
        {
            var id = call["id"]!.GetValue<string>();
            var waitsFor = call["dependsOn"]?.AsArray().Select(one => one!.GetValue<string>()).ToList() ?? [];
            var answer = waitsFor.Any(one => statuses[one] >= 400) ? Error(StatusCodes.Status424FailedDependency, "FailedDependency")
                : waitsFor.Count == 0 && ++sideBySide > 4 ? Error(StatusCodes.Status429TooManyRequests, "ApplicationThrottled", 5)
                : Serve(mailbox, call["method"]!.GetValue<string>(), "/v1.0" + call["url"]!.GetValue<string>(),
                    call["headers"]?["Prefer"]?.GetValue<string>() ?? "",
                    // Outlook reads a body only where it is told what it is.
                    call["headers"]?["Content-Type"]?.GetValue<string>() == "application/json" ? call["body"]?.AsObject() : null,
                    call["headers"]?["If-Match"]?.GetValue<string>() ?? "");
            statuses[id] = answer.Status;
            answers.Add(new
            {
                id,
                status = answer.Status,
                headers = answer.RetryAfter is { } wait
                    ? new Dictionary<string, string> { ["Retry-After"] = wait.ToString(CultureInfo.InvariantCulture) }
                    : [],
                // Bytes inside a batch are written as text.
                body = answer.Body is byte[] bytes ? Convert.ToBase64String(bytes) : answer.Body
            });
        }

        await HoldingAnswers.WaitAsync(ct);
        answers.Reverse();
        return Written(http, new Answer(StatusCodes.Status200OK, new { responses = answers }),
            isChange: calls.Any(call => call["method"]!.GetValue<string>() != "GET"));
    }

    // A part of a file, at the address its session was given: whoever has that needs no token, and Outlook refuses one with it.
    // The next parts are put off instead, `UploadsPutOff` of them, half of each taken all the same.
    private async Task<IResult> UploadAsync(string session, HttpContext http, CancellationToken ct)
    {
        _asked.Enqueue($"{http.Request.Method} /upload");
        if (http.Request.Headers.Authorization.Count > 0 || !_uploads.TryGetValue(session, out var upload))
        {
            return Written(http, Error(http.Request.Headers.Authorization.Count > 0 ? StatusCodes.Status401Unauthorized : StatusCodes.Status404NotFound, "x"));
        }

        if (http.Request.Method == "PUT")
        {
            using var part = new MemoryStream();
            await http.Request.Body.CopyToAsync(part, ct);
            var range = http.Request.Headers.ContentRange.ToString();
            if (range != $"bytes {upload.Bytes.Count}-{upload.Bytes.Count + part.Length - 1}/{upload.Size}" || part.Length > 4 * 1024 * 1024)
            {
                return Written(http, Error(StatusCodes.Status416RangeNotSatisfiable, "ErrorInvalidRange"));
            }

            if (UploadsPutOff > 0)
            {
                UploadsPutOff--;
                upload.Bytes.AddRange(part.ToArray()[..(int)(part.Length / 2)]);
                return Written(http, Error(StatusCodes.Status503ServiceUnavailable, "x", 1));
            }

            upload.Bytes.AddRange(part.ToArray());
            if (upload.Bytes.Count == upload.Size)
            {
                _uploads.TryRemove(session, out _);
                upload.Mailbox.Attach(upload.Message, new GraphFile(upload.Name, [.. upload.Bytes]) { MediaType = upload.MediaType });
                return Results.StatusCode(StatusCodes.Status201Created);
            }
        }

        return Written(http, new Answer(StatusCodes.Status200OK, new { nextExpectedRanges = new[] { $"{upload.Bytes.Count}-" } }));
    }

    private sealed record Upload(GraphMailbox Mailbox, string Message, string Name, string MediaType, int Size)
    {
        public List<byte> Bytes { get; } = [];
    }

    private Answer Serve(GraphMailbox? mailbox, string method, string address, string prefer, JsonObject? body, string version)
    {
        _asked.Enqueue(address);
        if (LosingAnswersTo is { } lost && method != "GET" && address.Contains(lost, StringComparison.Ordinal))
        {
            LosingAnswersTo = null;
            Serve(mailbox, method, address, prefer, body, version);
            return Error(StatusCodes.Status504GatewayTimeout, "Lost");
        }

        if (Failing is { Times: > 0 } failing)
        {
            if (failing.After > 0)
            {
                Failing = failing with { After = failing.After - 1 };
            }
            else
            {
                Failing = failing with { Times = failing.Times - 1 };
                return Error((int)failing.Status, "Failing", failing.RetryAfter);
            }
        }

        var (path, query) = address.Split('?', 2) is [var before, var after] ? (before, after) : (address, "");
        return mailbox switch
        {
            null => Error(StatusCodes.Status401Unauthorized, "InvalidAuthenticationToken"),
            { HasNoMailbox: true } => Error(StatusCodes.Status404NotFound, "MailboxNotEnabledForRESTAPI"),
            _ when method != "GET" && FailingChanges is { } failure => Error((int)failure, "Failing"),
            _ when method != "GET" => Change(
                mailbox, method, [.. path.Split('/', StringSplitOptions.RemoveEmptyEntries)[1..].Select(Uri.UnescapeDataString)], prefer, body,
                version),
            _ => path.Split('/', StringSplitOptions.RemoveEmptyEntries)[1..] switch
            {
                ["me", "mailFolders", "delta"] => Folders(mailbox),
                ["me", "contacts"] => ContactsOf(mailbox, folder: null, QueryHelpers.ParseQuery(query)),
                ["me", "contactFolders"] => ContactFolders(mailbox, parent: null),
                ["me", "contactFolders", var folder, "contacts"] => ContactsOf(mailbox, Uri.UnescapeDataString(folder), QueryHelpers.ParseQuery(query)),
                ["me", "contactFolders", var folder, "childFolders"] => ContactFolders(mailbox, Uri.UnescapeDataString(folder)),
                ["me", "mailFolders", "inbox", "messageRules"] => new Answer(StatusCodes.Status200OK, new { value = mailbox.Rules }),
                ["me", "messages"] => Found(mailbox, null, QueryHelpers.ParseQuery(query)),
                ["me", "mailFolders", var folder, "messages"] =>
                    Found(mailbox, Uri.UnescapeDataString(folder), QueryHelpers.ParseQuery(query)),
                ["me", "messages", var message] =>
                    Text(mailbox, Uri.UnescapeDataString(message), QueryHelpers.ParseQuery(query).ContainsKey("$expand")),
                ["me", "messages", var message, "attachments", .. var attachment] =>
                    Attached(mailbox, Uri.UnescapeDataString(message), [.. attachment.Select(Uri.UnescapeDataString)]),
                ["me", "mailFolders", var folder, "messages", "delta"] =>
                    Changes(mailbox, Uri.UnescapeDataString(folder), QueryHelpers.ParseQuery(query), prefer),
                _ => Error(StatusCodes.Status400BadRequest, "BadRequest")
            }
        };
    }

    private Answer Change(GraphMailbox mailbox, string method, string[] path, string prefer, JsonObject? body, string version)
    {
        // As Outlook was seen to, of whatever is removed.
        if (method == "DELETE" && prefer.Contains("return=", StringComparison.Ordinal))
        {
            return Error(StatusCodes.Status400BadRequest, "ReturnPreferHeaderNotAllowed");
        }

        if (path is ["me", "messages", ..] && ChangeDraft(mailbox, method, path[2..], body, version) is { } drafted)
        {
            return drafted;
        }

        if (path is ["me", "contacts", .. var contact])
        {
            return ChangeContact(mailbox, method, contact, body);
        }

        if (path is ["me", "mailFolders", "inbox", "messageRules", .. var rule])
        {
            return ChangeRule(mailbox, method, rule, body);
        }

        if (path is ["me", "mailFolders", ..] && body is not null)
        {
            return ChangeFolder(mailbox, method, path[2..], prefer, body);
        }

        if (path is not ["me", "messages", var id, ..] || body is null)
        {
            return Error(StatusCodes.Status400BadRequest, "BadRequest");
        }

        var refused = (method, path[3..]) switch
        {
            _ when mailbox.TextOf(id) is null => "ErrorItemNotFound",
            ("POST", ["move"]) when mailbox.Folders.All(folder => folder.Id != body["destinationId"]?.GetValue<string>()) =>
                "ErrorToFolderNotFound",
            ("POST", ["move"]) or ("PATCH", []) => null,
            _ => "BadRequest"
        };
        if (refused is not null)
        {
            return Error(refused == "BadRequest" ? StatusCodes.Status400BadRequest : StatusCodes.Status404NotFound, refused);
        }

        if (method == "POST")
        {
            mailbox.Move(id, body["destinationId"]!.GetValue<string>());
            mailbox.Moved++;
            mailbox.OnMoved?.Invoke(mailbox.Moved);
        }
        else
        {
            mailbox.Mark(id, body["isRead"]?.GetValue<bool>(), body["flag"]?["flagStatus"]?.GetValue<string>());
        }

        return prefer.Contains("return=minimal", StringComparison.Ordinal)
            ? new Answer(StatusCodes.Status204NoContent, null)
            : new Answer(StatusCodes.Status200OK, new { id });
    }

    // What Outlook was seen to take of each, and to refuse one more of (2026-12-31).
    private static readonly IReadOnlyDictionary<string, int> _mostOfAContact = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["emailAddresses"] = 3, ["homePhones"] = 2, ["businessPhones"] = 2, ["imAddresses"] = 3
    };

    private static Answer ChangeContact(GraphMailbox mailbox, string method, string[] path, JsonObject? body) => (method, path) switch
    {
        ("POST" or "PATCH", _) when _mostOfAContact.Any(most => (body![most.Key] as JsonArray)?.Count > most.Value) =>
            Error(StatusCodes.Status400BadRequest, "ErrorInvalidProperty"),
        ("POST", []) => new Answer(StatusCodes.Status201Created, mailbox.AddContact(body!)),
        ("PATCH", [var id]) when mailbox.ChangeContact(id, body!) is { } changed => new Answer(StatusCodes.Status200OK, changed),
        ("DELETE", [var id]) when mailbox.RemoveContact(id) => new Answer(StatusCodes.Status204NoContent, null),
        _ => Error(StatusCodes.Status404NotFound, "ErrorItemNotFound")
    };

    // Two to a page, so that there is always another. Its own folder of contacts is among the folders too, as documented.
    private Answer ContactsOf(GraphMailbox mailbox, string? folder, IReadOnlyDictionary<string, StringValues> query)
    {
        const int page = 2;
        var all = mailbox.Contacts.Where(contact => contact.Folder == (folder ?? GraphMailbox.OwnContacts)).Select(contact => contact.It).ToList();
        var skip = query.TryGetValue("$skip", out var said) ? int.Parse(said!, CultureInfo.InvariantCulture) : 0;
        var at = folder is null ? "me/contacts" : $"me/contactFolders/{folder}/contacts";
        return new Answer(StatusCodes.Status200OK, new Dictionary<string, object?>
        {
            ["value"] = all.Skip(skip).Take(page),
            ["@odata.nextLink"] = all.Count > skip + page ? $"{Url}{at}?$skip={skip + page}" : null
        });
    }

    private static Answer ContactFolders(GraphMailbox mailbox, string? parent) => new(StatusCodes.Status200OK, new
    {
        value = mailbox.ContactFolders.Where(folder => folder.Parent == parent).Select(folder => new { id = folder.Id })
    });

    private static Answer ChangeRule(GraphMailbox mailbox, string method, string[] path, JsonObject? body) => (method, path) switch
    {
        // What a rule has not is left out, and never said to be nothing.
        ("POST" or "PATCH", _) when body!.Any(part => part.Value is JsonObject terms && terms.Any(term => term.Value is null)) =>
            Error(StatusCodes.Status400BadRequest, "RequestBodyRead"),
        ("POST", []) => new Answer(StatusCodes.Status201Created, mailbox.AddRule(body!)),
        ("PATCH", [var id]) when mailbox.ChangeRule(id, body!) is { } changed => new Answer(StatusCodes.Status200OK, changed),
        ("DELETE", [var id]) when mailbox.RemoveRule(id) => new Answer(StatusCodes.Status204NoContent, null),
        _ => Error(StatusCodes.Status404NotFound, "ErrorItemNotFound")
    };

    // Null for what is no draft's.
    private Answer? ChangeDraft(GraphMailbox mailbox, string method, string[] path, JsonObject? body, string version)
    {
        if ((method, path) is ("POST", []))
        {
            return new Answer(StatusCodes.Status201Created, mailbox.Told(mailbox.Draft(body!)));
        }

        if (path is not [var id, ..] || mailbox.TextOf(id) is not { } text)
        {
            return path is [_, "send"] ? Error(StatusCodes.Status404NotFound, "ErrorItemNotFound") : null;
        }

        switch (method, path[1..])
        {
            case ("POST", ["createReply" or "createReplyAll"]):
                return new Answer(StatusCodes.Status201Created, mailbox.Told(mailbox.Answer(id, toAll: path[1] == "createReplyAll")));
            case ("POST", ["send"]):
                if (!mailbox.IsDraft(id) || mailbox.Shown(id) is { To: "", Cc: "", Bcc: "" })
                {
                    return Error(StatusCodes.Status400BadRequest, mailbox.IsDraft(id) ? "ErrorInvalidRecipients" : "ErrorInvalidRequest");
                }

                mailbox.Send(id);
                return new Answer(StatusCodes.Status202Accepted, null);
            case ("PATCH", []) when version.Length > 0 && version != mailbox.VersionOf(id):
                return Error(StatusCodes.Status412PreconditionFailed, "ErrorIrresolvableConflict");
            case ("PATCH", []) when body!.Any(field => field.Key is "body" or "subject" or "toRecipients" or "ccRecipients" or "bccRecipients"):
                if (!mailbox.IsDraft(id))
                {
                    return Error(StatusCodes.Status400BadRequest, "ErrorInvalidPropertySet");
                }

                mailbox.Write(id, body!);
                return new Answer(StatusCodes.Status200OK, mailbox.Told(id));
            case ("POST", ["attachments"]) when body!["contentBytes"]?.GetValue<string>() is { Length: < 4_200_000 } bytes:
                mailbox.Attach(id, new GraphFile(body["name"]!.GetValue<string>(), Convert.FromBase64String(bytes))
                {
                    MediaType = body["contentType"]!.GetValue<string>()
                });
                return new Answer(StatusCodes.Status201Created, new { id = "made" });
            case ("POST", ["attachments", "createUploadSession"]) when body!["AttachmentItem"] is { } item:
                var session = Guid.NewGuid().ToString("N");
                _uploads[session] = new Upload(mailbox, id, item["name"]!.GetValue<string>(), item["contentType"]!.GetValue<string>(),
                    item["size"]!.GetValue<int>());
                return new Answer(StatusCodes.Status201Created, new { uploadUrl = $"http://127.0.0.1:{_port}/upload/{session}" });
            case ("DELETE", ["attachments", var file]):
                if (text.Files.All(one => one.Id != file))
                {
                    return Error(StatusCodes.Status404NotFound, "ErrorItemNotFound");
                }

                mailbox.Detach(id, file);
                return new Answer(StatusCodes.Status204NoContent, null);
            default:
                return null;
        }
    }

    // As Outlook was seen to: two of one name side by side are refused, whatever their case, in another way for each change.
    private static Answer ChangeFolder(GraphMailbox mailbox, string method, string[] path, string prefer, JsonObject body)
    {
        var folders = mailbox.Folders;
        var named = body["displayName"]?.GetValue<string>();
        var to = body["destinationId"]?.GetValue<string>() is var said && said == "msgfolderroot" ? null : said;
        var folder = path is [var id, ..] ? folders.FirstOrDefault(one => one.Id == id) : null;
        bool isTaken(string? parent, string name) => folders.Any(one =>
            one.ParentId == parent && one != folder && one.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        bool isWithin(string? at) => at is not null && (at == folder!.Id || isWithin(folders.FirstOrDefault(one => one.Id == at)?.ParentId));
        switch (method, path)
        {
            case ("POST", [] or [_, "childFolders"]):
                if (path.Length > 0 && folder is null)
                {
                    return Error(StatusCodes.Status400BadRequest, "ErrorParentFolderNotFound");
                }

                if (named is null or { Length: 0 or > 255 } || isTaken(folder?.Id, named))
                {
                    return named is { Length: > 0 and <= 255 }
                        ? Error(StatusCodes.Status409Conflict, "ErrorFolderExists")
                        : Error(StatusCodes.Status400BadRequest, "ErrorFolderSavePropertyError");
                }

                var made = mailbox.AddFolder(named, folder?.Id);
                return new Answer(StatusCodes.Status201Created, new { id = made, displayName = named, parentFolderId = folder?.Id ?? "the-root" });
            case (_, [_, ..]) when folder is null:
                return Error(StatusCodes.Status404NotFound, "ErrorItemNotFound");
            case ("PATCH", [_]):
                if (folder!.WellKnownName is not null || named is null or { Length: 0 or > 255 } || isTaken(folder.ParentId, named))
                {
                    return Error(StatusCodes.Status400BadRequest, "ErrorFolderSavePropertyError");
                }

                mailbox.RenameFolder(folder.Id, named);
                break;
            case ("POST", [_, "move"]):
                if (to is not null && folders.All(one => one.Id != to))
                {
                    return Error(StatusCodes.Status404NotFound, "ErrorToFolderNotFound");
                }

                if (folder!.WellKnownName is not null || isWithin(to) || isTaken(to, folder.Name))
                {
                    return Error(StatusCodes.Status500InternalServerError,
                        folder.WellKnownName is null ? "ErrorMoveCopyFailed" : "ErrorMoveDistinguishedFolder");
                }

                mailbox.MoveFolder(folder.Id, to);
                break;
            default:
                return Error(StatusCodes.Status400BadRequest, "BadRequest");
        }

        return prefer.Contains("return=minimal", StringComparison.Ordinal)
            ? new Answer(StatusCodes.Status204NoContent, null)
            : new Answer(StatusCodes.Status200OK, new { id = folder!.Id });
    }

    private GraphMailbox? MailboxOf(HttpContext http) =>
        _tokens.GetValueOrDefault(http.Request.Headers.Authorization.ToString().Replace("Bearer ", ""));

    private Answer Folders(GraphMailbox mailbox) => new(StatusCodes.Status200OK, new Dictionary<string, object?>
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

    private static Answer Text(GraphMailbox mailbox, string id, bool withAttachments)
    {
        if (mailbox.TextOf(id) is not { } text)
        {
            return Error(StatusCodes.Status404NotFound, "ErrorItemNotFound");
        }

        var body = mailbox.Told(id);
        if (withAttachments)
        {
            body["attachments"] = text.Files.Select(Told);
        }

        return new Answer(StatusCodes.Status200OK, body);
    }

    private static Answer Attached(GraphMailbox mailbox, string id, string[] asked)
    {
        var files = mailbox.TextOf(id)?.Files;
        var file = asked.Length == 0 ? null : files?.FirstOrDefault(one => one.Id == asked[0]);
        return (files, asked, file) switch
        {
            (null, _, _) or (_, [_, ..], null) => Error(StatusCodes.Status404NotFound, "ErrorItemNotFound"),
            (_, [], _) => new Answer(StatusCodes.Status200OK, new { value = files.Select(Told) }),
            (_, [_, "$value"], { Bytes: { } bytes }) => new Answer(StatusCodes.Status200OK, bytes),
            (_, [_], { Within: { } within }) => new Answer(StatusCodes.Status200OK, new Dictionary<string, object?>(Told(file))
            {
                ["item"] = new Dictionary<string, object?>
                {
                    ["@odata.type"] = "#microsoft.graph.message",
                    ["id"] = "",
                    ["subject"] = within.Subject,
                    ["receivedDateTime"] = "2026-12-30T09:00:00Z",
                    ["from"] = GraphMailbox.Address(within.From),
                    ["hasAttachments"] = false,
                    ["body"] = new { contentType = "html", content = within.Html }
                }
            }),
            _ => Error(StatusCodes.Status400BadRequest, "BadRequest")
        };
    }

    private static Dictionary<string, object?> Told(GraphFile file) => new()
    {
        ["@odata.type"] = file switch
        {
            { Within: not null } => "#microsoft.graph.itemAttachment",
            { Bytes: null } => "#microsoft.graph.referenceAttachment",
            _ => "#microsoft.graph.fileAttachment"
        },
        ["id"] = file.Id,
        ["name"] = file.Name,
        ["contentType"] = file.MediaType,
        ["size"] = file.Size ?? (file.Bytes?.Length ?? 0) + 186,
        ["isInline"] = file.IsInline
    };

    private static Answer Found(GraphMailbox mailbox, string? folder, Dictionary<string, StringValues> asked)
    {
        // Outlook takes neither beside a search.
        if (!asked.TryGetValue("$search", out var search) || asked.ContainsKey("$orderby") || asked.ContainsKey("$filter")
            || search.ToString() is not ['"', .. { Length: > 0 } words, '"'])
        {
            return Error(StatusCodes.Status400BadRequest, "BadRequest");
        }

        // A folder that is gone answers as an empty one.
        var most = asked.TryGetValue("$top", out var top) ? int.Parse(top.ToString(), CultureInfo.InvariantCulture) : 10;
        return new Answer(StatusCodes.Status200OK, new
        {
            value = mailbox.Search(words, folder).Take(Math.Min(most, MostFound)).Select(id => new { id })
        });
    }

    private Answer Changes(GraphMailbox mailbox, string folder, Dictionary<string, StringValues> asked, string prefer)
    {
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
            : new Answer(StatusCodes.Status200OK, new Dictionary<string, object?>
            {
                ["value"] = page.Value.Entries.Select(entry => immutable
                    ? entry
                    : entry.ToDictionary(p => p.Key, p => p.Key == "id" ? $"{folder}/{p.Value}" : p.Value)),
                [page.Value.IsLast ? "@odata.deltaLink" : "@odata.nextLink"] =
                    $"{Url}me/mailFolders/{folder}/messages/delta?${(page.Value.IsLast ? "deltatoken" : "skiptoken")}={page.Value.Token}"
            });
    }

    private IResult Written(HttpContext http, Answer answer, bool isChange = false)
    {
        if (isChange && LosingAnswers > 0)
        {
            LosingAnswers--;
            http.Abort();
        }

        if (answer.RetryAfter is { } wait)
        {
            http.Response.Headers.RetryAfter = wait.ToString(CultureInfo.InvariantCulture);
        }

        return answer.Body switch
        {
            null => Results.StatusCode(answer.Status),
            byte[] bytes => Results.Bytes(bytes, "application/octet-stream"),
            _ => Results.Json(answer.Body, statusCode: answer.Status)
        };
    }

    private static Answer Error(int status, string code, int? retryAfter = null) =>
        new(status, new { error = new { code, message = "" } }, retryAfter);

    private sealed record Answer(int Status, object? Body, int? RetryAfter = null);
}

public sealed record GraphFolder(string Id, string Name, string? ParentId, string? WellKnownName);

// One mailbox, changed by a test as its person changes it in Outlook.
public sealed partial class GraphMailbox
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
    private readonly List<JsonObject> _rules = [];
    private readonly List<(string Folder, JsonObject It)> _contacts = [];
    private readonly List<(string Folder, string Id, string? Field)> _log = [];
    private readonly Dictionary<string, (IReadOnlyList<Dictionary<string, object?>> Left, int Since)> _pages = new(StringComparer.Ordinal);
    private int _epoch;
    private int _received;
    private int _made;
    private int _attached;

    // When a draft is begun.
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    public IReadOnlyList<(string Id, string Folder)> Messages
    {
        get
        {
            lock (_gate)
            {
                return [.. _messages.Select(message => (message.Key, message.Value.Folder))];
            }
        }
    }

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

    // Every folder's whole name, as its person sees them.
    public IReadOnlyList<string> FolderPaths
    {
        get
        {
            var folders = Folders;
            string pathOf(GraphFolder folder) =>
                folders.FirstOrDefault(one => one.Id == folder.ParentId) is { } parent ? $"{pathOf(parent)}/{folder.Name}" : folder.Name;
            return [.. folders.Where(folder => folder.WellKnownName is null).Select(pathOf).Order(StringComparer.Ordinal)];
        }
    }

    public string AddFolder(string name, string? parent = null, string? wellKnownName = null)
    {
        lock (_gate)
        {
            var folder = new GraphFolder($"f-made-{++_made}", name, parent, wellKnownName);
            _folders.Add(folder);
            return folder.Id;
        }
    }

    public const string OwnContacts = "cf-own";

    public List<(string Id, string? Parent)> ContactFolders { get; } = [(OwnContacts, null)];

    public IReadOnlyList<(string Folder, JsonObject It)> Contacts
    {
        get
        {
            lock (_gate)
            {
                return [.. _contacts.Select(contact => (contact.Folder, contact.It.DeepClone().AsObject()))];
            }
        }
    }

    public JsonObject AddContact(JsonObject said, string folder = OwnContacts)
    {
        lock (_gate)
        {
            var contact = new JsonObject
            {
                ["id"] = $"c-{++_made}", ["displayName"] = said["givenName"]?.DeepClone() ?? "", ["emailAddresses"] = new JsonArray(),
                ["homePhones"] = new JsonArray(), ["personalNotes"] = "", ["homeAddress"] = new JsonObject(), ["birthday"] = null
            };
            Lay(contact, said);
            _contacts.Add((folder, contact));
            return contact.DeepClone().AsObject();
        }
    }

    public JsonObject? ChangeContact(string id, JsonObject said)
    {
        lock (_gate)
        {
            if (_contacts.FirstOrDefault(contact => contact.It["id"]!.GetValue<string>() == id).It is not { } kept)
            {
                return null;
            }

            // Of a change that does not say what they are called, it makes that up itself.
            if (!said.ContainsKey("displayName"))
            {
                kept["displayName"] = "made up";
            }

            Lay(kept, said);
            return kept.DeepClone().AsObject();
        }
    }

    public bool RemoveContact(string id)
    {
        lock (_gate)
        {
            return _contacts.RemoveAll(contact => contact.It["id"]!.GetValue<string>() == id) > 0;
        }
    }

    // What it makes of a text it is given for a contact.
    public Func<string, string>? WritesAs { get; set; }

    // A part of it that has parts is taken whole.
    private void Lay(JsonObject contact, JsonObject said)
    {
        foreach (var (name, value) in said)
        {
            contact[name] = WritesAs is { } written && value?.GetValueKind() == JsonValueKind.String ? written(value.GetValue<string>()) : value?.DeepClone();
        }
    }

    // As Outlook has them, each with what it says of itself.
    public IReadOnlyList<JsonObject> Rules
    {
        get
        {
            lock (_gate)
            {
                return [.. _rules.Select(rule => rule.DeepClone().AsObject())];
            }
        }
    }

    public JsonObject AddRule(JsonObject said)
    {
        lock (_gate)
        {
            var rule = new JsonObject { ["id"] = $"r-{++_made}", ["isReadOnly"] = false, ["hasError"] = false };
            Say(rule, said);
            _rules.Add(rule);
            return rule.DeepClone().AsObject();
        }
    }

    public JsonObject? ChangeRule(string id, JsonObject said)
    {
        lock (_gate)
        {
            if (_rules.FirstOrDefault(rule => rule["id"]!.GetValue<string>() == id) is not { } kept)
            {
                return null;
            }

            Say(kept, said);
            return kept.DeepClone().AsObject();
        }
    }

    public bool RemoveRule(string id)
    {
        lock (_gate)
        {
            return _rules.RemoveAll(rule => rule["id"]!.GetValue<string>() == id) > 0;
        }
    }

    // Its conditions, its exceptions and its actions are each taken whole, and one said to be nothing is left as it was. What
    // is looked for in an address is kept in capitals, with no letter an address has not (2026-12-31).
    private static void Say(JsonObject rule, JsonObject said)
    {
        foreach (var (name, value) in said.Where(part => part.Value is not null))
        {
            var kept = value!.DeepClone();
            foreach (var term in new[] { "senderContains", "recipientContains" })
            {
                if (kept is JsonObject terms && terms[term] is JsonArray words)
                {
                    terms[term] = new JsonArray([
                        .. words.Select(word => (JsonNode)string.Concat(word!.GetValue<string>().Select(letter => char.IsAscii(letter) ? char.ToUpperInvariant(letter) : '?')))
                    ]);
                }
            }

            rule[name] = kept;
        }
    }

    // How many moves were asked of Outlook, and what a test does at one of them.
    public int Moved { get; internal set; }

    public Action<int>? OnMoved { get; set; }

    // The account has no mailbox, as one made with another provider's address has none.
    public bool HasNoMailbox { get; init; }

    public void RenameFolder(string id, string name)
    {
        lock (_gate)
        {
            var at = _folders.FindIndex(folder => folder.Id == id);
            _folders[at] = _folders[at] with { Name = name };
        }
    }

    public void MoveFolder(string id, string? parent)
    {
        lock (_gate)
        {
            var at = _folders.FindIndex(folder => folder.Id == id);
            _folders[at] = _folders[at] with { ParentId = parent };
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
        string to = "Ana <ana@outlook.example>", string thread = "", bool read = false, bool attachments = false,
        string text = "", string html = "", string? preview = null, string? messageId = null, IReadOnlyList<GraphFile>? files = null)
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
                ["toRecipients"] = AddressesIn(to),
                ["ccRecipients"] = Array.Empty<object>(),
                ["subject"] = subject,
                ["isRead"] = read,
                ["flag"] = new { flagStatus = "notFlagged" },
                ["isDraft"] = folder == "f-drafts",
                ["hasAttachments"] = attachments || files?.Any(file => !file.IsInline) == true,
                ["importance"] = "normal",
                ["categories"] = Array.Empty<string>(),
                ["bodyPreview"] = preview ?? text[..Math.Min(text.Length, 255)]
            }, at, new GraphWords(html.Length > 0 ? html : text, html.Length > 0, messageId ?? $"<{id}@mail.example>",
                [.. (files ?? []).Select(file => file with { Id = $"a-{++_attached}/of={id}" })]));
            _log.Add((folder, id, null));
            return id;
        }
    }

    internal GraphWords? TextOf(string id)
    {
        lock (_gate)
        {
            return _messages.GetValueOrDefault(id)?.Words;
        }
    }

    // As Outlook reads what is searched for: a word quoted whole, any other by how it begins, whatever their case and
    // accents, each somewhere in the message or in what came attached. AND, OR and NOT in capitals are operators.
    internal IReadOnlyList<string> Search(string asked, string? folder)
    {
        var words = SearchWord().Matches(asked)
            .Select(word => (Text: word.Value, Word: word.Groups["whole"] is { Success: true, Value: var whole } ? $" {Plain(whole)} " : $" {Plain(word.Value)}"))
            .ToList();
        var wanted = words.Index()
            .Where(word => word.Item.Text is not ("AND" or "OR" or "NOT"))
            .Select(word => (word.Item.Word, IsThere: word.Index == 0 || words[word.Index - 1].Text != "NOT"))
            .ToList();
        lock (_gate)
        {
            return
            [
                .. _messages.Values
                    .Where(m => folder is null || m.Folder == folder)
                    .Where(m => $" {Plain(SaidIn(m))} " is var said
                                && wanted.All(word => said.Contains(word.Word, StringComparison.Ordinal) == word.IsThere))
                    .OrderByDescending(m => m.At)
                    .Select(m => (string)m.Fields["id"]!)
            ];
        }
    }

    // Something is put into a message, as into a draft being written.
    public void Attach(string id, GraphFile file) =>
        Hold(id, files => [.. files, file with { Id = $"a-{++_attached}/of={id}" }]);

    public void Detach(string id, string file) => Hold(id, files => [.. files.Where(one => one.Id != file)]);

    private void Hold(string id, Func<IReadOnlyList<GraphFile>, IReadOnlyList<GraphFile>> change)
    {
        lock (_gate)
        {
            var kept = _messages[id];
            _messages[id] = kept with { Words = kept.Words with { Files = change(kept.Words.Files) } };
            kept.Fields["hasAttachments"] = _messages[id].Words.Files.Any(file => !file.IsInline);
            _log.Add((kept.Folder, id, "hasAttachments"));
        }
    }

    // The files of a message, as its person sees them.
    public IReadOnlyList<GraphFile> FilesOf(string id) => TextOf(id)!.Files;

    // A draft its person begins, or this server for them.
    public string Draft(string subject, string to = "", string html = "", string cc = "")
    {
        lock (_gate)
        {
            // Outlook dates a draft by when it was begun.
            var id = Receive(subject, Clock.GetUtcNow(), from: "Ana <ana@outlook.example>", folder: "f-drafts", to: to, read: true, html: html);
            _messages[id].Fields["ccRecipients"] = AddressesIn(cc);
            return id;
        }
    }

    internal string Draft(JsonObject said)
    {
        lock (_gate)
        {
            var id = Draft("");
            Write(id, said);
            return id;
        }
    }

    // As Outlook begins one: to whoever sent it, or to everybody but the mailbox's own, with what it answers quoted under a line.
    internal string Answer(string answered, bool toAll)
    {
        lock (_gate)
        {
            var (to, it) = (_messages[answered], _messages[answered].Fields);
            var subject = (string)it["subject"]!;
            var id = Receive(subject.StartsWith("Re: ", StringComparison.Ordinal) ? subject : $"Re: {subject}", Clock.GetUtcNow(),
                from: "Ana <ana@outlook.example>", folder: "f-drafts", to: "", thread: (string)it["conversationId"]!, read: true,
                html: $"<html><head></head><body><hr><div id=\"divRplyFwdMsg\"><b>From:</b> {JsonSerializer.Serialize(it["from"], _asWritten)}</div>"
                      + $"<div>{to.Words.Content}</div></body></html>");
            string addressOf(object one) => JsonSerializer.SerializeToNode(one)!["emailAddress"]!["address"]!.GetValue<string>();
            object[] others(string field) => [.. ((object[])it[field]!).Where(one => toAll && addressOf(one) != "ana@outlook.example")];
            _messages[id].Fields["toRecipients"] = others("toRecipients").Prepend(it["from"]!).ToArray();
            _messages[id].Fields["ccRecipients"] = others("ccRecipients");
            return id;
        }
    }

    // Its person sees it so in Outlook: whom it goes to, what about, and its HTML.
    public (string To, string Cc, string Bcc, string Subject, string Html) Shown(string id)
    {
        lock (_gate)
        {
            var (fields, words) = (_messages[id].Fields, _messages[id].Words);
            string people(string field) => string.Join(", ", JsonSerializer.SerializeToNode(fields.GetValueOrDefault(field) ?? Array.Empty<object>())!.AsArray()
                .Select(one => one!["emailAddress"]!["address"]!.GetValue<string>()));
            return (people("toRecipients"), people("ccRecipients"), people("bccRecipients"), (string)fields["subject"]!, words.Content);
        }
    }

    // Every draft there is, the first begun first.
    public IReadOnlyList<string> Drafts
    {
        get
        {
            lock (_gate)
            {
                return [.. _messages.Where(message => message.Value.Folder == "f-drafts").Select(message => message.Key)];
            }
        }
    }

    // Its person writes it over in Outlook.
    public void Write(string id, string? subject = null, string? html = null)
    {
        var said = new JsonObject();
        if (subject is not null)
        {
            said["subject"] = subject;
        }

        if (html is not null)
        {
            said["body"] = new JsonObject { ["contentType"] = "html", ["content"] = html };
        }

        Write(id, said);
    }

    // Its person sends it: the same message, among those sent and no draft.
    public void Send(string id)
    {
        lock (_gate)
        {
            _messages[id].Fields["isDraft"] = false;
            Move(id, "f-sent");
        }
    }

    internal bool IsDraft(string id)
    {
        lock (_gate)
        {
            return (bool)_messages[id].Fields["isDraft"]!;
        }
    }

    // Another after anything about the message changed.
    internal string VersionOf(string id)
    {
        lock (_gate)
        {
            return $"W/\"{id}.{_log.Count(entry => entry.Id == id)}\"";
        }
    }

    internal void Write(string id, JsonObject said)
    {
        lock (_gate)
        {
            var kept = _messages[id];
            foreach (var (field, value) in said)
            {
                if (field == "body")
                {
                    var html = value!["content"]!.GetValue<string>();
                    _messages[id] = kept with { Words = kept.Words with { Content = html, IsHtml = true } };
                    kept.Fields["bodyPreview"] = Tag().Replace(html, " ").Trim() is var words ? words[..Math.Min(words.Length, 255)] : "";
                }
                else
                {
                    // A name left out is filled in with the address.
                    kept.Fields[field] = field == "subject" ? value!.GetValue<string>() : value!.AsArray().Select(one => (object)new
                    {
                        emailAddress = new
                        {
                            name = one!["emailAddress"]!["name"]?.GetValue<string>() ?? one["emailAddress"]!["address"]!.GetValue<string>(),
                            address = one["emailAddress"]!["address"]!.GetValue<string>()
                        }
                    }).ToArray();
                }

                _log.Add((kept.Folder, id, field == "body" ? "bodyPreview" : field));
            }
        }
    }

    internal Dictionary<string, object?> Told(string id)
    {
        lock (_gate)
        {
            var words = _messages[id].Words;
            return new Dictionary<string, object?>(_messages[id].Fields)
            {
                ["@odata.etag"] = VersionOf(id),
                ["internetMessageId"] = words.MessageId,
                ["body"] = new { contentType = words.IsHtml ? "html" : "text", content = words.Content }
            };
        }
    }

    private static object[] AddressesIn(string written) => [.. written.Split(", ", StringSplitOptions.RemoveEmptyEntries).Select(Address)];

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tag();

    private static readonly JsonSerializerOptions _asWritten = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string SaidIn(Kept message) => string.Join(' ', new[]
    {
        JsonSerializer.Serialize(new[] { message.Fields["subject"], message.Fields["from"], message.Fields["toRecipients"] }, _asWritten),
        message.Words.Content
    }.Concat(message.Words.Files.Select(file =>
        $"{file.Name} {Encoding.UTF8.GetString(file.Bytes ?? [])} {file.Within?.Subject} {file.Within?.Html}")));

    // Its words alone, in small letters and without accents.
    private static string Plain(string text) => string.Join(' ', Word().Matches(string.Concat(text.Normalize(NormalizationForm.FormD)
        .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)).ToLowerInvariant()).Select(word => word.Value));

    [GeneratedRegex("""\\"(?<whole>[^"]*)\\"|\S+""")]
    private static partial Regex SearchWord();

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Word();

    // What its person sees of it in Outlook.
    public bool IsRead(string id)
    {
        lock (_gate)
        {
            return (bool)_messages[id].Fields["isRead"]!;
        }
    }

    public bool IsFlagged(string id)
    {
        lock (_gate)
        {
            return _messages[id].Fields["flag"] is { } flag && flag.Equals(new { flagStatus = "flagged" });
        }
    }

    // The folder it is in, by its id.
    public string FolderOf(string id)
    {
        lock (_gate)
        {
            return _messages[id].Folder;
        }
    }

    public void Mark(string id, bool read) => Mark(id, read, flag: null);

    internal void Mark(string id, bool? read, string? flag)
    {
        lock (_gate)
        {
            foreach (var (field, value) in new (string, object?)[] { ("isRead", read), ("flag", flag is null ? null : new { flagStatus = flag }) }
                         .Where(change => change.Item2 is not null))
            {
                _messages[id].Fields[field] = value;
                _log.Add((_messages[id].Folder, id, field));
            }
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

    internal static object Address(string written) => written.Split(" <") is [var name, var address]
        ? new { emailAddress = new { name, address = address.TrimEnd('>') } }
        : new { emailAddress = new { name = "", address = written } };

    private sealed record Kept(string Folder, Dictionary<string, object?> Fields, DateTimeOffset At, GraphWords Words);
}

internal sealed record GraphWords(string Content, bool IsHtml, string MessageId, IReadOnlyList<GraphFile> Files);

// What comes attached to a message: bytes, another message, or, with neither, a link to a file kept elsewhere.
public sealed record GraphFile(string Name, byte[]? Bytes = null)
{
    public string Id { get; init; } = "";
    public string MediaType { get; init; } = "application/octet-stream";
    public bool IsInline { get; init; }
    public (string From, string Subject, string Html)? Within { get; init; }

    // What Outlook says it is, where that is not what its bytes come to.
    public long? Size { get; init; }
}