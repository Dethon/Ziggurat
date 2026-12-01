using System.Text.Json;
using Domain.Contracts;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Infrastructure.Utils;

// One mount as its server publishes it, described once: the body of its filesystem:// resource and
// its entry in the extension are these same bytes, so the two cannot differ.
internal abstract class PublishedMount(FileSystemBackendBase backend, Type backendType)
{
    private readonly Lazy<string> _description = new(() => FileSystemServerResource.Describe(backend, backendType));

    public string Description => _description.Value;
}

internal sealed class PublishedMount<TBackend>(TBackend backend) : PublishedMount(backend, typeof(TBackend))
    where TBackend : FileSystemBackendBase;

// Declares the server's mounts in its capabilities, in the order they were registered, so an agent has
// them with the connection itself and asks for nothing. The resources stay, for an agent from before this.
//
// The SDK makes a server's options again for every stateless request. The value is parsed once and is
// immutable; the dictionary is each request's own, since whatever configures the options may add to it.
internal sealed class FileSystemMountsExtension(IEnumerable<PublishedMount> mounts) : IConfigureOptions<McpServerOptions>
{
    private readonly Lazy<JsonElement> _declared = new(() => Declare(mounts));

    public void Configure(McpServerOptions options)
    {
        options.Capabilities ??= new ServerCapabilities();
        options.Capabilities.Extensions = new Dictionary<string, object>(
            options.Capabilities.Extensions ?? new Dictionary<string, object>())
        {
            [FileSystemServerResource.Extension] = _declared.Value
        };
    }

    private static JsonElement Declare(IEnumerable<PublishedMount> mounts) =>
        JsonSerializer.SerializeToElement(new
        {
            mounts = mounts.Select(m => JsonSerializer.Deserialize<JsonElement>(m.Description)).ToList()
        });
}