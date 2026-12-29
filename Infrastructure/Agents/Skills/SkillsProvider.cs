using System.Text.Json;
using Domain.Contracts;
using Domain.DTOs;
using Domain.Extensions;
using Domain.Judgments;
using Domain.Prompts;
using Domain.Skills;
using Domain.Tools;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Infrastructure.Agents.Skills;

// The framework's skills provider, attached the way this repo needs it: the skills come from the
// session the turn runs in, the template is the bare list the base prompt's `skills` section
// explains, the load tool needs no approval, and the resource and script tools are not offered
// because no skill here ships a resource or a script (docs/adr/0039).
//
// A wrapper rather than the provider itself because the provider always builds all three tools
// and has no switch for the two nothing needs; what reaches the model is what leaves here. The
// load tool itself is re-faced at the same seam: the framework's description is generic and its
// `skillName` is free text, and the model was seen calling it as a warm-up probe with garbage
// names. Ours says when not to call it and lists the session's names as an enum, so a name that
// is not advertised cannot be sent.
public sealed class SkillsProvider : AIContextProvider, IDisposable
{
    // The whole of the template. The prose about what the list is and when to load from it is a
    // declared section of the base prompt, budgeted and snapshotted; the framework only appends
    // the list, so the snapshot renders through this same provider to show it.
    public const string Template = "{skills}";

    public static readonly string LoadToolName = AgentSkillsProvider.LoadSkillToolName;

    public const string LoadToolDescription =
        "Loads one skill from the `<available_skills>` list. Call it only when the request is of that skill's kind, once per conversation, never to check what it does or to fill a pause.";

    // The load tool's one argument, as the framework names it; the eval cites it by this name and
    // Domain spells it for the preload, so the two are pinned to each other and to the framework.
    public const string SkillNameParameter = SkillLoadTool.SkillNameParameter;

    private readonly Func<AgentSession?, IReadOnlyList<PromptSkill>> _skillsOf;
    private readonly Func<AgentSession?, IReadOnlyList<ChatMessage>> _historyOf;
    private readonly Func<AgentSession?, IVirtualFileSystemRegistry?> _registryOf;
    private readonly Action<AgentSession?, IReadOnlyList<ChatMessage>> _preloaded;
    private readonly ISkillPreloader? _preloader;
    private readonly ModelPayer _payer;
    private readonly string? _agentId;
    private readonly AgentSkillsProvider _inner;

    // The preloader is optional the way the recall hook is: a host without one — every test host
    // that does not ask for it — offers the list and the load tool and nothing arrives early. The
    // history reader is how "already loaded" is answered: the framework hands a context provider
    // the caller's messages alone, and the history provider has already read the thread this
    // turn, so this reads what it read rather than asking Redis again. The registry is how a
    // preload makes the reads a skill declares, over the session's own mounts; absent, it makes
    // none. What a preload put in the turn is told to `preloaded` as it does.
    public SkillsProvider(
        Func<AgentSession?, IReadOnlyList<PromptSkill>> skillsOf,
        ISkillPreloader? preloader = null,
        Func<AgentSession?, IReadOnlyList<ChatMessage>>? historyOf = null,
        Func<AgentSession?, IVirtualFileSystemRegistry?>? registryOf = null,
        ModelPayer? payer = null,
        string? agentId = null,
        Action<AgentSession?, IReadOnlyList<ChatMessage>>? preloaded = null)
    {
        _skillsOf = skillsOf;
        _agentId = agentId;
        // Who the agent's calls are paid by, which a preload asked here — a worker's, an eval's — is
        // paid by too.
        _payer = payer ?? ModelPayer.Deployment;
        // And billed to the agent the calls are, by its id: an agent's name is its prompt's, which for
        // a worker is "subagent-<id>", and usage billed to it listed the worker apart from its calls.
        _historyOf = historyOf ?? (_ => []);
        _registryOf = registryOf ?? (_ => null);
        _preloaded = preloaded ?? ((_, _) => { });
        _preloader = preloader;
        _inner = new AgentSkillsProvider(
            new SessionSkillsSource(skillsOf),
            new AgentSkillsProviderOptions
            {
                SkillsInstructionPrompt = Template,
                DisableLoadSkillApproval = true
            },
            ownsSource: true);
    }

    // What the model sees for a skill: the framework's inline skill, whose body a load returns
    // wrapped in the framework's own tags.
    public static AgentInlineSkill Inline(PromptSkill skill) =>
        new(skill.Name, skill.Description, skill.Body);

#pragma warning disable MAAI001 // The invoking context is the only way to drive a provider by hand.
    // The advertisement alone, rendered by the framework: what is appended to the instructions of
    // an agent that has these skills. The snapshot tests call this so the whole prompt is on file.
    public static async Task<string> AdvertisementAsync(
        IReadOnlyList<PromptSkill> skills, AIAgent agent, CancellationToken ct = default)
    {
        using var provider = new SkillsProvider(_ => skills);
        var context = await provider.InvokingAsync(new InvokingContext(agent, null, new AIContext()), ct);
        return context.Instructions ?? string.Empty;
    }

    protected override async ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken cancellationToken = default)
    {
        var provided = await _inner.InvokingAsync(
            new InvokingContext(context.Agent, context.Session, new AIContext()), cancellationToken);

        var load = provided.Tools?
            .OfType<AIFunction>()
            .FirstOrDefault(t => string.Equals(t.Name, LoadToolName, StringComparison.Ordinal));

        var skills = _skillsOf(context.Session);
        return new AIContext
        {
            Instructions = provided.Instructions,
            Tools = load is null
                ? null
                : [new LoadSkillFunction(load, [.. skills.Select(s => s.Name)])],
            Messages = await PreloadAsync(context, skills, cancellationToken)
        };
    }

    // The one insertion point. The judge is asked on the turn's request — the last user message
    // the caller handed in — over the session's skills minus those the history already holds,
    // and what it is sure of is returned as the pair a load leaves, after the user message so
    // the cached prefix is untouched. The history provider persists it with the turn, so the
    // next turn's already-loaded check finds it. The pair is the thread's record: the chat
    // client sends a note in its place (`SkillPreloadNote`), so no model is shown a call it did
    // not make. The preloader bounds its own deadline, so
    // awaiting it here waits no longer than what is left of it; nothing it answers late is
    // applied, because the turn has moved on. The judge's own failures never reach here as
    // throws — every one is an absence — so this is a head start and never a way to lose a turn.
    private async Task<IReadOnlyList<ChatMessage>?> PreloadAsync(
        InvokingContext context, IReadOnlyList<PromptSkill> skills, CancellationToken ct)
    {
        if (_preloader is null || skills.Count == 0)
        {
            return null;
        }

        var requestMessages = context.AIContext.Messages?.ToList() ?? [];
        var request = requestMessages.LastOrDefault(m => m.Role == ChatRole.User);
        // A built app's ask is offered its servers' skills to load, never handed one: the judge is not asked
        // what an app's request needs. Nor what /compact needs: the host answers it, and no model acts on it.
        if (request is null || string.IsNullOrWhiteSpace(request.Text) || request.IsAppTurn() || request.IsCompaction())
        {
            return null;
        }

        // A live turn started the judgment where it built the message, beside recall; only a
        // turn nobody started one for — an eval run, a worker — asks here. A preloader that
        // throws is a turn with no head start: the contract says it never does, and this is
        // where that promise is held for the paths the conversation group does not cover.
        SkillPreload preload;
        try
        {
            var pending = SkillPreloadPending.TryTake(request);
            preload = pending is not null
                ? await pending
                : await _preloader.PreloadAsync(
                    new SkillPreloadRequest(request.Text, skills, _historyOf(context.Session).Concat(requestMessages))
                    {
                        Caller = new JudgmentCaller(request.GetTurnModel(), request.GetSenderId(), _agentId ?? context.Agent.Name)
                        {
                            Payer = _payer,
                            UserId = request.GetAccountId()
                        },
                        Reader = SkillPreloadReads.ReaderOver(_registryOf(context.Session))
                    },
                    ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }

        // One prefix per turn, so two skills' call ids differ from a later turn's.
        if (preload.Skills.Count == 0)
        {
            return null;
        }

        var pair = SkillLoadTool.AsPreloaded(preload, $"{SkillLoadTool.HostCallMark}{Guid.NewGuid().ToString("N")[..8]}");
        _preloaded(context.Session, pair);
        return pair;
    }
#pragma warning restore MAAI001

    // The framework's load, invoked as the framework wrote it, behind a face of our own.
    private sealed class LoadSkillFunction(AIFunction inner, IReadOnlyList<string> names) : DelegatingAIFunction(inner)
    {
        // A load reads prose this repo ships and changes nothing a sibling call could see, so it
        // runs beside whatever else the message asked for.
        private static readonly FootprintDeclaration _footprint = FootprintDeclaration.Always(CallFootprint.Nothing);

        public override string Description => LoadToolDescription;

        public override object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType == typeof(FootprintDeclaration)
                ? _footprint
                : base.GetService(serviceType, serviceKey);

        public override JsonElement JsonSchema { get; } = SchemaOver(names);

        private static JsonElement SchemaOver(IReadOnlyList<string> names)
        {
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    [SkillNameParameter] = new
                    {
                        type = "string",
                        description = "The name of the skill to load, exactly as listed.",
                        @enum = names
                    }
                },
                required = new[] { SkillNameParameter },
                additionalProperties = false
            }));
            return document.RootElement.Clone();
        }
    }

    public void Dispose() => _inner.Dispose();

    // The skills of whichever session the turn runs in. An agent outlives many sessions and each
    // session dials its own servers, so the skills are the session's, asked for per turn.
    private sealed class SessionSkillsSource(Func<AgentSession?, IReadOnlyList<PromptSkill>> skillsOf)
        : AgentSkillsSource
    {
        public override Task<IList<AgentSkill>> GetSkillsAsync(
            AgentSkillsSourceContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult<IList<AgentSkill>>([.. skillsOf(context.Session).Select(Inline)]);
    }
}