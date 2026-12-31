using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using Domain.Tools.FileSystem;
using Domain.Tools.FileSystem.Bridge;
using Infrastructure.Agents;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Tests.Unit.Domain.Tools.FileSystem.Bridge;

// A call its person is asked about each time is refused to whoever cannot ask them, a sandbox command and a built app's
// page, whatever the agent's whitelist lets through, and the refusal says which call of the agent's own to make.
public class VfsBridgeAskedEachTimeTests
{
    private readonly VfsBridge _bridge = new(new FakeTimeProvider(DateTimeOffset.UtcNow), new VfsBridgeSettings());

    private readonly MailMount _mail = new(new Dictionary<string, string>
    {
        ["rules/bank.json"] = "{}",
        ["drafts/lunch/draft.md"] = "hi",
        ["inbox/a.md"] = "a"
    });

    private VirtualFileSystemRegistry Registry(params (FileSystemBackendBase Backend, string MountPoint, ShellReach? Reach)[] others)
    {
        var registry = BridgeFixtures.Registry(others);
        registry.Mount(new FileSystemMount("mail", "/mail", "m") { AskedEachTime = _mail.AskedEachTime }, _mail.Held());
        return registry;
    }

    private async Task<JsonNode> RunAsync(Func<VfsCall, CancellationToken, Task> script)
    {
        var sandbox = new ScriptedSandbox(_bridge, async (call, ct) =>
        {
            await script(call, ct);
            return BridgeFixtures.Ran("");
        });
        return await new VfsExecTool(Registry((sandbox, ScriptedSandbox.Mount, ShellReach.Contained)), _bridge)
            .RunAsync("/sandbox", "script", arguments: BridgeFixtures.Whitelisted);
    }

    private static void ShouldBeRefused(JsonNode result, string callable)
    {
        var change = result["vfsChanges"]!.AsArray().ShouldHaveSingleItem()!;
        change["status"]!.GetValue<string>().ShouldBe(VfsChange.Statuses.Refused);
        change["error"]!["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.PermissionDenied);
        change["error"]!["hint"]!.GetValue<string>().ShouldContain(callable);
    }

    [Fact]
    public async Task ACommandsWrite_IsRefused_AndToldWhichToolToCall()
    {
        var result = await RunAsync((call, ct) => call.WriteAsync("/mail/rules/new.json", "{}"u8.ToArray(), isNew: true, ct));

        ShouldBeRefused(result, FileSystemToolFeature.Callable(VfsTextCreateTool.Name));
        _mail.Writes.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("/mail/rules/bank.json")]
    [InlineData("/mail/rules")]
    public async Task ACommandsRemoval_IsRefused(string path)
    {
        ShouldBeRefused(await RunAsync((call, ct) => call.DeleteAsync(path, ct)), FileSystemToolFeature.Callable(VfsRemoveTool.Name));
        _mail.Writes.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("/mail/rules/bank.json", "/mail/inbox/bank.json", false)]
    [InlineData("/mail/inbox/a.md", "/mail/rules/a.json", false)]
    [InlineData("/mail/inbox/a.md", "/mail/rules/bank.json", true)]
    public async Task ACommandsMove_IsRefused_ByEitherEnd(string from, string to, bool overwrite)
    {
        ShouldBeRefused(
            await RunAsync((call, ct) => call.RenameAsync(from, to, overwrite, ct)), FileSystemToolFeature.Callable(VfsMoveTool.Name));
        _mail.Writes.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACommandsRunOfAnAction_IsRefused_AndToldTheCallThatRunsIt()
    {
        var result = await RunAsync((call, ct) => call.ActionAsync("/mail/drafts/lunch/send", [], ct));

        ShouldBeRefused(result, FileSystemToolFeature.Callable(VfsExecTool.Name));
        var hint = result["vfsChanges"]![0]!["error"]!["hint"]!.GetValue<string>();
        hint.ShouldContain("/mail/drafts/lunch");
        hint.ShouldContain("./send");
        _mail.Ran.ShouldBeEmpty();
    }

    [Fact]
    public async Task WhatTheMountDoesNotSay_RunsAsBefore()
    {
        var result = await RunAsync(async (call, ct) =>
        {
            (await call.ReadAsync("/mail/rules/bank.json", ct)).ShouldBeOfType<BridgeAnswer<byte[]>.Ok>();
            await call.WriteAsync("/mail/inbox/b.md", "b"u8.ToArray(), isNew: true, ct);
            await call.ActionAsync("/mail/drafts/lunch/preview", [], ct);
        });

        result["vfsChanges"]!.AsArray().Select(c => c!["status"]!.GetValue<string>())
            .ShouldBe([VfsChange.Statuses.Applied, VfsChange.Statuses.Applied]);
        _mail.Ran.ShouldBe([("drafts/lunch", "./preview")]);
    }

    // A page's own write and run go through the same call.
    [Theory]
    [InlineData(AppCalls.Operations.Remove, """{"path":"/mail/rules/bank.json"}""")]
    [InlineData(AppCalls.Operations.Create, """{"filePath":"/mail/rules/new.json","content":"{}"}""")]
    [InlineData(AppCalls.Operations.Run, """{"path":"/mail/drafts/lunch/send"}""")]
    public async Task ABuiltAppsPage_IsRefusedToo(string operation, string arguments)
    {
        var registry = Registry();
        var call = new VfsCall("", registry, BridgeFixtures.Everything, null, registry.GetMounts(), null, 1024);

        var answer = await new AppWrite(call, ["/mail"], [])
            .RunAsync(operation, JsonNode.Parse(arguments)!.AsObject(), CancellationToken.None);

        var refusal = answer.ShouldBeOfType<AppCallAnswer.Json>().Node;
        refusal["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.PermissionDenied);
        refusal["message"]!.GetValue<string>().ShouldContain("asked each time");
        (_mail.Writes.Count, _mail.Ran.Count).ShouldBe((0, 0));
    }

    private sealed class MailMount(IDictionary<string, string> files) : MemoryDisk("mail", files)
    {
        public List<(string Path, string Command)> Ran { get; } = [];

        public override AskedEachTimePaths AskedEachTime => new(["rules/**"], ["drafts/*/send"]);

        public override Task<FsResult<FsExecResult>> ExecAsync(string path, string command, int? timeoutSeconds, CancellationToken ct)
        {
            Ran.Add((path, command));
            return Task.FromResult<FsResult<FsExecResult>>(new FsResult<FsExecResult>.Ok(BridgeFixtures.Ran(path)));
        }
    }
}