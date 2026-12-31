using System.Collections;
using System.Text.Json;
using Domain.Contracts;
using Domain.Tools.FileSystem;
using Microsoft.Extensions.AI;

namespace Domain.Tools;

// Whether a call names a path of a mount whose content is its person's alone (FileSystemMount.IsPersonal). What such a
// call failed of is measured by its code and never by its words: they name a file, or quote the statement asked, and
// whoever reads the deployment's metrics is not whose it is.
public sealed class PersonalCalls(IVirtualFileSystemRegistry registry)
{
    public static bool Of(AIFunction tool, IReadOnlyDictionary<string, object?> arguments) =>
        tool.GetService<PersonalCalls>() is { } declaration && arguments.Values.Any(declaration.Names);

    public static AIFunction Carried(AIFunction tool, IVirtualFileSystemRegistry registry) =>
        new DeclaringFunction<PersonalCalls>(tool, new PersonalCalls(registry));

    // At any depth: a server's tool that takes files names several.
    private bool Names(object? argument) => argument switch
    {
        string text => IsPersonal(text),
        JsonElement { ValueKind: JsonValueKind.String } element => IsPersonal(element.GetString()!),
        JsonElement { ValueKind: JsonValueKind.Array } array => array.EnumerateArray().Any(item => Names(item)),
        JsonElement { ValueKind: JsonValueKind.Object } structure => structure.EnumerateObject().Any(property => Names(property.Value)),
        IEnumerable items => items.Cast<object?>().Any(Names),
        _ => false
    };

    private bool IsPersonal(string text) =>
        text.StartsWith('/')
        && registry.Resolve(text).TryGetValue(out var at, out _)
        && ExecReach.MountAt(registry.GetMounts(), at.MountPoint) is { IsPersonal: true };
}