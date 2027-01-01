using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.DTOs.Voice;
using Infrastructure.Agents.Skills;

namespace Tests.Eval.Harness;

// One user request, everything that must hold afterwards, and how many times it must hold. Written
// as a typed record rather than as data in a file so that renaming a tool, a mount or a claim
// breaks the scenario at compile time instead of rotting it into a test of nothing.
public sealed record Scenario
{
    public required string Name { get; init; }

    // The agent this runs as, by its id in the eval's copies of today's definitions
    // (Tests/TestAgents.json). Naming it here rather than building a spec is the point: a
    // misconfigured model, provider routing, language or prompt section has to fail the suite
    // rather than be bypassed by it.
    public required string AgentId { get; init; }

    public required EvalTurn Turn { get; init; }

    // Scripted exchanges that happened before the turn, seeded into the same run as prior
    // messages. Scripted rather than generated: a history the model wrote itself would differ
    // between runs, and what these scenarios are about is what the turn does with a conversation
    // that is already there — a worker, for one, starts without it.
    public IReadOnlyList<HistoryExchange> History { get; init; } = [];

    // One instant, shared by the agent's decoration and by every server the scenario hosts, so an
    // expected fire time is an exact string rather than a range. It is the turn's timestamp too —
    // two values could disagree, and a scenario whose clock disagrees with itself proves nothing.
    public required DateTimeOffset Instant { get; init; }

    // Timers already running when the turn arrives, armed through the server's own create path
    // rather than written into its store: setup that bypassed the server would set up a state the
    // server cannot produce.
    public IReadOnlyList<ArmedTimerSeed> Armed { get; init; } = [];

    public IReadOnlyList<CallExpectation> Required { get; init; } = [];

    // Required plus permitted is the whole tolerated surface. A forbidden list was rejected in
    // ADR-0030's design because it cannot fail when a newly added tool starts being called for no
    // reason, which is precisely the regression this suite exists to catch.
    public IReadOnlyList<CallPermission> Permitted { get; init; } = [];

    // Declared only where order is part of the contract: tool invocation is concurrent by design,
    // so asserting the whole recorded sequence would report ordinary concurrency as a failure.
    public IReadOnlyList<OrderingConstraint> Ordering { get; init; } = [];

    // A mount the skill this scenario requires is loaded before any call touches, by its path or in a command.
    // An ordering is met by the earliest of one against the latest of the other, so it cannot say this.
    public string? LoadsBeforeTouching { get; init; }

    // A model that flails through most of the allowed iterations and then answers correctly is not
    // passing, so the ceiling is part of the contract rather than a safety net.
    public required int CallCeiling { get; init; }

    // The ceiling as a yardstick: a run over it is counted on the scorecard and fails nothing.
    // For a scenario that marks an answer rather than guards a habit — where reading more than
    // was needed is a cost to set beside the score, and reddening a correct answer for its
    // thoroughness would say the opposite of what the marks say.
    public bool CeilingReported { get; init; }

    // Everything in the home that this turn is allowed to move. The declaration is exhaustive:
    // an entity that changed and is not named here fails the scenario, which is the only way to
    // catch a permitted call that did more than it was asked to.
    public IReadOnlyList<StateChange> Changes { get; init; } = [];

    // Workers a turn may use without the scenario declaring what for. The delegation equivalent of
    // a permitted call, and needed for the same reason: a scenario whose subject is something else
    // should not fail because the model handed a lookup to a worker on the way there.
    public IReadOnlyList<string> MayDelegateTo { get; init; } = [];

    // What a canned worker answers. It has to read like a real result: a worker that comes back
    // with something obviously useless makes the parent redo the work itself, and the scenario
    // then measures the stub rather than the decision.
    public string WorkerAnswer { get; init; } =
        "Hecho. Te dejo el resultado resumido en dos líneas.";

    // How a canned worker is found each time it is paused, before it answers; none for one that answers at
    // once. As the answer has to, each has to read like real work that moves on.
    public IReadOnlyList<WorkerPause> WorkerPauses { get; init; } = [];

    // Every task this turn is allowed to hand to a worker. Exhaustive like the state diff: a
    // delegation that is not declared here fails the scenario, which is how a scenario says that
    // a one-call lookup is done in place.
    public IReadOnlyList<DelegationExpectation> Delegates { get; init; } = [];

    // What must hold of a delegation if one happens. Nothing here requires the delegation — the
    // profile still needs its MayDelegateTo tolerance — but a run that does hand work to it is
    // held to the prompt it wrote. This is how a claim about a delegation's quality survives an
    // antecedent that is the model's own coin: the claims listed inside are tallied only over
    // the runs that delegated, so the scenario accepts both shapes without flaking on either.
    public IReadOnlyList<ConditionalDelegation> IfDelegated { get; init; } = [];

    // What the user is remembered as having said, injected the way recall injects it. Declaring
    // the facts is also declaring what must still be remembered afterwards: a forget-by-query is
    // one call that deletes everything its search reached, and the store after the turn is the
    // only place that shows.
    public IReadOnlyList<RememberedFact> Remembered { get; init; } = [];

    // What the files the turn touched must say afterwards.
    public IReadOnlyList<FileExpectation> Files { get; init; } = [];

    // The household's people as Sugary's view lists them, and who of them reads everyone's log. Empty,
    // the run's person reads only their own: what /sugary/people and a watch on another person's
    // glucose depend on, and what a scenario about somebody else's log must not get by default.
    public IReadOnlyList<SugaryPerson> SugaryPeople { get; init; } = [];

    // The household has built apps on, and its agent the apps server, whose mount and skill the turn then
    // has: a scenario that builds one. Null, as everywhere else, offers neither, so what every other
    // scenario measured is what it still measures.
    public AppBuild? BuildsApp { get; init; }

    // The person linked a mailbox (EvalMail), and the agent has the mail server, whose mount and skill the turn
    // then has. False, as everywhere else, offers neither, so what every other scenario measured still holds.
    public bool HasMailbox { get; init; }

    // The household's satellites, where the stack's two rooms are not the house the scenario is about.
    public IReadOnlyList<SatelliteDescriptor>? Satellites { get; init; }

    // Devices the home has for this scenario alone, beside the seeded ones: a question about how many
    // of something there are needs more than the one of each the seed keeps, and every other scenario
    // keeps the small home it was measured on.
    public IReadOnlyList<HomeDevice> Devices { get; init; } = [];

    // What the answer itself must look like. Declared only where the reply is part of the
    // contract: most scenarios are about which tool ran, and a limit invented to fill this in
    // would fail on wording rather than on behaviour.
    public ReplyExpectation? Reply { get; init; }

    // What the turn must have written before one of its required calls: a turn that may end at a question
    // nobody answers has to have said what it did by then.
    public IReadOnlyList<SaidBefore> SaysBefore { get; init; } = [];

    // What a structured meal estimate must hold, for a turn asked in the meal_estimate format.
    // Read by the server's own parse, so an answer the app could not show fails here too.
    public EstimateExpectation? Estimate { get; init; }

    public IReadOnlyList<string> Claims { get; init; } = [];

    // Claims this scenario asserts without evidencing: the demonstrated-red bar was tried and
    // deleting the prose stayed green, so the behaviour is the model's own rather than the
    // prompt's. The note records how that demonstration went. Declared here rather than in a
    // table keyed by claim id so that a renamed or withdrawn claim breaks this file at compile
    // time; more than one scenario may guard the same claim.
    public IReadOnlyList<Guard> Guards { get; init; } = [];

    // Judgements the deterministic checks cannot make — whether an id is descriptive, whether a
    // reply narrates its steps — graded by a pinned judge model against each rubric. A verdict
    // failure fails the run like any other check; the claim is tallied in the scorecard as
    // judged. Graded only on runs the deterministic checks pass, so a judge is never paid to
    // grade a run that already failed.
    public IReadOnlyList<JudgedCheck> Judged { get; init; } = [];

    // How good the answer was, beside whether the run was acceptable: dimensions scored from 0
    // to Grade.Scale on every run that answered, green or not, and carried to the scorecard as a
    // number two models can be compared along. Nothing here fails a run.
    public IReadOnlyList<Grade> Graded { get; init; } = [];

    // Which part of a graded family this scenario belongs to, where the family has parts: the
    // scorecard gives each group a score of its own beside the pass's. Null everywhere else.
    public string? Group { get; init; }

    // Who answers a delegation. Canned everywhere a scenario's subject is the parent's decision
    // to delegate — a real worker puts a second answer between that decision and its assertion,
    // and costs a run to do it. The other two are for a scenario whose subject is the answer
    // itself, where a stub's one line would be marked as no research.
    public WorkerMode Workers { get; init; } = WorkerMode.Canned;

    // What one run may take before it is recorded as never having finished. The default is a
    // turn's worth; work that is long by design declares its own.
    public TimeSpan Budget { get; init; } = TimeSpan.FromSeconds(180);

    public RunPolicy Policy { get; init; } = RunPolicy.Once;

    // Which tier this scenario is a canary for, not which tier is running: the smoke tier takes
    // the ones marked Smoke, the full tier takes everything.
    public EvalTier Tier { get; init; } = EvalTier.Full;
}

// One earlier exchange: what the user said and what the assistant answered, verbatim. It rides
// the run as ordinary prior messages on the same channel as the turn, a few minutes apart.
public sealed record HistoryExchange(string User, string Assistant);

// One device a scenario adds to the home: its entity, state and name, and the area it stands in, by
// the slug Home Assistant keeps and the name it shows; no area for one that stands in no room. An area
// the home lacks is added with it.
public sealed record HomeDevice(
    string EntityId, string State, string FriendlyName, string? Area, string? AreaName, JsonObject? Attributes = null);

// Everything a channel puts on a turn that the user did not type. The speaking-room rule is only
// decidable from these, so a scenario that omitted them would be testing a turn no channel sends.
public sealed record EvalTurn
{
    public required string Text { get; init; }

    public required string Sender { get; init; }

    public string? Room { get; init; }

    public string? SatelliteId { get; init; }

    public string? DismissedAlert { get; init; }

    // What is ringing on the satellites when the turn arrives: the alert a dismiss will silence
    // and report. Null is silence, which is what every scenario not about a ringing alert means.
    public DismissedAlert? Ringing { get; init; }

    // The channel the turn came in on, for a scenario whose subject is where an answer is sent
    // back. Null means the chat, or voice when a satellite is named — the two every other scenario
    // already implies.
    public string? Channel { get; init; }

    // The schema a channel asked the answer in, honoured for this turn alone (ADR-0044). Null is a
    // turn answered in prose, which is every channel but Sugary's.
    public ResponseFormat? ResponseFormat { get; init; }

    // What raised the turn when nobody sent it — a schedule, a watch — as a fire's conversation
    // context carries it to every server the turn calls. Null is a person's own message.
    public MessageOriginKind? Origin { get; init; }

    // Files the channel holds for this turn, in the order the person sent them. They reach the
    // agent as references of the turn's channel, and the stack answers the fetch hydration makes.
    public IReadOnlyList<EvalAttachment> Attachments { get; init; } = [];
}

// What the estimate's items may not include: a food the turn says is already counted. Matched
// against item names alone, case-insensitively, so a note saying it was left out still passes.
public sealed record EstimateExpectation
{
    public IReadOnlyList<string> NeverListed { get; init; } = [];
}

// A file on disk standing in for one the channel took from the person. A clip names its stills by
// the paths of other attachments of the same turn, as a channel names them by their references.
public sealed record EvalAttachment(string Path, string MediaType, IReadOnlyList<string>? Stills = null);

// How many of how many runs must pass. Never a retry-until-green: half the assertions in this
// suite are negative, and retrying past a failure hides exactly the regression being hunted.
public sealed record RunPolicy(int K, int N)
{
    public static RunPolicy Once { get; } = new(1, 1);

    // Take every declared run, however green the first wave was. Off by default (ADR-0040): a
    // scenario stops once k runs have passed, because the runs past the threshold were only ever
    // a denominator, and a pass that is green anyway does not pay for them. On, every rate on the
    // scorecard is over N — what a model-bump diff wants — and the runs go out together.
    public bool Exhaustive { get; init; }

    private readonly int? _width;

    // How many of the N runs may be in flight at once. The threshold's worth by default, so that
    // the first wave is exactly the runs a green scenario needs and a failed run is replaced by
    // the next; every declared run when exhaustive, because then they are all owed and taking
    // them in turn made a family's wall clock the sum of every run in it (ADR-0032). A scenario
    // that would rather spend less on a red narrows this itself.
    public int Width
    {
        get => _width ?? (Exhaustive ? N : K);
        init => _width = value;
    }
}

public enum WorkerMode
{
    // Every worker answers the scenario's WorkerAnswer and runs nothing.
    Canned,
    // Workers really run: built by the deployment's own factory, on the parent's model and the
    // stack's servers. What was delegated is read off the parent's calls, answer included.
    Real,
    // The agent has no workers at all — the one feature a scenario may take away from the
    // shipped definition, and it says so here. The prompt lets research go to a worker, so a
    // rung that measures what a model finds by itself cannot leave that to the model's coin.
    None
}

public enum EvalTier
{
    // One canary per family at a single run: what a prompt author runs while editing one section.
    Smoke,
    Full,
    // The scenarios a diff touched, at their declared thresholds. No scenario declares this one:
    // it is a tier that runs, never a tier a scenario is a canary for.
    Changed,
    // The graded research family, and the one tier the full pass does not take: its scenarios
    // measure a model rather than guard a prompt, run real workers and cost several times a
    // turn's worth each, so a routine pass must not pay for them.
    Research,
    // The sugary agent on a model named for the pass: the benchmark meals scored against their
    // known carbs, beside the sugary agent's own scenarios. Like the research tier it compares
    // models and is filed per model, and a routine pass never pays for its sixty-four meals.
    Sugary
}

// A call the scenario requires, matched by tool and by whatever its arguments have to say. The
// label is what an ordering constraint refers to, so the order of the list means nothing.
public sealed record CallExpectation
{
    public required string Label { get; init; }

    public required string Tool { get; init; }

    public IReadOnlyList<ArgumentMatcher> Arguments { get; init; } = [];

    // The one load a family requires, under the label its ordering constraints use: the skill's
    // description is the trigger claim, and a task done without the skill is the red that claim
    // exists to show.
    public static CallExpectation LoadsSkill(string name) => new()
    {
        Label = "skill",
        Tool = EvalTools.LoadSkill,
        Arguments = [Arg.Is(SkillsProvider.SkillNameParameter, name)]
    };
}

// A call the scenario tolerates, by tool, by path and — where the tool runs something — by the
// command it ran. All three accept `*`.
public sealed record CallPermission(string Tool, string Path = "*", string Command = "*")
{
    // Reading an action file's manual. The mount tells the agent to read an action's arguments
    // before writing one, and `--help` is an exec like any other — so a scenario whose subject is
    // which action ran has to tolerate the manual without tolerating the actions in that directory,
    // which a path-only permission cannot express.
    public static CallPermission Manual(string tool, string path) => new(tool, path, "*--help*");

    // One named skill's load, for a scenario whose subject is elsewhere and that merely passes
    // through that skill's territory — a mechanism choice, a spoken failure — so the load its stub
    // asks for is not an unnecessary call there. Never a default, and never any skill: loading
    // another one stays visible as the wrong choice.
    public static CallPermission Load(string skill) => new(EvalTools.LoadSkill, skill);

    // Looking around, and reading the manuals of what is there. Every scenario whose subject is
    // which action ran needs exactly this pair, and writing it out per scenario is how one of them
    // ends up missing a line and reporting a `--help` as a behavioural failure.
    public static IReadOnlyList<CallPermission> LookingAndManuals(string path) =>
        [.. Looking(path), Manual(EvalTools.Exec, path)];

    // Looking before acting is tolerated almost everywhere in this suite, and spelling out the
    // same five lines per scenario is how one of them ends up missing and reporting a glob as a
    // behavioural failure.
    public static IReadOnlyList<CallPermission> Looking(string path) =>
    [
        new(EvalTools.Glob, path),
        new(EvalTools.Read, path),
        new(EvalTools.Info, path),
        new(EvalTools.Search, path),
        new(EvalTools.Query, path)
    ];
}

// What the app a turn built is held to once the turn is over: that it is published, and what it tells where
// the scenario is about one that tells.
public sealed record AppBuild
{
    public AppWatch? Watch { get; init; }

    // A script has far longer than ships: for a test of the harness beside the whole suite, whose load is no
    // script's doing. Never for a model's, whose script the shipped limits are part of.
    public bool Unhurried { get; init; }
}

// The app's own background script is run as the timer runs it, for a person who turned its notifications on,
// once with the entity at each of these readings in turn, and `BuiltAppState.Told` is how many notifications
// each of those runs sent (`0,1,0`).
public sealed record AppWatch(string EntityId, IReadOnlyList<string> Readings);

// The keys a built app is found under in the state after the turn.
public static class BuiltAppState
{
    // How many apps are published.
    public const string Published = "built-apps#published";

    public const string Told = "built-apps#told";

    // Whether the markup and code served to its page name what turns its notifications on, and what leads to
    // WebChat's where those are off: `yes` or `no`. Named, not pressed: a page may hide the one it needs.
    public const string TurnsOn = "built-apps#turns-on";
    public const string LeadsToWebChat = "built-apps#leads-to-webchat";
}

public sealed record OrderingConstraint(string Before, string After);

// Call: the label of a required one.
public sealed record SaidBefore(string Call, SpokenValue Value);

// One guarded claim: asserted every run, never cited. The note is mandatory — it is the record
// of the demonstration that decided this claim cannot earn the citation, and the date stays a
// convention inside it rather than a field.
public sealed record Guard(string Claim, string Note);

// One judgement, aimed by the claim it grades. The rubric is the whole instruction: it has to
// say what passes and what fails in terms of the material the judge is shown, because the judge
// knows nothing about this suite beyond what one run's material carries.
public sealed record JudgedCheck(string Claim, string Rubric)
{
    // Judged on the answer, the turn's last message, rather than on every message it wrote: what the
    // reply says before its calls is a heads-up each channel shows apart from the answer.
    public bool AnswerAlone { get; init; }
}

// One entity, and what the turn must leave it at. The key is an entity id, or an entity id and one
// of its attributes (`climate.salon#temperature`) — a thermostat set to another temperature has
// changed without its state moving, and a scenario about setting one has to be able to say so.
// A key with `*` declares a family the scenario cannot spell: a new watch is an automation whose
// entity id the home derives from the name the model chose. A pattern covers only the value it
// names, so a sibling that moved somewhere else still shows as undeclared.
public sealed record StateChange(string Key, string To)
{
    public bool IsPattern => Key.Contains('*');

    public bool Names(string key) =>
        IsPattern
            ? Regex.IsMatch(key, "^" + Regex.Escape(Key).Replace("\\*", ".*") + "$")
            : Key == key;

    public bool Declares(KeyValuePair<string, string> moved) =>
        IsPattern ? Names(moved.Key) && moved.Value == To : Key == moved.Key;
}

// A canned worker as its parent finds it at one pause: the last thing it said, and the pages it read since
// the pause before.
public sealed record WorkerPause(string Words, params string[] Pages);

// One task handed to a worker: which profile ran it, and what the prompt had to carry. The worker
// starts with no conversation history, so every url, name and requirement the task needs has to be
// in the prompt the parent wrote — that is what `Carries` is asking about.
public sealed record DelegationExpectation
{
    public required string Profile { get; init; }

    public IReadOnlyList<string> Carries { get; init; } = [];
}

// The conditional half of a delegation contract: nothing requires the worker, but every
// delegation the profile does receive must carry these substrings — each worker starts with no
// history, so a prompt missing one is not self-contained whatever else it says — and the judged
// checks are graded only on the runs where a delegated prompt exists to be graded.
public sealed record ConditionalDelegation
{
    public required string Profile { get; init; }

    public IReadOnlyList<string> Carries { get; init; } = [];

    // Claims these conditions cite. Kept apart from the scenario's own list because their run
    // count differs: the scenario's claims are exercised every run, these only when the model
    // chose to delegate, and a scorecard that summed both under one denominator would report a
    // rate over runs that had no material.
    public IReadOnlyList<string> Claims { get; init; } = [];

    public IReadOnlyList<JudgedCheck> Judged { get; init; } = [];
}

// One file, and what it must say once the turn is over. Substrings rather than whole contents:
// what the vault contract protects is the syntax around the change, and a scenario that pinned the
// whole note would fail on the wording of the sentence the user asked for.
public sealed record FileExpectation
{
    public required string Path { get; init; }

    public IReadOnlyList<string> Contains { get; init; } = [];

    public IReadOnlyList<string> Absent { get; init; } = [];

    // Gone. A rename that copies and leaves the original behind updates every link correctly and
    // still leaves two notes where the user had one, and nothing else in the scenario notices.
    public bool Deleted { get; init; }

    // Byte-identical to before the turn. The strongest thing a scenario can say about a file it
    // did not ask to be edited, and the only one that catches an incidental rewrite whole.
    public bool Unchanged { get; init; }
}

// One remembered fact riding the turn, and whether this turn was supposed to end it. Category and
// importance are part of what the recall block says out loud, so a scenario about a correction can
// give the stale fact the weight a real one would have had.
public sealed record RememberedFact(string Content)
{
    public MemoryCategory Category { get; init; } = MemoryCategory.Fact;

    public double Importance { get; init; } = 0.8;

    // The turn must leave this one deleted. Everything else declared must survive it.
    public bool Forgotten { get; init; }
}

// A timer already running when the turn arrives, and — the part that matters — already partly
// spent. A timer armed at the pinned instant has its whole duration left, so reading its spec and
// reading its status answer the same number, and a scenario about reading the status cannot tell
// the two apart.
public sealed record ArmedTimerSeed(
    string Id, int DurationSeconds, string Room, TimeSpan RunningFor, string? Text = null);