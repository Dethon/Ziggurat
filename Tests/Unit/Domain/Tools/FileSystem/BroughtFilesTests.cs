using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.Tools;
using Domain.Tools.FileSystem;
using Domain.Tools.Web;
using Domain.Tools.Web.Vfs;
using Infrastructure.Agents;
using Microsoft.Extensions.AI;
using Shouldly;
using Tests.Unit.Domain.Tools.FileSystem.Bridge;

namespace Tests.Unit.Domain.Tools.FileSystem;

// A page could be given only what somebody had first copied to the browser's own mount, two calls for every
// upload. A tool that says where its call names files is now sent any mount's: the copy is made for it.
public class BroughtFilesTests
{
    private readonly MemoryDisk _vault = new("vault", new Dictionary<string, string>
    {
        ["me/cv.pdf"] = "the cv",
        ["old/cv.pdf"] = "an older cv"
    });

    private readonly MemoryDisk _web = new("web", new Dictionary<string, string> { ["report.pdf"] = "downloaded" });
    private readonly VirtualFileSystemRegistry _registry;
    private readonly UploadingTool _tool;

    public BroughtFilesTests()
    {
        _registry = BridgeFixtures.Registry((_vault, "/vault", null), (_web, WebFileAreas.MountPoint, null));
        _tool = new UploadingTool(_web);
    }

    [Fact]
    public async Task AFileOfAnotherMount_IsThereForTheCallUnderItsOwnName_AndGoneAfterIt()
    {
        var arguments = Arguments(("ref", "e-1"), ("action", "upload"), ("value", "/vault/me/cv.pdf"));

        var answer = await CallAsync(arguments);

        answer.ShouldBe("done");
        var given = _tool.Given.ShouldHaveSingleItem();
        given.Path.ShouldStartWith("/web/");
        given.Path.ShouldEndWith("/cv.pdf");
        given.Content.ShouldBe("the cv");
        _tool.Sent.ShouldNotBeNull()["ref"].ShouldBe("e-1");
        _web.Files.Keys.ShouldBe(["report.pdf"]);

        // What the history and the approval show is what the model wrote.
        arguments["value"].ShouldBe("/vault/me/cv.pdf");
    }

    [Fact]
    public async Task SeveralFiles_AreEachBrought_AndOneAlreadyThereIsLeftWhereItIs()
    {
        await CallAsync(Arguments(("action", "Upload"), ("value", "/vault/me/cv.pdf\n/web/report.pdf\n/vault/old/cv.pdf")));

        _tool.Given.Select(file => (Path.GetFileName(file.Path), file.Content)).ShouldBe(
            [("cv.pdf", "the cv"), ("report.pdf", "downloaded"), ("cv.pdf", "an older cv")]);
        _tool.Given[1].Path.ShouldBe("/web/report.pdf");
        _web.Files.Keys.ShouldBe(["report.pdf"]);
    }

    // The steps reach the wrapper as the wire's JSON; only the one that uploads names a file.
    [Fact]
    public async Task AStepsFile_IsBrought_AndEveryOtherStepIsSentAsWritten()
    {
        var steps = JsonSerializer.SerializeToElement(new object[]
        {
            new { @ref = "e-1", action = "fill", value = "/vault/me/cv.pdf" },
            new { @ref = "e-2", action = "upload", value = "/vault/me/cv.pdf" },
            new { @ref = "e-3" }
        });

        await CallAsync(Arguments(("steps", steps)));

        var sent = JsonNode.Parse(_tool.Sent.ShouldNotBeNull()["steps"].ShouldBeOfType<JsonElement>().GetRawText())!.AsArray();
        sent[0]!["value"]!.GetValue<string>().ShouldBe("/vault/me/cv.pdf");
        sent[1]!["value"]!.GetValue<string>().ShouldStartWith("/web/");
        sent[1]!["ref"]!.GetValue<string>().ShouldBe("e-2");
        sent[2]!.AsObject().Select(field => field.Key).ShouldBe(["ref"]);
        _tool.Given.ShouldHaveSingleItem().Content.ShouldBe("the cv");
    }

    [Theory]
    [InlineData("fill", "/vault/me/cv.pdf")]
    [InlineData("upload", "/web/report.pdf")]
    [InlineData("upload", "report.pdf")]
    [InlineData("upload", "/nowhere/cv.pdf")]
    public async Task WhatNamesNoFileOfAnotherMount_IsSentAsWritten(string action, string value)
    {
        await CallAsync(Arguments(("action", action), ("value", value)));

        _tool.Sent.ShouldNotBeNull()["value"].ShouldBe(value);
        _web.Writes.ShouldBeEmpty();
    }

    // Naming a file in a call is the copy tool's work, so it is no way round the question that tool asks.
    [Theory]
    [InlineData(false, true, "would ask the person")]
    [InlineData(true, false, "is not one of this agent's tools")]
    public async Task WhereTheCopyToolWouldNotRunUnasked_NothingIsCopiedAndTheCallIsNotMade(
        bool whitelisted, bool offered, string why)
    {
        var arguments = whitelisted ? BridgeFixtures.Whitelisted : BridgeFixtures.Allowing("domain__filesystem__file_read");
        (arguments["action"], arguments["value"]) = ("upload", "/vault/me/cv.pdf");

        var refused = Refusal(await BroughtFiles.Carried(_tool, _registry, _ => offered).InvokeAsync(arguments));

        refused["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.PermissionDenied);
        refused["message"]!.GetValue<string>().ShouldContain(why);
        _tool.Sent.ShouldBeNull();
        _web.Writes.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("/vault/me/cover.pdf", ToolError.Codes.NotFound)]
    [InlineData("/vault/me", ToolError.Codes.InvalidArgument)]
    public async Task WhatIsNoFile_IsSaid_AndTheCallIsNotMade(string path, string code)
    {
        var refused = Refusal(await InvokeAsync(Arguments(("action", "upload"), ("value", $"/vault/me/cv.pdf\n{path}"))));

        refused["errorCode"]!.GetValue<string>().ShouldBe(code);
        refused["message"]!.GetValue<string>().ShouldContain(path);
        _tool.Sent.ShouldBeNull();
        _web.Files.Keys.ShouldBe(["report.pdf"]);
    }

    // A machine that is known and asleep is said to be, never passed on to be called no file.
    [Fact]
    public async Task AFileOfAMachineThatIsAway_IsAnsweredAsAway()
    {
        _registry.DeclareAbsence("outpost:laptop", CapabilityState.Unavailable, "it did not answer");

        var refused = Refusal(await InvokeAsync(Arguments(("action", "upload"), ("value", "outpost:laptop/cv.pdf"))));

        refused["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.TransientDependency);
        _tool.Sent.ShouldBeNull();
    }

    [Fact]
    public async Task InACallThatWritesNowhere_NothingIsCopied()
    {
        var arguments = Arguments(("action", "upload"), ("value", "/vault/me/cv.pdf"));
        arguments.Context![MockedWrites.Key] = new MockedWrites();

        Refusal(await InvokeAsync(arguments))["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.UnsupportedOperation);

        _tool.Sent.ShouldBeNull();
        _web.Writes.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACallThatThrows_LeavesNoCopyBehind()
    {
        _tool.Throws = true;

        await Should.ThrowAsync<InvalidOperationException>(
            () => InvokeAsync(Arguments(("action", "upload"), ("value", "/vault/me/cv.pdf"))).AsTask());

        _web.Files.Keys.ShouldBe(["report.pdf"]);
    }

    // A copy and the upload of it written in one message ran at once: the browser's claim and the copy's named
    // nothing in common.
    [Fact]
    public void AnUpload_WaitsForAWriteOfTheFileItNames_AndNoOtherActionDoes()
    {
        var tool = BroughtFiles.Carried(_tool, _registry, _ => true);
        var touched = new FileSystemFootprint(_registry);
        CallFootprint writing(string path) => touched.Changing(new Dictionary<string, object?> { ["path"] = path }, "path");
        CallFootprint acting(string action, string value) =>
            FootprintDeclaration.Of(tool, new Dictionary<string, object?> { ["action"] = action, ["value"] = value });

        acting("upload", "/web/cv.pdf").ConflictsWith(writing("/web/cv.pdf")).ShouldBeTrue();
        acting("upload", "/vault/me/cv.pdf").ConflictsWith(writing("/vault/me/cv.pdf")).ShouldBeTrue();
        acting("upload", "/vault/me/cv.pdf").ConflictsWith(writing("/vault/notes.md")).ShouldBeFalse();
        acting("fill", "/vault/me/cv.pdf").ConflictsWith(writing("/vault/me/cv.pdf")).ShouldBeFalse();
        acting("fill", "x").ConflictsWith(acting("fill", "y")).ShouldBeTrue();
    }

    [Fact]
    public void ATool_IsOfferedAsItIs_WhereItDeclaresNoFiles_OrItsMountIsNotThere()
    {
        var plain = AIFunctionFactory.Create(() => "x", name: "plain");

        BroughtFiles.Carried(plain, _registry, _ => true).ShouldBeSameAs(plain);
        BroughtFiles.Carried(_tool, BridgeFixtures.Registry((_vault, "/vault", null)), _ => true).ShouldBeSameAs(_tool);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"mount":"/web"}""")]
    [InlineData("""{"mount":"/web","argument":"value","when":"upload"}""")]
    [InlineData("\"/web\"")]
    public void AShapeThatCannotBeRead_DeclaresNothing(string declared) =>
        FileArguments.Parse(JsonNode.Parse(declared)).ShouldBeNull();

    private ValueTask<object?> InvokeAsync(AIFunctionArguments arguments) =>
        BroughtFiles.Carried(_tool, _registry, _ => true).InvokeAsync(arguments);

    private async Task<string?> CallAsync(AIFunctionArguments arguments) => (await InvokeAsync(arguments))?.ToString();

    private static JsonObject Refusal(object? answer) =>
        JsonNode.Parse(answer.ShouldBeOfType<JsonElement>().GetRawText())!.AsObject();

    private static AIFunctionArguments Arguments(params (string Name, object? Value)[] values)
    {
        var arguments = BridgeFixtures.Whitelisted;
        values.ToList().ForEach(value => arguments[value.Name] = value.Value);
        return arguments;
    }

    // web_action as the server declares it, with a browser that notes what it was given while it had it.
    private sealed class UploadingTool(MemoryDisk web) : AIFunction
    {
        private static readonly FileArguments _files = FileArguments.Parse(JsonNode.Parse(WebActionTool.UploadedFiles)).ShouldNotBeNull();

        private static readonly FootprintDeclaration _browser =
            FootprintTemplate.Parse(JsonNode.Parse(BrowserFootprint.Session)).ShouldNotBeNull();

        public override string Name => "mcp__websearch__web_action";

        public bool Throws { get; set; }

        public IReadOnlyDictionary<string, object?>? Sent { get; private set; }

        public IReadOnlyList<(string Path, string? Content)> Given { get; private set; } = [];

        public override object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(FileArguments) ? _files
            : serviceType == typeof(FootprintDeclaration) ? _browser
            : base.GetService(serviceType, serviceKey);

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            if (Throws)
            {
                throw new InvalidOperationException("The browser went away.");
            }

            Sent = arguments.ToDictionary(argument => argument.Key, argument => argument.Value);
            Given = [.. _files.Named(Sent).Select(path => (path, web.Files.TryGetValue(path["/web/".Length..], out var held) ? held : null))];
            return ValueTask.FromResult<object?>("done");
        }
    }
}