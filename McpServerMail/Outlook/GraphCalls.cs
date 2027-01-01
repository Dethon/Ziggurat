using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs.Mail;
using McpServerMail.Settings;

namespace McpServerMail.Outlook;

// How Microsoft Graph is called for one mailbox, whatever is asked of it: with a token the accounts service lends, at most
// four requests at once, several calls as batches, and no sooner than it says. What it put off is asked again, and
// nothing else is. Every id asked for is the immutable one, which a move leaves as it was.
//
// A batch's calls each wait for the one before: side by side Outlook takes about four and refuses the rest, and 2,000
// moves took 223 s so and 65 s in turn (2026-12-31). One that fails leaves those after it not run (424).
public sealed class GraphCalls(
    HttpClient http, LinkedMailbox mailbox, ILinkedMailboxes accounts, OutlookSettings settings, TimeProvider clock)
{
    private const int MostInABatch = 20;
    private const int MostAtOnce = 4;

    // A token this close to its end is replaced before it is sent.
    private static readonly TimeSpan _margin = TimeSpan.FromMinutes(1);

    // Where Outlook asks to be left alone and does not say for how long.
    private static readonly TimeSpan _unsaidWait = TimeSpan.FromSeconds(5);

    // Outlook takes a file's parts in lengths that divide by 320 KB, and few MB at a time.
    private const int PartOfAFile = 10 * 320 * 1024;

    private readonly Uri _graph = new(settings.GraphUrl);
    private readonly SemaphoreSlim _atOnce = new(MostAtOnce, MostAtOnce);
    private readonly SemaphoreSlim _borrowing = new(1, 1);
    private readonly Lock _gate = new();
    private DateTimeOffset _quietUntil;
    private Borrowed? _borrowed;

    // Each call's answer, in the order asked. One still put off is one Outlook wants more patience for than there is
    // (OutlookSettings.MostWait).
    public async Task<IReadOnlyList<GraphAnswer>> AskAsync(IReadOnlyList<GraphCall> calls, CancellationToken ct)
    {
        var within = calls.Select(call => call with { Address = Within(call.Address).AbsoluteUri }).ToList();
        var answers = new GraphAnswer[calls.Count];
        IReadOnlyList<int> left = [.. Enumerable.Range(0, calls.Count)];
        for (var waited = TimeSpan.Zero; left.Count > 0;)
        {
            // A batch answers in JSON, so bytes are asked for alone.
            var batches = left.ToLookup(at => within[at].IsRaw);
            await Task.WhenAll(batches[false].Chunk(MostInABatch).Concat(batches[true].Chunk(1)).Select(async batch =>
            {
                foreach (var (at, answer) in batch.Zip(await SendAsync([.. batch.Select(at => within[at])], ct)))
                {
                    answers[at] = answer;
                }
            }));

            var asked = left.Count;
            left = [.. left.Where(at => answers[at].WasTurnedAway || answers[at].WasNotRun || answers[at].IsPutOff && !within[at].Once)];
            var wait = left.Max(at => answers[at].Wait) ?? TimeSpan.Zero;
            // Not run and nothing said why: asked again it would be so again.
            if (waited + wait > settings.MostWait || wait == TimeSpan.Zero && left.Count == asked)
            {
                break;
            }

            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, clock, ct);
                waited += wait;
            }
        }

        return answers;
    }

    // A file sent in parts to where Outlook said to, gone on with from where it has it wherever a part was put off. That address
    // opens by itself, and it is none of Graph's own: no token goes with it.
    public async Task<GraphAnswer> UploadAsync(string address, byte[] file, CancellationToken ct)
    {
        var at = new Uri(address);
        if (at.Scheme != _graph.Scheme)
        {
            throw new MailUnavailableException("Outlook answered no address of its own for a file");
        }

        var (from, waited) = (0, TimeSpan.Zero);
        while (true)
        {
            var part = new ReadOnlyMemory<byte>(file, from, Math.Min(PartOfAFile, file.Length - from));
            using var put = new HttpRequestMessage(HttpMethod.Put, at) { Content = new ReadOnlyMemoryContent(part) };
            put.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            put.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, from + part.Length - 1, file.Length);
            var answer = await ExchangeInTurnAsync(put, ct);
            if (answer.IsSuccess)
            {
                from += part.Length;
                if (from == file.Length)
                {
                    return answer;
                }

                continue;
            }

            var wait = answer.Wait ?? _unsaidWait;
            if (answer is { IsPutOff: false, Status: < 500 } || waited + wait > settings.MostWait)
            {
                return answer;
            }

            await Task.Delay(wait, clock, ct);
            waited += wait;
            using var ask = new HttpRequestMessage(HttpMethod.Get, at);
            var standing = await ExchangeInTurnAsync(ask, ct);
            if (!standing.IsSuccess || standing.As<GraphUpload>().ExpectedFrom is not { } expected || expected >= file.Length)
            {
                return answer;
            }

            from = expected;
        }
    }

    private async Task<GraphAnswer> ExchangeInTurnAsync(HttpRequestMessage request, CancellationToken ct)
    {
        await _atOnce.WaitAsync(ct);
        try
        {
            return await AnswerToAsync(request, isRaw: false, ct);
        }
        finally
        {
            _atOnce.Release();
        }
    }

    private async Task<IReadOnlyList<GraphAnswer>> SendAsync(IReadOnlyList<GraphCall> calls, CancellationToken ct)
    {
        await _atOnce.WaitAsync(ct);
        try
        {
            // Told to another request meanwhile, or while it waited its turn.
            if (Quiet() is { } quiet)
            {
                return [.. calls.Select(_ => GraphAnswer.PutOff(quiet))];
            }

            var whole = await ExchangeAsync(calls, ct);
            IReadOnlyList<GraphAnswer> answers = calls.Count == 1 ? [whole]
                : whole.IsSuccess ? Parts(whole, calls.Count)
                : [.. calls.Select(_ => whole)];
            Quieten(answers.Max(answer => answer.Wait));
            return answers;
        }
        finally
        {
            _atOnce.Release();
        }
    }

    private TimeSpan? Quiet()
    {
        lock (_gate)
        {
            return _quietUntil - clock.GetUtcNow() is { Ticks: > 0 } left ? left : null;
        }
    }

    private void Quieten(TimeSpan? wait)
    {
        if (wait is not { } asked)
        {
            return;
        }

        lock (_gate)
        {
            _quietUntil = new[] { _quietUntil, clock.GetUtcNow() + asked }.Max();
        }
    }

    // With the token it has, and once more with a fresh one where Outlook refuses that.
    private async Task<GraphAnswer> ExchangeAsync(IReadOnlyList<GraphCall> calls, CancellationToken ct)
    {
        var token = await TokenAsync(refused: null, ct);
        var answer = await ExchangeAsync(calls, token, ct);
        return answer.Status == (int)HttpStatusCode.Unauthorized
            ? await ExchangeAsync(calls, await TokenAsync(refused: token, ct), ct)
            : answer;
    }

    private async Task<GraphAnswer> ExchangeAsync(IReadOnlyList<GraphCall> calls, string token, CancellationToken ct)
    {
        using var request = calls is [var only]
            ? new HttpRequestMessage(only.Method, only.Address) { Content = only.Body is null ? null : JsonContent.Create(only.Body) }
            : new HttpRequestMessage(HttpMethod.Post, new Uri(_graph, "$batch")) { Content = JsonContent.Create(AsBatch(calls)) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (calls is [var alone])
        {
            request.Headers.TryAddWithoutValidation("Prefer", alone.Prefer);
            if (alone.IfStill is { } version)
            {
                request.Headers.TryAddWithoutValidation("If-Match", version);
            }
        }

        return await AnswerToAsync(request, isRaw: calls is [{ IsRaw: true }], ct);
    }

    private async Task<GraphAnswer> AnswerToAsync(HttpRequestMessage request, bool isRaw, CancellationToken ct)
    {
        try
        {
            using var response = await http.SendAsync(request, ct);
            var status = (int)response.StatusCode;
            return !response.IsSuccessStatusCode
                    ? new GraphAnswer(status, await RefusalAsync(response, ct), WaitOf(status, response.Headers.RetryAfter))
                : response.StatusCode == HttpStatusCode.NoContent ? new GraphAnswer(status, default)
                : isRaw ? new GraphAnswer(status, default) { Bytes = await response.Content.ReadAsByteArrayAsync(ct) }
                // The last part of a file is answered with where it is, a message sent is Accepted, and nothing said of either.
                : response.Content.Headers.ContentLength == 0 ? new GraphAnswer(status, default)
                : new GraphAnswer(status, await response.Content.ReadFromJsonAsync<JsonElement>(ct));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new MailUnavailableException($"Outlook could not be asked: {ex.GetType().Name}", ex);
        }
        catch (JsonException ex)
        {
            throw GraphAnswer.Unreadable(ex);
        }
    }

    // It need not be JSON: its status says enough of one that is not.
    private static async Task<JsonElement> RefusalAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return default;
        }
    }

    private JsonObject AsBatch(IReadOnlyList<GraphCall> calls) => new()
    {
        ["requests"] = new JsonArray([.. calls.Select((call, at) =>
        {
            var request = new JsonObject
            {
                ["id"] = $"{at + 1}",
                ["method"] = call.Method.Method,
                ["url"] = $"/{call.Address[_graph.AbsoluteUri.Length..]}",
                ["headers"] = new JsonObject { ["Prefer"] = call.Prefer }
            };
            if (call.IfStill is { } version)
            {
                request["headers"]!["If-Match"] = version;
            }

            if (call.Body is { } body)
            {
                request["body"] = body.DeepClone();
                request["headers"]!["Content-Type"] = "application/json";
            }

            if (at > 0)
            {
                request["dependsOn"] = new JsonArray($"{at}");
            }

            return request;
        })])
    };

    // A batch answers its calls in whatever order they ended.
    private IReadOnlyList<GraphAnswer> Parts(GraphAnswer whole, int count)
    {
        var byId = whole.As<GraphBatch>().Responses?.ToDictionary(part => part.Id) ?? [];
        return
        [
            .. Enumerable.Range(1, count).Select(id => byId.TryGetValue($"{id}", out var part)
                ? new GraphAnswer(part.Status, part.Body, WaitOf(part.Status, AskedWait(part)))
                : throw new MailUnavailableException("Outlook answered a batch without all of its answers"))
        ];
    }

    private static RetryConditionHeaderValue? AskedWait(GraphPart part) =>
        part.Headers?.FirstOrDefault(header => header.Key.Equals("Retry-After", StringComparison.OrdinalIgnoreCase)).Value is { } said
        && RetryConditionHeaderValue.TryParse(said, out var wait)
            ? wait
            : null;

    // Only an answer that asks to be asked later has one.
    private TimeSpan? WaitOf(int status, RetryConditionHeaderValue? said)
    {
        var wait = said?.Delta ?? said?.Date - clock.GetUtcNow();
        return status switch
        {
            (int)HttpStatusCode.TooManyRequests => wait is { Ticks: > 0 } ? wait : _unsaidWait,
            (int)HttpStatusCode.ServiceUnavailable => wait is { Ticks: > 0 } ? wait : null,
            _ => null
        };
    }

    // The token opens a person's whole mailbox, and a cursor is a whole address it goes to: only ever Graph's own.
    private Uri Within(string at)
    {
        var address = new Uri(_graph, at);
        return _graph.IsBaseOf(address)
            ? address
            : throw new MailUnavailableException("Outlook answered a way on that leads outside Microsoft Graph");
    }

    private async Task<string> TokenAsync(string? refused, CancellationToken ct)
    {
        await _borrowing.WaitAsync(ct);
        try
        {
            if (_borrowed is { } held && held.Token != refused && clock.GetUtcNow() < held.Until - _margin)
            {
                return held.Token;
            }

            var access = await accounts.AccessAsync(
                new MailboxAccessQuery(mailbox.HouseholdId, mailbox.UserId, mailbox.Id,
                    refused is null ? null : MailboxToken.FingerprintOf(refused)), ct);
            var token = access.Token ?? throw new MailUnavailableException("the accounts service lent no token for an Outlook mailbox");
            _borrowed = new Borrowed(token.AccessToken, clock.GetUtcNow() + TimeSpan.FromSeconds(token.ValidForSeconds));
            return token.AccessToken;
        }
        finally
        {
            _borrowing.Release();
        }
    }

    private sealed record Borrowed(string Token, DateTimeOffset Until);
}

// One thing asked of Graph: an address under its own, whole or not.
public sealed record GraphCall(string Address)
{
    public HttpMethod Method { get; init; } = HttpMethod.Get;

    public JsonObject? Body { get; init; }

    public int? PageSize { get; init; }

    // Answered as it is, and not in JSON.
    public bool IsRaw { get; init; }

    // A change that is answered with what it made.
    public bool Makes { get; init; }

    // What must not be done twice: asked again only where Outlook did not take it (WasTurnedAway).
    public bool Once { get; init; }

    // The version a change is made to, and to no other: 412 where it is another by now.
    public string? IfStill { get; init; }

    // Any other answers that it was made, and not the whole message it was made to. One that says nothing of its own, as a
    // removal, has no such answer to make, and Outlook refuses it for being asked (ReturnPreferHeaderNotAllowed).
    public string Prefer => string.Create(CultureInfo.InvariantCulture,
        $"IdType=\"ImmutableId\"{(PageSize is { } size ? $", odata.maxpagesize={size}" : "")}{(Body is null || Makes ? "" : ", return=minimal")}");
}

// Wait: how long Outlook wants to be left alone before it is asked this again.
public sealed record GraphAnswer(int Status, JsonElement Body, TimeSpan? Wait = null)
{
    // What a raw call was answered.
    public byte[]? Bytes { get; init; }

    public bool IsSuccess => Status is >= 200 and < 300;
    public bool IsPutOff => Wait is not null;

    // Put off before anything was done, which a 503 does not say.
    public bool WasTurnedAway => Status == (int)HttpStatusCode.TooManyRequests;

    // What Outlook calls a refusal, where it says.
    public string? Code => Body.ValueKind == JsonValueKind.Object && Body.TryGetProperty("error", out var error)
                           && error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var code)
        ? code.GetString()
        : null;

    // A call of a batch that waited for one that failed.
    public bool WasNotRun => Status == (int)HttpStatusCode.FailedDependency;

    public static GraphAnswer PutOff(TimeSpan wait) => new((int)HttpStatusCode.TooManyRequests, default, wait);

    public static MailUnavailableException Unreadable(Exception ex) => new("Outlook's answer could not be read", ex);

    public T As<T>()
    {
        try
        {
            return (Body.ValueKind == JsonValueKind.Undefined ? default : Body.Deserialize<T>(JsonSerializerOptions.Web))
                   ?? throw new JsonException("it answered nothing");
        }
        catch (JsonException ex)
        {
            throw Unreadable(ex);
        }
    }

    // Nothing of a mailbox is ever logged.
    public override string ToString() => $"{nameof(GraphAnswer)} {{ Status = {Status} }}";
}