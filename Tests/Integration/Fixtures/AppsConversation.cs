using System.Text.Json.Nodes;
using Domain.DTOs.Channel;

namespace Tests.Integration.Fixtures;

// One conversation of a person's at the apps mount, as its turns call it: what tells it from another of theirs is the
// conversation its calls name. sideOf: the main chat it works in the workspace of.
public sealed class AppsConversation(AppsServer server, Account person, string id, string? sideOf = null)
{
    public ConversationContext Turn { get; } = AppsServer.TurnOf(person) with
    {
        ConversationId = id,
        WorkspaceOf = sideOf is null ? null : new ConversationRef("jonas", sideOf)
    };

    public Task<JsonNode> WriteAsync(string path, string content) =>
        CallAsync("fs_create", new()
        {
            ["path"] = path, ["content"] = content, ["overwrite"] = true, ["createDirectories"] = true
        });

    public Task<JsonNode> EditAsync(string path, string from, string to) =>
        CallAsync("fs_edit", new()
        {
            ["path"] = path, ["edits"] = new[] { new { oldString = from, newString = to } }
        });

    public Task<JsonNode> RemoveAsync(string path) => CallAsync("fs_delete", new() { ["path"] = path });

    public Task<JsonNode> MoveAsync(string source, string destination) =>
        CallAsync("fs_move", new() { ["sourcePath"] = source, ["destinationPath"] = destination });

    public Task<JsonNode> CopyAsync(string source, string destination) =>
        CallAsync("fs_copy", new()
        {
            ["sourcePath"] = source, ["destinationPath"] = destination, ["overwrite"] = true, ["createDirectories"] = true
        });

    public Task<JsonNode> CallAsync(string tool, Dictionary<string, object?> arguments) => server.CallAsync(tool, arguments, Turn);

    public Task<JsonNode> ExecAsync(string app, string command) =>
        CallAsync("fs_exec", new() { ["path"] = $"/{app}", ["command"] = command });

    // The action's own output, which must have ended well.
    public async Task<string> RunAsync(string app, string command)
    {
        var ran = await ExecAsync(app, command);
        return ran["exitCode"]?.GetValue<int>() == 0
            ? ran["stdout"]!.GetValue<string>()
            : throw new InvalidOperationException(ran.ToJsonString());
    }

    // What the action refused with.
    public async Task<string> RefusedAsync(string app, string command)
    {
        var ran = await ExecAsync(app, command);
        return ran["exitCode"]?.GetValue<int>() is > 0
            ? ran["stderr"]!.GetValue<string>()
            : throw new InvalidOperationException(ran.ToJsonString());
    }

    // A file's text, or null where this conversation sees none.
    public async Task<string?> ReadAsync(string path)
    {
        var read = await CallAsync("fs_blob_read", new() { ["path"] = path, ["offset"] = 0, ["length"] = 256 * 1024 });
        return read["contentBase64"] is { } content
            ? System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(content.GetValue<string>()))
            : read["errorCode"]?.GetValue<string>() == global::Domain.Tools.ToolError.Codes.NotFound ? null
            : throw new InvalidOperationException(read.ToJsonString());
    }
}