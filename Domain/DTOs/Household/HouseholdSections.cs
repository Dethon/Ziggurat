using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Domain.Apps;
using Domain.DTOs.Tunnel;
using Domain.DTOs.WebChat;
using JetBrains.Annotations;

namespace Domain.DTOs.Household;

// The sections a household's configuration is made of, each a document of its own with a version of
// its own (.claude/rules/household-config.md). Its current shapes are the records below; a change of
// shape is a new step appended to its schema's list, never an edit of an old one.
public static partial class HouseholdSections
{
    public const string Settings = "settings";
    public const string Agents = "agents";
    // The home's ChatGPT sign-in (ChatGptPlanSection), which only signing in writes: no operator's file
    // and no section route names it, so it is in no list of sections.
    public const string ChatGptPlan = "chatGptPlan";

    public const string Keys = "keys";
    public const string Features = "features";
    public const string Spaces = "spaces";
    public const string AppAsks = "app-asks";
    public const string AppStorage = "app-storage";

    public static readonly SectionSchema<HouseholdSettings> SettingsSchema = new(
        Settings, [SectionSteps.Unversioned], SettingsProblems);

    public static readonly SectionSchema<AgentsSection> AgentsSchema = new(
        Agents, [SectionSteps.Unversioned], AgentsProblems);

    public static readonly SectionSchema<KeysSection> KeysSchema = new(
        Keys, [SectionSteps.Unversioned], KeysProblems,
        ["openRouter/apiKey", "idealista/apiKey", "idealista/secret", "braveSearch/apiKey", "telegramBots/*/token", "lemonade/apiKey"]);

    public static readonly SectionSchema<FeaturesSection> FeaturesSchema = new(
        Features, [SectionSteps.Unversioned], _ => []);

    public static readonly SectionSchema<SpacesSection> SpacesSchema = new(
        Spaces, [SectionSteps.Unversioned], SpacesProblems);

    public static readonly SectionSchema<AppAsksSection> AppAsksSchema = new(
        AppAsks, [SectionSteps.Unversioned], AppAsksProblems);

    public static readonly SectionSchema<AppStorageSection> AppStorageSchema = new(
        AppStorage, [SectionSteps.Unversioned], AppStorageProblems);

    public static IReadOnlyList<SectionSchema> All { get; } =
        [SettingsSchema, AgentsSchema, KeysSchema, FeaturesSchema, SpacesSchema, AppAsksSchema, AppStorageSchema];

    public static SectionSchema? Named(string name) => All.FirstOrDefault(s => s.Name == name);

    // An agent's id rides in Redis keys, URLs and a Telegram chat's choice, so it is a slug.
    public static bool IsAgentId(string? id) => id is { Length: > 0 and <= 64 } && Slugs.IsValid(id);

    // An owner reads these on the settings page, under the fields' own labels, so they speak of the
    // field rather than of the document's path.
    private static IEnumerable<string> SettingsProblems(HouseholdSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.Name) || settings.Name.Length > HouseholdSettings.NameLength)
        {
            yield return $"The name must be 1–{HouseholdSettings.NameLength} characters.";
        }

        if (!TimeZoneInfo.TryFindSystemTimeZoneById(settings.TimeZone, out _))
        {
            yield return $"The time zone '{settings.TimeZone}' is not one: write its IANA name, such as Europe/Madrid or America/New_York.";
        }

        if (settings.Language is { } language && !LanguageTag().IsMatch(language))
        {
            yield return $"The language '{language}' is not a language tag, such as es or en-GB.";
        }

        if (settings.MaxToolRounds is < 1 or > HouseholdSettings.MaxToolRoundsLimit)
        {
            yield return $"The tool rounds per turn must be 1–{HouseholdSettings.MaxToolRoundsLimit:N0}, or empty for no limit.";
        }
    }

    private static IEnumerable<string> AgentsProblems(AgentsSection section)
    {
        foreach (var agent in section.Agents)
        {
            if (!IsAgentId(agent.Id))
            {
                yield return $"agent id '{agent.Id}' must be lowercase letters, digits and inner hyphens";
            }

            switch (agent)
            {
                case { Template: not null, Definition: not null } or { Template: null, Definition: null }:
                    yield return $"agent {agent.Id} names a template or carries a definition, exactly one";
                    break;
                case { Template: { } template } when string.IsNullOrWhiteSpace(template):
                    yield return $"agent {agent.Id} names an empty template";
                    break;
                case { Template: not null } when string.IsNullOrWhiteSpace(agent.Name):
                    yield return $"agent {agent.Id} is made from a template and needs a name";
                    break;
                case { Definition: { } definition } when definition.Id != agent.Id:
                    yield return $"agent {agent.Id} carries the definition of {definition.Id}";
                    break;
                case { Definition: not null } when agent.Name is not null || agent.CustomInstructions is not null:
                    yield return $"agent {agent.Id} carries a definition, whose own name and customInstructions are its";
                    break;
                // A bot's token is a secret, and this section is not sealed: it is the keys section's.
                case { Definition.TelegramBotToken: not null }:
                    yield return $"agent {agent.Id}'s definition carries a Telegram bot token, which belongs in the keys section";
                    break;
            }

            // The household's lemonade server is its Lemonade forwarder: it carries chat to the box, and
            // serves no tools.
            if (agent.Definition?.McpServerEndpoints.Any(e => !HouseholdServerNames.ServesTools(e)) == true)
            {
                yield return $"agent {agent.Id} names {HouseholdServerNames.Lemonade} as a server: that is the household's " +
                             "Lemonade box, not a tool server";
            }
        }

        foreach (var id in section.Agents.GroupBy(a => a.Id).Where(g => g.Count() > 1).Select(g => g.Key))
        {
            yield return $"agent id {id} is used more than once";
        }

        if (section.DefaultAgent is { } fallback && section.Agents.All(a => a.Id != fallback))
        {
            yield return $"the default agent {fallback} is none of the household's agents";
        }

        if (section.VoiceAgent is { } voice && section.Agents.All(a => a.Id != voice))
        {
            yield return $"the voice agent {voice} is none of the household's agents";
        }

        if (section.VoiceAgent is { } spoken && section.Agents.FirstOrDefault(a => a.Id == spoken) is { MayAnswerAloud: false })
        {
            yield return $"{spoken} answers one request at a time and holds no conversation, so it cannot answer aloud";
        }
    }

    private static IEnumerable<string> KeysProblems(KeysSection keys)
    {
        if (keys.OpenRouter is { ApiKey: var openRouter } && string.IsNullOrWhiteSpace(openRouter))
        {
            yield return "keys.openRouter.apiKey is empty; leave openRouter out for no key";
        }

        if (keys.Idealista is { } idealista
            && (string.IsNullOrWhiteSpace(idealista.ApiKey) || string.IsNullOrWhiteSpace(idealista.Secret)))
        {
            yield return "keys.idealista needs both apiKey and secret; leave idealista out for none";
        }

        if (keys.BraveSearch is { ApiKey: var brave } && string.IsNullOrWhiteSpace(brave))
        {
            yield return "keys.braveSearch.apiKey is empty; leave braveSearch out for no key";
        }

        if (keys.Lemonade is { ThroughKit: true } kit && (kit.ApiUrl is not null || kit.ApiKey is not null))
        {
            yield return "keys.lemonade is reached through the tenant kit or at an address, not both: " +
                         "a box through the kit takes no apiUrl and no apiKey";
        }
        else if (keys.Lemonade is { ThroughKit: false } box && !LemonadeBox.IsAddress(box.ApiUrl))
        {
            yield return "keys.lemonade.apiUrl must be an absolute http or https address; leave lemonade out for none";
        }

        foreach (var (agentId, bot) in keys.TelegramBots)
        {
            if (!IsAgentId(agentId))
            {
                yield return $"Telegram bot for '{agentId}': the key is the id of the agent it is bound to";
            }

            if (string.IsNullOrWhiteSpace(bot.Token))
            {
                yield return $"Telegram bot for {agentId} has an empty token";
            }
        }
    }

    private static IEnumerable<string> SpacesProblems(SpacesSection section)
    {
        if (section.Spaces.Count == 0)
        {
            yield return "a household has at least one space";
        }

        foreach (var space in section.Spaces)
        {
            if (!SpaceConfig.IsValidSlug(space.Slug))
            {
                yield return $"space slug '{space.Slug}' must be lowercase letters, digits and inner hyphens";
            }

            if (string.IsNullOrWhiteSpace(space.Name))
            {
                yield return $"space {space.Slug} needs a name";
            }

            if (!SpaceConfig.IsValidHexColor(space.AccentColor))
            {
                yield return $"space {space.Slug}'s accentColor '{space.AccentColor}' is no hex colour (#rgb, #rrggbb or #rrggbbaa)";
            }

            if (space.DefaultAgent is { } agent && !IsAgentId(agent))
            {
                yield return $"space {space.Slug}'s default agent '{agent}' is no agent id";
            }

            if (space.AppId is not { } app)
            {
                if (space.Approved is not null)
                {
                    yield return $"space {space.Slug} shares no app, so it has no approved reach";
                }

                continue;
            }

            foreach (var problem in space.Approved?.Problems(space.Slug) ?? [])
            {
                yield return problem;
            }

            if (!BuiltAppId.IsValid(app))
            {
                yield return $"space {space.Slug}'s app '{app}' is no built app's id";
            }

            if (space.Slug == SpaceConfig.DefaultSlug)
            {
                yield return "the default space holds the conversations of removed spaces, so it shares no app";
            }

            if (space.DefaultAgent is not null)
            {
                yield return $"space {space.Slug} shares an app, so it opens on no agent";
            }
        }

        foreach (var slug in section.Spaces.GroupBy(s => s.Slug).Where(g => g.Count() > 1).Select(g => g.Key))
        {
            yield return $"space slug {slug} is used more than once";
        }

        foreach (var app in section.Spaces.Where(s => s.IsApp).GroupBy(s => s.AppId).Where(g => g.Count() > 1).Select(g => g.Key))
        {
            yield return $"app {app} is shared by more than one space";
        }
    }

    // An owner reads these on the apps page, beside the caps they name.
    private static IEnumerable<string> AppAsksProblems(AppAsksSection section) =>
        (section.DailyCap is { } household && !AppAsksSection.IsCap(household)
            ? [$"The household's daily cap must be 0–{AppAsksSection.MaxDailyCap} asks."]
            : Array.Empty<string>())
        .Concat(section.Apps
            .Select(app => !BuiltAppId.IsValid(app.Key) ? $"'{app.Key}' is no built app's id, so it has no daily cap."
                : !AppAsksSection.IsCap(app.Value) ? $"The app {app.Key}'s daily cap must be 0–{AppAsksSection.MaxDailyCap} asks."
                : null)
            .OfType<string>());

    // An owner reads these on the apps page, beside the limits they name.
    private static IEnumerable<string> AppStorageProblems(AppStorageSection section) =>
        section.Apps
            .Select(app => !BuiltAppId.IsValid(app.Key) ? $"'{app.Key}' is no built app's id, so it has no storage limit."
                : app.Value is < 0 or > AppStorageSection.MaxMebibytes
                    ? $"The app {app.Key}'s storage limit must be 0–{AppStorageSection.MaxMebibytes:N0} MiB."
                    : null)
            .OfType<string>();

    [GeneratedRegex("^[A-Za-z]{2,8}(-[A-Za-z0-9]{1,8})*$", RegexOptions.CultureInvariant)]
    private static partial Regex LanguageTag();
}

// The household's own name, the zone its dates and schedules are read in, the language its
// agents answer in unless a conversation says otherwise (none: they follow the conversation), and how
// many rounds of tool calls one turn may run (none: as many as its model asks for).
[PublicAPI]
public sealed record HouseholdSettings
{
    public const int NameLength = 200;
    public const int MaxToolRoundsLimit = 10_000;

    public string Name { get; init; } = "";
    public string TimeZone { get; init; } = "";
    public string? Language { get; init; }
    public int? MaxToolRounds { get; init; }
}

// The household's agents and the one a channel that names none reaches (the shared Telegram bot's
// default; none leaves the choice to the agent's own default).
[PublicAPI]
public sealed record AgentsSection
{
    public string? DefaultAgent { get; init; }

    // Who answers on the household's voice satellites, one of its agents whatever its template; none
    // marked is its agent of the voice template (HouseholdAgents.VoiceAgent).
    public string? VoiceAgent { get; init; }
    public IReadOnlyList<HouseholdAgent> Agents { get; init; } = [];

    // The ids of agents removed from the household, never given to another: an id keys its people's
    // conversations, the schedules it runs and a Telegram bot bound to it, none of which goes with
    // the agent, and a new agent under it inherited them all.
    public IReadOnlyList<string> RemovedIds { get; init; } = [];
}

// One of the household's agents: either a shipped template with the name and custom instructions the
// household gave it, or — the home household's own agents — a full definition seeded from what the
// deployment ran before, in the shape of today's AgentDefinition, which carries its own name and
// instructions (and never a bot token: bots are the keys section's).
[PublicAPI]
public sealed record HouseholdAgent
{
    public string Id { get; init; } = "";
    public string? Template { get; init; }
    public string? Name { get; init; }
    public string? CustomInstructions { get; init; }
    public AgentDefinition? Definition { get; init; }

    // An agent with no tools answers one request with one answer (the Sugary estimator) and holds no
    // conversation, so it cannot answer the household's satellites.
    [JsonIgnore]
    public bool MayAnswerAloud => !(Definition?.NoTools ?? Prompts.AgentTemplates.Named(Template ?? "")?.NoTools ?? false);
}

// The household's secrets. Every field is sealed at rest, and each is unsealed only into the view of
// the server it belongs to: the OpenRouter key into the agent's, Idealista's into Idealista's,
// Brave's into the household's web search, the bots into Telegram's. A bot is keyed by the id of the agent it is bound to, which is also what its
// token is sealed for, so one bot's token moved under another's entry does not open.
[PublicAPI]
public sealed record KeysSection
{
    public OpenRouterKey? OpenRouter { get; init; }
    public IdealistaKeys? Idealista { get; init; }

    // What the household's web search asks Brave with; the kit holds none of its own.
    public BraveSearchKey? BraveSearch { get; init; }

    public IReadOnlyDictionary<string, TelegramBotKey> TelegramBots { get; init; } = new Dictionary<string, TelegramBotKey>();

    // The household's own Lemonade chat host: the models on it are offered to its people alone, and
    // their turns patched to one run there. The address is configuration the owner sees back; only
    // the key is sealed.
    public LemonadeBox? Lemonade { get; init; }
}

[PublicAPI]
public sealed record LemonadeBox(string? ApiUrl, string? ApiKey, bool ThroughKit = false)
{
    // Behind the household's router, reached through its tenant kit's forwarder (the `lemonade`
    // server): no address, and no key — the kit holds the box's.
    public static LemonadeBox Kit { get; } = new(null, null, ThroughKit: true);

    public static bool IsAddress(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var address)
        && (address.Scheme == Uri.UriSchemeHttp || address.Scheme == Uri.UriSchemeHttps)
        && !string.IsNullOrEmpty(address.Authority);

    // Printed — a log line, an assertion's message — it says only whether there is a key.
    public override string ToString() => ThroughKit
        ? "LemonadeBox { through the tenant kit }"
        : $"LemonadeBox {{ ApiUrl = {ApiUrl}, ApiKey = {(ApiKey is null ? "none" : "[set]")} }}";
}

[PublicAPI]
public sealed record OpenRouterKey(string ApiKey);

[PublicAPI]
public sealed record IdealistaKeys(string ApiKey, string Secret);

[PublicAPI]
public sealed record BraveSearchKey(string ApiKey);

[PublicAPI]
public sealed record TelegramBotKey(string Token);

// Which shared features the household's agents are offered. A household that saved none has these:
// everything but Idealista, which searches on the household's own key and does nothing without one.
[PublicAPI]
public sealed record FeaturesSection
{
    public bool Scheduling { get; init; } = true;
    public bool Timers { get; init; } = true;
    public bool Sugary { get; init; } = true;
    public bool Idealista { get; init; }
    public bool Memory { get; init; } = true;
    public bool Workers { get; init; } = true;

    // The apps server: off until the operator turns it on, since it spends the deployment's shared
    // storage and browser. Never an owner's to change (HouseholdFeaturesAdmin).
    public bool Apps { get; init; }
}

// What the apps server reads of the features section: its own switch.
[PublicAPI]
public sealed record AppsFeature(bool On);

// The household's chat-client spaces. A household that saved none has the one default space.
[PublicAPI]
public sealed record SpacesSection
{
    public IReadOnlyList<HouseholdSpace> Spaces { get; init; } = [HouseholdSpace.Default];
}

[PublicAPI]
public sealed record HouseholdSpace
{
    public static readonly HouseholdSpace Default = new()
    {
        Slug = SpaceConfig.DefaultSlug, Name = "Main", AccentColor = SpaceConfig.DefaultAccentColor
    };

    public string Slug { get; init; } = "";
    public string Name { get; init; } = "";
    public string AccentColor { get; init; } = SpaceConfig.DefaultAccentColor;

    // The agent a conversation opened in this space starts on unless the person picked another.
    public string? DefaultAgent { get; init; }

    // Where the space sits in the client's list, lowest first.
    public int Order { get; init; }

    // A built app this space shares with the whole household (an app space): its page is the app's
    // published origin, its name and colour the app's, and it holds no topics.
    public string? AppId { get; init; }

    // The reach an owner approved for the app space's app when sharing it, or since: while shared, its
    // published origin is granted no more of what its manifest asks. None approves nothing.
    public AppReach? Approved { get; init; }

    [JsonIgnore]
    public bool IsApp => AppId is not null;
}

// How many asks a day the household's built apps may send their assistant (.claude/rules/apps.md, "The daily
// cap"): a default for every app of the household and a cap of each app's own, both its owners'. What
// neither sets is the deployment's (the apps server's Asks:DailyCap). None of an app is a cap of no asks.
[PublicAPI]
public sealed record AppAsksSection
{
    // Each ask is a model's turn on the household's key, and a day has 1,440 minutes: a page asking several
    // times a minute all day long is no app's need, and a cap above it bounds nothing.
    public const int MaxDailyCap = 10_000;

    public int? DailyCap { get; init; }

    // By the app's id, never its slug, so a rename keeps the app's cap.
    public IReadOnlyDictionary<string, int> Apps { get; init; } = new Dictionary<string, int>();

    public static bool IsCap(int cap) => cap is >= 0 and <= MaxDailyCap;

    // The limit an app's asks meet: its own cap, else the household's, else the deployment's.
    public int LimitOf(string appId, int deployment) =>
        Apps.TryGetValue(appId, out var own) ? own : DailyCap ?? deployment;
}

// How much each of the household's built apps may keep — its working tree and its history — set by its owners
// for an app of its own, in MiB. What it leaves unset is the deployment's (the apps server's
// Quotas:BytesPerRepository). The storage is the deployment's shared disk, so the ceiling is this section's,
// and the operator's set-household-config is held to it too.
[PublicAPI]
public sealed record AppStorageSection
{
    // 5 GiB: with the deployment's apps per household (20) a household keeps at most 100 GiB.
    public const int MaxMebibytes = 5 * 1024;

    // By the app's id, never its slug, so a rename keeps the app's limit.
    public IReadOnlyDictionary<string, int> Apps { get; init; } = new Dictionary<string, int>();

    // The bytes an app's repository may hold: its own limit, else the deployment's. Held to the ceiling here too,
    // so no answer the apps server is given lets an app past it.
    public long BytesOf(string appId, long deployment) =>
        Apps.TryGetValue(appId, out var own) ? Math.Clamp(own, 0, MaxMebibytes) * 1024L * 1024 : deployment;
}