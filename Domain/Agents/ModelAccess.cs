using Domain.DTOs;

namespace Domain.Agents;

// Which models a household can pay for: any with an OpenRouter key (its own, or the deployment's for
// the home), OpenAI's that its ChatGPT plan serves, and its own box's, which cost nothing. The one rule
// the pickers and the agent both ask, so what is offered is what a turn may be switched to.
public sealed record ModelAccess(bool OpenRouter, ChatGptPlan? Plan)
{
    public bool Serves(string model) =>
        LemonadeModelId.IsLemonade(model) || OpenRouter || Plan?.Serves(model) == true;

    // The model an agent runs on: its own, or where nothing pays for that the first configured one the
    // household can pay for — the same on every host, since the list is the deployment's and is sent in
    // its order. Null where there is none. Never a box's, which a person picks and nothing falls back to.
    public string? InPlaceOf(string model, IEnumerable<string> configured) =>
        Serves(model) ? model : configured.FirstOrDefault(id => !LemonadeModelId.IsLemonade(id) && Serves(id));
}