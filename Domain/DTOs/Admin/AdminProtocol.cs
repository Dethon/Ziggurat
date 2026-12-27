using System.Text.Json.Serialization;
using JetBrains.Annotations;

namespace Domain.DTOs.Admin;

// The admin API on the accounts service (.claude/rules/admin.md), spelled once for the service and
// for the two browser clients that call it: the owner's admin area in the chat client and the
// operator's household list in the dashboard. Every route sits under one of two roots, which decide
// who may call it: /household acts on the household the caller's assertion names and is its owners',
// /operator acts across households and is the operator's.
public static class AdminProtocol
{
    public const string Root = "/accounts/admin";
    public const string Household = Root + "/household";
    public const string Operator = Root + "/operator";

    public const string Settings = Household + "/settings";
    public const string HouseholdChanges = Household + "/changes";
    public const string AllChanges = Operator + "/changes";

    // The household's keys: read as their states alone, and each saved on its own route once its
    // provider has been asked about it. A bot is put under the id of the agent it is bound to.
    public const string Keys = Household + "/keys";
    public const string OpenRouterKey = Keys + "/openrouter";
    public const string LemonadeBox = Keys + "/lemonade";
    public const string IdealistaKeys = Keys + "/idealista";
    public const string BraveSearchKey = Keys + "/brave-search";
    public const string TelegramBots = Keys + "/telegram";
    public const string TelegramBotRoute = TelegramBots + "/{agentId}";

    public static string TelegramBot(string agentId) => $"{TelegramBots}/{Uri.EscapeDataString(agentId)}";

    // The home's ChatGPT plan: a sign-in is started (answered OpenAI's page), finished with the address
    // that page sent the owner's browser to, checked again, and ended with a DELETE. What an owner chooses
    // about it is PUT at the plan itself (ChatGptPlanEdit).
    public const string ChatGptPlan = Keys + "/chatgpt";
    public const string ChatGptPlanStart = ChatGptPlan + "/start";
    public const string ChatGptPlanFinish = ChatGptPlan + "/finish";

    // A saved key put to its provider again, from what is stored: the page sends no key and is answered
    // none (the keys page's Check again).
    public const string CheckSuffix = "/check";
    public const string OpenRouterKeyCheck = OpenRouterKey + CheckSuffix;
    public const string IdealistaKeysCheck = IdealistaKeys + CheckSuffix;
    public const string BraveSearchKeyCheck = BraveSearchKey + CheckSuffix;
    public const string ChatGptPlanCheck = ChatGptPlan + CheckSuffix;
    public const string LemonadeBoxCheck = LemonadeBox + CheckSuffix;
    public const string TelegramBotCheckRoute = TelegramBotRoute + CheckSuffix;

    public static string TelegramBotCheck(string agentId) => TelegramBot(agentId) + CheckSuffix;

    // How many of a saved key's last characters an answer shows, so the owner can tell which key is
    // saved without it being shown; a key too short to spare them shows none.
    public const int KeyCharactersShown = 4;
    public const int ShortestKeyShown = 12;
    // The operator's household list: GET lists every household, POST creates one with its owner.
    public const string Households = Operator + "/households";

    // A recovery link for one owner of one household, minted by the operator.
    public const string OwnerRecoveryRoute = Households + "/{householdId}/owners/{userId}/recovery";

    public static string OwnerRecovery(string householdId, string userId) =>
        $"{Households}/{Uri.EscapeDataString(householdId)}/owners/{Uri.EscapeDataString(userId)}/recovery";

    // Whether a household runs: PUT a HouseholdSuspension to suspend it or resume it.
    public const string SuspensionRoute = Households + "/{householdId}/suspension";

    public static string Suspension(string householdId) => $"{Households}/{Uri.EscapeDataString(householdId)}/suspension";

    // Whether a household's agents are offered the apps server: PUT a HouseholdAppsFeature. The
    // operator's alone, since apps spend the deployment's shared storage and browser; owners see it.
    public const string AppsFeatureRoute = Households + "/{householdId}/features/apps";

    public static string AppsFeature(string householdId) => $"{Households}/{Uri.EscapeDataString(householdId)}/features/apps";

    // The household's agents (AdminAgents): each one's name and custom instructions, its last few
    // versions and a restore of one, an agent added from a shipped template, one removed.
    public const string Agents = Household + "/agents";
    public const string AgentRoute = Agents + "/{agentId}";
    public const string AgentVersionsRoute = AgentRoute + "/versions";
    // The apps that stop with an agent (AdminAgentApps), asked before it is removed.
    public const string AgentAppsRoute = AgentRoute + "/apps";
    public const string RestoreAgentVersionRoute = AgentVersionsRoute + "/{versionId}/restore";

    public static string Agent(string agentId) => $"{Agents}/{Uri.EscapeDataString(agentId)}";

    // Which agent answers the household's satellites (VoiceAgentChoice). Beside the agents rather than
    // under them, where it would read as an agent's id.
    public const string VoiceAgent = Household + "/voice-agent";

    public static string AgentApps(string agentId) => $"{Agent(agentId)}/apps";

    public static string AgentVersions(string agentId) => $"{Agent(agentId)}/versions";

    public static string RestoreAgentVersion(string agentId, string versionId) =>
        $"{AgentVersions(agentId)}/{Uri.EscapeDataString(versionId)}/restore";

    // The household's people (AdminMembers): an invite, a member's role and sees-all, disabling and
    // re-enabling one, and a recovery link for one.
    public const string Members = Household + "/members";
    public const string MemberInvites = Members + "/invites";
    public const string MemberTelegramGroups = Members + "/telegram-groups";
    public const string MemberRoute = Members + "/{userId}";
    public const string DisableMemberRoute = MemberRoute + "/disable";
    public const string EnableMemberRoute = MemberRoute + "/enable";
    public const string MemberRecoveryRoute = MemberRoute + "/recovery";

    public static string Member(string userId) => $"{Members}/{Uri.EscapeDataString(userId)}";

    public static string DisableMember(string userId) => $"{Member(userId)}/disable";

    public static string EnableMember(string userId) => $"{Member(userId)}/enable";

    public static string MemberRecovery(string userId) => $"{Member(userId)}/recovery";

    // The household's features (the features section, whole) and its chat-client spaces (AdminSpaces
    // read, the spaces section saved whole).
    public const string Features = Household + "/features";
    public const string Spaces = Household + "/spaces";

    // The household's daily caps on its built apps' asks (AdminAppAsks read, the app asks section saved whole).
    public const string AppAsks = Household + "/app-asks";

    // Each of the household's built apps' own storage limit (AdminAppStorage read, the app storage section saved whole).
    public const string AppStorage = Household + "/app-storage";

    // The household's own servers (AdminServers): a tunnel credential minted for a server by name, and
    // one revoked, which closes the tunnel it opened.
    public const string Servers = Household + "/servers";
    public const string RevokeServerCredentialRoute = Servers + "/credentials/{credentialId}/revoke";

    public static string RevokeServerCredential(string credentialId) =>
        $"{Servers}/credentials/{Uri.EscapeDataString(credentialId)}/revoke";

    // The household's usage over a month (AdminUsage), ?month=yyyy-MM, the current one when none is named.
    public const string Usage = Household + "/usage";

    // Every admin request carries this header with this value. A cross-site form cannot set a
    // header, and a cross-origin script that does is preflighted, which nothing here answers: so a
    // request carrying it came from a page on the host the API is served on.
    public const string RequestHeader = "X-Requested-With";
    public const string RequestHeaderValue = "ziggurat-admin";

    // How many changes a read answers when it names no limit, and the most it ever answers.
    public const int DefaultChangeCount = 50;
    public const int MaxChangeCount = 200;
}

// What a refused change says: a sentence for the person and, for a value the section's rules
// refused, each problem as the rules phrase it. Never a value that was sent.
[PublicAPI]
public sealed record AdminRefusal(string Message, IReadOnlyList<string> Problems);

// A change that stood, with what is now saved, and a warning when it stood with a caveat (its
// readers not told at once, a key the provider could not be asked about).
[PublicAPI]
public sealed record AdminSaved<T>(T Value, string? Warning = null);

// One recorded change: who made it (their account, and the name they go by now), what (the route it
// came on and a summary that never carries a secret), on which household, and when.
[PublicAPI]
public sealed record AdminChangeEntry(
    string Id,
    string HouseholdId,
    string ActorUserId,
    string ActorTenantId,
    string ActorName,
    string Route,
    string Summary,
    DateTimeOffset At);
// What the household's keys are, never what they say: each saved key's state, when it was last
// checked and its last few characters. A key saved for the home takes priority over the deployment's;
// with none its agents run on the deployment's key (PaysWithDeploymentKey), so only another household
// needs an OpenRouter key of its own.
[PublicAPI]
public sealed record HouseholdKeys(
    bool PaysWithDeploymentKey,
    KeyStatus? OpenRouter,
    KeyStatus? Idealista,
    IReadOnlyList<TelegramBotStatus> TelegramBots)
{
    // Its agents refuse every turn until one is set: what the owner is sent to the keys page for.
    public bool NeedsOpenRouterKey => !PaysWithDeploymentKey && OpenRouter is null;

    // The home's ChatGPT plan, connected or not; null for another household, which connects none.
    public ChatGptPlanStatus? ChatGptPlan { get; init; }

    // The household's own Lemonade box: at its address with its key's state, or through the tenant kit.
    public LemonadeBoxStatus? Lemonade { get; init; }

    // What the household's web search asks Brave with: with none, its searches are refused.
    public KeyStatus? BraveSearch { get; init; }

    // The home: with no box of its own it runs on the deployment's, and its own may be on its network.
    public bool IsHome { get; init; }
}

// A box at an address: its address as saved and its key's state. A box through the tenant kit: neither,
// and its forwarder's tunnel's state as the agent's relay tells it (unknown when it cannot be asked).
[PublicAPI]
public sealed record LemonadeBoxStatus(string? ApiUrl, KeyStatus? Status)
{
    public bool ThroughKit { get; init; }
    public ServerConnection? Connection { get; init; }
}

// Whose plan it is (Email, kept when it is disconnected, since signing in again is as that account),
// since when, and the models it pays for. Reason: why it ended, where OpenAI ended it.
[PublicAPI]
public sealed record ChatGptPlanStatus(
    ChatGptPlanState State, string? Email, DateTimeOffset? ConnectedAt, IReadOnlyList<string> Models, string? Reason = null)
{
    // The owner's choice of whether OpenRouter answers for OpenAI's models where the plan does not (ChatGptPlan).
    public bool AllowsOpenRouter { get; init; } = true;
}

[JsonConverter(typeof(JsonStringEnumConverter<ChatGptPlanState>))]
public enum ChatGptPlanState
{
    NotConnected,
    Connected,
    Ended
}

// AnotherAccount: not the account the household last signed in with.
[PublicAPI]
public sealed record ChatGptSignInStart(bool AnotherAccount = false);

// What an owner chooses about a connected plan (ChatGptPlanStatus). Null, a body that does not say, is refused.
[PublicAPI]
public sealed record ChatGptPlanEdit(bool? AllowsOpenRouter);

// OpenAI's page, for the owner's browser.
[PublicAPI]
public sealed record ChatGptSignInPage(string Url);

// The address OpenAI sent the owner's browser back to, whole. It carries a code spent by finishing.
[PublicAPI]
public sealed record ChatGptSignInFinish(string Address)
{
    public override string ToString() => nameof(ChatGptSignInFinish);
}

// Working: the provider accepted it when last asked. Rejected: the provider refused it, on saving
// or in use. Unchecked: saved while the provider could not be asked, or saved by the operator's
// command, which asks nobody.
[JsonConverter(typeof(JsonStringEnumConverter<KeyState>))]
public enum KeyState
{
    Working,
    Rejected,
    Unchecked
}

[PublicAPI]
public sealed record KeyStatus(KeyState State, string LastCharacters, DateTimeOffset? CheckedAt, string? Reason = null);

[PublicAPI]
public sealed record TelegramBotStatus(string AgentId, KeyStatus Key);
// A household the operator creates: its name and the display name of the owner it starts with.
[PublicAPI]
public sealed record NewHousehold(string Name, string OwnerName);

// A link that enrolls a passkey for one owner of a household — the owner a new household starts
// with, or one the operator recovers. Shown once, in the answer that minted it: only its hash is kept.
[PublicAPI]
public sealed record OwnerLink(string HouseholdId, string UserId, string DisplayName, string Url, DateTimeOffset ExpiresAt);

// One household as the operator's list shows it: its people by role, the servers connected to the
// agent's relay now (null when the agent could not be asked), when any of its people's sessions was
// last seen by the session check (null when none ever was), since when it is suspended (null
// while it runs), and whether the operator turned its apps feature on.
[PublicAPI]
public sealed record HouseholdListEntry(
    string Id,
    string Name,
    bool IsHome,
    DateTimeOffset CreatedAt,
    IReadOnlyList<HouseholdPerson> Owners,
    IReadOnlyList<HouseholdPerson> Members,
    IReadOnlyList<HouseholdConnectedServer>? ConnectedServers,
    DateTimeOffset? LastSeenAt,
    DateTimeOffset? SuspendedAt = null,
    bool Apps = false);

[PublicAPI]
public sealed record HouseholdPerson(string UserId, string DisplayName, bool IsOperator);

[PublicAPI]
public sealed record HouseholdConnectedServer(string Name, DateTimeOffset ConnectedSince);
// A household suspended or resumed by the operator: sent with Suspended alone, answered with since when
// it is suspended (null once resumed). While suspended its sessions, turns, fires and tunnels are all
// refused, and nothing of it is deleted.
[PublicAPI]
public sealed record HouseholdSuspension(bool Suspended, DateTimeOffset? Since = null);

// The household's apps feature as the operator sets it: sent and answered with whether it is on.
[PublicAPI]
public sealed record HouseholdAppsFeature(bool On);