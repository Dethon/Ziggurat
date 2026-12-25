using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Domain.Agents;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs;
using Domain.Extensions;
using Infrastructure.Agents.Mcp;
using Infrastructure.Metrics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Agents.ChatClients;

public sealed class OpenRouterChatClient : IChatClient
{
    private readonly OpenRouterHost _host;
    private readonly OpenRouterUsageTap _tap = new();

    // Null for a client handed in, which has no wire to put the bytes back on.
    private readonly HeldMedia? _media;
    private readonly ChatGptPlanSocket? _planSocket;
    private readonly ChatGptPlanPayment? _chatGptPlan;

    // The same host with no plan ahead of it, for a request the plan stood aside from.
    private readonly OpenRouterHost? _withoutPlan;

    // The client's own, so a conversation's: what a model counts turns on what is in front of it —
    // pictures, code, another language — and the request before this one is the nearest thing to it.
    private readonly ConcurrentDictionary<string, TokenDensity> _tokenDensity = new(StringComparer.OrdinalIgnoreCase);
    private readonly IMetricsPublisher _metricsPublisher;
    private readonly Func<string, int?> _contextWindowFor;
    private readonly string _model;
    private readonly TimeProvider _timeProvider;
    private readonly TimeZoneInfo? _turnZone;
    private readonly IAttachmentSource? _attachmentSource;
    private readonly IReadImageStore? _readImageStore;
    private readonly Func<string, bool> _modelAcceptsImages;
    private readonly Func<string, bool> _modelAcceptsVideo;
    private readonly Func<string, bool> _modelAcceptsAudio;
    private readonly Func<string, bool> _modelAcceptsDocuments;
    private readonly bool _soundWrittenDown;
    private readonly MediaLimits _mediaLimits;
    private readonly int _maxRetries;
    private readonly OpenRouterRequestOptions _shape;
    private readonly ConversationSummaries? _summaries;
    private readonly ConversationSummariser? _summariser;
    private readonly ConversationCount? _counted;
    private readonly ILogger? _logger;

    public OpenRouterChatClient(
        string endpoint,
        string apiKey,
        string model,
        int? maxContextTokens = null,
        IMetricsPublisher? metricsPublisher = null,
        string? sessionId = null,
        TimeProvider? timeProvider = null,
        ProviderRouting? providerRouting = null,
        HttpMessageHandler? transportHandler = null,
        IAttachmentSource? attachmentSource = null,
        MediaLimits? mediaLimits = null,
        IReadImageStore? readImageStore = null,
        Func<string, bool>? modelAcceptsImages = null,
        Func<string, int?>? contextWindowFor = null,
        int? maxRetries = null,
        Func<string, bool>? modelAcceptsVideo = null,
        TimeZoneInfo? turnZone = null,
        Func<string, bool>? modelAcceptsDocuments = null,
        Func<string, bool>? modelAcceptsAudio = null,
        TimeSpan? answerWithin = null,
        ChatGptPlanPayment? chatGptPlan = null,
        Func<string, IReadOnlyList<string>>? modelOwnEfforts = null,
        ConversationSummaries? summaries = null,
        ConversationCount? counted = null,
        ILogger? logger = null,
        bool soundWrittenDown = false)
    {
        _model = model;
        _soundWrittenDown = soundWrittenDown;
        _shape = new OpenRouterRequestOptions(modelOwnEfforts ?? (_ => []));
        _summaries = summaries;
        _counted = counted;
        _logger = logger;
        _contextWindowFor = contextWindowFor ?? (_ => maxContextTokens);
        _metricsPublisher = metricsPublisher ?? NoOpMetricsPublisher.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _turnZone = turnZone;
        _attachmentSource = attachmentSource;
        _readImageStore = readImageStore is null ? null : new ForgetOnceReadImageStore(readImageStore);
        _modelAcceptsImages = modelAcceptsImages ?? (_ => true);
        _modelAcceptsVideo = modelAcceptsVideo ?? (_ => true);
        _modelAcceptsAudio = modelAcceptsAudio ?? (_ => true);
        _modelAcceptsDocuments = modelAcceptsDocuments ?? (_ => true);
        _mediaLimits = mediaLimits ?? MediaLimits.Default;
        _maxRetries = maxRetries ?? OpenRouterRetryPolicy.DefaultMaxRetries;
        _summariser = summaries is null
            ? null
            : new ConversationSummariser(summaries, _shape, _maxRetries, _timeProvider, logger);
        var media = _media = new HeldMedia();
        var transport = transportHandler ?? HostedConnectionPool.Shared;
        // A line to carry a conversation on by: a call of none (memory's) has nothing to carry on.
        _planSocket = chatGptPlan is not null && !string.IsNullOrWhiteSpace(sessionId)
            ? new ChatGptPlanSocket(chatGptPlan.Sessions, sessionId, transport, media)
            : null;
        _chatGptPlan = chatGptPlan;
        HttpMessageHandler openRouter = new OpenRouterWireHandler(_tap, media, sessionId, providerRouting) { InnerHandler = transport };
        if (chatGptPlan is { OpenRouterPays: true })
        {
            _withoutPlan = hostOver(openRouter, apiKey);
        }

        // A household paid for by its plan alone has no key, and the client does not take an empty one:
        // nothing is ever sent with this (ChatGptPlanHandler).
        _host = hostOver(
            chatGptPlan is null
                ? openRouter
                : new ChatGptPlanHandler(chatGptPlan, sessionId, transport, media, _planSocket, _mediaLimits, _tap.On)
                {
                    InnerHandler = openRouter
                },
            chatGptPlan is { OpenRouterPays: false } ? "none" : apiKey);

        OpenRouterHost hostOver(HttpMessageHandler handler, string key) => OpenRouterHost.Over(
            handler, endpoint, key, model, _maxRetries, answerWithin, summaries?.AnswerWithin ?? answerWithin);
    }

    internal OpenRouterChatClient(
        IChatClient innerClient,
        string model,
        int? maxContextTokens = null,
        IMetricsPublisher? metricsPublisher = null,
        TimeProvider? timeProvider = null,
        IAttachmentSource? attachmentSource = null,
        MediaLimits? mediaLimits = null,
        IReadImageStore? readImageStore = null,
        Func<string, bool>? modelAcceptsImages = null,
        Func<string, int?>? contextWindowFor = null,
        Func<string, bool>? modelAcceptsVideo = null,
        TimeZoneInfo? turnZone = null,
        int? maxRetries = null,
        Func<string, bool>? modelAcceptsDocuments = null,
        Func<string, bool>? modelAcceptsAudio = null,
        bool soundWrittenDown = false)
    {
        _model = model;
        _soundWrittenDown = soundWrittenDown;
        _shape = new OpenRouterRequestOptions(_ => []);
        _contextWindowFor = contextWindowFor ?? (_ => maxContextTokens);
        _metricsPublisher = metricsPublisher ?? NoOpMetricsPublisher.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _turnZone = turnZone;
        _attachmentSource = attachmentSource;
        _readImageStore = readImageStore is null ? null : new ForgetOnceReadImageStore(readImageStore);
        _modelAcceptsImages = modelAcceptsImages ?? (_ => true);
        _modelAcceptsVideo = modelAcceptsVideo ?? (_ => true);
        _modelAcceptsAudio = modelAcceptsAudio ?? (_ => true);
        _modelAcceptsDocuments = modelAcceptsDocuments ?? (_ => true);
        _mediaLimits = mediaLimits ?? MediaLimits.Default;
        _maxRetries = maxRetries ?? OpenRouterRetryPolicy.DefaultMaxRetries;
        _host = new OpenRouterHost(innerClient, innerClient);
    }

    private ChatClientMetadata Metadata => _host.Turns.GetService<ChatClientMetadata>() ?? new ChatClientMetadata();

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var allUpdates = await GetStreamingResponseAsync(messages, options, cancellationToken)
            .ToListAsync(cancellationToken);
        return allUpdates.ToChatResponse();
    }

    // A household's plan may stand aside from a request written for the room its line has, and a host that is
    // sent the whole of it on every round has less. The turn's request is then made again from its messages,
    // for that host, after what was shown of its answer where a line was lost on the way.
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var asked = LostThought.LeftOut(messages);
        var soFar = new AnswerSoFar(_maxRetries);
        await using (var answer = AnswerAsync(asked, options, _host, soFar, ct).GetAsyncEnumerator(ct))
        {
            while (true)
            {
                try
                {
                    if (!await answer.MoveNextAsync())
                    {
                        yield break;
                    }
                }
                catch (PlanStoodAsideException) when (_withoutPlan is not null)
                {
                    break;
                }

                yield return answer.Current;
            }
        }

        await foreach (var update in AnswerAsync(asked, options, _withoutPlan!, soFar, ct))
        {
            yield return update;
        }
    }

    private async IAsyncEnumerable<ChatResponseUpdate> AnswerAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? options,
        OpenRouterHost host,
        AnswerSoFar soFar,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // Decorated on the way out and never on the way in: what the client sends carries the
        // sender, the local time, the recall block and the bytes of any attachment, and what gets
        // persisted stays as typed.
        var line = messages
            .Select(x => TurnDecoration.Apply(x, _turnZone ?? _timeProvider.LocalTimeZone))
            .ToList();
        // The model a per-message config patch resolved to rides this request's own options
        // (McpAgent.CreateRunOptions puts it there), so metrics stamp what the request ran on
        // and a concurrent turn has nothing shared to overwrite. Resolved before hydration,
        // because whether an image part may travel at all depends on it: the wire rejects a
        // request carrying an image the model cannot take rather than stripping it. Whether a clip
        // or its stills go is the same question asked about video.
        var effectiveModel = options?.ModelId ?? _model;
        // A plan takes neither sound nor video. One read while OpenRouter answered is left out of what the plan
        // is sent, never a reason to ask OpenRouter instead: the conversation is cached with the plan, and
        // read anew there a long one costs more than the clip is worth.
        var plan = host == _host ? _chatGptPlan : null;
        var byPlan = plan?.Takes(effectiveModel) == true;
        var inputs = new ModelInputs(
            effectiveModel,
            _modelAcceptsImages(effectiveModel),
            !byPlan && _modelAcceptsVideo(effectiveModel),
            _modelAcceptsDocuments(effectiveModel),
            !byPlan && _modelAcceptsAudio(effectiveModel),
            OnChatGptPlan: _planSocket is not null && plan?.TakesOnItsLine(effectiveModel) == true,
            SoundWrittenDown: _soundWrittenDown);

        // The conversation reaches this send on the turn's own options, the way MCP tool metadata
        // already does: a chat client is built per model from DI, so there is nothing per
        // conversation for it to have been constructed with.
        var turnContext = ConversationContextMeta.TryRead(options);

        // Decided for this turn rather than at construction, and from the model the turn runs on:
        // a model a person switched to for one turn may hold less than the agent's own does. Before
        // hydration, since the window bounds how many pages of read PDFs the model is sent.
        var maxContextTokens = _contextWindowFor(effectiveModel);
        var fixedOverhead = MessageTruncator.EstimateOptionsOverheadTokens(options);
        var asking = line.LastOrDefault(m => m.Role == ChatRole.User);

        // A Continue's hidden ask is its turn's message, read here for who carries the turn on; the
        // model is sent the conversation as it was cut off, and the ask only where it must be.
        List<ChatMessage> decorated = [.. Continuation.AsRead(line)];
        var conversation = new SentConversation(
            decorated, maxContextTokens, fixedOverhead,
            _tokenDensity.GetValueOrDefault(effectiveModel, TokenDensity.AsEstimated),
            read => AttachmentHydration.ApplyAsync(
                read,
                _attachmentSource,
                turnContext,
                new ReadImageContext(
                    _readImageStore, turnContext?.ConversationId, inputs.Images, inputs.Video, inputs.Audio, inputs.Documents,
                    MessageTruncator.DocumentPagesWithin(maxContextTokens, fixedOverhead) ?? int.MaxValue,
                    inputs.SoundWrittenDown),
                _mediaLimits,
                ct,
                inputs));

        using var media = _media?.Begin();
        var request = new ModelRequest(
            host, effectiveModel, options, conversation,
            new RequestLedger(_metricsPublisher, _tap, _counted, _summaries, asking, effectiveModel, maxContextTokens),
            media, WasWorkedPersistently);

        // The person asked for their conversation's summary themselves (/compact): the host answers
        // that turn, and what is read is everything before the ask, as a summary would be asked of it.
        var asksSummary = asking?.IsCompaction() == true;
        IReadOnlyList<ChatMessage> read = asksSummary ? decorated[..decorated.LastIndexOf(asking!)] : decorated;
        await conversation.ReadAsync(
            read, _summaries is null ? null : await _summaries.Kept.FindAsync(_summaries.History, ct));
        if (asksSummary)
        {
            var told = _summariser is null || asking!.GetEntryId() is not { } askedAs
                ? CompactionAnswers.NowhereToKeepIt
                : await _summariser.SummariseAskedAsync(request, askedAs, read, ct);
            var answer = new ChatResponseUpdate(ChatRole.Assistant, told)
            {
                MessageId = Guid.NewGuid().ToString("N"),
                ModelId = effectiveModel,
                FinishReason = ChatFinishReason.Stop
            };
            answer.SetTimestamp(_timeProvider.GetUtcNow());
            yield return answer;
            yield break;
        }

        if (_summariser is not null)
        {
            await _summariser.SummariseIfDueAsync(request, ct);
        }

        if (conversation.Overflowed)
        {
            request.Ledger.Truncated(conversation.Dropped, conversation.TokensBefore, conversation.TokensAfter, maxContextTokens);
        }

        await foreach (var update in ReadAnswerAsync(request, soFar, turnContext?.ConversationId, ct))
        {
            yield return update;
        }
    }

    // A provider now and then ends a reply with nothing in it — on prod, Pearl Research generated
    // what was by every sign a tool call and OpenRouter passed on none of it, finish "stop". After
    // a tool result that ends the turn with no word, so it is asked once more; nothing was shown,
    // so the second reply simply follows. Only there: after the person's own message an empty
    // reply is what the model chose.
    //
    // And a connection is lost in the middle of an answer now and then — OpenAI closes a plan's
    // socket after an hour, whatever is being said on it. The rest is asked for (AnswerSoFar).
    //
    // Or it says in the stream that it could not answer (its servers overloaded). A call it had made is run,
    // and otherwise it is asked again where that may help (AnswerSoFar): the turn goes on, and the error is
    // said on the call it came after (TemporaryError), once however often it is met. Words are carried on
    // from as after a lost connection, with nothing said of it. Where nothing goes on, it is the turn's failure.
    private async IAsyncEnumerable<ChatResponseUpdate> ReadAnswerAsync(
        ModelRequest request, AnswerSoFar soFar, string? conversationId, [EnumeratorCancellation] CancellationToken ct)
    {
        var (options, conversation) = (request.Options, request.Conversation);
        var noted = request.WithNotes(conversation.Kept);
        var sent = request.OnTheWire(noted);
        string? toldOn = null;
        while (true)
        {
            var heard = new StreamedAnswer(answered: soFar.HasWords);
            IOException? lost = null;
            var served = asked().ResendingOnOverflowAsync(cutToWhatTheProviderCounted, ct).TellingSchemaRefusalsAsync(options, ct);
            await using var reading = DsmlToolCalls.RepairAsync(served, ct).GetAsyncEnumerator(ct);
            while (true)
            {
                try
                {
                    if (!await reading.MoveNextAsync())
                    {
                        break;
                    }
                }
                catch (IOException ex) when (!ct.IsCancellationRequested && (heard.Finish is not null || soFar.CanBeTakenUp(options)))
                {
                    lost = heard.Finish is null ? ex : null;
                    break;
                }

                var update = reading.Current;
                heard.Read(update, _timeProvider.GetUtcNow());
                soFar.Show(update);

                yield return update;
            }

            if (lost is not null)
            {
                if (soFar.EndOfALostThought() is { } end)
                {
                    yield return end;
                }

                var wait = soFar.Lose();
                _logger?.LogWarning(
                    lost, "An answer of {Model} in conversation {Conversation} was lost on its way ({Loss} so far): {Next}",
                    request.Model, conversationId, soFar.Losses,
                    soFar.HasCall ? "the call it had made is run" : soFar.HasWords ? "the rest is asked for" : "it is asked for again");
                if (soFar.HasCall)
                {
                    yield break;
                }

                await askingAgainAsync(reading, wait);
                continue;
            }

            // Each ask was paid for, so each is billed.
            await request.Ledger.BillAsync(heard.Usage, round: true, ct);
            if (heard.Usage?.Details?.InputTokenCount is { } counted)
            {
                conversation.Recalibrate(counted);
                _tokenDensity[request.Model] = conversation.Density;
            }

            // Asked of what was sent before the clips moved: a read video's clip follows the tool
            // results as a user-role message, and nobody said it.
            var followsAResult = noted.LastOrDefault()?.Role == ChatRole.Tool;
            var isEmpty = followsAResult && !heard.Answered && (heard.Finish is null || heard.Finish == ChatFinishReason.Stop);
            var again = soFar.WaitAfter(heard.Failure, isEmpty, options);
            if (heard.Failure is { } failure)
            {
                if (again is null && !soFar.HasCall)
                {
                    throw new AnswerFailedException(failure.Message);
                }

                _logger?.LogWarning(
                    "An answer of {Model} in conversation {Conversation} failed ({Failure}): {Next}",
                    request.Model, conversationId, failure.Message,
                    again is { } after ? $"it is asked for again in {after.TotalSeconds:0} s" : "the call it had made is run");
                if (soFar.EndOfALostThought() is { } end)
                {
                    yield return end;
                }

                var call = soFar.LastCall
                           ?? (followsAResult && !soFar.HasWords ? CompactedConversation.LastCallIn(conversation.Decorated) : null);
                if (call is not null && call != toldOn)
                {
                    toldOn = call;
                    yield return soFar.Failed(TemporaryError.After(call, failure));
                }
            }

            if (again is not { } pause)
            {
                yield break;
            }

            await askingAgainAsync(reading, pause);
        }

        IAsyncEnumerable<ChatResponseUpdate> asked() => request.Provider.Turns.GetStreamingResponseAsync(
            [.. sent, .. soFar.CarriedOn()], _shape.AsSent(options, request.Model), ct);

        IAsyncEnumerable<ChatResponseUpdate>? cutToWhatTheProviderCounted(ContextOverflow refused)
        {
            var window = conversation.CutTo(refused);
            _tokenDensity[request.Model] = conversation.Density;
            if (window is null)
            {
                return null;
            }

            request.Ledger.Truncated(conversation.Dropped, conversation.TokensBefore, conversation.TokensAfter, window);
            noted = request.WithNotes(conversation.Kept);
            sent = request.OnTheWire(noted);
            return asked();
        }

        // Hung up first: a plan's line answers one request at a time.
        async Task askingAgainAsync(IAsyncDisposable reading, TimeSpan wait)
        {
            await reading.DisposeAsync();
            soFar.TakeUp();
            await Task.Delay(wait, _timeProvider, ct);
        }
    }

    // Whether a turn the conversation holds was worked persistently, by what the agent kept on its
    // message: the effort it resolved, by the name the turn's options carried, and the model it ran on.
    // A model that takes no such effort was asked for the most it does, and that is no mode to tell it of.
    private bool WasWorkedPersistently(ChatMessage asked) =>
        asked.GetModel() is { } model && _shape.IsPersistent(asked.GetExactEffort(), model);

    public object? GetService(Type serviceType, object? key = null)
    {
        if (serviceType == typeof(ChatClientMetadata))
        {
            return Metadata;
        }

        // Asked for by an evaluation harness after a turn, and by nothing in a deployment. The
        // route only exists once a response has streamed, so a caller that asks before one has
        // gets null rather than the configured model dressed up as the served one.
        if (serviceType == typeof(ServedRoute))
        {
            return _tap.Route;
        }

        return serviceType.IsInstanceOfType(this)
            ? this
            : _host.Turns.GetService(serviceType, key);
    }

    public void Dispose()
    {
        _host.Dispose();
        _withoutPlan?.Dispose();
        _planSocket?.Dispose();
    }

    // One handler (= one connection pool) for the whole process: a per-conversation
    // handler would pay a fresh TCP+TLS handshake to OpenRouter on every new
    // conversation's first LLM call.
    internal static SocketsHttpHandler SharedHandler => HostedConnectionPool.Shared;
}