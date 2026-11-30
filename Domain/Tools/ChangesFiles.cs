using Microsoft.Extensions.AI;

namespace Domain.Tools;

// Says a tool may change something through a mount: write a file, or run an action or a command. It
// travels on the function, as StartsLaterTurns does, so the approval client asks the very call it is
// deciding. Derived from the one list of operations (FileSystemOperation.Changes) by whoever offers the
// tool: the file tools (FileSystemToolFeature), and a server's own fs_* tools (QualifiedMcpTool), which an
// agent without the file tools is offered and which reach the mount round them. Refused to a turn that
// changes nothing (ConversationContext.ChangesNothing).
public sealed class ChangesFiles
{
    public static readonly ChangesFiles Declared = new();

    private ChangesFiles()
    {
    }

    public static bool Of(AIFunction tool) => tool.GetService<ChangesFiles>() is not null;

    // The tool as the session offers it. Everything the model sees is the inner function's.
    public static AIFunction Carried(AIFunction tool) => new CarryingFunction(tool);

    private sealed class CarryingFunction(AIFunction inner) : DelegatingAIFunction(inner)
    {
        public override object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType == typeof(ChangesFiles)
                ? Declared
                : base.GetService(serviceType, serviceKey);
    }
}