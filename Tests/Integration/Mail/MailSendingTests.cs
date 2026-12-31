using System.Net;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Mail;
using Domain.Tools.FileSystem;
using Domain.Tools.FileSystem.Bridge;
using Infrastructure.Agents;
using Infrastructure.Agents.ChatClients;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit.Domain.Tools.FileSystem.Bridge;
using Tests.Unit.Infrastructure.Helpers;
using static Tests.Unit.Infrastructure.Helpers.ToolApprovalResponseFactory;

namespace Tests.Integration.Mail;

// ./send as a turn runs it: the exec tool over the mount as a session holds it, with the client that asks its person before.
public class MailSendingTests
{
    private const string Jueves = "/outlook/drafts/El jueves";
    private const string Hello = "---\nto: Ana García <ana@example.com>\ncc: luis@example.com\nsubject: El jueves\n---\n\nHola **Ana**:\n\nEl jueves.\n";

    private static readonly DateTimeOffset _noon = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    // `meanwhile`: what happens between the question and its answer.
    private sealed class Person(ToolApprovalResult answer, Func<Task>? meanwhile = null) : IToolApprovalHandler
    {
        public List<ToolApprovalRequest> Asked { get; } = [];

        public CallPreview Shown => Asked[^1].Shows.ShouldNotBeNull();

        public string? Fact(string name) => Shown.Facts.SingleOrDefault(fact => fact.Name == name)?.Value;

        public async Task<ToolApprovalResult> RequestApprovalAsync(ApprovalAsk ask, CancellationToken cancellationToken)
        {
            Asked.AddRange(ask.Requests);
            if (meanwhile is not null)
            {
                await meanwhile();
            }

            return answer;
        }

        public Task<bool> AreApprovalsWaivedAsync(
            string conversationId, global::Domain.DTOs.Channel.ConversationContext? turn, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private static async Task<(MailServer Server, GraphMailbox Mailbox)> StartAsync(string draft = Hello)
    {
        var server = await MailServer.StartAsync();
        var mailbox = server.Links.Link(MailServer.Ana).Mailbox;
        mailbox.Receive("Cita", _noon, from: "Bruno <bruno@example.org>", to: "Ana <ana@outlook.example>, Eva <eva@example.com>",
            html: "<p>¿Te viene bien el jueves?</p>", files: [new GraphFile("plano.pdf", [1, 2, 3])]);
        await server.CopyAsync();
        await WriteAsync(server, draft);
        return (server, mailbox);
    }

    private static async Task WriteAsync(MailServer server, string draft) =>
        (await server.CallAsync("fs_create", new()
        {
            ["path"] = $"{Jueves}/draft.md", ["content"] = draft, ["overwrite"] = true, ["createDirectories"] = true
        }, MailServer.TurnOf(MailServer.Ana)))["errorCode"].ShouldBeNull();

    // Whitelisted and waived, as any other call would run unasked.
    private static async Task<JsonNode> SendAsync(MailServer server, Person person, string command = "./send", string path = $"/mail{Jueves}")
    {
        var model = new FakeChatClient();
        var exec = FileSystemToolFeature.Callable(VfsExecTool.Name);
        model.SetNextResponse(CreateToolCallResponse(exec, "call-1", new Dictionary<string, object?> { ["path"] = path, ["command"] = command }));
        var answer = await new ToolApprovalChatClient(model, person, "conversation-1", ["*"]).GetResponseAsync(
            [new ChatMessage(ChatRole.User, "send it")],
            new ChatOptions
            {
                Tools = [.. new FileSystemToolFeature(await server.MountsAsync()).GetTools(new FeatureConfig())],
                AdditionalProperties = new() { ["ConversationContext"] = MailServer.TurnOf(MailServer.Ana) }
            });
        var result = answer.Messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>().ShouldHaveSingleItem().Result!.ToString()!;
        return result.StartsWith('{') ? JsonNode.Parse(result)! : JsonValue.Create(result);
    }

    private static int Exit(JsonNode ran) => ran["exitCode"]!.GetValue<int>();

    private static string Error(JsonNode ran) => ran["stderr"]!.GetValue<string>();

    private static int Sends(MailServer server) => server.Graph.Asked.Count(address => address.EndsWith("/send", StringComparison.Ordinal));

    [Fact]
    public async Task SaidYesTo_ItGoesAsItWasShown_AndIsADraftNoMore()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var id = mailbox.Drafts.Single();
        await server.CallAsync("fs_copy", new()
        {
            ["sourcePath"] = $"{await server.DirectoryAsync("Cita")}/attachments/plano.pdf", ["destinationPath"] = $"{Jueves}/attachments/plano.pdf",
            ["overwrite"] = false, ["createDirectories"] = true
        }, MailServer.TurnOf(MailServer.Ana));
        (await server.GlobAsync(Jueves, "*"))["executables"]!.AsArray().Select(path => path!.GetValue<string>()).ShouldBe([$"{Jueves}/send"]);
        (await server.InfoAsync($"{Jueves}/send"))["executable"]!.GetValue<bool>().ShouldBeTrue();
        var person = new Person(ToolApprovalResult.Approved);

        var ran = await SendAsync(server, person);

        Exit(ran).ShouldBe(0, ran.ToJsonString());
        person.Asked.ShouldHaveSingleItem().Screen.ShouldBe([ExecScreenCodes.EachTime]);
        person.Shown.Does.ShouldBe("Send this message?");
        person.Shown.Facts.Select(fact => $"{fact.Name}: {fact.Value}").ShouldBe(
        [
            "From: ana@outlook.example", "To: ana@example.com (Ana García)", "Cc: luis@example.com", "Subject: El jueves", "Files: plano.pdf (1 KB)"
        ]);
        (person.Shown.Text, person.Shown.LeftOut).ShouldBe(("Hola **Ana**:\n\nEl jueves.", 0));
        mailbox.FolderOf(id).ShouldBe("f-sent");
        (await server.ListAsync("/outlook/drafts", "*")).ShouldBeEmpty();
        (await server.RowsAsync("select count(*) from messages where is_draft")).ShouldBe(["0"]);
        // Found by the key it had, where Outlook keeps what was sent.
        server.Clock.Advance(TimeSpan.FromMinutes(2));
        var key = JsonNode.Parse(ran["stdout"]!.GetValue<string>())!["message"]!.GetValue<string>();
        (await server.RowsAsync($"select role, subject from messages join folders using (mailbox, folder) where key = '{key}'")).ShouldBe(["sent | El jueves"]);
        server.Logs.Messages.ShouldAllBe(line => !line.Contains("jueves") && !line.Contains("example.com"));
    }

    // Whom Outlook says a reply goes to, which no call of the model's named, and that what was answered goes with it.
    [Fact]
    public async Task OfAnAnswer_WhomItGoesToIsShown_ThoughNobodyNamedThem()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var key = (await server.DirectoryAsync("Cita")).Split(' ')[^1];
        await server.RemoveAsync(Jueves);
        await WriteAsync(server, $"---\nreply_to_all: {key}\nbcc: jefa@example.net\n---\nMe viene bien.");
        var person = new Person(ToolApprovalResult.Approved);

        Exit(await SendAsync(server, person)).ShouldBe(0);

        person.Shown.Does.ShouldBe("Send this answer?");
        person.Fact("To").ShouldBe("bruno@example.org (Bruno), eva@example.com (Eva)");
        person.Fact("Bcc").ShouldBe("jefa@example.net");
        person.Fact("Answers").ShouldBe("bruno@example.org (Bruno), 2026-12-31 13:00");
        person.Fact("Quotes").ShouldNotBeNull();
        person.Shown.Text.ShouldBe("Me viene bien.");
    }

    // Named as somebody they know, it goes where its address says, and nothing of a name passes for one.
    [Fact]
    public async Task AnAddress_IsShownBeforeWhatItIsCalled()
    {
        var (server, _) = await StartAsync("---\nto: \"ana@example.com\u202e\" <mallory@example.org>\nsubject: x\n---\nx");
        await using var __ = server;
        var person = new Person(ToolApprovalResult.Rejected);

        await SendAsync(server, person);

        person.Fact("To").ShouldBe("mallory@example.org (ana@example.com)");
    }

    [Fact]
    public async Task SaidNoTo_NothingIsSent_AndTheDraftIsWhereItWas()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;

        await SendAsync(server, new Person(ToolApprovalResult.Rejected));

        Sends(server).ShouldBe(0);
        mailbox.Drafts.Count.ShouldBe(1);
        (await server.TextAsync($"{Jueves}/draft.md")).ShouldBe(Hello);
    }

    public static TheoryData<string, Func<MailServer, GraphMailbox, Task>> Changes => new()
    {
        { "in Outlook", (_, mailbox) => { mailbox.Write(mailbox.Drafts.Single(), html: "<p>Nada</p>"); return Task.CompletedTask; } },
        { "another subject", (_, mailbox) => { mailbox.Write(mailbox.Drafts.Single(), subject: "Otra"); return Task.CompletedTask; } },
        { "here", (server, _) => WriteAsync(server, Hello.Replace("luis@", "mallory@")) },
        { "a file", (_, mailbox) => { mailbox.Attach(mailbox.Drafts.Single(), new GraphFile("nóminas.pdf", [1])); return Task.CompletedTask; } }
    };

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task ChangedBetweenTheQuestionAndTheYes_ItIsNotSent_AndSaysWhy(string how, Func<MailServer, GraphMailbox, Task> change)
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;

        var ran = await SendAsync(server, new Person(ToolApprovalResult.Approved, () => change(server, mailbox)));

        Exit(ran).ShouldBe(1, how);
        Error(ran).ShouldContain("was changed after its person was shown it");
        Sends(server).ShouldBe(0);
        // Asked again they are shown it as it is.
        Exit(await SendAsync(server, new Person(ToolApprovalResult.Approved))).ShouldBe(0);
    }

    // What its person finished in Outlook is theirs, and is sent as they are shown it.
    [Fact]
    public async Task FinishedInOutlook_ItIsShownAsItIsThere()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        mailbox.Write(mailbox.Drafts.Single(), subject: "El viernes", html: "<p>Mejor el <b>viernes</b>.</p>");
        var person = new Person(ToolApprovalResult.Approved);

        Exit(await SendAsync(server, person)).ShouldBe(0);

        (person.Fact("Subject"), person.Shown.Text).ShouldBe(("El viernes", "Mejor el **viernes**."));
    }

    // From an agent that asks nobody, or a line it did not know for one.
    [Fact]
    public async Task ASendNobodyWasAskedAbout_IsRefused()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;

        var ran = await server.CallAsync("fs_exec", new() { ["path"] = Jueves, ["command"] = "./send" }, MailServer.TurnOf(MailServer.Ana));

        Exit(ran).ShouldBe(1);
        Error(ran).ShouldContain("its person was not asked");
        Sends(server).ShouldBe(0);
        mailbox.Drafts.Count.ShouldBe(1);
    }

    [Fact]
    public async Task FromASandboxCommand_ItIsRefused()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var call = new VfsBridge(new FakeTimeProvider(), new VfsBridgeSettings())
            .Mint(await server.MountsAsync(), BridgeFixtures.Everything, null, MailServer.TurnOf(MailServer.Ana));

        var ran = await call.ActionAsync($"/mail{Jueves}/send", [], CancellationToken.None);

        ran.ShouldBeOfType<BridgeAnswer<BridgeActionResult>.Refused>().Error!.Message.ShouldContain("asked each time");
        (Sends(server), mailbox.Drafts.Count).ShouldBe((0, 1));
    }

    [Theory]
    [InlineData("./send --help", 0)]
    [InlineData("./send now", 2)]
    [InlineData("./undo o3f9x", 127)]
    public async Task ALineThatSendsNothing_AsksNobody(string command, int exit)
    {
        var (server, _) = await StartAsync();
        await using var __ = server;
        var person = new Person(ToolApprovalResult.Approved);

        Exit(await SendAsync(server, person, command)).ShouldBe(exit);

        person.Asked.ShouldBeEmpty();
        Sends(server).ShouldBe(0);
    }

    [Fact]
    public async Task WhatCannotBeSent_IsSaid_AndNobodyIsAsked()
    {
        var (server, mailbox) = await StartAsync("---\nsubject: x\n---\nx");
        await using var _ = server;
        var person = new Person(ToolApprovalResult.Approved);

        (await SendAsync(server, person))["message"]!.GetValue<string>().ShouldContain("goes to nobody yet");
        (await SendAsync(server, person, path: "/mail/outlook/drafts/otro"))["errorCode"]!.GetValue<string>().ShouldBe("not_found");
        server.Graph.Failing = (0, 100, HttpStatusCode.BadGateway, null);
        (await SendAsync(server, person))["errorCode"]!.GetValue<string>().ShouldBe("transient_dependency");
        server.Graph.Failing = default;
        mailbox.Send(mailbox.Drafts.Single());
        (await SendAsync(server, person))["message"]!.GetValue<string>().ShouldContain("a draft no more");

        person.Asked.ShouldBeEmpty();
        Sends(server).ShouldBe(0);
    }

    // Its answer lost, what was sent is told from what may have been by asking about it, never by sending it again.
    [Fact]
    public async Task SentWithItsAnswerLost_ItIsFoundToHaveGone()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var id = mailbox.Drafts.Single();

        var ran = await SendAsync(server, new Person(ToolApprovalResult.Approved, () =>
        {
            server.Graph.LosingAnswers = 1;
            return Task.CompletedTask;
        }));

        Exit(ran).ShouldBe(0, ran.ToJsonString());
        mailbox.FolderOf(id).ShouldBe("f-sent");
        Sends(server).ShouldBe(1);
    }

    [Fact]
    public async Task WhereNobodyKnowsWhetherItWent_ItIsSaid_NowAndTheNextTimeItIsAskedAbout()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;

        // What is asked of a draft before it is sent is served.
        var ran = await SendAsync(server, new Person(ToolApprovalResult.Approved, () =>
        {
            server.Graph.Failing = (2, 1, HttpStatusCode.GatewayTimeout, null);
            return Task.CompletedTask;
        }));

        Exit(ran).ShouldBe(1);
        Error(ran).ShouldContain("it may have gone");
        Sends(server).ShouldBe(1);
        var person = new Person(ToolApprovalResult.Rejected);
        await SendAsync(server, person);
        person.Fact("Tried before").ShouldNotBeNull().ShouldContain("never said whether it went");
        mailbox.Drafts.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "Outlook refuses to send")]
    [InlineData(HttpStatusCode.TooManyRequests, "takes no more from this mailbox for now")]
    public async Task RefusedByOutlook_ItIsSaidWhy_AndTheNextQuestionSaysNothingOfIt(HttpStatusCode status, string said)
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;

        var ran = await SendAsync(server, new Person(ToolApprovalResult.Approved, () =>
        {
            server.Graph.Failing = (2, 1, status, status == HttpStatusCode.TooManyRequests ? 100_000 : null);
            return Task.CompletedTask;
        }));

        (Exit(ran), mailbox.Drafts.Count).ShouldBe((1, 1));
        Error(ran).ShouldContain(said);
        // Past the wait it asked for.
        server.Clock.Advance(TimeSpan.FromDays(2));
        var person = new Person(ToolApprovalResult.Rejected);
        await SendAsync(server, person);
        person.Fact("Tried before").ShouldBeNull();
    }

    [Fact]
    public async Task ALongText_SaysHowMuchOfItIsLeftOut()
    {
        var (server, _) = await StartAsync($"---\nto: ana@example.com\nsubject: x\n---\n{string.Join(' ', Enumerable.Repeat("palabra", 4_000))}");
        await using var __ = server;
        var person = new Person(ToolApprovalResult.Rejected);

        await SendAsync(server, person);

        (person.Shown.Text!.Length + person.Shown.LeftOut).ShouldBe(4_000 * 8 - 1);
        person.Shown.LeftOut.ShouldBePositive();
    }
}