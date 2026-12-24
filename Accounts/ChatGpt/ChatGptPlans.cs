using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Accounts.Configuration;
using Accounts.Settings;
using Accounts.Store;
using Domain.DTOs;
using Domain.DTOs.Admin;
using Domain.DTOs.Household;
using Microsoft.AspNetCore.WebUtilities;

namespace Accounts.ChatGpt;

// Why a sign-in was not finished, in words for the owner; nothing was changed.
public sealed class ChatGptSignInException(string message) : Exception(message);

// The home's ChatGPT plan: signed in to by an owner, kept signed in here, and lent to the agent one
// short-lived access token at a time. The refresh token never leaves this service.
//
// Everything that changes the sign-in runs one at a time: OpenAI replaces the refresh token on every
// refresh and ends the session of whoever presents a spent one, so two at once would sign the
// household out.
public sealed class ChatGptPlans(
    HouseholdConfigStore store, HouseholdDataKeys dataKeys, ChatGptClient openAi, AccountsSettings settings, AccountsClock clock,
    ILogger<ChatGptPlans> logger)
{
    public const string SignInAgain = "OpenAI ended the sign-in: continue with ChatGPT again.";

    private readonly SemaphoreSlim _changing = new(1, 1);

    // One attempt per owner, the newest; a restart forgets them, and the owner starts again.
    private readonly ConcurrentDictionary<string, Attempt> _attempts = new(StringComparer.Ordinal);

    // What the household's readers are told, or null for one with no plan to pay with. A sign-in OpenAI ended
    // is no owner's word that OpenRouter may answer, so where they said it may not the plan is still told,
    // under no sign-in: its calls are refused until an owner connects it again, or thinks better of it.
    public async Task<ChatGptPlan?> PlanAsync(ConfiguredHousehold household, CancellationToken ct) =>
        !household.IsHome
            ? null
            : await ReadAsync(household.Id, ct) switch
            {
                { Session: { } session } section =>
                    new ChatGptPlan(session.Connection, session.Models) { AllowsOpenRouter = section.AllowsOpenRouter },
                { AllowsOpenRouter: false, EndedModels: { } models } => new ChatGptPlan("", models) { AllowsOpenRouter = false },
                _ => null
            };

    public async Task<ChatGptPlanStatus?> StatusAsync(ConfiguredHousehold household, CancellationToken ct)
    {
        if (!household.IsHome)
        {
            return null;
        }

        var section = await ReadAsync(household.Id, ct);
        return new ChatGptPlanStatus(
            section.Session is not null ? ChatGptPlanState.Connected
            : section.Ended is not null ? ChatGptPlanState.Ended
            : ChatGptPlanState.NotConnected,
            section.Account?.Email, section.Session?.ConnectedAt, [.. (section.Session?.Models ?? []).Select(m => m.Name)], section.Ended)
        {
            AllowsOpenRouter = section.AllowsOpenRouter
        };
    }

    // The OpenAI page the owner continues on. `another`: as an account not signed in with before, which
    // OpenAI registers anew; otherwise as the last one, where there was one.
    public async Task<string> StartAsync(string householdId, string userId, bool another, CancellationToken ct)
    {
        // Before anybody is sent to OpenAI, since what comes back could not be kept.
        if (dataKeys.MasterKeyId is null)
        {
            throw new HouseholdSecretsUnavailableException(
                $"no master key is configured ({HouseholdDataKeys.MasterKeySetting}), so a ChatGPT sign-in could not be sealed");
        }

        return await ChangingAsync(async () =>
        {
            var section = await ReadAsync(householdId, ct);
            if (section.HostId is null)
            {
                section = section with { HostId = $"urn:uuid:{Guid.NewGuid()}" };
                await SaveAsync(householdId, section, announce: false, ct);
            }

            var attempt = new Attempt(
                householdId, Secret(), Secret(), Secret(), another ? null : section.Account,
                clock.Time.GetUtcNow() + settings.ChatGptPlan.SignInLifetime);
            _attempts[userId] = attempt;
            return openAi.AuthorizeUrl(section.HostId!, attempt.Account, attempt.State, attempt.Nonce, attempt.Verifier);
        }, ct);
    }

    // The address the owner's browser was sent back to, which nothing answers (it is their own
    // machine's), pasted back. Answers why the readers were not told, or null when they were.
    public async Task<string?> FinishAsync(string householdId, string userId, string? address, CancellationToken ct)
    {
        var callback = Uri.TryCreate(address?.Trim(), UriKind.Absolute, out var uri)
            ? QueryHelpers.ParseQuery(uri.Query)
            : [];
        if (callback.GetValueOrDefault("state").ToString() is not { Length: > 0 } state)
        {
            throw new ChatGptSignInException(
                $"That is not the address ChatGPT sent you to: copy all of it, starting with {settings.ChatGptPlan.RedirectUri}.");
        }

        if (!_attempts.TryGetValue(userId, out var attempt)
            || attempt.HouseholdId != householdId
            || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(state), Encoding.UTF8.GetBytes(attempt.State)))
        {
            throw new ChatGptSignInException("That address is from another sign-in: continue with ChatGPT again, and paste the newest one.");
        }

        // A code is spent by asking with it, so the attempt is over whatever comes of it.
        _attempts.TryRemove(KeyValuePair.Create(userId, attempt));
        if (attempt.Until <= clock.Time.GetUtcNow())
        {
            throw new ChatGptSignInException("That sign-in has expired: continue with ChatGPT again.");
        }

        if (callback.GetValueOrDefault("code").ToString() is not { Length: > 0 } code)
        {
            throw new ChatGptSignInException("ChatGPT was not connected: the request was declined there.");
        }

        var returned = callback.GetValueOrDefault("client_id").ToString();
        var clientId = attempt.Account?.ClientId ?? returned;
        if (clientId.Length == 0 || (returned.Length > 0 && returned != clientId))
        {
            throw new ChatGptSignInException("ChatGPT answered for another registration: continue with ChatGPT again.");
        }

        // Not the request's to cancel from here on: a token issued and not kept is a session nobody can end.
        return await ChangingAsync(() => ConnectAsync(attempt, clientId, code), ct);
    }

    // The plan's access token for the agent, good for a while yet. `refused`: the fingerprint of one
    // OpenAI refused, which is refreshed unless it already was. Null where there is no sign-in.
    public async Task<ChatGptPlanToken?> TokenAsync(string householdId, string? refused, CancellationToken ct) =>
        await ChangingAsync(async () =>
        {
            if (await ReadAsync(householdId, ct) is not { Session: { } session, Account: { } account } section)
            {
                return null;
            }

            var left = session.AccessExpiresAt - clock.Time.GetUtcNow();
            var isRefused = refused is not null && refused == ChatGptPlanToken.FingerprintOf(session.AccessToken);
            if (isRefused || left < settings.ChatGptPlan.RefreshMargin)
            {
                try
                {
                    session = await RefreshAsync(householdId, section, account, session);
                }
                catch (Exception ex) when (!isRefused && left > TimeSpan.Zero && Unreachable(ex))
                {
                    logger.LogWarning("The ChatGPT sign-in could not be refreshed, and its token still has {Left}: {Reason}", left, ex.Message);
                }
            }

            return session is null
                ? null
                : new ChatGptPlanToken(session.Connection, session.AccessToken,
                    (int)(session.AccessExpiresAt - clock.Time.GetUtcNow()).TotalSeconds);
        }, ct);

    // The stored sign-in put to OpenAI again: refreshed, and its models read afresh. False where there
    // is none to check; a sign-in OpenAI ended is found so, and shown so.
    public Task<bool> CheckAsync(string householdId, CancellationToken ct) =>
        ChangingAsync(async () =>
        {
            if (await ReadAsync(householdId, ct) is not { Session: { } session, Account: { } account } section)
            {
                return false;
            }

            await RefreshAsync(householdId, section, account, session);
            return true;
        }, ct);

    // Signed out here whatever OpenAI answers; Confirmed is whether it said the session is over there.
    public Task<(bool Was, bool Confirmed, string? NotTold)> DisconnectAsync(string householdId, CancellationToken ct) =>
        ChangingAsync(async () =>
        {
            var section = await ReadAsync(householdId, ct);
            if (section is { Session: null, Ended: null })
            {
                return (false, true, (string?)null);
            }

            var notTold = await SaveAsync(
                householdId, section with { Session = null, Ended = null, EndedModels = null }, announce: true, CancellationToken.None);
            var confirmed = section is not { Session: { } session, Account: { } account }
                            || await RevokedAsync(account.ClientId, session.RefreshToken);
            return (true, confirmed, notTold);
        }, ct);

    // Whether OpenRouter may answer for OpenAI's models. Was: whether there is a plan to say it of.
    public Task<(bool Was, string? NotTold)> AllowOpenRouterAsync(string householdId, bool allows, CancellationToken ct) =>
        ChangingAsync(async () => await ReadAsync(householdId, ct) is var section and not { Session: null, Ended: null }
            ? (true, await SaveAsync(householdId, section with { AllowsOpenRouter = allows }, announce: true, ct))
            : (false, (string?)null), ct);

    private async Task<string?> ConnectAsync(Attempt attempt, string clientId, string code)
    {
        ChatGptTokens tokens;
        try
        {
            tokens = await openAi.ExchangeAsync(clientId, code, attempt.Verifier, CancellationToken.None);
        }
        catch (ChatGptRefusedException ex)
        {
            throw new ChatGptSignInException($"ChatGPT did not finish the sign-in ({ex.Code}): continue with ChatGPT again.");
        }

        try
        {
            if (tokens.RefreshToken is not { Length: > 0 } refreshToken
                || tokens.Scope?.Split(' ').Contains(ChatGptClient.PlanScope) != true)
            {
                throw new ChatGptSignInException(
                    "You signed in, but did not allow the use of the ChatGPT plan, which is all this is for: continue again and allow it.");
            }

            var who = await openAi.IdentityAsync(tokens.IdToken, clientId, attempt.Nonce, CancellationToken.None)
                      ?? throw new ChatGptSignInException("ChatGPT's answer does not say who signed in: continue with ChatGPT again.");
            if (attempt.Account is { } before && before.Subject != who.Subject)
            {
                throw new ChatGptSignInException(
                    "That is another ChatGPT account than before: continue with the same one, or choose to use another account.");
            }

            var models = await ModelsOfNewAsync(tokens.AccessToken);
            var section = await ReadAsync(attempt.HouseholdId, CancellationToken.None);
            var now = clock.Time.GetUtcNow();
            var notTold = await SaveAsync(attempt.HouseholdId, section with
            {
                Account = new ChatGptAccount(clientId, who.Subject, who.Email),
                Session = new ChatGptSession(
                    Tokens.NewId(), now, tokens.AccessToken, now.AddSeconds(tokens.ExpiresIn), refreshToken, models),
                Ended = null,
                EndedModels = null
            }, announce: true, CancellationToken.None);
            if (section is { Session: { } replaced, Account: { } earlier })
            {
                await RevokedAsync(earlier.ClientId, replaced.RefreshToken);
            }

            return notTold;
        }
        catch when (tokens.RefreshToken is { Length: > 0 })
        {
            await RevokedAsync(clientId, tokens.RefreshToken);
            throw;
        }
    }

    private async Task<IReadOnlyList<ChatGptPlanModel>> ModelsOfNewAsync(string accessToken)
    {
        try
        {
            return await openAi.ModelsAsync(accessToken, CancellationToken.None) is { Count: > 0 } models
                ? models
                : throw new ChatGptSignInException("This ChatGPT account's plan offers no models to use here.");
        }
        catch (ChatGptRefusedException ex)
        {
            throw new ChatGptSignInException($"This ChatGPT account's plan cannot be used here ({ex.Code}).");
        }
    }

    // The sign-in refreshed, or null where OpenAI ended it. What replaces a spent refresh token is
    // stored before anything else is asked with it, and not on the asker's cancellation: lost, the
    // household is signed out. Nobody is told of a token, only of what they were answered changing.
    private async Task<ChatGptSession?> RefreshAsync(
        string householdId, ChatGptPlanSection section, ChatGptAccount account, ChatGptSession session)
    {
        ChatGptTokens tokens;
        try
        {
            tokens = await openAi.RefreshAsync(account.ClientId, session.RefreshToken, CancellationToken.None);
        }
        catch (ChatGptRefusedException ex) when (ex.Ends)
        {
            logger.LogWarning("The ChatGPT sign-in of household {Household} is over ({Code})", householdId, ex.Code);
            await SaveAsync(
                householdId, section with { Session = null, Ended = SignInAgain, EndedModels = session.Models }, announce: true,
                CancellationToken.None);
            return null;
        }

        var refreshed = session with
        {
            AccessToken = tokens.AccessToken,
            AccessExpiresAt = clock.Time.GetUtcNow().AddSeconds(tokens.ExpiresIn),
            RefreshToken = tokens.RefreshToken is { Length: > 0 } next ? next : session.RefreshToken
        };
        await SaveAsync(householdId, section with { Session = refreshed }, announce: false, CancellationToken.None);

        try
        {
            var models = await openAi.ModelsAsync(refreshed.AccessToken, CancellationToken.None);
            if (models.Count > 0 && !models.SequenceEqual(refreshed.Models))
            {
                refreshed = refreshed with { Models = models };
                await SaveAsync(householdId, section with { Session = refreshed }, announce: true, CancellationToken.None);
            }
        }
        catch (Exception ex) when (Unreachable(ex) || ex is ChatGptRefusedException)
        {
            logger.LogWarning("The ChatGPT plan's models could not be read, so those known stand: {Reason}", ex.Message);
        }

        return refreshed;
    }

    private async Task<bool> RevokedAsync(string clientId, string refreshToken)
    {
        try
        {
            await openAi.RevokeAsync(clientId, refreshToken, CancellationToken.None);
            return true;
        }
        catch (Exception ex) when (Unreachable(ex) || ex is ChatGptRefusedException)
        {
            logger.LogWarning("OpenAI did not confirm the end of a ChatGPT sign-in: {Reason}", ex.Message);
            return false;
        }
    }

    // OpenAI could not be reached or could not answer. Its own timeout arrives as a cancellation, and
    // nothing here asks with a caller's.
    public static bool Unreachable(Exception ex) => ex is HttpRequestException or SocketException or TaskCanceledException;

    private async Task<ChatGptPlanSection> ReadAsync(string householdId, CancellationToken ct) =>
        await store.ReadAsync(householdId, ChatGptPlanSection.Schema, ct) ?? new ChatGptPlanSection();

    private async Task<string?> SaveAsync(string householdId, ChatGptPlanSection section, bool announce, CancellationToken ct) =>
        await store.SaveAsync(householdId, ChatGptPlanSection.Schema, ChatGptPlanSection.Schema.Write(section), ct, announce) is
            SectionSave.Saved saved
            ? saved.NotTold
            : throw new InvalidOperationException($"household {householdId}'s ChatGPT sign-in was not saved");

    private async Task<T> ChangingAsync<T>(Func<Task<T>> change, CancellationToken ct)
    {
        await _changing.WaitAsync(ct);
        try
        {
            return await change();
        }
        finally
        {
            _changing.Release();
        }
    }

    private static string Secret() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    private sealed record Attempt(
        string HouseholdId, string State, string Nonce, string Verifier, ChatGptAccount? Account, DateTimeOffset Until);
}