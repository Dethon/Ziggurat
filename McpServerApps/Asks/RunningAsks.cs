using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Domain.Apps;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Mcp.Hosting;
using McpServerApps.Settings;

namespace McpServerApps.Asks;

// The asks whose turn the agent runs now, by their turn's key: what joins the page's requests, one for the ask and one
// for each call of its tools it answers, to the one turn behind them, and the agent's calls to that page. In memory by
// design, as the turn's wait is: after a restart nobody waits on the turn either, and its next call is told so.
public sealed class RunningAsks(AgentTurns turns, AppsSettings settings)
{
    private readonly ConcurrentDictionary<string, RunningAsk> _running = new(StringComparer.Ordinal);

    // The clock is the asks' own, as AgentTurns' is its caller's.
    internal RunningAsk Start(ChannelMessageNotification message, AskedFrom from, TimeProvider clock)
    {
        var key = Guid.NewGuid().ToString("N");
        var ask = new RunningAsk(key, from, settings.Asks.MaxToolCalls, clock, () => _running.TryRemove(key, out _));
        _running[key] = ask;
        ask.Run(ct => turns.SendAsync(message with { TurnKey = key }, Timeout.InfiniteTimeSpan, clock, ct));
        return ask;
    }

    // The ask of this name if this origin and viewer asked it: another's is not told from none.
    internal RunningAsk? Find(string key, AppOrigin origin, Account viewer) =>
        _running.TryGetValue(key, out var ask) && ask.From.Origin == origin && ask.From.Viewer == viewer
            ? ask
            : null;

    internal Task<string> CallAsync(CallPageToolParams call, CancellationToken ct) =>
        _running.TryGetValue(call.TurnKey, out var ask) ? ask.CallAsync(call.Tool, call.Arguments, ct) : Task.FromResult(AppAsks.PageGone);
}

// Who asked, from which origin, and what every leg of the ask is answered from. Text is as a check's report shows it.
internal sealed record AskedFrom(AppOrigin Origin, Account Viewer, string Conversation, bool HasSchema, string? Text);

internal abstract record AskStep
{
    // The model called a tool: the page is to carry it out.
    public sealed record Called(string Id, string Tool, JsonElement Arguments) : AskStep;

    // The turn is over, and so is the ask.
    public sealed record Ended(TurnReply Reply) : AskStep;
}

internal sealed class RunningAsk(string key, AskedFrom from, int maxCalls, TimeProvider clock, Action forget)
{
    private readonly Lock _gate = new();
    private readonly Channel<Waiting> _calls = Channel.CreateUnbounded<Waiting>();
    private readonly CancellationTokenSource _over = new();
    private Task<TurnReply> _turn = null!;

    // The call the page has, and what ends the ask if it never answers.
    private Waiting? _out;
    private ITimer? _deadline;
    private int _made;
    private bool _ended;

    public string Key => key;

    public AskedFrom From => from;

    public void Run(Func<CancellationToken, Task<TurnReply>> send) => _turn = EndedAsync(send);

    // What comes next: the model's next call, or the turn's end. A wait that runs out, or a page that stops waiting
    // (ct), stops the turn, and is answered once that is said to the agent; a turn never sent says so even then.
    public async Task<AskStep> NextAsync(TimeSpan wait, TimeSpan toolWait, CancellationToken ct)
    {
        using var leg = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var called = _calls.Reader.ReadAsync(leg.Token).AsTask();
        try
        {
            await Task.WhenAny(_turn, called).WaitAsync(wait, clock, ct);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            await leg.CancelAsync();
        }

        if (!ct.IsCancellationRequested && !_turn.IsCompleted && called.IsCompletedSuccessfully && Hand(await called, toolWait))
        {
            var call = await called;
            return new AskStep.Called(call.Id, call.Tool, call.Arguments);
        }

        await leg.CancelAsync();
        End();
        return new AskStep.Ended(await _turn);
    }

    // Whether the page had this call, which is then answered: any other, or a second answer to it, is nobody's.
    public bool TryAnswer(string call, string text)
    {
        Waiting answered;
        lock (_gate)
        {
            if (_ended || _out is not { } given || given.Id != call)
            {
                return false;
            }

            (answered, _out) = (given, null);
            _deadline?.Dispose();
        }

        answered.Answer.TrySetResult(text);
        return true;
    }

    // The model's call, waiting on the page. One past the most an ask may make starts no wait again, so a model that
    // goes on calling runs out of the one it has.
    public async Task<string> CallAsync(string tool, JsonElement arguments, CancellationToken ct)
    {
        var call = new Waiting(Guid.NewGuid().ToString("N"), tool, arguments);
        lock (_gate)
        {
            if (_ended)
            {
                return AppAsks.PageGone;
            }

            if (_made == maxCalls)
            {
                return AppAsks.TooManyToolCalls;
            }

            _made++;
        }

        _calls.Writer.TryWrite(call);
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct, _over.Token);
        try
        {
            return await call.Answer.Task.WaitAsync(waiting.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return AppAsks.PageGone;
        }
    }

    // Over, however it ended: a turn still running is stopped, and a call still waiting is told there is no page.
    public void End()
    {
        lock (_gate)
        {
            if (_ended)
            {
                return;
            }

            _ended = true;
            _deadline?.Dispose();
        }

        forget();
        _over.Cancel();
    }

    private bool Hand(Waiting call, TimeSpan toolWait)
    {
        lock (_gate)
        {
            if (_ended)
            {
                return false;
            }

            _out = call;
            _deadline = clock.CreateTimer(_ => End(), null, toolWait, Timeout.InfiniteTimeSpan);
            return true;
        }
    }

    // A turn this ask ended itself is one nobody waited out.
    private async Task<TurnReply> EndedAsync(Func<CancellationToken, Task<TurnReply>> send)
    {
        try
        {
            return await send(_over.Token);
        }
        catch (OperationCanceledException) when (_over.IsCancellationRequested)
        {
            return new TurnReply.TimedOut();
        }
    }

    private sealed record Waiting(string Id, string Tool, JsonElement Arguments)
    {
        public TaskCompletionSource<string> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}