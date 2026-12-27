using System.ClientModel;
using System.ClientModel.Primitives;
using Domain.DTOs;
using Microsoft.Extensions.AI;
using OpenAI.Responses;

namespace Infrastructure.Agents.ChatClients;

// A host as each kind of request is made of it: over the same handlers, waited on for as long as its kind is.
internal sealed class OpenRouterHost(IChatClient turns, IChatClient summaries, params IReadOnlyList<HttpClient> connections)
    : IDisposable
{
    public IChatClient Turns => turns;

    public IChatClient Summaries => summaries;

    // A turn stands still for as long as its summary is waited on, so a host that was silent for all of
    // that is not asked the same again, where one silent over a turn's answer is.
    public static OpenRouterHost Over(
        HttpMessageHandler handler, string endpoint, string apiKey, string model, int maxRetries,
        TimeSpan? answerWithin, TimeSpan? summaryWithin)
    {
        var (turns, summaries) = (ConnectionOver(handler, answerWithin), ConnectionOver(handler, summaryWithin));
        return new OpenRouterHost(
            CreateClient(endpoint, apiKey, model, turns, answerWithin, new OpenRouterRetryPolicy(maxRetries, repeatsSilence: true)),
            CreateClient(endpoint, apiKey, model, summaries, summaryWithin, new OpenRouterRetryPolicy(maxRetries, repeatsSilence: false)),
            turns, summaries);
    }

    public void Dispose()
    {
        turns.Dispose();
        summaries.Dispose();
        foreach (var connection in connections)
        {
            connection.Dispose();
        }
    }

    // The handlers go on to the process's one pool, which no client's end is the end of.
    private static HttpClient ConnectionOver(HttpMessageHandler handler, TimeSpan? within)
    {
        var http = new HttpClient(handler, disposeHandler: false);
        http.Timeout = within ?? http.Timeout;
        return http;
    }

    // The Responses wire, because it is the one on which a tool result may carry an image: a
    // Chat Completions tool message is a plain string, and that constraint shaped the whole
    // read-image feature until this client switched. OpenRouter serves it at the same base URL,
    // honours session_id, provider routing and usage accounting on it, and translates it for
    // non-OpenAI models. See docs/adr/0029.
    private static IChatClient CreateClient(
        string endpoint, string apiKey, string model, HttpClient http, TimeSpan? answerWithin, OpenRouterRetryPolicy retries)
    {
        var options = new ResponsesClientOptions
        {
            Endpoint = new Uri(endpoint),
            Transport = new HttpClientPipelineTransport(http)
        };
        // How long the host may say nothing, set twice because two clocks run on it: the HTTP client's
        // until the headers, and the pipeline's until the headers and then on each read of the stream.
        // Unset is the SDK's hundred seconds for each, which a hosted model keeps to in a turn and a retry
        // follows; a summary's is its own (ConversationSummaries.AnswerWithin).
        if (answerWithin is { } wait)
        {
            options.NetworkTimeout = wait;
        }

        // Unset is the hosted default: the SDK's budget and backoff for transient failures, and a
        // longer, provider-hinted one for a 429 (OpenRouterRetryPolicy). Zero is for a host that
        // must never see a turn twice.
        options.RetryPolicy = retries;
        options.AddPolicy(new LastTrysWordPolicy(), PipelinePosition.PerCall);

        return new ResponsesClient(new ApiKeyCredential(apiKey), options)
            .AsIChatClient(model);
    }
}

// Stamps what OpenRouter reads off the body (session pin, provider routing, usage accounting)
// and taps what its typed response drops (cost, the prompt-cache counter) on the way back.
internal sealed class OpenRouterWireHandler(
    OpenRouterUsageTap tap, HeldMedia media, string? sessionId, ProviderRouting? providerRouting)
    : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        await OpenRouterHttpHelpers.PrepareRequestBodyAsync(
            request, sessionId, providerRouting, cancellationToken, media);
        var response = await base.SendAsync(request, cancellationToken);

        if (response.Content.Headers.ContentType?.MediaType?.Equals("text/event-stream",
                StringComparison.OrdinalIgnoreCase) == true)
        {
            response.Content = tap.On(response.Content);
        }

        return response;
    }
}