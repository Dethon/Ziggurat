using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.DTOs.Household;
using Domain.Exceptions;
using Domain.Monitor;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Agents.ChatClients;

// In front of a client's OpenRouter wire: a call to a model its household's ChatGPT plan serves is sent
// to OpenAI on the plan, and whatever the plan does not take — its limit reached, its sign-in ended,
// OpenAI down, a request it refuses — goes on to OpenRouter as it was written, where the household has
// a key there and lets it answer for OpenAI's models (ChatGptPlan.AllowsOpenRouter). Nothing is sent
// twice that was answered: a plan's answer is taken only once it has begun to say something, and a
// failure after that is the turn's; a connection lost or a host gone silent there is taken up by the client (AnswerSoFar). One that
// says nothing is waited on twice (user's decision, 2026-12-27).
//
// Where there is nothing to fall back on, what a person can mend is said to them in a sentence
// (RefusalAnswers), and any other failure stands, for the client's own retries.
internal sealed class ChatGptPlanHandler(
    ChatGptPlanPayment payment, string? sessionId, HttpMessageHandler transport, HeldMedia media, ChatGptPlanSocket? socket,
    MediaLimits limits, Func<HttpContent, HttpContent> tapped) : DelegatingHandler
{
    private const string LimitReached = "subscription_sharing_usage_limit_exceeded";
    private const string NotEligible = "subscription_sharing_user_not_eligible";

    // OpenAI refuses a plain body much over a mebibyte on this route and takes it compressed.
    private const int CompressedFrom = 512 * 1024;

    private const int SilencesWaitedOut = 2;

    private readonly HttpMessageInvoker _openAi = new(transport, disposeHandler: false);

    // What the plan last went silent over, and how often. The wait is the pipeline's, on the whole of a try, and
    // so is trying again: silences are counted here across its tries, which all ask the same.
    private (string Asked, int Times) _silent = ("", 0);

    private ChatGptPlanSessions Sessions => payment.Sessions;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (await BodyAsync(request, cancellationToken) is not var (body, text) || ChatGptPlanWire.ModelOf(body) is not { } name)
        {
            return await base.SendAsync(request, cancellationToken);
        }

        var model = payment.Plan.ModelOf(name);
        var openRouterAnswers = payment.OpenRouterAnswers(name);
        if (model is null || (openRouterAnswers && ChatGptPlanWire.HasSoundOrVideo(body)))
        {
            return openRouterAnswers
                ? await OpenRouterAsync(request, name, text, cancellationToken)
                : throw new TurnRefusedException(payment.OpenRouterPays ? RefusalAnswers.PlanRefused : RefusalAnswers.WithoutKey);
        }

        PlanAnswer answer;
        try
        {
            answer = SilencesOver(text) < SilencesWaitedOut
                ? await AskAsync(connection => ChatGptPlanWire.AsPlan(body, model, connection, sessionId, Sessions.Now), cancellationToken)
                : new PlanAnswer(null, "it began and said no more for all of two waits");
        }
        // The wait running out, which cancels the try, or a person's stop, after which nothing asks this again.
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _silent = (text, SilencesOver(text) + 1);
            throw;
        }
        catch (Exception ex) when (openRouterAnswers && !cancellationToken.IsCancellationRequested
                                   && ex is HttpRequestException or SocketException or IOException or OperationCanceledException
                                       or AccountsUnavailableException)
        {
            answer = new PlanAnswer(null, $"it could not be reached ({ex.GetType().Name})");
        }
        // As a handler says it could not send, which is what the client in front of it asks again after.
        catch (AccountsUnavailableException ex)
        {
            throw new HttpRequestException(ex.Message, ex);
        }

        if (answer.Failure is null)
        {
            return answer.Response!;
        }

        // A plan at its limit is everyday; anything else keeps the plan from being used while OpenRouter
        // answers as if nothing were wrong, so this line is the one place it shows.
        Sessions.Logger?.Log(answer.Told == RefusalAnswers.PlanLimitReached ? LogLevel.Information : LogLevel.Warning,
            "Household {Household}'s ChatGPT plan did not take a call to {Model}{Instead}: {Reason}",
            payment.HouseholdId, name, openRouterAnswers ? ", asked of OpenRouter instead" : "", answer.Failure);
        if (openRouterAnswers)
        {
            answer.Response?.Dispose();
            return await OpenRouterAsync(request, name, text, cancellationToken);
        }

        if (answer.Told is null)
        {
            // Forgotten as it is told: the person's own retry is waited on afresh.
            _silent = ("", 0);
            return answer.Response ?? throw new HostSilentException();
        }

        answer.Response?.Dispose();
        throw new TurnRefusedException(answer.Told);
    }

    private int SilencesOver(string text) => _silent.Asked == text ? _silent.Times : 0;

    // An overload told by a status, said as OpenAI says it in a stream, which is how the client waits one out
    // (AnswerSoFar). Left as a status, the pipeline would ask again by itself first, on a count of its own.
    private static HttpResponseMessage AsToldInAStream(PlanError error) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            $"data: {new JsonObject { ["type"] = "error", ["code"] = error.Code, ["message"] = error.Message, ["sequence_number"] = 0 }.ToJsonString()}\n\n",
            Encoding.UTF8, "text/event-stream")
    };

    // In the plan's place, with the request as it is unless it was given the room of the plan's line: that is
    // for the client to write again (OpenRouterChatClient), since what leaves view is named in its place.
    private Task<HttpResponseMessage> OpenRouterAsync(HttpRequestMessage request, string model, string text, CancellationToken ct)
    {
        var (count, bytes) = media.WeightIn(text);
        var room = limits.For(model);
        return count > room.Pictures || bytes > room.PictureBytes
            ? throw new PlanStoodAsideException()
            : base.SendAsync(request, ct);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _openAi.Dispose();
        }

        base.Dispose(disposing);
    }

    // Failure: why the plan did not take the call, null where it did. Told: what a person is told of
    // that where nothing else can answer, null where the failure is nobody's to mend. Response: what
    // OpenAI answered, where it answered anything.
    private sealed record PlanAnswer(HttpResponseMessage? Response, string? Failure = null, string? Told = null);

    private async Task<PlanAnswer> AskAsync(Func<string, PlanRequest> bodyFor, CancellationToken ct)
    {
        if (Sessions.PausedAnswer(payment.Plan.Connection) is { } paused)
        {
            return new PlanAnswer(null, "it is left alone for now", paused);
        }

        if (await Sessions.TokenAsync(payment.HouseholdId, payment.Plan.Connection, ct) is not { } token)
        {
            return new PlanAnswer(null, "it is signed in to no more", RefusalAnswers.PlanRefused);
        }

        var response = await PostAsync(bodyFor(token.Connection), token, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            if (await Sessions.InPlaceOfAsync(payment.HouseholdId, token, ct) is not { } another)
            {
                return new PlanAnswer(null, "OpenAI ended its sign-in", RefusalAnswers.PlanRefused);
            }

            token = another;
            response = await PostAsync(bodyFor(token.Connection), token, ct);
        }

        // Lost while the model still thought, over a line OpenAI closed: the conversation is cached with the plan,
        // so the plan is asked once more before it counts as out of reach.
        if (response.IsSuccessStatusCode)
        {
            try
            {
                return await OpenedAsync(response, token.Connection, ct);
            }
            catch (IOException ex) when (!ct.IsCancellationRequested)
            {
                Sessions.Logger?.LogWarning(
                    ex, "Household {Household}'s ChatGPT plan was lost before it answered anything: it is asked once more", payment.HouseholdId);
                response = await PostAsync(bodyFor(token.Connection), token, ct);
            }
        }

        return response.IsSuccessStatusCode
            ? await OpenedAsync(response, token.Connection, ct)
            : await RefusedAsync(response, ct);
    }

    private async Task<HttpResponseMessage> PostAsync(PlanRequest asked, ChatGptPlanToken token, CancellationToken ct)
    {
        if (socket is not null && await socket.AskAsync(asked, token, ct) is { } answered)
        {
            return answered;
        }

        var text = asked.Body.ToJsonString();
        using var request = new HttpRequestMessage(HttpMethod.Post, Sessions.ResponsesUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        // On a plan OpenAI picks the machine, and so the cached prompt, by this header and not by the body's
        // prompt_cache_key alone; Codex and opencode both send it.
        if (ChatGptPlanWire.CacheKeyOf(sessionId) is { } cacheKey)
        {
            request.Headers.Add(ChatGptPlanWire.SessionHeader, cacheKey);
        }

        request.Content = media.LengthOf(text) < CompressedFrom ? media.AsContent(text) : await CompressedAsync(text, ct);
        return await _openAi.SendAsync(request, ct);
    }

    private async Task<HttpContent> CompressedAsync(string text, CancellationToken ct)
    {
        var packed = new MemoryStream();
        await using (var zstd = new ZstandardStream(packed, CompressionLevel.Fastest, leaveOpen: true))
        {
            await media.WriteAsync(text, piece => zstd.WriteAsync(piece, ct));
        }

        var content = new ByteArrayContent(packed.GetBuffer(), 0, (int)packed.Length);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Headers.ContentEncoding.Add("zstd");
        return content;
    }

    private async Task<PlanAnswer> RefusedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        // Read here and left in the response, which is the answer where nothing else can give one.
        await response.Content.LoadIntoBufferAsync(ct);
        var error = ChatGptPlanWire.ErrorOf(await response.Content.ReadAsStringAsync(ct));
        if (AnswerSoFar.IsOverload(error.Code))
        {
            var status = (int)response.StatusCode;
            response.Dispose();
            return new PlanAnswer(AsToldInAStream(error), $"{status}, {error}");
        }

        return new PlanAnswer(response, $"{(int)response.StatusCode}, {error}",
            Told(error.Code) ?? (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                ? Pause(RefusalAnswers.PlanRefused)
                : null));
    }

    // An answer is the plan's once an event says more than that the response was opened: a limit reached
    // is now and then told in the stream, under a 200.
    private async Task<PlanAnswer> OpenedAsync(HttpResponseMessage response, string connection, CancellationToken ct)
    {
        try
        {
            return await PeekedAsync(response, connection, ct);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private async Task<PlanAnswer> PeekedAsync(HttpResponseMessage response, string connection, CancellationToken ct)
    {
        var stream = await response.Content.ReadAsStreamAsync(ct);
        var opened = new MemoryStream();
        var chunk = new byte[8 * 1024];
        var line = 0;
        (bool Opening, PlanError? Failed) said = (true, null);
        while (said.Opening)
        {
            var read = await stream.ReadAsync(chunk, ct);
            if (read == 0)
            {
                break;
            }

            opened.Write(chunk, 0, read);
            var bytes = opened.GetBuffer().AsMemory(0, (int)opened.Length);
            for (var end = bytes.Span[line..].IndexOf((byte)'\n'); end >= 0 && said.Opening; end = bytes.Span[line..].IndexOf((byte)'\n'))
            {
                var text = Encoding.UTF8.GetString(bytes.Span.Slice(line, end));
                line += end + 1;
                if (text.StartsWith("data:", StringComparison.Ordinal))
                {
                    said = ChatGptPlanWire.Read(text[5..]);
                }
            }
        }

        var content = new StreamContent(new ChatGptPlanStream(stream, opened.ToArray(), connection, code => Told(code), response));
        content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        var answer = new HttpResponseMessage(response.StatusCode) { Content = tapped(content), RequestMessage = response.RequestMessage };
        return said.Failed is { } error
            ? new PlanAnswer(answer, $"it failed, {error}", Told(error.Code))
            : new PlanAnswer(answer);
    }

    // What a person is told of a code only they can mend, and the plan left alone meanwhile.
    private string? Told(string? code) => code switch
    {
        LimitReached => Pause(RefusalAnswers.PlanLimitReached),
        NotEligible => Pause(RefusalAnswers.PlanRefused),
        _ => null
    };

    private string Pause(string answer)
    {
        Sessions.Pause(payment.Plan.Connection, answer);
        return answer;
    }

    private static async Task<(JsonObject Body, string Text)?> BodyAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.Method != HttpMethod.Post || request.Content is not { } content)
        {
            return null;
        }

        try
        {
            var text = await content.ReadAsStringAsync(ct);
            return JsonNode.Parse(text) is JsonObject body ? (body, text) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

// A household's ChatGPT plan did not take a request, and OpenRouter has no room for all it carries.
internal sealed class PlanStoodAsideException() : Exception("The household's ChatGPT plan stood aside from a request OpenRouter has no room for.");