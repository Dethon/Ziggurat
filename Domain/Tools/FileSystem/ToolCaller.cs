using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Microsoft.Extensions.AI;

namespace Domain.Tools.FileSystem;

// Who a file tool's call acts for, as data the call itself carries: the approval client puts the
// turn's conversation on every call's own arguments (ToolApprovalChatClient), and a tool resolves its
// paths to the backends as that caller sees them. A server behind a mount is told who is calling
// from there, and a write that raises later turns — a schedule, a watch — is delegated for that
// caller alone. A call with nothing on its arguments acts for nobody. A call carrying a WriteMock sees every
// mount through it, bound first so the mock reads as the caller: the one place a file tool's writes are made
// nowhere, so no tool knows whether its call is mocked.
public static class ToolCaller
{
    public static ConversationContext? Of(AIFunctionArguments? arguments) =>
        arguments?.Context?.TryGetValue(ConversationContext.ContextKey, out var caller) == true
            ? caller as ConversationContext
            : null;

    public static FsResult<FileSystemResolution> Resolve(
        this IVirtualFileSystemRegistry registry, string virtualPath, AIFunctionArguments? arguments) =>
        registry.Resolve(virtualPath).Map(resolution => As(resolution, arguments));

    // Both ends of a transfer as the caller sees them, through one view where they share a backend:
    // Transfer tells a move within one mount from a move across two by the backend's identity.
    public static (FileSystemResolution Source, FileSystemResolution Destination) As(
        FileSystemResolution source, FileSystemResolution destination, AIFunctionArguments? arguments)
    {
        var from = As(source, arguments);
        return (from, ReferenceEquals(source.Backend, destination.Backend)
            ? destination with { Backend = from.Backend }
            : As(destination, arguments));
    }

    private static FileSystemResolution As(FileSystemResolution resolution, AIFunctionArguments? arguments)
    {
        var bound = resolution.As(Of(arguments), AskedEachTime.AgreedIn(arguments));
        return WriteMock.Of(arguments)?.Over(bound) ?? bound;
    }
}