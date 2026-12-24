using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Domain.Agents;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.DTOs.WebChat;
using Domain.Exceptions;
using Domain.Extensions;
using Domain.Prompts;
using Domain.Skills;
using Infrastructure.Agents.Mcp;
using Infrastructure.Metrics;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using OpenAI.Responses;

namespace Infrastructure.Agents.ChatClients;

public sealed class OpenRouterChatClient : IChatClient
{
    private readonly Host _host;
    private readonly List<HttpClient> _httpClients = [];
    private readonly ConcurrentQueue<decimal> _costQueue = new();
    private readonly ConcurrentQueue<long> _cachedTokenQueue = new();
    private readonly ServedRouteSink _routeSink = new();
    private readonly HeldMedia _media = new();
    private readonly ChatGptPlanSocket? _planSocket;
    private readonly ChatGptPlanPayment? _chatGptPlan;

    // The same host with no plan ahead of it, for a request the plan stood aside from.
    private readonly Host? _withoutPlan;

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
    private readonly Func<string, IReadOnlyList<string>> _modelOwnEfforts;
    private readonly ConversationSummaries? _summaries;
    private readonly ConversationCount? _counted;
    private readonly ILogger? _logger;

    // A twentieth of the size: how much more a conversation grows before a summary that did not come
    // is asked for again.
    private const int SummaryRetryFraction = 20;

    // Fewer characters than this is no handoff of a conversation that size, whatever it says: the turn
    // it is asked of was told to keep a reply beside its calls to a line or two (persistent.md), and a
    // line or two read in place of hours of work is worse than the window's cut.
    private const int LeastSummaryChars = 400;

    // Fewer tokens of conversation than this and a summary saves nothing, and an honest one would be
    // shorter than LeastSummaryChars: the person who asks for it (/compact) is told so, and no request made.
    private const int LeastTokensToSummarise = 1_000;

    // The size the conversation must pass before it is asked for a summary again: after one that did
    // not come, and after one that left it over its size all the same.
    private int _summaryWaits;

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
        _modelOwnEfforts = modelOwnEfforts ?? (_ => []);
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
        // A line to carry a conversation on by: a call of none (memory's) has nothing to carry on.
        _planSocket = chatGptPlan is not null && !string.IsNullOrWhiteSpace(sessionId)
            ? new ChatGptPlanSocket(chatGptPlan.Sessions, sessionId, transportHandler ?? HostedConnectionPool.Shared, _media)
            : null;
        _chatGptPlan = chatGptPlan;
        HttpMessageHandler openRouter = new WireHandler(_costQueue, _cachedTokenQueue, _routeSink, _media, sessionId, providerRouting)
        {
            InnerHandler = transportHandler ?? HostedConnectionPool.Shared
        };
        if (chatGptPlan is { OpenRouterPays: true })
        {
            _withoutPlan = hostOver(openRouter, apiKey);
        }

        // A household paid for by its plan alone has no key, and the client does not take an empty one:
        // nothing is ever sent with this (ChatGptPlanHandler).
        _host = hostOver(
            chatGptPlan is null ? openRouter : new ChatGptPlanHandler(
                chatGptPlan, sessionId, transportHandler ?? HostedConnectionPool.Shared, _media, _planSocket, _mediaLimits,
                content => OpenRouterHttpHelpers.WrapWithUsageTee(content, _costQueue, _cachedTokenQueue, _routeSink))
            {
                InnerHandler = openRouter
            },
            chatGptPlan is { OpenRouterPays: false } ? "none" : apiKey);

        // A turn stands still for as long as its summary is waited on, so a host that was silent for all of
        // that is not asked the same again, where one silent over a turn's answer is.
        Host hostOver(HttpMessageHandler handler, string key) => new(
            clientOver(handler, key, answerWithin, repeatsSilence: true),
            clientOver(handler, key, summaries?.AnswerWithin ?? answerWithin, repeatsSilence: false));

        // The handlers go on to the process's one pool, which no client's end is the end of.
        IChatClient clientOver(HttpMessageHandler handler, string key, TimeSpan? within, bool repeatsSilence)
        {
            var http = new HttpClient(handler, disposeHandler: false);
            http.Timeout = within ?? http.Timeout;
            _httpClients.Add(http);
            return CreateClient(endpoint, key, model, new HttpClientPipelineTransport(http), within,
                new OpenRouterRetryPolicy(maxRetries ?? OpenRouterRetryPolicy.DefaultMaxRetries, repeatsSilence));
        }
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
        _modelOwnEfforts = _ => [];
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
        _host = new Host(innerClient, innerClient);
    }

    // Off for a host that must never be sent a turn twice (Lemonade).
    private bool AsksAgain => _maxRetries != 0;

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
        Host host,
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
        Task<IReadOnlyList<ChatMessage>> hydrated(IReadOnlyList<ChatMessage> read) => AttachmentHydration.ApplyAsync(
            read,
            _attachmentSource,
            turnContext,
            new ReadImageContext(
                _readImageStore, turnContext?.ConversationId, inputs.Images, inputs.Video, inputs.Audio, inputs.Documents,
                MessageTruncator.DocumentPagesWithin(maxContextTokens, fixedOverhead) ?? int.MaxValue,
                inputs.SoundWrittenDown),
            _mediaLimits,
            ct,
            inputs);

        // As it goes to the model: its clips where a provider takes them, and no bytes in its text.
        using var media = _media.Begin();
        IReadOnlyList<ChatMessage> asSent(IReadOnlyList<ChatMessage> whole) =>
            MediaInputParts.AsSent(_httpClients.Count == 0 ? whole : media.Named(whole));

        var asking = line.LastOrDefault(m => m.Role == ChatRole.User);
        var sender = asking?.GetSenderId();
        var account = asking?.GetAccountId();
        var agent = asking?.GetAgentId();
        var turn = new TurnLabels(asking?.GetConversationContext()?.Origin.ChannelId, asking?.GetAppTurn()?.AppId);

        ContextSize readingAs(long tokens) => new((int)tokens, _summaries?.AtTokens(effectiveModel), maxContextTokens);

        // Each request is billed as it answers, to the deployment's metrics and to the conversation that
        // pays for it (ConversationCount). A round of the conversation's own turn says what it reads as
        // from there: what the round read and what it answered, which the next one begins from.
        async Task billAsync(UsageContent? usage, bool round)
        {
            if (PublishUsage(usage, sender, account, agent, effectiveModel, turn) is { } billed && _counted is { } counted)
            {
                await counted.Kept.CountAsync(
                    counted.Conversation,
                    round && counted.OwnRounds ? billed with { Context = readingAs(billed.InputTokens + billed.OutputTokens) } : billed,
                    ct);
            }
        }

        // A Continue's hidden ask is its turn's message, read above for who carries the turn on; the
        // model is sent the conversation as it was cut off, and the ask only where it must be.
        List<ChatMessage> decorated = [.. Continuation.AsRead(line)];

        // The person asked for their conversation's summary themselves (/compact): the host answers
        // that turn, below, and what is read is everything before the ask, as a summary would be asked
        // of it.
        var asksSummary = asking?.IsCompaction() == true;
        IReadOnlyList<ChatMessage> read = asksSummary ? decorated[..decorated.LastIndexOf(asking!)] : decorated;

        // A conversation that was summarised is read through its summary by every turn after, before
        // anything is put back into it: what the summary covers is fetched for nobody.
        var compaction = _summaries is null ? null : await _summaries.Kept.FindAsync(_summaries.History, ct);
        var transformedMessages = await hydrated(CompactedConversation.AsRead(read, compaction));

        var density = _tokenDensity.GetValueOrDefault(effectiveModel, TokenDensity.AsEstimated);
        IReadOnlyList<ChatMessage> withNotes(IReadOnlyList<ChatMessage> kept) => SkillPreloadNote.AsSent(
            PersistentTurnNote.AsSent(SpokenTurnNote.AsSent(kept, options?.Instructions), WasWorkedPersistently));

        var truncated = MessageTruncator.Truncate(
            transformedMessages, maxContextTokens,
            out var droppedCount, out var tokensBefore, out var tokensAfter,
            out var overflowDetected, fixedOverheadTokens: fixedOverhead, density: density);

        // What a summary written now, unasked, would be asked of and end on, and the call a reader is
        // shown it on; null where none is due.
        async Task<UnaskedSummary?> unaskedSummaryAsync()
        {
            if (CompactedConversation.EndOf(decorated) is { } end)
            {
                return end == compaction?.AfterCallId
                    ? null
                    : new UnaskedSummary(truncated, summary => ConversationCompaction.AfterCall(end, summary),
                        CompactedConversation.LastCallOfRound(decorated, end));
            }

            if (CompactedConversation.BeforeTurn(decorated) is not var (through, from)
                || CompactedConversation.NotYetSummarised(decorated[..from], compaction) == 0)
            {
                return null;
            }

            // Past the size by this turn's own messages (a long paste, a file) rather than by the turns
            // before, a summary would stand for next to nothing: those must weigh half of what is sent.
            var before = MessageTruncator.Truncate(
                await hydrated(CompactedConversation.AsRead(decorated[..from], compaction)), maxContextTokens,
                out _, out var weighed, out _, out _, fixedOverheadTokens: fixedOverhead, density: density);
            return weighed * 2 < tokensBefore
                ? null
                : new UnaskedSummary(before, summary => ConversationCompaction.OfTurn(through, summary), null);
        }

        if (asksSummary)
        {
            string told;
            if (_summaries is null || asking!.GetEntryId() is not { } askedAs)
            {
                told = CompactionAnswers.NowhereToKeepIt;
            }
            else if (CompactedConversation.NotYetSummarised(read, compaction) == 0)
            {
                told = CompactionAnswers.NothingYet;
            }
            else if (transformedMessages.Sum(MessageTruncator.EstimateMessageTokens) < LeastTokensToSummarise)
            {
                told = CompactionAnswers.TooShort;
            }
            else
            {
                var (summary, lacking) = await SummaryAsync(
                    host, asSent(withNotes(truncated)), options, effectiveModel, personAsked: true, usage => billAsync(usage, round: false), ct);
                if (summary is null)
                {
                    _logger?.LogWarning(
                        "Conversation {Conversation} was not summarised when asked to be: {Why}", _summaries.History, lacking);
                    told = CompactionAnswers.NotSummarised(lacking!);
                }
                else
                {
                    // It ends with this turn, the ask and this answer to it: no later turn reads either.
                    var kept = ConversationCompaction.OfTurn(askedAs, summary) with
                    {
                        Marks = CompactedConversation.MarksKept(decorated, compaction)
                    };
                    await _summaries.Kept.KeepAsync(_summaries.History, kept, ct);
                    MessageTruncator.Truncate(
                        CompactedConversation.AsRead(decorated, kept), null,
                        out _, out var summarised, out _, out _, fixedOverheadTokens: fixedOverhead, density: new TokenDensity(density.Latest, []));
                    _summaryWaits = 0;
                    // No round follows to say how little the conversation reads as now.
                    if (_counted is { OwnRounds: true } counted)
                    {
                        await counted.Kept.ReadsAsAsync(counted.Conversation, readingAs(summarised), ct);
                    }

                    PublishTruncation(sender, account, effectiveModel, read.Count, tokensBefore, summarised, maxContextTokens);
                    _logger?.LogInformation(
                        "Conversation {Conversation} was summarised when asked to be: {Before} tokens read as {After}",
                        _summaries.History, tokensBefore, summarised);
                    told = CompactionAnswers.Summarised(tokensBefore, summarised);
                }
            }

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

        // A conversation grown past its model's size is asked for its summary before anything is cut, and
        // carries on from that, at any effort. Where the summary ends is what finds it again
        // (ConversationCompaction), and no end is summarised twice: a turn at work ends it on the round
        // of tools it just finished, and a turn's first request (a conversation that grew there between
        // turns, by talk with no tools or a turn that passed the size in one request) with the turn
        // before, as Codex summarises before a turn. That one holds nothing of this turn, which has no
        // call yet to show it on.
        if (_summaries?.AtTokens(effectiveModel) is { } size
            && tokensBefore > Math.Max(size, _summaryWaits)
            && await unaskedSummaryAsync() is { } due)
        {
            // The reply stands still for as long as the summary takes: whoever reads it is told one is
            // being written, and then that it was, or that it did not come (ConversationCompactedContent).
            void say(CompactionMark mark)
            {
                if (due.ShownOn is { } shownOn)
                {
                    BesideReplyContent.FeedOf(options)?.Invoke(
                        new AgentResponseUpdate { Contents = [new ConversationCompactedContent(shownOn, mark)] });
                }
            }

            say(new CompactionMark(tokensBefore));
            var (summary, lacking) = await SummaryAsync(
                host, asSent(withNotes(due.Asked)), options, effectiveModel, personAsked: false, usage => billAsync(usage, round: false), ct);
            if (summary is null)
            {
                // The conversation goes whole, and is asked again only once it has grown some more, or
                // every request of the turn would pay for a second one.
                _summaryWaits = tokensBefore + size / SummaryRetryFraction;
                _logger?.LogWarning(
                    "Conversation {Conversation} was not summarised at {Tokens} tokens: {Why}", _summaries.History, tokensBefore, lacking);
                say(new CompactionMark(tokensBefore, Withdrawn: true));
            }
            else
            {
                var whole = tokensBefore;
                // Kept at once, with where the ones before it were written: it is paid for, whatever
                // becomes of the request that reads it.
                compaction = due.EndingWith(summary) with
                {
                    Marks = CompactedConversation.MarksKept(decorated, compaction)
                };
                await _summaries.Kept.KeepAsync(_summaries.History, compaction, ct);
                transformedMessages = await hydrated(CompactedConversation.AsRead(decorated, compaction));
                // Counted for the messages by their place, which a summary moves.
                density = new TokenDensity(density.Latest, []);
                truncated = MessageTruncator.Truncate(
                    transformedMessages, maxContextTokens,
                    out droppedCount, out tokensBefore, out tokensAfter,
                    out overflowDetected, fixedOverheadTokens: fixedOverhead, density: density);

                // Half the size again from where the summary left it: nothing where that is small, and
                // where what no summary covers is itself over the size, not a summary a round.
                _summaryWaits = tokensBefore + size / 2;

                // And again with its own place, once it is known what it reads as: what a reader is told.
                var written = new CompactionMark(whole, tokensBefore);
                if (due.ShownOn is { } shownOn)
                {
                    compaction = compaction with
                    {
                        Marks = new Dictionary<string, CompactionMark>(compaction.Marks ?? new Dictionary<string, CompactionMark>())
                        {
                            [shownOn] = written
                        }
                    };
                    await _summaries.Kept.KeepAsync(_summaries.History, compaction, ct);
                }

                say(written);
                PublishTruncation(sender, account, effectiveModel, decorated.Count - transformedMessages.Count, whole, tokensBefore, size);
                _logger?.LogInformation(
                    "Conversation {Conversation} was summarised: {Before} tokens read as {After}", _summaries.History, whole, tokensBefore);
            }
        }

        if (overflowDetected)
        {
            PublishTruncation(sender, account, effectiveModel, droppedCount, tokensBefore, tokensAfter, maxContextTokens);
        }

        // Last, on what is left to send: a preload is recorded as a pair and sent as a note, and
        // everything above — who is speaking, what is pinned, what a group weighs — is asked of
        // the record, where the last user-role message is still the person's.
        // A turn spoken in WebChat's voice mode reads the voice rules beside it, and a conversation
        // worked persistently what that asks of it where the mode began, both placed before the
        // preload note is so that note still lands ahead of the whole request (withNotes).
        var noted = withNotes(truncated);
        var sent = asSent(noted);

        IAsyncEnumerable<ChatResponseUpdate> asked() => host.Turns.GetStreamingResponseAsync(
            [.. sent, .. soFar.CarriedOn()], WithExactReasoningEffort(WithVerbatimStrictSchema(options), effectiveModel), ct);

        void recalibrate(long counted)
        {
            density = density.CountedAs(counted, tokensAfter, transformedMessages, truncated);
            _tokenDensity[effectiveModel] = density;
        }

        // The net under the calibration: a conversation's first request has nothing to go by but the
        // estimate, and one tool result can outgrow what the last request said. The provider's own
        // count settles the density, its own maximum bounds the window, and what that cuts is sent
        // once. Null where that cuts nothing more — the refusal stands.
        IAsyncEnumerable<ChatResponseUpdate>? cutToWhatTheProviderCounted(ContextOverflow refused)
        {
            recalibrate(refused.CountedTokens);
            var window = Math.Min(maxContextTokens ?? refused.MaxTokens, refused.MaxTokens);
            truncated = MessageTruncator.Truncate(
                transformedMessages, window,
                out var droppedNow, out tokensBefore, out tokensAfter,
                out _, fixedOverheadTokens: fixedOverhead, density: density);
            if (droppedNow <= droppedCount)
            {
                return null;
            }

            droppedCount = droppedNow;
            PublishTruncation(sender, account, effectiveModel, droppedCount, tokensBefore, tokensAfter, window);
            noted = withNotes(truncated);
            sent = asSent(noted);
            return asked();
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
        string? toldOn = null;
        while (true)
        {
            UsageContent? usage = null;
            ChatFinishReason? finish = null;
            IOException? lost = null;
            ErrorContent? failure = null;
            var answered = soFar.HasWords;

            var served = ResendingOnOverflowAsync(asked(), cutToWhatTheProviderCounted, ct);
            await using var reading = DsmlToolCalls.RepairAsync(SchemaRefusalsAsync(served, options, ct), ct).GetAsyncEnumerator(ct);
            while (true)
            {
                try
                {
                    if (!await reading.MoveNextAsync())
                    {
                        break;
                    }
                }
                catch (IOException ex) when (!ct.IsCancellationRequested && (finish is not null || soFar.CanBeTakenUp(options)))
                {
                    lost = finish is null ? ex : null;
                    break;
                }

                var update = reading.Current;
                // The Responses adapter leaves MessageId empty where the chat wire stamped the
                // completion id, and everything that reassembles a streamed turn keys on it. The
                // response id is one id per model turn — the aggregation the consumers want.
                update.MessageId ??= update.ResponseId;
                update.SetTimestamp(_timeProvider.GetUtcNow());
                // OpenAI ends an answer that ran out of room with an event of its own, which the adapter passes
                // on saying neither why it ended nor what it cost.
                if (update.RawRepresentation is StreamingResponseIncompleteUpdate { Response: { } cutShort })
                {
                    var ended = cutShort.AsChatResponse();
                    update.FinishReason ??= ended.FinishReason;
                    update.Contents = [.. update.Contents, .. ended.Usage is { } spent ? [new UsageContent(spent)] : Array.Empty<AIContent>()];
                }

                // What a persistent answer says of its deadline and its clock is nobody's to read, keep
                // or send back (PersistentReasoning).
                if (update.Contents.Any(PersistentReasoning.IsOfAnAnswer))
                {
                    update.Contents = [.. update.Contents.Where(content => !PersistentReasoning.IsOfAnAnswer(content))];
                }

                if (FailureTold(update) is { } told)
                {
                    failure ??= told;
                    update.Contents = [.. update.Contents.Where(content => content is not ErrorContent)];
                }

                usage = update.Contents.OfType<UsageContent>().FirstOrDefault() ?? usage;
                finish = update.FinishReason ?? finish;
                answered |= Answers(update);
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
                    effectiveModel, turnContext?.ConversationId, soFar.Losses,
                    soFar.HasCall ? "the call it had made is run" : soFar.HasWords ? "the rest is asked for" : "it is asked for again");
                if (soFar.HasCall)
                {
                    yield break;
                }

                await askingAgainAsync(reading, wait);
                continue;
            }

            // Each ask was paid for, so each is billed.
            await billAsync(usage, round: true);
            if (usage?.Details?.InputTokenCount is { } counted)
            {
                recalibrate(counted);
            }

            // Asked of what was sent before the clips moved: a read video's clip follows the tool
            // results as a user-role message, and nobody said it.
            var followsAResult = noted.LastOrDefault()?.Role == ChatRole.Tool;
            var again = soFar.WaitAfter(
                failure, isEmpty: followsAResult && !answered && (finish is null || finish == ChatFinishReason.Stop), options);
            if (failure is not null)
            {
                if (again is null && !soFar.HasCall)
                {
                    throw new AnswerFailedException(failure.Message);
                }

                _logger?.LogWarning(
                    "An answer of {Model} in conversation {Conversation} failed ({Failure}): {Next}",
                    effectiveModel, turnContext?.ConversationId, failure.Message,
                    again is { } after ? $"it is asked for again in {after.TotalSeconds:0} s" : "the call it had made is run");
                if (soFar.EndOfALostThought() is { } end)
                {
                    yield return end;
                }

                var call = soFar.LastCall ?? (followsAResult && !soFar.HasWords ? CompactedConversation.LastCallIn(decorated) : null);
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

        // Hung up first: a plan's line answers one request at a time.
        async Task askingAgainAsync(IAsyncDisposable reading, TimeSpan wait)
        {
            await reading.DisposeAsync();
            soFar.TakeUp();
            await Task.Delay(wait, _timeProvider, ct);
        }
    }

    private void PublishTruncation(
        string? sender, string? account, string model, int dropped, int tokensBefore, int tokensAfter, int? window) =>
        _metricsPublisher.Publish(new ContextTruncationEvent
        {
            Sender = sender ?? "unknown",
            UserId = account,
            Model = model,
            DroppedMessages = dropped,
            EstimatedTokensBefore = tokensBefore,
            EstimatedTokensAfter = tokensAfter,
            MaxContextTokens = window ?? 0
        });

    // Only a refusal that comes before anything was shown can be answered with another request, and
    // only once: a second one means the cut did not help.
    private static async IAsyncEnumerable<ChatResponseUpdate> ResendingOnOverflowAsync(
        IAsyncEnumerable<ChatResponseUpdate> updates,
        Func<ContextOverflow, IAsyncEnumerable<ChatResponseUpdate>?> cut,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var reading = updates.GetAsyncEnumerator(ct);
        try
        {
            var first = true;
            while (true)
            {
                bool more;
                try
                {
                    more = await reading.MoveNextAsync();
                }
                catch (ClientResultException ex) when (
                    first && ContextOverflow.TryRead(ex) is { } refused && cut(refused) is { } again)
                {
                    await reading.DisposeAsync();
                    reading = again.GetAsyncEnumerator(ct);
                    first = false;
                    continue;
                }

                if (!more)
                {
                    yield break;
                }

                first = false;
                yield return reading.Current;
            }
        }
        finally
        {
            await reading.DisposeAsync();
        }
    }

    // Words or a call; reasoning alone, or blank text, leaves the person with nothing to read.
    private static bool Answers(ChatResponseUpdate update) =>
        update.Contents.Any(c => c is FunctionCallContent || c is TextContent { Text: var text } && !string.IsNullOrWhiteSpace(text));

    // The channel a turn came on and the built app whose ask it was, which its usage is counted under.
    private sealed record TurnLabels(string? Channel, string? AppId);

    // Told to the deployment's metrics, and handed back as the conversation counts it; nothing where the
    // reply said no usage.
    private RequestUsage? PublishUsage(
        UsageContent? usage, string? sender, string? account, string? agent, string model, TurnLabels turn)
    {
        if (usage?.Details is null)
        {
            return null;
        }

        var billed = new TokenUsageEvent
        {
            Sender = sender ?? "unknown",
            UserId = account,
            AgentId = agent,
            Channel = turn.Channel,
            AppId = turn.AppId,
            Model = model,
            InputTokens = (int)(usage.Details.InputTokenCount ?? 0),
            OutputTokens = (int)(usage.Details.OutputTokenCount ?? 0),
            CachedInputTokens = DrainCachedTokenQueue() ?? ReadCachedInputTokens(usage.Details),
            Cost = DrainCostQueue() ?? 0m
        };
        _metricsPublisher.Publish(billed);
        return new RequestUsage(billed.InputTokens, billed.OutputTokens, billed.CachedInputTokens);
    }

    // A strict schema goes out as it was written. The adapter would otherwise rewrite it into the
    // subset it assumes strict mode takes — moving `minimum`, `maximum` and their kind into the
    // description, where nothing enforces them — and the schema a channel asked for is a contract
    // it parses the answer against, not a hint. Pre-setting the text format through the raw
    // options is the adapter's own way in; it only fills a format nobody set. A non-strict
    // schema keeps the adapter's handling, which is what memory's lenient readers were built on.
    private static ChatOptions? WithVerbatimStrictSchema(ChatOptions? options)
    {
        if (!AsksStrictFormat(options) || options!.ResponseFormat is not ChatResponseFormatJson { Schema: { } schema } json)
        {
            return options;
        }

        var verbatim = options.Clone();
        var inner = options.RawRepresentationFactory;
        verbatim.RawRepresentationFactory = client =>
        {
            var raw = inner?.Invoke(client) as CreateResponseOptions ?? new CreateResponseOptions();
            raw.TextOptions ??= new ResponseTextOptions();
            raw.TextOptions.TextFormat = ResponseTextFormat.CreateJsonSchemaFormat(
                json.SchemaName ?? "json_schema",
                BinaryData.FromString(schema.GetRawText()),
                json.SchemaDescription,
                jsonSchemaIsStrict: true);
            return raw;
        };
        return verbatim;
    }

    // A summary due unasked: the request it is asked of, where it ends, and the call a reader is shown
    // it on, if any.
    private sealed record UnaskedSummary(
        IReadOnlyList<ChatMessage> Asked, Func<string, ConversationCompaction> EndingWith, string? ShownOn);

    // The conversation's own summary, asked of the model that holds it: the request as it would have
    // gone, so the prompt cached of it is read rather than paid for again, with the ask as its last
    // message and no call allowed. It says why where none came, or none that is one: refused,
    // unreachable, timed out, broken off, empty or too short.
    //
    // A failure told in the stream is asked about once more, whatever had been said before it: nobody
    // was shown any of it, and a ChatGPT plan that reached its limit there stands aside for OpenRouter
    // from the next call on (ChatGptPlanHandler). So is one whose connection was lost. What was written up to
    // the failure is never a summary. An overload is waited out where the person asked, as an answer's is.
    //
    // Unasked for, a summary is a saving: the turn is never failed for the lack of one, and only its own
    // stop ends it here. Where the person asked (/compact) it is the turn, and an account that cannot
    // pay for it fails that as it would any other, in the words an owner can act on.
    private async Task<(string? Summary, string? Lacking)> SummaryAsync(
        Host host, IReadOnlyList<ChatMessage> sent, ChatOptions? options, string model, bool personAsked, Func<UsageContent?, Task> billed, CancellationToken ct)
    {
        var asked = options?.Clone() ?? new ChatOptions();
        asked.ToolMode = ChatToolMode.None;
        asked.ResponseFormat = null;
        var overloads = new AnswerSoFar(_maxRetries);
        try
        {
            for (var ask = 0; ; ask++)
            {
                List<ChatResponseUpdate> updates;
                try
                {
                    updates = await host.Summaries
                        .GetStreamingResponseAsync([.. sent, new ChatMessage(ChatRole.User, CompactionPrompt.Ask)], WithExactReasoningEffort(asked, model), ct)
                        .ToListAsync(ct);
                }
                catch (IOException) when (AsksAgain && ask == 0 && !ct.IsCancellationRequested)
                {
                    continue;
                }

                await billed(updates.SelectMany(u => u.Contents).OfType<UsageContent>().LastOrDefault());
                if (updates.Select(FailureTold).LastOrDefault(told => told is not null) is { } failure)
                {
                    if (personAsked && AnswerSoFar.IsOverload(failure.ErrorCode))
                    {
                        if (overloads.WaitAfter(failure, isEmpty: true, asked) is { } wait)
                        {
                            await Task.Delay(wait, _timeProvider, ct);
                            continue;
                        }
                    }
                    else if (AsksAgain && ask == 0)
                    {
                        continue;
                    }

                    return (null, failure.Message);
                }

                var summary = string.Concat(updates.SelectMany(u => u.Contents).OfType<TextContent>().Select(t => t.Text)).Trim();
                return summary.Length >= LeastSummaryChars
                    ? (summary, null)
                    : (null, $"the model answered in {summary.Length} characters");
            }
        }
        // The provider's read timeout is a cancellation nobody asked for, and a failure the pipeline
        // tried again comes as all of its tries together.
        catch (Exception ex) when (
            !ct.IsCancellationRequested
            && !(personAsked && ex is TurnRefusedException or ClientResultException { Status: 401 or 402 })
            && ex is ClientResultException or HttpRequestException or SocketException or IOException
                or OperationCanceledException or AggregateException or TurnRefusedException)
        {
            return (null, ex.Message);
        }
    }

    // What a stream said went wrong, under a 200: an `error` event is the adapter's error content, and a
    // `response.failed` it hands on with no content at all.
    private static ErrorContent? FailureTold(ChatResponseUpdate update)
    {
        var told = update.Contents.OfType<ErrorContent>().LastOrDefault()
                   ?? (update.RawRepresentation is StreamingResponseFailedUpdate failed
                       ? new ErrorContent(failed.Response?.Error?.Message) { ErrorCode = failed.Response?.Error?.Code.ToString() }
                       : null);
        return told is null || !string.IsNullOrWhiteSpace(told.Message)
            ? told
            : new ErrorContent("the provider failed to answer") { ErrorCode = told.ErrorCode };
    }

    // Whether a turn the conversation holds was worked persistently, by what the agent kept on its
    // message: the effort it resolved, by the name the turn's options carried, and the model it ran on.
    // A model that takes no such effort was asked for the most it does, and that is no mode to tell it of.
    private bool WasWorkedPersistently(ChatMessage asked) => asked.GetModel() is { } model && IsPersistent(asked.GetExactEffort(), model);

    private bool IsPersistent(string? effort, string model) =>
        effort is AgentConfigPatch.PersistentEffort && _modelOwnEfforts(model).Contains(AgentConfigPatch.PersistentEffort);

    // OpenRouter takes two efforts Microsoft.Extensions.AI has no member for, minimal and max
    // (ReasoningLevel). One goes out by its own name through the raw options, which the adapter only
    // fills where nobody set them; the summary is set beside it as the adapter would have set it.
    //
    // An effort only some models take (persistent) is written for those alone: OpenRouter refuses the
    // request of any other for an effort it does not know, so that one is asked for the most it does.
    // What the name becomes on the wire is the wire's (PersistentReasoning).
    private ChatOptions? WithExactReasoningEffort(ChatOptions? options, string model)
    {
        if (options?.AdditionalProperties?.TryGetValue(ExactReasoningEffortKey, out var value) != true
            || value is not string asked)
        {
            return options;
        }

        var name = AgentConfigPatch.SupportedEfforts.Contains(asked) || _modelOwnEfforts(model).Contains(asked) ? asked : "max";

        var exact = options.Clone();
        var inner = options.RawRepresentationFactory;
        exact.RawRepresentationFactory = client =>
        {
            var raw = inner?.Invoke(client) as CreateResponseOptions ?? new CreateResponseOptions();
            raw.ReasoningOptions = new ResponseReasoningOptions
            {
                ReasoningEffortLevel = new ResponseReasoningEffortLevel(name),
                ReasoningSummaryVerbosity = options.Reasoning?.Output switch
                {
                    ReasoningOutput.Summary => ResponseReasoningSummaryVerbosity.Concise,
                    ReasoningOutput.Full => ResponseReasoningSummaryVerbosity.Detailed,
                    _ => (ResponseReasoningSummaryVerbosity?)null
                }
            };
            return raw;
        };
        return exact;
    }

    // A request carrying a strict schema that the provider answers 400 is refused for the schema more often than
    // not, and the same request fails alike every time: said as that refusal, so a channel whose caller wrote the
    // schema (a built app's ask) tells it to fix the schema rather than to ask again. The provider's words ride
    // along. Any other status, or a 400 to a request with no schema, is the failure it was.
    private static async IAsyncEnumerable<ChatResponseUpdate> SchemaRefusalsAsync(
        IAsyncEnumerable<ChatResponseUpdate> updates, ChatOptions? options, [EnumeratorCancellation] CancellationToken ct)
    {
        var strict = AsksStrictFormat(options);
        await using var reading = updates.GetAsyncEnumerator(ct);
        while (true)
        {
            bool more;
            try
            {
                more = await reading.MoveNextAsync();
            }
            catch (ClientResultException ex) when (strict && ex.Status == 400)
            {
                throw new ResponseFormatRefusedException(ex.Message, ex);
            }

            if (!more)
            {
                yield break;
            }

            yield return reading.Current;
        }
    }

    private static bool AsksStrictFormat(ChatOptions? options) =>
        options is { ResponseFormat: ChatResponseFormatJson { Schema: not null } }
        && options.AdditionalProperties?.TryGetValue(StrictResponseFormatKey, out var strict) == true
        && strict is true;

    // Set by McpAgent on a turn whose message asked for a format. Deliberately not the adapter's
    // own `strict` key: that one is a single switch for the format and every tool, and a strict
    // tool has its parameter schema rewritten — an optional parameter made required. Only the
    // answer's schema is asked to be strict; the tools go out as they would on any other turn.
    internal const string StrictResponseFormatKey = "ziggurat.strictResponseFormat";

    // Set by McpAgent to an OpenRouter effort name the options' ReasoningEffort can only approximate.
    // A host that is not OpenRouter drops it and gets the approximation (LemonadeChatClient).
    internal const string ExactReasoningEffortKey = "ziggurat.exactReasoningEffort";

    // The adapter's own property first: it is all a host whose stream is not tapped (a Lemonade box) has
    // to go by. Then by key name rather than a fixed constant: the provider/SDK spelling of this
    // counter has moved between versions (prompt_tokens_details.cached_tokens ->
    // InputTokenDetails.CachedTokenCount -> UsageDetails.CachedInputTokenCount), and guessing wrong
    // silently reports "no caching" for a model that is in fact caching most of its prompt.
    private static long? ReadCachedInputTokens(UsageDetails details) =>
        details.CachedInputTokenCount
        ?? details.AdditionalCounts?
            .Where(count => count.Key.Contains("cach", StringComparison.OrdinalIgnoreCase))
            .Select(count => (long?)count.Value)
            .FirstOrDefault();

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
            return _routeSink.Current;
        }

        return serviceType.IsInstanceOfType(this)
            ? this
            : _host.Turns.GetService(serviceType, key);
    }

    public void Dispose()
    {
        _host.Dispose();
        _withoutPlan?.Dispose();
        _httpClients.ForEach(http => http.Dispose());
        _planSocket?.Dispose();
    }

    // A host as each kind of request is made of it: over the same handlers, waited on for as long as its kind is.
    private sealed record Host(IChatClient Turns, IChatClient Summaries) : IDisposable
    {
        public void Dispose()
        {
            Turns.Dispose();
            Summaries.Dispose();
        }
    }

    // The Responses wire, because it is the one on which a tool result may carry an image: a
    // Chat Completions tool message is a plain string, and that constraint shaped the whole
    // read-image feature until this client switched. OpenRouter serves it at the same base URL,
    // honours session_id, provider routing and usage accounting on it, and translates it for
    // non-OpenAI models. See docs/adr/0029.
    private static IChatClient CreateClient(
        string endpoint, string apiKey, string model, HttpClientPipelineTransport transport, TimeSpan? answerWithin,
        OpenRouterRetryPolicy retries)
    {
        var options = new ResponsesClientOptions
        {
            Endpoint = new Uri(endpoint),
            Transport = transport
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

        return new ResponsesClient(new ApiKeyCredential(apiKey), options)
            .AsIChatClient(model);
    }

    // Mirrors DrainCostQueue: the provider reports this once per response, in the same usage block.
    internal long? DrainCachedTokenQueue()
    {
        long? last = null;
        while (_cachedTokenQueue.TryDequeue(out var cached))
        {
            last = cached;
        }
        return last;
    }

    internal decimal? DrainCostQueue()
    {
        decimal? last = null;
        while (_costQueue.TryDequeue(out var cost))
        {
            last = cost;
        }

        return last;
    }

    // One handler (= one connection pool) for the whole process: a per-conversation
    // handler would pay a fresh TCP+TLS handshake to OpenRouter on every new
    // conversation's first LLM call.
    internal static SocketsHttpHandler SharedHandler => HostedConnectionPool.Shared;

    // Stamps what OpenRouter reads off the body (session pin, provider routing, usage accounting)
    // and taps what its typed response drops (cost, the prompt-cache counter) on the way back.
    private sealed class WireHandler(
        ConcurrentQueue<decimal> costQueue,
        ConcurrentQueue<long> cachedQueue, ServedRouteSink routeSink, HeldMedia media,
        string? sessionId, ProviderRouting? providerRouting)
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
                response.Content = OpenRouterHttpHelpers.WrapWithUsageTee(
                    response.Content, costQueue, cachedQueue, routeSink);
            }

            return response;
        }
    }
}