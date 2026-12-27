using Domain.DTOs.Admin;
using Domain.DTOs.Household;
using WebChat.Client.Models;

namespace WebChat.Client.Contracts;

// The admin API on the accounts service, as the household's owners reach it from the admin area.
public interface IAdminService
{
    Task<AdminAnswer<HouseholdSettings>> GetSettingsAsync();

    Task<AdminAnswer<HouseholdSettings>> SaveSettingsAsync(HouseholdSettings settings, HouseholdSettings? loaded = null);

    // The household's keys as their states and last characters; each key is saved on its own and
    // never read back.
    Task<AdminAnswer<HouseholdKeys>> GetKeysAsync();

    Task<AdminAnswer<HouseholdKeys>> SaveOpenRouterKeyAsync(OpenRouterKey key);

    Task<AdminAnswer<HouseholdKeys>> SaveIdealistaKeysAsync(IdealistaKeys keys);

    Task<AdminAnswer<HouseholdKeys>> SaveBraveSearchKeyAsync(BraveSearchKey key);

    Task<AdminAnswer<HouseholdKeys>> SaveLemonadeBoxAsync(LemonadeBox box);

    Task<AdminAnswer<HouseholdKeys>> RemoveLemonadeBoxAsync();

    // The home's ChatGPT plan: OpenAI's page to continue on, then the address that page ended on.
    Task<AdminAnswer<ChatGptSignInPage>> StartChatGptSignInAsync(bool anotherAccount);

    Task<AdminAnswer<HouseholdKeys>> FinishChatGptSignInAsync(string address);

    Task<AdminAnswer<HouseholdKeys>> DisconnectChatGptPlanAsync();

    Task<AdminAnswer<HouseholdKeys>> EditChatGptPlanAsync(ChatGptPlanEdit edit);

    Task<AdminAnswer<HouseholdKeys>> SaveTelegramBotAsync(string agentId, TelegramBotKey bot);

    // A saved key put to its provider again from what is stored, at its check route (AdminProtocol.*Check).
    Task<AdminAnswer<HouseholdKeys>> CheckKeyAsync(string checkPath);
    Task<AdminAnswer<AdminAgents>> GetAgentsAsync();

    Task<AdminAnswer<AdminAgents>> SaveAgentAsync(string agentId, AgentEdit edit);

    Task<AdminAnswer<AdminAgents>> AddAgentAsync(AgentAddition addition);

    Task<AdminAnswer<AdminAgents>> RemoveAgentAsync(string agentId);

    Task<AdminAnswer<AdminAgentApps>> GetAgentAppsAsync(string agentId);

    Task<AdminAnswer<AdminAgents>> SetVoiceAgentAsync(VoiceAgentChoice choice);

    Task<AdminAnswer<IReadOnlyList<AdminAgentVersion>>> GetAgentVersionsAsync(string agentId);

    Task<AdminAnswer<AdminAgents>> RestoreAgentVersionAsync(string agentId, string versionId);

    Task<AdminAnswer<AdminMembers>> GetMembersAsync();

    Task<AdminAnswer<MemberLink>> InviteMemberAsync(MemberInvite invite);

    Task<AdminAnswer<AdminMembers>> SaveMemberAsync(string userId, MemberEdit edit);

    Task<AdminAnswer<AdminMembers>> DisableMemberAsync(string userId);

    Task<AdminAnswer<AdminMembers>> EnableMemberAsync(string userId);

    Task<AdminAnswer<MemberLink>> MintMemberRecoveryAsync(string userId);

    Task<AdminAnswer<TelegramGroupCode>> MintTelegramGroupCodeAsync();

    Task<AdminAnswer<FeaturesSection>> GetFeaturesAsync();

    Task<AdminAnswer<FeaturesSection>> SaveFeaturesAsync(FeaturesSection features, FeaturesSection? loaded = null);

    // The spaces in their order, beside the household's agents a space may open on; saved whole.
    Task<AdminAnswer<AdminSpaces>> GetSpacesAsync();

    Task<AdminAnswer<AdminSpaces>> SaveSpacesAsync(SpacesSection spaces, SpacesSection? loaded = null);

    // The household's daily caps on its apps' asks, beside its published apps a cap may be set for; saved whole.
    Task<AdminAnswer<AdminAppAsks>> GetAppAsksAsync();

    Task<AdminAnswer<AdminAppAsks>> SaveAppAsksAsync(AppAsksSection caps, AppAsksSection? loaded = null);

    // Each of the household's apps' own storage limit, beside its published apps one may be set for; saved whole.
    Task<AdminAnswer<AdminAppStorage>> GetAppStorageAsync();

    Task<AdminAnswer<AdminAppStorage>> SaveAppStorageAsync(AppStorageSection limits, AppStorageSection? loaded = null);

    // The household's own servers; a minted credential is in its answer alone, never read back.
    Task<AdminAnswer<AdminServers>> GetServersAsync();

    Task<AdminAnswer<MintedServerCredential>> AddServerAsync(ServerAddition addition);

    Task<AdminAnswer<AdminServers>> RevokeServerCredentialAsync(string credentialId);

    // The household's usage over a month, yyyy-MM, or the current one when none is named.
    Task<AdminAnswer<AdminUsage>> GetUsageAsync(string? month);
}