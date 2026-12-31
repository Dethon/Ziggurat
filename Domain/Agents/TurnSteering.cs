using System.Text.Json;
using Domain.Conversations;
using Domain.Tools.FileSystem;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Domain.Agents;

// One turn's handle: made by the conversation group as the turn starts, signalled when its own person steers
// it, and read by the tool loop once each tool call returns, which then asks the model nothing more. It rides
// the turn's own run options down to the tool loop's chat options, never an ambient, so a worker — whose run
// builds options of its own — is never cut by its parent's steer. A worker's run is handed one of its own, which
// the clock signals to pause it (SubAgentRunTool). It also carries how the turn ended back to
// the group, and what the group knows of a stopped one that its run cannot (`letGo`, asked as the history
// takes the turn).
public sealed class TurnSteering(Func<TurnEnding?>? letGo = null)
{
    public const string OptionsKey = "TurnSteering";

    private int _steered;

    public bool IsSteered => Volatile.Read(ref _steered) == 1;

    public void Steer() => Interlocked.Exchange(ref _steered, 1);

    private volatile TurnEnding? _ending;

    // How the turn ended, once its history decided what is kept of it. None for a turn stopped before its run
    // reached the history, whose messages the conversation group keeps itself when the channel drew them.
    public TurnEnding? Ending => _ending;

    // A steer whose turn had just started when its sender stopped the reply: the hub had not heard the turn it
    // cut end, so it put the steer back in its sender's composer, and a stopped turn kept as well would give
    // them the steer twice. So a stopped turn is what the group says it is, where it let go of it.
    public TurnEnding End(TurnEnding ending) =>
        _ending = ending is TurnEnding.Stopped ? letGo?.Invoke() ?? ending : ending;

    public static TurnSteering? Of(ChatOptions? options) =>
        options?.AdditionalProperties?.GetValueOrDefault(OptionsKey) as TurnSteering;
}

// Has the page waiting on a turn carry out a call of a tool it offered (PageTool), by the page's own name for it, and
// answers with the text the model reads.
public delegate Task<string> PageToolCaller(string tool, JsonElement arguments, CancellationToken ct);

// What the conversation group hands the agent for a turn. Not options that replace what the agent builds
// for itself (instructions, tools, the config patch): the agent builds those as for a turn handed none,
// and carries these beside them.
public sealed class TurnRunOptions : AgentRunOptions
{
    public TurnRunOptions()
    {
    }

    private TurnRunOptions(TurnRunOptions options) : base(options)
    {
        Steering = options.Steering;
        MockedWrites = options.MockedWrites;
        Page = options.Page;
    }

    public TurnSteering? Steering { get; init; }

    // Where the turn's file writes and action runs are made nowhere (a check's app turn), what its calls mocked;
    // none for every other turn.
    public MockedWrites? MockedWrites { get; init; }

    // The page waiting on the turn, for a built app's ask that offers tools of its own; none for every other turn.
    public PageToolCaller? Page { get; init; }

    public override AgentRunOptions Clone() => new TurnRunOptions(this);
}