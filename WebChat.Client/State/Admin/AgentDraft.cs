using Domain.DTOs.Admin;

namespace WebChat.Client.State.Admin;

// What an owner may change of an agent, as the agents page's fields hold it.
public sealed record AgentDraft
{
    public string Name { get; set; } = "";
    public string Instructions { get; set; } = "";

    public static AgentDraft Of(AdminAgent agent) => new() { Name = agent.Name, Instructions = agent.CustomInstructions ?? "" };

    public AgentEdit ToEdit(AdminAgent? loaded) =>
        new(Name.Trim(), string.IsNullOrWhiteSpace(Instructions) ? null : Instructions.Trim())
        {
            // What the page showed, so another owner's change to the other field since then stands.
            Loaded = loaded is null ? null : new AgentEdit(loaded.Name, loaded.CustomInstructions)
        };
}