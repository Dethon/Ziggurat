using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Domain.Tools;
using McpServerApps.Egress;
using McpServerApps.Settings;

namespace McpServerApps.Background;

// What a background script reads of the public web: a GET of an origin its app was granted (its manifest's
// `connect`, narrowed while shared), answered as text. The script chooses the address and nothing else:
// what is sent is this class's own, with no cookie, credential or header of anybody's.
//
// **Every hop is judged before it is asked for**, the address given and each redirect alike: https, no
// credentials in it, an origin granted. What its name resolves to is then judged and dialled by
// PublicDialler, so a granted name that leads into the deployment's network reaches nothing there.
//
// Nothing here logs, and its client is its own rather than a factory's, which would log each address: one
// may say what its person is interested in, as may what comes back.
public sealed class ScriptFetches(HttpMessageHandler handler, AppsSettings settings, TimeProvider clock) : IDisposable
{
    private const int MaxAddress = 2048;

    private static readonly HttpStatusCode[] _redirects =
    [
        HttpStatusCode.MovedPermanently, HttpStatusCode.Found, HttpStatusCode.SeeOther, HttpStatusCode.TemporaryRedirect,
        HttpStatusCode.PermanentRedirect
    ];

    private readonly HttpClient _client = ClientOn(handler);

    public static SocketsHttpHandler HandlerOn(PublicDialler dialler)
    {
        var handler = dialler.CreateHandler();
        // Decoded here, and so bounded as decoded (TextAsync).
        handler.AutomaticDecompression = DecompressionMethods.All;
        return handler;
    }

    public async Task<ScriptAnswer> GetAsync(string? address, IReadOnlyList<string> granted, CancellationToken ct)
    {
        if (address is not { Length: > 0 and <= MaxAddress } || !Uri.TryCreate(address, UriKind.Absolute, out var at))
        {
            return Invalid($"A fetch takes one whole https address, of at most {MaxAddress} characters, and nothing else: it is always a GET.");
        }

        using var time = new CancellationTokenSource(settings.Background.FetchTimeout, clock);
        using var fetching = CancellationTokenSource.CreateLinkedTokenSource(ct, time.Token);
        try
        {
            for (var redirects = 0; ; redirects++)
            {
                if (Refusal(at, granted) is { } refused)
                {
                    return refused;
                }

                using var response = await _client.GetAsync(at, HttpCompletionOption.ResponseHeadersRead, fetching.Token);
                if (!_redirects.Contains(response.StatusCode) || response.Headers.Location is not { } location)
                {
                    return await AnswerAsync(response, at, fetching.Token);
                }

                if (redirects == settings.Background.MaxRedirects)
                {
                    return Invalid($"That address redirects more than {settings.Background.MaxRedirects} times.");
                }

                at = new Uri(at, location);
            }
        }
        catch (HttpRequestException ex) when (ex.InnerException is NotPublicAddressException)
        {
            return new ScriptAnswer.Refused(ToolError.PermissionDenied(
                $"{Origin(at)} does not lead to a public address, and no other is ever fetched.",
                "Read the household's own devices and services through the mounts."));
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException
                                   || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return Unanswered(at);
        }
    }

    private static ScriptAnswer? Refusal(Uri at, IReadOnlyList<string> granted)
    {
        if (at.Scheme != Uri.UriSchemeHttps || at.UserInfo.Length > 0)
        {
            return Invalid("Only https addresses with no name or password in them are fetched, and redirected to.");
        }

        return granted.Any(origin => IsOf(at, origin))
            ? null
            : new ScriptAnswer.Refused(ToolError.PermissionDenied(
                $"This app may not fetch {Origin(at)}.",
                "Name that origin in app.json's connect and publish. In an app space an owner also has to approve it; "
                + "it works at the first run after they do."));
    }

    private static bool IsOf(Uri at, string origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var granted) && granted.Scheme == at.Scheme && granted.Port == at.Port
        && granted.IdnHost.Equals(at.IdnHost, StringComparison.OrdinalIgnoreCase);

    private async Task<ScriptAnswer> AnswerAsync(HttpResponseMessage response, Uri at, CancellationToken ct)
    {
        var type = response.Content.Headers.ContentType;
        if (type is not null && EncodingOf(type) is null)
        {
            return Invalid("Only text and JSON are fetched, in an encoding this server reads.");
        }

        byte[]? body;
        try
        {
            body = await BodyAsync(response, ct);
        }
        // A body cut off part way, or not in the encoding it says: its stream's own failures.
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            return Unanswered(at);
        }

        if (body is null)
        {
            return Invalid($"That answer is over {settings.Background.MaxFetchBytes} bytes, the most one fetch reads.");
        }

        if (type is null && body.Length > 0)
        {
            return Invalid("Only text and JSON are fetched, and that answer does not say what it is.");
        }

        using var reader = new StreamReader(new MemoryStream(body), type is null ? Encoding.UTF8 : EncodingOf(type)!);
        return new ScriptAnswer.Value(new JsonObject
        {
            ["status"] = (int)response.StatusCode,
            ["contentType"] = type?.ToString(),
            ["text"] = await reader.ReadToEndAsync(ct),
            ["url"] = at.GetComponents(UriComponents.HttpRequestUrl, UriFormat.UriEscaped)
        });
    }

    // As decoded, or null for too large, read no further than that takes.
    private async Task<byte[]?> BodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var body = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (body.Length + read > settings.Background.MaxFetchBytes)
            {
                return null;
            }

            body.Write(buffer, 0, read);
        }

        return body.ToArray();
    }

    // What a text's bytes are read as; null for no text, or one in an encoding unknown here.
    private static Encoding? EncodingOf(MediaTypeHeaderValue type)
    {
        var name = type.MediaType ?? "";
        var isText = name.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
                     || new[] { "/json", "+json", "/xml", "+xml" }.Any(kind => name.EndsWith(kind, StringComparison.OrdinalIgnoreCase));
        if (!isText)
        {
            return null;
        }

        if (type.CharSet?.Trim('"') is not { Length: > 0 } charset)
        {
            return Encoding.UTF8;
        }

        try
        {
            return CodePagesEncodingProvider.Instance.GetEncoding(charset) ?? Encoding.GetEncoding(charset);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string Origin(Uri at) => at.GetLeftPart(UriPartial.Authority);

    private static ScriptAnswer Invalid(string message) =>
        new ScriptAnswer.Refused(ToolError.Result(ToolError.Codes.InvalidArgument, message));

    private static ScriptAnswer Unanswered(Uri at) =>
        new ScriptAnswer.Refused(ToolError.TransientDependency($"{Origin(at)} did not answer as it should.", "Fetch it again at the next run."));

    private static HttpClient ClientOn(HttpMessageHandler handler)
    {
        // No timeout of its own: GetAsync's covers the redirects and the whole answer.
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.Accept.ParseAdd("text/*, application/json, application/xml;q=0.9");
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible)");
        return client;
    }

    public void Dispose() => _client.Dispose();
}