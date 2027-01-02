using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using Domain.Agents;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;
using Domain.Extensions;
using Domain.Judgments;
using Domain.Metrics;
using Domain.Tools;
using Domain.Tools.Ask;
using Domain.Tools.FileSystem;
using Domain.Tools.SubAgents;
using Domain.Tools.Todo;
using Domain.Tools.Web;
using Infrastructure.Agents.Mcp;
using Infrastructure.Agents.Skills;
using Infrastructure.Metrics;
using Infrastructure.Utils;
using Microsoft.Extensions.AI;

namespace Infrastructure.Agents.ChatClients;

public sealed class ToolApprovalChatClient : FunctionInvokingChatClient
{
    private readonly IToolApprovalHandler _approvalHandler;
    private readonly ToolPatternMatcher _patternMatcher;
    // Concurrent because it is read off the turn: a sandbox command's file operations ask it
    // through the bridge while another call's approval may be remembering a tool.
    private readonly ConcurrentDictionary<string, byte> _dynamicallyApproved;

    // The sites a call acting as the person was approved and remembered for, each with its tool.
    // Apart from the tools remembered above on purpose: those answer the exec bridge by tool name
    // (ToolPermission), and a yes for one site must never read there as a yes for the tool.
    private readonly ConcurrentDictionary<AsPersonSubject, byte> _approvedSubjects = new();
    private readonly IMetricsPublisher _metricsPublisher;
    private readonly string _conversationId;
    private readonly IToolInvocationObserver? _observer;
    private readonly int? _maxToolRounds;
    private readonly bool _isWorker;
    private readonly IExecScreen? _execScreen;
    private readonly string? _agentId;
    private readonly ModelPayer _payer;
    private int _observed;

    // One line per request, found by the history the request's calls are all handed. Per request
    // rather than per client because a call can open a request of its own on a client like this
    // one — a worker — and its calls must not queue behind the call that is waiting for them.
    private readonly ConditionalWeakTable<IList<ChatMessage>, WrittenOrder> _writtenOrders = new();

    // The person's answer about each site a call acted as them on, for the rest of the turn it was
    // given in, found by the turn's history as the written order is. A plain yes to the first of a
    // site's calls is a yes to the rest of them: a profile read and then three of its pages asked
    // twice, and calls of one message, asked together before any answer, would ask once each.
    private readonly ConditionalWeakTable<IList<ChatMessage>, ConcurrentDictionary<AsPersonSubject, TaskCompletionSource<ToolApprovalResult>>>
        _turnAnswers = new();

    // Set on the options of a turn nobody may be asked in: a built app's ask, whose person waits on an answer
    // in an app whose code — and whatever web text it carried in — wrote the request. Every call that would be
    // asked is refused at once, whoever would have asked (the whitelist, the exec screen, acting as the
    // person).
    public const string AsksNobodyKey = "AsksNobody";

    // Set on the options of a request sent only for the provider to read (McpAgent.PrimeAsync): whatever it
    // answers is let go, a call among it.
    public const string RunsNoCallsKey = "RunsNoCalls";

    // A turn that asks nobody goes on past a refused call, so a model that keeps calling what cannot be asked
    // would loop to the invocation limit within the ask's timeout, the exec screen asking Jev each time.
    // Counted in rounds, not calls: calls written together are one attempt, and counting them ended an ask
    // whose first message held three before the model read any refusal. Three rounds leave room to try
    // another way after a refusal or two; the third ends the turn.
    private const int RefusingRoundsPerUnaskedTurn = 3;

    // The rounds of a turn that asks nobody in which a call was refused, found by the turn's history as the
    // written order is, so the count is each turn's own; written by the calls of one message at once.
    private readonly ConditionalWeakTable<IList<ChatMessage>, ConcurrentDictionary<int, byte>> _refusingRounds = new();

    // What failed in each turn and was not tried again yet, found by the turn's history as the written order is.
    private readonly ConditionalWeakTable<IList<ChatMessage>, FailedCalls> _failedCalls = new();

    // Approved for every agent without a whitelist entry: loading a skill reads prose this repo
    // ships and changes nothing, and a load that stalled a turn on a prompt nobody sees would cost
    // the very round trip the skill exists to save (docs/adr/0039). The model's question for the person
    // does nothing but ask them: a card asking leave to ask would be two questions for one. Its own to-do
    // list changes nothing but what the model reads.
    private static readonly HashSet<string> _alwaysApproved =
        new([SkillsProvider.LoadToolName, AskPersonTool.Callable, .. TodoTools.Names], StringComparer.OrdinalIgnoreCase);

    public ToolApprovalChatClient(
        IChatClient innerClient,
        IToolApprovalHandler approvalHandler,
        string conversationId,
        IEnumerable<string>? whitelistPatterns = null,
        IMetricsPublisher? metricsPublisher = null,
        IToolInvocationObserver? observer = null,
        IExecScreen? execScreen = null,
        string? agentId = null,
        ModelPayer? payer = null,
        int? maxToolRounds = null,
        bool isWorker = false)
        : base(innerClient)
    {
        _isWorker = isWorker;
        _observer = observer;
        _execScreen = execScreen;
        _agentId = agentId;
        // Who pays for the agent's calls, which the screen asked about one of them is paid by too.
        _payer = payer ?? ModelPayer.Deployment;
        ArgumentNullException.ThrowIfNull(approvalHandler);
        ArgumentNullException.ThrowIfNull(conversationId);
        _approvalHandler = approvalHandler;
        _patternMatcher = new ToolPatternMatcher(whitelistPatterns);
        _dynamicallyApproved = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        _metricsPublisher = metricsPublisher ?? NoOpMetricsPublisher.Instance;
        _conversationId = conversationId;

        IncludeDetailedErrors = true;
        // The household's bound, or none: a long job (an app built and playtested) runs well past any
        // fixed count, and a turn cut off there stops mid-work with no word.
        MaximumIterationsPerRequest = maxToolRounds ?? int.MaxValue;
        _maxToolRounds = maxToolRounds;
        // Every call of a message is handed over at once; which of them actually run at once is
        // decided call by call, by what each says it touches (WrittenOrder). It must stay on for
        // steering too: a steered turn's Terminate on the sequential path would leave the batch's
        // later calls without results.
        AllowConcurrentInvocation = true;
        MaximumConsecutiveErrorsPerRequest = 3;
    }

    protected override async ValueTask<object?> InvokeFunctionAsync(
        FunctionInvocationContext context,
        CancellationToken cancellationToken)
    {
        // Before anything is awaited: a place in line is taken in the order calls are handed
        // over, and that is only the order they were written until the first of them waits.
        var place = _writtenOrders
            .GetValue(context.Messages, _ => new WrittenOrder())
            .Take(FootprintDeclaration.Of(context.Function, context.Arguments));
        try
        {
            return await DecideAsync(context, place, cancellationToken);
        }
        finally
        {
            // However the call ended — returned, threw, refused, cancelled — or the calls written
            // after it would wait for something that is never coming.
            place.GiveUp();

            // A steered turn ends here, once this call has its result: the library reads the flag only
            // after the call returns, and with concurrency on it still waits for the rest of the batch,
            // so every call the model made keeps its result and the model is not asked again.
            if (TurnSteering.Of(context.Options)?.IsSteered == true)
            {
                context.Terminate = true;
            }
        }
    }

    private async ValueTask<object?> DecideAsync(
        FunctionInvocationContext context, WrittenOrder.Place place, CancellationToken cancellationToken)
    {
        var toolName = context.Function.Name;
        // An app's own code, which already runs as its viewer with no leave asked, and answers for nothing of the
        // agent's: no whitelist names it, and what its arguments are called means nothing here.
        if (IsPageTool(context.Function))
        {
            return await InvokeInTurnAsync(context, toolName, place, cancellationToken);
        }

        var arguments = ToReadOnlyDictionary(context.CallContent.Arguments);
        var asPerson = AsPersonSubject.Of(toolName, arguments);
        var eachTime = AskedEachTime.Of(context.Function, arguments);
        var request = new ToolApprovalRequest(context.Messages.LastOrDefault()?.MessageId, toolName, arguments)
        {
            Screen = (eachTime, asPerson) switch
            {
                (true, null) => [ExecScreenCodes.EachTime],
                (true, _) => [ExecScreenCodes.EachTime, ExecScreenCodes.AsPerson],
                (false, null) => null,
                _ => [ExecScreenCodes.AsPerson]
            }
        };

        // A turn that asks nobody leaves nothing a later turn acts on, whatever the whitelist says: what it
        // wrote would run later as a full turn of the person, outside every bound this one has. Refused as a
        // call that would be asked is, so the model is told the same and the bound counts it.
        if (AsksNobody(context.Options) && StartsLaterTurns.Of(context.Function, request.Arguments))
        {
            return Rejected(context, toolName);
        }

        // Before everything a standing yes could answer by, and on a fire too, whose question goes to the channel it
        // delivers to (user's decision, 2026-12-31): the yes is to this call and remembers nothing.
        if (eachTime)
        {
            if (Unaskable(context.Options) is { } why)
            {
                return Refused(context, toolName, why);
            }

            // What it would do is read once the calls written before it are done, or a message written and sent in one
            // breath would be shown as it was before.
            await place.TurnAsync(cancellationToken);
            if (!(await AskedEachTime.PreviewAsync(
                    context.Function, arguments, ConversationContextMeta.TryRead(context.Options), cancellationToken))
                .TryGetValue(out var preview, out var impossible))
            {
                return impossible.ToNode();
            }

            if (preview.Asks)
            {
                context.Arguments.Context ??= new Dictionary<object, object?>();
                context.Arguments.Context[AskedEachTime.AgreedKey] = preview.Agrees;
                return await AskAsync(context, request with { Shows = preview.Shows }, place, cancellationToken, remember: () => { });
            }

            request = request with { Screen = asPerson is null ? null : [ExecScreenCodes.AsPerson] };
        }

        // A call acting as the person is asked about by its site, whatever the whitelist or a
        // remembered tool says: the flag is the model's to set, and a page's own text can ask it
        // to, so nothing but the person's own yes for that site lets it run.
        if (asPerson is { } subject && !IsUnpromptedFire(context.Options))
        {
            // A call with no site has nothing to scope the yes to, so it is asked every time.
            if (subject.Site is null)
            {
                return await AskAsync(context, request, place, cancellationToken, remember: () => { });
            }

            if (_approvedSubjects.ContainsKey(subject))
            {
                return await InvokeInTurnAsync(context, toolName, place, cancellationToken);
            }

            var answers = _turnAnswers.GetValue(context.Messages, _ => new());
            var mine = new TaskCompletionSource<ToolApprovalResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var answer = answers.GetOrAdd(subject, mine);
            if (answer != mine)
            {
                var given = await answer.Task.WaitAsync(cancellationToken);
                return given.LetsThrough()
                    ? await InvokeInTurnAsync(context, toolName, place, cancellationToken)
                    : Rejected(context, toolName);
            }

            ToolApprovalResult result;
            try
            {
                result = await RequestAsync(context, request, cancellationToken);
            }
            catch (Exception ex)
            {
                // Nobody answered: the calls waiting on this one hear the same, never a yes, and
                // the site's next call asks again rather than being handed the failure.
                answers.TryRemove(KeyValuePair.Create(subject, mine));
                mine.TrySetException(ex);
                _ = mine.Task.Exception;
                throw;
            }

            mine.TrySetResult(result);
            return await AnsweredAsync(
                context, toolName, result, place, cancellationToken, remember: () => _approvedSubjects.TryAdd(subject, 0));
        }

        // Before the whitelist and the screen alike: a waived conversation asks nothing, so there is nothing
        // for the judge to decide.
        if (asPerson is null && await IsWaivedAsync(context.Options, cancellationToken))
        {
            return await InvokeInTurnAsync(context, toolName, place, cancellationToken);
        }

        if (RunsUnasked(toolName))
        {
            // Every path that would run unasked is screened first — a remembered approval included,
            // so one tap cannot switch the screen off for the rest of the conversation. A flag is
            // not a refusal: it is the prompt a tool nobody whitelisted gets, saying why.
            if (await ScreenAsync(context, cancellationToken) is { Asks: true } flagged)
            {
                return await AskAsync(context, request with { Screen = flagged.Codes }, place, cancellationToken);
            }

            return await InvokeInTurnAsync(context, toolName, place, cancellationToken);
        }

        return await AskAsync(context, request, place, cancellationToken);
    }

    // A schedule's, a watch's or a finished download's turn has nobody present to ask: its
    // approvals go to the channel it delivers to, so asking there would leave a card on every
    // morning's fresh conversation. Such a fire runs as the whitelist says, and what bounds where
    // it may act as the person is the browse server's own rule. A login wake is not one of these:
    // it is the person's own conversation, just after they pressed Done.
    private static bool IsUnpromptedFire(ChatOptions? options) =>
        ConversationContextMeta.TryRead(options)?.OriginKind
            is MessageOriginKind.Schedule or MessageOriginKind.Watch or MessageOriginKind.Download;

    // A person is asked the moment the model wrote the call; what waits for the calls ahead is
    // the running, so the questions of one message still arrive together. Approve-and-remember
    // remembers the tool, unless the caller says what else the yes covers.
    private async ValueTask<object?> AskAsync(
        FunctionInvocationContext context,
        ToolApprovalRequest request,
        WrittenOrder.Place place,
        CancellationToken cancellationToken,
        Action? remember = null)
    {
        var result = await RequestAsync(context, request, cancellationToken);
        return await AnsweredAsync(context, request.ToolName, result, place, cancellationToken, remember);
    }

    // The turn rides with the question as a field of it, so whose question it is never depends on
    // which call happens to be in flight. Every question passes here, so a turn that asks nobody is
    // refused here, once for every reason a call could be asked.
    private Task<ToolApprovalResult> RequestAsync(
        FunctionInvocationContext context, ToolApprovalRequest request, CancellationToken cancellationToken) =>
        AsksNobody(context.Options)
            ? Task.FromResult(ToolApprovalResult.Rejected)
            : _approvalHandler.RequestApprovalAsync(
                ApprovalAsk.For(_conversationId, [request], ConversationContextMeta.TryRead(context.Options)),
                cancellationToken);

    // Read at each call, so a waiver given or taken back mid-turn counts from the next one. A turn that asks
    // nobody is an app's own code asking, which the person waived nothing for.
    private async Task<bool> IsWaivedAsync(ChatOptions? options, CancellationToken cancellationToken) =>
        !AsksNobody(options)
        && await _approvalHandler.AreApprovalsWaivedAsync(
            _conversationId, ConversationContextMeta.TryRead(options), cancellationToken);

    private PersonQuestions QuestionsOf(ChatOptions? options) =>
        AsksNobody(options) || IsUnpromptedFire(options)
            ? PersonQuestions.Nobody
            : new PersonQuestions((question, choices, ct) => _approvalHandler.AskQuestionAsync(
                QuestionAsk.For(_conversationId, question, choices, ConversationContextMeta.TryRead(options)), ct));

    private static bool IsPageTool(AIFunction function) => function.GetService<PageToolFunction>() is not null;

    private static bool AsksNobody(ChatOptions? options) =>
        options?.AdditionalProperties?.GetValueOrDefault(AsksNobodyKey) is true;

    private async ValueTask<object?> AnsweredAsync(
        FunctionInvocationContext context,
        string toolName,
        ToolApprovalResult result,
        WrittenOrder.Place place,
        CancellationToken cancellationToken,
        Action? remember)
    {
        if (!result.LetsThrough())
        {
            return Rejected(context, toolName);
        }

        if (result is ToolApprovalResult.ApprovedAndRemember)
        {
            (remember ?? (() => _dynamicallyApproved.TryAdd(toolName, 0)))();
        }

        return await InvokeInTurnAsync(context, toolName, place, cancellationToken);
    }

    // A person who said no ends the turn on it.
    private object? Rejected(FunctionInvocationContext context, string toolName)
    {
        if (!AsksNobody(context.Options))
        {
            context.Terminate = true;
            return ApprovalRejection.ResultFor(toolName);
        }

        return Refused(context, toolName, ApprovalRejection.Unaskable.AnAppAsks);
    }

    // Where nobody could be asked the turn goes on, the refusal its tool's result: nobody turned it down, and somebody
    // waits on an answer the model can still write — until the rounds with a refusal reach the bound, which ends it as
    // a person's no would.
    private string Refused(FunctionInvocationContext context, string toolName, ApprovalRejection.Unaskable why)
    {
        var rounds = _refusingRounds.GetValue(context.Messages, _ => new ConcurrentDictionary<int, byte>());
        rounds.TryAdd(context.Iteration, 0);
        context.Terminate = rounds.Count >= RefusingRoundsPerUnaskedTurn;
        return ApprovalRejection.UnaskableResultFor(toolName, why);
    }

    // Who cannot be asked about a call its person is asked about each time: an app's code, a worker, which its person
    // never reads, and whoever is spoken to by a satellite, who would have to judge a whole message by ear.
    private ApprovalRejection.Unaskable? Unaskable(ChatOptions? options) =>
        AsksNobody(options) ? ApprovalRejection.Unaskable.AnAppAsks
        : _isWorker ? ApprovalRejection.Unaskable.AWorkerAsks
        : ConversationContextMeta.TryRead(options)?.Origin.ChannelId == ChannelIds.Voice ? ApprovalRejection.Unaskable.ItIsSpoken
        : null;

    // The one question every unasked path answers: always approved, whitelisted, or remembered for
    // this conversation.
    private bool RunsUnasked(string toolName) =>
        _alwaysApproved.Contains(toolName) || _patternMatcher.IsMatch(toolName) || _dynamicallyApproved.ContainsKey(toolName);

    // Only a call whose function carries an ExecReach is screened — the exec a session built over
    // its own mounts — and only where the path lands on a mount with a shell. A call the person is
    // being asked about anyway never reaches here: asking is already what a flag would produce.
    private async Task<ExecScreenVerdict?> ScreenAsync(FunctionInvocationContext context, CancellationToken ct)
    {
        if (_execScreen is null
            || context.Function.GetService<ExecReach>() is not { } reach
            || reach.WorkingDirectory(CallArguments.Text(context.Arguments, "path")) is not { } path
            || reach.Of(path, CallArguments.Text(context.Arguments, "command") ?? "") is not { } shellReach)
        {
            return null;
        }

        var asking = context.Messages.LastOrDefault(m => m.Role == ChatRole.User);

        return await _execScreen.ScreenAsync(
            new ExecScreenRequest(
                shellReach, CallArguments.Text(context.Arguments, "command") ?? "", path, context.Messages)
            {
                Caller = new JudgmentCaller(asking?.GetTurnModel(), asking?.GetSenderId(), _agentId, _conversationId)
                {
                    Payer = _payer,
                    UserId = asking?.GetAccountId()
                }
            },
            ct);
    }

    // Pass-through in both directions: what the observer is handed is the option set the agent
    // built and the route the inner client ends up reporting, and nothing about the turn changes
    // because somebody is watching it.
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var response = await base.GetResponseAsync(messages, options, cancellationToken);
        if (NotRun(response.Messages.SelectMany(m => m.Contents)) is { } notRun)
        {
            response.Messages.Add(new ChatMessage(ChatRole.Tool, notRun.Contents));
        }

        ObserveTurn(options);
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (options?.AdditionalProperties?.ContainsKey(RunsNoCallsKey) == true)
        {
            await foreach (var update in InnerClient.GetStreamingResponseAsync(messages, options, cancellationToken))
            {
                yield return update;
            }

            yield break;
        }

        var contents = new List<AIContent>();
        await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
        {
            contents.AddRange(update.Contents);
            yield return update;
        }

        if (NotRun(contents) is { } notRun)
        {
            yield return notRun;
        }

        // After the stream, not before it: the route is only known once a provider has answered.
        ObserveTurn(options);
    }

    // At the household's bound the library offers the last ask no tools and runs no call it writes
    // anyway, and returns it with no result: kept so, the next turn read it as done (a file it never
    // wrote). Each is answered as not run, and why.
    private ChatResponseUpdate? NotRun(IEnumerable<AIContent> contents)
    {
        if (_maxToolRounds is not { } limit)
        {
            return null;
        }

        var seen = contents.ToList();
        var answered = seen.OfType<FunctionResultContent>().Select(r => r.CallId).ToHashSet(StringComparer.Ordinal);
        var unrun = seen.OfType<FunctionCallContent>().Where(c => !c.InformationalOnly && !answered.Contains(c.CallId)).ToList();
        return unrun.Count == 0
            ? null
            : new ChatResponseUpdate(ChatRole.Tool,
            [
                .. unrun.Select(call => new FunctionResultContent(call.CallId,
                    $"Not run: this turn reached its household's limit of {limit} rounds of tool calls. Say where the work stands; the person can ask you to go on."))
            ]);
    }

    private void ObserveTurn(ChatOptions? options) =>
        _observer?.OnTurn(new TurnObservation(
            options?.Instructions, GetService(typeof(ServedRoute)) as ServedRoute)
        { AgentId = _agentId });

    // Every call of one iteration passes through here, including the two that never reach
    // InvokeFunctionAsync: a call whose tool threw, and a call naming a tool nothing serves. That
    // is why the observation hangs off this override rather than off the invocation itself —
    // those two are exactly what an evaluation is hunting, and neither produces a result.
    protected override IList<ChatMessage> CreateResponseMessages(
        ReadOnlySpan<FunctionInvocationResult> results)
    {
        if (_observer is not null)
        {
            foreach (var result in results)
            {
                _observer.OnInvoked(
                    Describe(result, Interlocked.Increment(ref _observed) - 1) with { AgentId = _agentId });
            }
        }

        return base.CreateResponseMessages(results);
    }

    private static ToolInvocation Describe(FunctionInvocationResult result, int sequence) => new()
    {
        Sequence = sequence,
        ToolName = result.CallContent.Name,
        Arguments = SerializeArguments(result.CallContent.Arguments),
        Result = result.Result?.ToString(),
        Error = result.Exception?.Message,
        Outcome = result.Status switch
        {
            FunctionInvocationStatus.RanToCompletion => ToolInvocationOutcome.Completed,
            FunctionInvocationStatus.NotFound => ToolInvocationOutcome.NotFound,
            _ => ToolInvocationOutcome.Failed
        }
    };

    // Relaxed escaping, because the only reader of this string is a person reading a dump: the
    // default encoder turns every quote inside a nested document into \u0022 and the arguments
    // become unreadable exactly where they matter most.
    private static readonly JsonSerializerOptions _argumentJson =
        new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string SerializeArguments(IDictionary<string, object?>? arguments)
    {
        try
        {
            return JsonSerializer.Serialize(arguments ?? new Dictionary<string, object?>(), _argumentJson);
        }
        catch (NotSupportedException)
        {
            // An argument the serializer cannot write is still evidence the call happened, and an
            // observation must never be the thing that takes a turn down.
            return "{}";
        }
    }

    // Outside the measurement: the time a call spends behind another is that call's, not this
    // tool's.
    private async ValueTask<object?> InvokeInTurnAsync(
        FunctionInvocationContext context,
        string toolName,
        WrittenOrder.Place place,
        CancellationToken cancellationToken)
    {
        await place.TurnAsync(cancellationToken);
        return await InvokeWithMetricsAsync(context, toolName, cancellationToken);
    }

    private async ValueTask<object?> InvokeWithMetricsAsync(
        FunctionInvocationContext context,
        string toolName,
        CancellationToken cancellationToken)
    {
        // A tool call is measured whether it returned or threw, which is why this used to be the
        // same latency block twice. The scope publishes on both paths from one statement, and the
        // tool-call event reads its duration off the scope rather than a second stopwatch.
        using var latency = _metricsPublisher.MeasureLatency(LatencyStage.ToolExec, _conversationId);
        var failedCalls = _failedCalls.GetValue(context.Messages, _ => new FailedCalls());
        var followed = failedCalls.Followed(toolName, context.Iteration);

        // On the call's own arguments, so a tool acting for this conversation without a model call
        // of its own — the exec bridge — asks exactly what this client would decide, at the moment
        // it asks: an approval remembered mid-command counts from then on. A waiver is read as the call
        // starts and holds for its length.
        var waived = await IsWaivedAsync(context.Options, cancellationToken);
        context.Arguments.Context ??= new Dictionary<object, object?>();
        context.Arguments.Context[ToolPermission.ContextKey] = new ToolPermission(name => waived || RunsUnasked(name));
        // And the conversation the call serves, for the same tools: what they do outside the turn
        // still has to say who is calling.
        var turn = ConversationContextMeta.TryRead(context.Options);
        context.Arguments.Context[ConversationContext.ContextKey] = turn;
        // And the conversation itself, for a tool that gives the model back what it wrote there.
        context.Arguments.Context[ConversationSoFar.ContextKey] = new ConversationSoFar(context.Messages, context.CallContent.CallId);
        // And which call this is, with where what a worker does inside it is said: the reply of the
        // turn that made the call, which stands still until the call answers.
        context.Arguments.Context[WorkerActivity.ContextKey] = WorkerActivity.For(context.CallContent.CallId, context.Options);
        // And whom the call may put a question of its own to: the turn's person, through the same handler
        // its approvals go to — nobody on a turn that asks nobody or a fire nobody is present for.
        context.Arguments.Context[PersonQuestions.ContextKey] = QuestionsOf(context.Options);
        // And whether a file the call shows that person has anywhere to go, asked of the same handler.
        context.Arguments.Context[PersonFiles.ContextKey] = new PersonFiles(ct => _approvalHandler.TakesFilesAsync(turn, ct));
        // And, on a check's ask alone, its mocked writes: the file tools then judge each write and make it
        // nowhere (MockedWrites). Here, past every gate above, so a write the ask may not make is refused as in
        // any ask before anything is mocked.
        if (MockedWrites.Of(context.Options) is { } mocked)
        {
            context.Arguments.Context[MockedWrites.Key] = mocked;
        }

        try
        {
            var result = await base.InvokeFunctionAsync(context, cancellationToken);
            measured(ToolResult.Of(new FunctionResultContent(context.CallContent.CallId, result)).Failure);
            return result;
        }
        catch (Exception ex)
        {
            measured(new ToolFailure(ToolError.CodeFor(ex), ex.Message, Hinted: false));
            throw;
        }

        void measured(ToolFailure? failure)
        {
            if (failure is not null)
            {
                failedCalls.Add(toolName, context.Iteration, new FailedToolCall(failure.Code, failure.Hinted));
            }

            _metricsPublisher.Publish(new ToolCallEvent
            {
                ToolName = IsPageTool(context.Function) ? PageToolFunction.MeasuredAs : toolName,
                DurationMs = latency.ElapsedMilliseconds,
                Success = failure is null,
                Error = failure is null || PersonalCalls.Of(context.Function, ToReadOnlyDictionary(context.CallContent.Arguments))
                    ? null
                    : failure.Message,
                ErrorCode = failure?.Code,
                Hinted = failure is { Hinted: true },
                RetryOf = followed,
                ConversationId = _conversationId
            });
        }
    }

    private static IReadOnlyDictionary<string, object?> ToReadOnlyDictionary(IDictionary<string, object?>? source)
    {
        return source as IReadOnlyDictionary<string, object?>
               ?? new Dictionary<string, object?>(source ?? new Dictionary<string, object?>());
    }
}