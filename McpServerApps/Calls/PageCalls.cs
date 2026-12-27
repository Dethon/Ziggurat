using System.Text;
using Domain.Apps;
using Domain.Json;
using McpServerApps.Background;
using McpServerApps.Checks;
using McpServerApps.Serving;
using McpServerApps.Settings;
using McpServerApps.Store;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace McpServerApps.Calls;

// Every call an app's page makes of its own origin (the client library's POSTs), from its arrival to its answer. A kind
// of call supplies its work and says where it differs (PageCall); the rest is here, once, in this order:
//
// - What is no call, a removed app and a page of another origin are the one 404, before anything is looked at.
// - Who is asking is settled before whether the app is there (OriginAdmission): anyone who may not open it is that same
//   404, byte for byte.
// - What this origin withholds is refused, then one past its session's minute, then a body over its bound, which is
//   never held, or of another shape. Only then is it carried out.
// - A check's is told by its session alone, never by what it sends. Its body is read first, so what is listed says what
//   was asked whatever refuses it; its minute is its viewport's, so a page behaves as it would at any one size; and it
//   is on the check's record before the page has its answer (CheckRecord).
// - The answer is under the app's policy, one viewer's, and kept by nobody between.
public sealed class PageCalls(IEnumerable<IPageCallKind> kinds, BuiltAppStore store, OriginAdmission admission, AppsSettings settings)
{
    // Spelled as the client library spells them and no other way: what the agent is handed is never the page's spelling.
    private readonly IReadOnlyDictionary<string, PageCall> _calls =
        kinds.SelectMany(kind => kind.Calls).ToDictionary(call => call.Path, StringComparer.Ordinal);

    // Whether `apps.writes()` waits for a call made there (PageCall.Awaited).
    internal bool Awaits(string path) => _calls.TryGetValue(path, out var call) && call.Awaited;

    public async Task AnswerAsync(HttpContext context, AppOrigin origin)
    {
        var request = context.Request;
        var ct = context.RequestAborted;
        if (!_calls.TryGetValue(request.Path.Value ?? "", out var call) || store.IsRemoved(origin.Id) || !FromThisOrigin(request))
        {
            await OriginAnswer.NotFoundAsync(context);
            return;
        }

        switch (await admission.OfAsync(request, origin, ct))
        {
            case Admission.ViewerUnchecked:
                await call.Unchecked.Viewer.SendAsync(context, AppContentPolicy.Closed);
                return;
            case Admission.AccessUnchecked:
                await call.Unchecked.Access.SendAsync(context, AppContentPolicy.Closed);
                return;
            case Admission.Open open:
                var answer = await AnsweredAsync(call, request, open, ct);
                if (call.Bare)
                {
                    context.Response.StatusCode = answer.Status;
                    return;
                }

                await answer.SendAsync(context, AppContentPolicy.For(open.Served.Manifest, settings.Cdns));
                return;
            default:
                await OriginAnswer.NotFoundAsync(context);
                return;
        }
    }

    private static Task<OriginAnswer> AnsweredAsync(PageCall call, HttpRequest request, Admission.Open open, CancellationToken ct) =>
        open.Session switch
        {
            { Proof: ViewerProof.Assertion, Check: null } => ViewersAsync(call, request, open, ct),
            { Proof: ViewerProof.CheckCall, Check: { } check } => ChecksAsync(call, request, open, check, ct),
            _ => throw new InvalidOperationException("A check's session has its record, and a viewer's has none.")
        };

    private static async Task<OriginAnswer> ViewersAsync(PageCall call, HttpRequest request, Admission.Open open, CancellationToken ct)
    {
        if ((call.Withheld?.Invoke(open) ?? PastRate(call, SessionOf(request))) is { } refused)
        {
            return refused;
        }

        var (asked, unread) = await ReadAsync(call, request, new PageRequest(request, open, Check: null), ct);
        return unread ?? await call.Answer(asked, ct);
    }

    private static async Task<OriginAnswer> ChecksAsync(
        PageCall call, HttpRequest request, Admission.Open open, CheckRecord check, CancellationToken ct)
    {
        if (call.Unheard is { } unheard)
        {
            return unheard;
        }

        using var arrival = check.Arrive(call.Awaited);
        var (asked, unread) = await ReadAsync(call, request, new PageRequest(request, open, arrival.Viewport), ct);
        var answer = call.Kind is { } kind && check.Refuses(kind)
            ? CheckRefusals.Answer(kind)
            : call.Withheld?.Invoke(open)
              ?? PastRate(call, $"{SessionOf(request)} viewport {arrival.Viewport.Ordinal}")
              ?? unread
              ?? call.Mocked?.Invoke(asked, arrival.Viewport)
              ?? await call.Answer(asked, ct);
        if (call.Listed?.Invoke(asked, answer) is { } listed)
        {
            arrival.Viewport.Keep(call.Path, answer.Status, listed);
        }

        return answer;
    }

    private static string SessionOf(HttpRequest request) => request.Cookies[AppSessions.CookieName] ?? "";

    private static OriginAnswer? PastRate(PageCall call, string counted) =>
        call.Rate is { } rate && !rate.Admitted(counted) ? rate.Past : null;

    // Every app shares the apps domain, so a sibling app's page is same-site: its POST here carries this
    // origin's cookie, and only its Origin header says it is not this origin's own page.
    private static bool FromThisOrigin(HttpRequest request) =>
        Uri.TryCreate(request.Headers.Origin.ToString(), UriKind.Absolute, out var origin)
        && string.Equals(origin.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase);

    // What it says, or what one past its bound or of another shape is answered, one spelling half a character among
    // them: a string cut through an emoji, which no text here holds, so whatever read it would throw.
    private static async Task<(PageRequest Asked, OriginAnswer? Unread)> ReadAsync(
        PageCall call, HttpRequest request, PageRequest asked, CancellationToken ct)
    {
        if (call.Form is { } takes && request.HasFormContentType)
        {
            return await FormAsync(request, takes.MaxBytes, call.MaxBytes, ct) is { } form
                ? (asked with { Form = form }, form.SelectMany(field => field.Value).OfType<string>().Any(HalfCharacters.In) ? takes.Malformed : null)
                : (asked, takes.Malformed);
        }

        if (await BodyAsync(request, call.MaxBytes, ct) is not { } body)
        {
            return (asked, call.Malformed);
        }

        asked = asked with { Body = body };
        if (HalfCharacters.In(Encoding.UTF8.GetString(body)))
        {
            return (asked, call.Malformed);
        }

        var said = call.Shape?.Invoke(body);
        return (asked with { Said = said }, call.Shape is not null && said is null ? call.Malformed : null);
    }

    // Null for one longer than max: a body larger is never held.
    private static async Task<byte[]?> BodyAsync(HttpRequest request, int max, CancellationToken ct)
    {
        if (request.ContentLength > max)
        {
            return null;
        }

        using var body = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await request.Body.ReadAsync(buffer, ct)) > 0)
        {
            if (body.Length + read > max)
            {
                return null;
            }

            body.Write(buffer, 0, read);
        }

        return body.ToArray();
    }

    // Past the server's own bound on a body, which a form's may be over: this one takes its place. Null for one over
    // it, or that is no form.
    private static async Task<IFormCollection?> FormAsync(HttpRequest request, long max, int maxField, CancellationToken ct)
    {
        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = max;
        }

        try
        {
            return await request.ReadFormAsync(
                new FormOptions { MultipartBodyLengthLimit = max, ValueLengthLimit = maxField, ValueCountLimit = 16 }, ct);
        }
        catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException)
        {
            return null;
        }
    }
}