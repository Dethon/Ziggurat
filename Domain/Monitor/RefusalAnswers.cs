namespace Domain.Monitor;

// What a person is told when the agent refuses their turn, spelled once for the agent that answers it
// and for a channel that says it in its own language: voice speaks each of these as a Spanish sentence
// of its own (McpChannelVoice's SpokenRefusals), because this prose spoken by a Spanish voice is noise.
// A refusal added here is one voice must learn to say, which its tests ask of every one in All.
public static class RefusalAnswers
{
    // A person of a household the operator suspended. Nothing they can do here changes it.
    public const string Suspended =
        "Your household is suspended, so its assistant does not answer until whoever runs this deployment resumes it.";

    // A person whose turn was refused. Who they are is the one thing the agent could not believe, so it
    // says no more than that; the reason is on the errors feed.
    public const string NotVerified = "This message could not be verified as yours, so it was not answered.";

    // A member an owner disabled: who they are was believed, and the household says the agent acts for
    // them no more. Whoever disabled them can say why.
    public const string Disabled =
        "Your account in this household is disabled, so this message was not answered. Ask the household's owner.";

    // Whether their household runs, or still lets them in, could not be read just now: never that it is
    // suspended or that they are disabled, which may not be so.
    public const string Unchecked =
        "Whether your household lets this message through could not be checked right now, so it was not answered. Try again in a moment.";

    // A household that set no OpenRouter key: nothing was asked of any model, and nothing will be until a
    // key is added, which they cannot do from here.
    public const string WithoutKey =
        "Your household has no OpenRouter key set, so its assistant cannot answer yet. Ask whoever runs it to add one.";

    // A satellite in a household with no voice agent (HouseholdAgents.VoiceAgent): where to pick one of
    // its agents to answer aloud, or add one from the voice template.
    public const string NoVoiceAgent =
        "Your household has no voice agent yet, so nobody answers here. An owner can pick one on the Agents page, or add one from the Nabu template.";

    // A conversation whose agent its household no longer has, or a channel with none to answer it. Shown on a
    // page or in Telegram: a satellite is told NoVoiceAgent, so voice has no sentence for it and it is not in All.
    public const string NoAgent =
        "Your household has no assistant that answers here any more, so this message was not answered. An owner can add one on the Agents page.";

    // A household whose own OpenRouter key OpenRouter refused in the turn (401): the owner's keys page
    // shows it rejected, and replacing it there is the fix.
    public const string KeyRefused =
        "OpenRouter refused your household's key, so its assistant could not answer. An owner can replace it on the Keys page.";

    // A household whose own OpenRouter account has no credit left (402): nothing here can add it.
    public const string OutOfCredit =
        "Your household's OpenRouter account is out of credit, so its assistant could not answer. An owner can add credit at openrouter.ai.";

    // A household whose ChatGPT plan has reached its usage limit, with no OpenRouter key or an owner who keeps
    // OpenRouter from answering for OpenAI's models: it comes back by itself, and OpenRouter would answer meanwhile.
    public const string PlanLimitReached =
        "Your household's ChatGPT plan has reached its usage limit, so its assistant could not answer. Try again later, or ask an owner to let OpenRouter answer meanwhile on the Keys page.";

    // The same household, its sign-in ended or its plan not one OpenAI lets be used here.
    public const string PlanRefused =
        "OpenAI refused your household's ChatGPT plan, so its assistant could not answer. An owner can connect it again on the Keys page.";

    // A turn of the Sugary app for a household whose owner turned Sugary off on the Features page: its
    // estimator would run without the rules its own server serves, so nothing is estimated.
    public const string SugaryOff =
        "Sugary is turned off for your household, so nothing was estimated. An owner can turn it back on on the Features page.";

    // A built app's ask for a household whose built apps the operator has not turned on: the apps feature
    // is the operator's alone, so no owner can change it.
    public const string AppsOff =
        "Built apps are not turned on for your household, so this app could not ask its assistant. Whoever runs this deployment can turn them on.";

    // A built app's ask naming the agent that built it, which its household no longer has: named, so the
    // app's author knows which one, and never answered by another agent instead. Said to an app alone,
    // never on a satellite, so voice has no sentence for it and it is not in All.
    public static string AgentGone(string agentId) => $"{AgentGoneOpening}'{agentId}'{AgentGoneClosing}";

    private const string AgentGoneOpening = "Your household no longer has the agent ";

    private const string AgentGoneClosing =
        " that built this app, so the app cannot ask it. An owner can add it back on the Agents page.";

    // A turn whose agent could not be built for a reason that is nobody's to fix here — a store the
    // agent reads was down, say: nothing was asked of any model, and the same message may simply be
    // sent again. Not the household's refusal, so it has no code: an app says its own "try again".
    public const string SetupFailed =
        "Something went wrong getting the assistant ready for this message, so it was not answered. Try sending it again in a moment.";

    public static IReadOnlyList<string> All { get; } =
        [Suspended, NotVerified, Disabled, Unchecked, WithoutKey, NoVoiceAgent, KeyRefused, OutOfCredit, PlanLimitReached, PlanRefused,
            SugaryOff, AppsOff, SetupFailed];

    // Each refusal's short code, for a channel that says it in words of its own rather than showing these
    // (the Sugary app, in the person's language; a built app's ask). The values are a wire: Sugary's app
    // words each one.
    public static class Codes
    {
        public const string Suspended = "suspended";
        public const string NotVerified = "not-verified";
        public const string Disabled = "disabled";
        public const string Unchecked = "unchecked";
        public const string WithoutKey = "without-key";
        public const string NoVoiceAgent = "no-voice-agent";
        public const string KeyRefused = "key-refused";
        public const string OutOfCredit = "out-of-credit";
        public const string PlanLimitReached = "plan-limit";
        public const string PlanRefused = "plan-refused";
        public const string SugaryOff = "sugary-off";
        public const string AppsOff = "apps-off";
        public const string AgentGone = "agent-gone";
    }

    // The code of an answer the agent gave (Codes), null for an answer that is no refusal. Read off the words
    // because the reply carries nothing else: AgentGone, naming its agent, is known by the sentence around it.
    public static string? CodeOf(string answer) => answer.Trim() switch
    {
        Suspended => Codes.Suspended,
        NotVerified => Codes.NotVerified,
        Disabled => Codes.Disabled,
        Unchecked => Codes.Unchecked,
        WithoutKey => Codes.WithoutKey,
        NoVoiceAgent => Codes.NoVoiceAgent,
        KeyRefused => Codes.KeyRefused,
        OutOfCredit => Codes.OutOfCredit,
        PlanLimitReached => Codes.PlanLimitReached,
        PlanRefused => Codes.PlanRefused,
        SugaryOff => Codes.SugaryOff,
        AppsOff => Codes.AppsOff,
        var named when IsAgentGone(named) => Codes.AgentGone,
        _ => null
    };

    private static bool IsAgentGone(string answer) =>
        answer.StartsWith(AgentGoneOpening, StringComparison.Ordinal) && answer.EndsWith(AgentGoneClosing, StringComparison.Ordinal);
}