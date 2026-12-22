using System.Text.Json;
using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Domain.Outposts;
using Microsoft.Extensions.AI;

namespace Domain.Tools.FileSystem;

// A server's tool that is named files (FileArguments), offered so that a file of any of the session's mounts will
// do: one that is not on the server's own mount is copied there for the length of the call, and the call sent with
// the copy's path. No tool reaches across mounts for it: this is the copy the model would have made, made as the
// copy tool makes it and only where that would run with nobody asked, so an agent that must ask before it copies
// is told to, and naming a file here is no way round the question.
public static class BroughtFiles
{
    // Bounds the tidying alone, which no caller waits on for longer: what is left the mount's own sweep takes.
    private static readonly TimeSpan _removalLimit = TimeSpan.FromSeconds(10);

    // As it is where the tool declares no files, or the session has not mounted where they would go.
    public static AIFunction Carried(AIFunction tool, IVirtualFileSystemRegistry registry, Func<string, bool> offered) =>
        tool.GetService<FileArguments>() is { } declared
        && registry.GetMounts().Any(mount => SameMount(mount.MountPoint, declared.Mount))
            ? new BringingFunction(tool, declared, registry, offered)
            : tool;

    private static bool SameMount(string one, string other) =>
        string.Equals(one.TrimEnd('/'), other.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    private sealed class BringingFunction(
        AIFunction inner, FileArguments declared, IVirtualFileSystemRegistry registry, Func<string, bool> offered)
        : DelegatingAIFunction(inner)
    {
        // The files it names are read when it runs, on the server's own mount too: a copy or an edit of one
        // written before it in the same message is waited for.
        public override object? GetService(Type serviceType, object? serviceKey = null)
        {
            var answered = base.GetService(serviceType, serviceKey);
            return serviceKey is null && answered is FootprintDeclaration declaration
                ? new FootprintDeclaration(call =>
                {
                    var touched = new FileSystemFootprint(registry);
                    return declaration.For(call)
                        .And(CallFootprint.Reading([.. declared.Named(call).Select(touched.At)]));
                })
                : answered;
        }

        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            var elsewhere = new List<(string Path, FileSystemResolution Source)>();
            foreach (var path in declared.Named(arguments))
            {
                if (registry.Resolve(path, arguments).TryGetValue(out var source, out var unresolved))
                {
                    if (!SameMount(source.MountPoint, declared.Mount))
                    {
                        elsewhere.Add((path, source));
                    }
                }
                else if (OutpostMountPoint.Addresses(path) || unresolved.ErrorCode != ToolError.Codes.NotFound)
                {
                    // A mount that is known and away is said here. Any other path is the server's to judge: it
                    // may take one from its own mount's root.
                    return Refused(unresolved);
                }
            }

            if (elsewhere.Count == 0)
            {
                return await base.InvokeCoreAsync(arguments, cancellationToken);
            }

            if (MockedWrites.Of(arguments) is not null)
            {
                return Refused(ToolError.Result(
                    ToolError.Codes.UnsupportedOperation,
                    $"Nothing is written in this check, so {elsewhere[0].Path} is not copied to {declared.Mount} for the call."));
            }

            if (ToolPermission.Of(arguments).Refusal(VfsCopyTool.Name, offered) is { } unasked)
            {
                return Refused(unasked);
            }

            // One directory a call, one inside it a file, so each keeps its own name: that is what it is
            // known by where it goes.
            var folder = $"{declared.Mount}/brought-{Guid.NewGuid():N}";
            try
            {
                var brought = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (path, source) in elsewhere)
                {
                    var copy = $"{folder}/{brought.Count + 1}/{path.TrimEnd('/').Split('/')[^1]}";
                    if (await CopyAsync(path, source, copy, arguments, cancellationToken) is { } failed)
                    {
                        return Refused(failed);
                    }

                    brought[path] = copy;
                }

                return await base.InvokeCoreAsync(
                    new AIFunctionArguments(declared.Respelled(arguments, path => brought.GetValueOrDefault(path, path))
                        .ToDictionary(argument => argument.Key, argument => argument.Value))
                    {
                        Context = arguments.Context,
                        Services = arguments.Services
                    },
                    cancellationToken);
            }
            finally
            {
                await RemoveAsync(folder, arguments);
            }
        }

        private async Task<ToolErrorResult?> CopyAsync(
            string path, FileSystemResolution source, string copy, AIFunctionArguments arguments, CancellationToken ct)
        {
            if (!registry.Resolve(copy, arguments).TryGetValue(out var destination, out var unmounted))
            {
                return unmounted;
            }

            if (!(await source.Backend.InfoAsync(source.RelativePath, ct)).TryGetValue(out var info, out var unread))
            {
                return unread;
            }

            if (!info.Exists)
            {
                return ToolError.Result(ToolError.Codes.NotFound, $"Path not found: {path}");
            }

            if (info.IsDirectory == true)
            {
                return ToolError.Result(
                    ToolError.Codes.InvalidArgument, $"{path} is a directory.", "Name the files in it, one a line, or an archive of it.");
            }

            return (await Transfer.RunAsync(new TransferRequest
            {
                Source = source,
                Destination = destination,
                SourcePath = path,
                DestinationPath = declared.Mount,
                Intent = TransferIntent.Copy
            }, ct)).TryGetValue(out _, out var failed)
                ? null
                : failed;
        }

        // Whatever became of the call, and never what it is told by: a copy left behind is swept with the rest.
        private async Task RemoveAsync(string folder, AIFunctionArguments arguments)
        {
            using var limit = new CancellationTokenSource(_removalLimit);
            try
            {
                if (registry.Resolve(folder, arguments).TryGetValue(out var brought, out _))
                {
                    await brought.Backend.DeleteAsync(brought.RelativePath, limit.Token);
                }
            }
            catch (Exception)
            {
                // Left for the sweep.
            }
        }

        // As the tool's own answers reach the tool loop, a JSON element, so a refusal is counted as one.
        private static object Refused(ToolErrorResult error) => JsonSerializer.SerializeToElement(error.ToNode());
    }
}