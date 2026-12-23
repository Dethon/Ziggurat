using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using Domain.Agents;
using Domain.Contracts;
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
    // person), and nothing reaches any channel about a call, asked or not.
    public const string AsksNobodyKey = "AsksNobody";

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
    // does nothing but ask them: a card asking leave to ask would be two questions for one.
    private static readonly HashSet<string> _alwaysApproved =
        new([SkillsProvider.LoadToolName, AskPersonTool.Callable], StringComparer.OrdinalIgnoreCase);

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
        int? maxToolRounds = null)
        : base(innerClient)
    {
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
        var request = new ToolApprovalRequest(
            context.Messages.LastOrDefault()?.MessageId,
            toolName,
            ToReadOnlyDictionary(context.CallContent.Arguments));

        // A turn that asks nobody leaves nothing a later turn acts on, whatever the whitelist says: what it
        // wrote would run later as a full turn of the person, outside every bound this one has. Refused as a
        // call that would be asked is, so the model is told the same and the bound counts it.
        if (AsksNobody(context.Options) && StartsLaterTurns.Of(context.Function, request.Arguments))
        {
            return Rejected(context, toolName);
        }

        // A call acting as the person is asked about by its site, whatever the whitelist or a
        // remembered tool says: the flag is the model's to set, and a page's own text can ask it
        // to, so nothing but the person's own yes for that site lets it run.
        if (AsPersonSubject.Of(toolName, request.Arguments) is { } subject && !IsUnpromptedFire(context.Options))
        {
            var asked = request with { Screen = [ExecScreenCodes.AsPerson] };

            // A call with no site has nothing to scope the yes to, so it is asked every time.
            if (subject.Site is null)
            {
                return await AskAsync(context, asked, place, cancellationToken, remember: () => { });
            }

            if (_approvedSubjects.ContainsKey(subject))
            {
                return await RunUnaskedAsync(context, request, place, cancellationToken);
            }

            var answers = _turnAnswers.GetValue(context.Messages, _ => new());
            var mine = new TaskCompletionSource<ToolApprovalResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var answer = answers.GetOrAdd(subject, mine);
            if (answer != mine)
            {
                var given = await answer.Task.WaitAsync(cancellationToken);
                return given is ToolApprovalResult.Approved or ToolApprovalResult.ApprovedAndRemember or ToolApprovalResult.AutoApproved
                    ? await RunUnaskedAsync(context, request, place, cancellationToken)
                    : Rejected(context, toolName);
            }

            ToolApprovalResult result;
            try
            {
                result = await RequestAsync(context, asked, cancellationToken);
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

        if (RunsUnasked(toolName))
        {
            // Every path that would run unasked is screened first — a remembered approval included,
            // so one tap cannot switch the screen off for the rest of the conversation. A flag is
            // not a refusal: it is the prompt a tool nobody whitelisted gets, saying why.
            if (await ScreenAsync(context, cancellationToken) is { Asks: true } flagged)
            {
                return await AskAsync(context, request with { Screen = flagged.Codes }, place, cancellationToken);
            }

            return await RunUnaskedAsync(context, request, place, cancellationToken);
        }

        return await AskAsync(context, request, place, cancellationToken);
    }

    // The notification is display-only; overlapping it with the invocation keeps a channel round
    // trip off the tool's critical path. A notify failure still surfaces, but no longer prevents
    // the tool from executing.
    private async ValueTask<object?> RunUnaskedAsync(
        FunctionInvocationContext context,
        ToolApprovalRequest request,
        WrittenOrder.Place place,
        CancellationToken cancellationToken)
    {
        var notifyTask = AsksNobody(context.Options)
            ? Task.CompletedTask
            : _approvalHandler.NotifyAutoApprovedAsync(_conversationId, [request], cancellationToken);
        var invokeTask = InvokeInTurnAsync(context, request.ToolName, place, cancellationToken).AsTask();
        await Task.WhenAll(notifyTask, invokeTask);
        return await invokeTask;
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

    private PersonQuestions QuestionsOf(ChatOptions? options) =>
        AsksNobody(options) || IsUnpromptedFire(options)
            ? PersonQuestions.Nobody
            : new PersonQuestions((question, choices, ct) => _approvalHandler.AskQuestionAsync(
                QuestionAsk.For(_conversationId, question, choices, ConversationContextMeta.TryRead(options)), ct));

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
        switch (result)
        {
            case ToolApprovalResult.ApprovedAndRemember:
                (remember ?? (() => _dynamicallyApproved.TryAdd(toolName, 0)))();
                return await InvokeInTurnAsync(context, toolName, place, cancellationToken);

            case ToolApprovalResult.Approved:
            case ToolApprovalResult.AutoApproved:
                return await InvokeInTurnAsync(context, toolName, place, cancellationToken);

            case ToolApprovalResult.Rejected:
            default:
                return Rejected(context, toolName);
        }
    }

    // A person who said no ends the turn on it. A turn that asks nobody goes on, the refusal its tool's
    // result: nobody turned it down, and the app waits on an answer the model can still write — until the
    // rounds with a refusal reach the bound, which ends it as a person's no would.
    private object? Rejected(FunctionInvocationContext context, string toolName)
    {
        if (!AsksNobody(context.Options))
        {
            context.Terminate = true;
            return ApprovalRejection.ResultFor(toolName);
        }

        var rounds = _refusingRounds.GetValue(context.Messages, _ => new ConcurrentDictionary<int, byte>());
        rounds.TryAdd(context.Iteration, 0);
        context.Terminate = rounds.Count >= RefusingRoundsPerUnaskedTurn;
        return ApprovalRejection.UnaskableResultFor(toolName);
    }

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
        // it asks: an approval remembered mid-command counts from then on.
        context.Arguments.Context ??= new Dictionary<object, object?>();
        context.Arguments.Context[ToolPermission.ContextKey] = new ToolPermission(RunsUnasked);
        // And the conversation the call serves, for the same tools: what they do outside the turn
        // still has to say who is calling.
        context.Arguments.Context[ConversationContext.ContextKey] = ConversationContextMeta.TryRead(context.Options);
        // And which call this is, with where what a worker does inside it is said: the reply of the
        // turn that made the call, which stands still until the call answers.
        context.Arguments.Context[WorkerActivity.ContextKey] = WorkerActivity.For(context.CallContent.CallId, context.Options);
        // And whom the call may put a question of its own to: the turn's person, through the same handler
        // its approvals go to — nobody on a turn that asks nobody or a fire nobody is present for.
        context.Arguments.Context[PersonQuestions.ContextKey] = QuestionsOf(context.Options);
        // And whether a file the call shows that person has anywhere to go, asked of the same handler.
        context.Arguments.Context[PersonFiles.ContextKey] = new PersonFiles(_approvalHandler.TakesFilesAsync);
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
            measured(DetectError(result));
            return result;
        }
        catch (Exception ex)
        {
            measured(new CallFailure(ToolError.CodeFor(ex), ex.Message, Hinted: false));
            throw;
        }

        void measured(CallFailure? failure)
        {
            if (failure is not null)
            {
                failedCalls.Add(toolName, context.Iteration, new FailedToolCall(failure.Code, failure.Hinted));
            }

            _metricsPublisher.Publish(new ToolCallEvent
            {
                ToolName = toolName,
                DurationMs = latency.ElapsedMilliseconds,
                Success = failure is null,
                Error = failure?.Message,
                ErrorCode = failure?.Code,
                Hinted = failure is { Hinted: true },
                RetryOf = followed,
                ConversationId = _conversationId
            });
        }
    }

    private sealed record CallFailure(string? Code, string? Message, bool Hinted);

    // Both checks are required, not redundant:
    //   - MCP tool results carry the envelope inside `content` AND have `isError:true` at the
    //     protocol level (set by ToolResponse.Create(Exception/JsonNode) at the boundary).
    //   - In-process Domain tool invocations return the envelope directly with no `isError`
    //     wrapper, so we still need the `ok:false` check to catch those.
    // Either way what is kept is the envelope's code and message alone: its hint may hold what a file does, and
    // the operator reads these for every household. Content that is no envelope is kept as it came.
    private static CallFailure? DetectError(object? result)
    {
        if (result is not JsonElement { ValueKind: JsonValueKind.Object } json)
        {
            return null;
        }

        if (json.TryGetProperty("isError", out var isError) && isError.ValueKind == JsonValueKind.True)
        {
            return json.TryGetProperty("content", out var content)
                ? EnvelopeIn(content) ?? new CallFailure(null, content.ToString(), Hinted: false)
                : new CallFailure(null, null, Hinted: false);
        }

        return EnvelopeOf(json);
    }

    private static CallFailure? EnvelopeOf(JsonElement json) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False
            ? new CallFailure(Text(json, "errorCode"), Text(json, "message"), Hinted: Text(json, "hint") is { Length: > 0 })
            : null;

    private static CallFailure? EnvelopeIn(JsonElement content)
    {
        var text = content.ValueKind == JsonValueKind.Array
            ? content.EnumerateArray().Select(block => Text(block, "text")).FirstOrDefault(said => said is not null)
            : content.ValueKind == JsonValueKind.String ? content.GetString() : null;
        try
        {
            using var envelope = JsonDocument.Parse(text ?? "null");
            return EnvelopeOf(envelope.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static IReadOnlyDictionary<string, object?> ToReadOnlyDictionary(IDictionary<string, object?>? source)
    {
        return source as IReadOnlyDictionary<string, object?>
               ?? new Dictionary<string, object?>(source ?? new Dictionary<string, object?>());
    }
}