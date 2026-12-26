using Domain.Agents;
using Domain.DTOs;

namespace Infrastructure.Agents.ChatClients;

// What a payer's calls are paid with on this host: a key for OpenRouter, their own or the deployment's where
// they name none (its .env may leave that empty), and their ChatGPT plan where the host borrows plans' tokens.
public sealed record PayerFunds(string Key, ChatGptPlanPayment? Plan)
{
    public ModelAccess Access => new(HasKey(Key), Plan?.Plan);

    public static PayerFunds Of(ModelPayer payer, string deploymentKey, ChatGptPlanSessions? plans)
    {
        var key = payer.Key?.Reveal() ?? deploymentKey;
        return new PayerFunds(key, ChatGptPlanPayment.Of(payer, plans, HasKey(key)));
    }

    // A secret, so a record that would print it prints nothing of it (ModelKey).
    public override string ToString() => nameof(PayerFunds);

    private static bool HasKey(string key) => !string.IsNullOrWhiteSpace(key);
}