using Domain.DTOs;
using Domain.DTOs.Household;

namespace Accounts.ChatGpt;

// The home's ChatGPT sign-in as it is stored, sealed and announced as any section is, and read by no
// list of sections: only signing in writes it. A household that never signed in has none of the three.
//
// HostId names this deployment to OpenAI and never changes. Account is what OpenAI registered for the
// person who signed in, kept when the session ends so the same account signs in again as the same
// client. Ended says why a session ended that nobody signed out of, and EndedModels what it paid for.
// AllowsOpenRouter is the owner's choice (Domain's ChatGptPlan), kept through signing out and in again.
public sealed record ChatGptPlanSection
{
    public const string AccessTokenPath = "session/accessToken";
    public const string RefreshTokenPath = "session/refreshToken";

    public string? HostId { get; init; }
    public ChatGptAccount? Account { get; init; }
    public ChatGptSession? Session { get; init; }
    public string? Ended { get; init; }
    public IReadOnlyList<ChatGptPlanModel>? EndedModels { get; init; }
    public bool AllowsOpenRouter { get; init; } = true;

    public static readonly SectionSchema<ChatGptPlanSection> Schema = new(
        HouseholdSections.ChatGptPlan, [document => document], _ => [], [AccessTokenPath, RefreshTokenPath]);
}

// One client id is one ChatGPT account in one workspace, and is never used for another.
public sealed record ChatGptAccount(string ClientId, string Subject, string? Email);

// Connection is another for every sign-in, so nothing kept of an earlier one is used for this
// (Domain's ChatGptPlan).
public sealed record ChatGptSession(
    string Connection,
    DateTimeOffset ConnectedAt,
    string AccessToken,
    DateTimeOffset AccessExpiresAt,
    string RefreshToken,
    IReadOnlyList<ChatGptPlanModel> Models)
{
    public override string ToString() => $"{nameof(ChatGptSession)} {{ Connection = {Connection} }}";
}