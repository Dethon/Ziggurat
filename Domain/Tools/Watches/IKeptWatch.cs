namespace Domain.Tools.Watches;

// A watch as its keeper holds it, its file as the caller asking reads it.
public interface IKeptWatch<out TSpec> where TSpec : WatchSpec
{
    string Id { get; }

    // The agent that created it, which runs its prompts whoever writes it later.
    string AgentId { get; }

    TSpec Spec { get; }
}