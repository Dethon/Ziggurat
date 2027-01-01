using System.Net;
using System.Text.Json.Nodes;
using Domain.DTOs;
using Domain.Tools.FileSystem;
using Domain.Tools.FileSystem.Bridge;
using Domain.Tools.Mail.Rules;
using Infrastructure.Agents;
using McpServerMail.Outlook;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit.Domain.Tools.FileSystem.Bridge;

namespace Tests.Integration.Mail;

public class MailRulesTests
{
    private const string Rules = "/mail/outlook/rules";
    private const string Luz = $"{Rules}/Luz.json";

    private static readonly DateTimeOffset _noon = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    private static readonly string _luz = new JsonObject
    {
        ["when"] = new JsonObject { ["from"] = "facturas@iberdrola.example", ["subject_contains"] = new JsonArray("factura") },
        ["unless"] = new JsonObject { ["has_attachments"] = true },
        ["do"] = new JsonObject { ["move_to"] = "Facturas/Luz", ["mark_read"] = true }
    }.ToJsonString();

    private static async Task<(MailServer Server, GraphMailbox Mailbox)> StartAsync()
    {
        var server = await MailServer.StartAsync();
        var mailbox = server.Links.Link(MailServer.Ana).Mailbox;
        mailbox.Receive("Cita", _noon);
        mailbox.AddFolder("Luz", mailbox.AddFolder("Facturas"));
        await server.CopyAsync();
        return (server, mailbox);
    }

    private static Person Yes(Func<Task>? meanwhile = null) => new(ToolApprovalResult.Approved, meanwhile);

    private static Task<JsonNode> CreateAsync(MailServer server, Person person, string path, string content, bool overwrite = false) =>
        AskedTurn.RunAsync(server, person, VfsTextCreateTool.Name, new() { ["filePath"] = path, ["content"] = content, ["overwrite"] = overwrite });

    private static Task<JsonNode> EditAsync(MailServer server, Person person, string path, string from, string to) =>
        AskedTurn.RunAsync(server, person, VfsTextEditTool.Name, new()
        {
            ["filePath"] = path, ["edits"] = new[] { new { oldString = from, newString = to } }
        });

    private static Task<JsonNode> RemoveAsync(MailServer server, Person person, string path) =>
        AskedTurn.RunAsync(server, person, VfsRemoveTool.Name, new() { ["path"] = path });

    private static string? Code(JsonNode answer) => (answer as JsonObject)?["errorCode"]?.GetValue<string>();

    private static string Said(JsonNode answer) => $"{answer["message"]} {answer["hint"]}";

    private static JsonObject Made(string name, int order, params (string Name, JsonNode Value)[] actions) => new()
    {
        ["displayName"] = name, ["sequence"] = order, ["isEnabled"] = true,
        ["conditions"] = new JsonObject { ["subjectContains"] = new JsonArray("x") },
        ["actions"] = new JsonObject(actions.Select(action => KeyValuePair.Create(action.Name, (JsonNode?)action.Value)))
    };

    [Fact]
    public async Task ARule_IsMadeEditedAndRemoved_EachOnceItsPersonSaidYes()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        mailbox.AddRule(Made("Otra", 4, ("markAsRead", true)));
        (await server.ListAsync("/outlook", "*")).ShouldContain("/outlook/rules/");
        var person = Yes();

        var made = await CreateAsync(server, person, Luz, _luz);

        Code(made).ShouldBeNull(made.ToJsonString());
        made["note"]!.GetValue<string>().ShouldBe($"It is {Luz}. It runs on mail as it arrives in the inbox, and not on what is there already.");
        person.Asked.ShouldHaveSingleItem().Screen.ShouldBe([ExecScreenCodes.EachTime]);
        person.Shown.Does.ShouldBe("Make this inbox rule?");
        person.Shown.Facts.Select(fact => $"{fact.Name}: {fact.Value}").ShouldBe(
        [
            "Mailbox: ana@outlook.example", "Rule: Luz", "When: it is from facturas@iberdrola.example, and its subject has \"factura\"",
            "Unless: it has attachments", "Then: moves it to Facturas/Luz, marks it read", "Order: 5"
        ]);
        var rule = mailbox.Rules.Single(one => one["displayName"]!.GetValue<string>() == "Luz");
        (rule["sequence"]!.GetValue<int>(), rule["isEnabled"]!.GetValue<bool>()).ShouldBe((5, true));
        rule["conditions"]!.ToJsonString().ShouldBe("""{"fromAddresses":[{"emailAddress":{"address":"facturas@iberdrola.example"}}],"subjectContains":["factura"]}""");
        rule["actions"]!["markAsRead"]!.GetValue<bool>().ShouldBeTrue();
        (await server.ListAsync("/outlook/rules", "*")).ShouldBe(["/outlook/rules/Otra.json", "/outlook/rules/Luz.json"], ignoreOrder: true);
        (await server.RowsAsync("select name, position, is_on, applies_when, \"unless\", does from rules order by position")).ShouldBe(
        [
            "Otra | 4 | true | its subject has \"x\" |  | marks it read",
            "Luz | 5 | true | it is from facturas@iberdrola.example, and its subject has \"factura\" | it has attachments | moves it to Facturas/Luz, marks it read"
        ]);

        // Reordered and called otherwise in one go, and shown as it was too.
        person = Yes();
        var edited = await EditAsync(server, person, Luz, "\"name\": \"Luz\",\n  \"on\": true,\n  \"order\": 5", "\"name\": \"Luz y gas\",\n  \"on\": true,\n  \"order\": 1");
        Code(edited).ShouldBeNull(edited.ToJsonString());
        edited["note"]!.GetValue<string>().ShouldStartWith($"It is {Rules}/Luz y gas.json.");
        (person.Shown.Does, person.Fact("Until now")).ShouldBe(("Change this inbox rule?", "its name was Luz; its order was 5"));
        rule = mailbox.Rules[1];
        (rule["displayName"]!.GetValue<string>(), rule["sequence"]!.GetValue<int>()).ShouldBe(("Luz y gas", 1));

        person = Yes();
        Code(await EditAsync(server, person, $"{Rules}/Luz y gas.json", "\"on\": true", "\"on\": false")).ShouldBeNull();
        (person.Shown.Does, person.Fact("Until now")).ShouldBe(("Turn off this inbox rule?", null));
        mailbox.Rules[1]["isEnabled"]!.GetValue<bool>().ShouldBeFalse();

        person = Yes();
        var removed = await RemoveAsync(server, person, $"{Rules}/Luz y gas.json");
        Code(removed).ShouldBeNull(removed.ToJsonString());
        person.Shown.Does.ShouldBe("Remove this inbox rule?");
        removed["note"]!.GetValue<string>().ShouldContain("\"move_to\": \"Facturas/Luz\"");
        mailbox.Rules.Select(one => one["displayName"]!.GetValue<string>()).ShouldBe(["Otra"]);
        (await server.ListAsync("/outlook/rules", "*")).ShouldBe(["/outlook/rules/Otra.json"]);
        server.Logs.Messages.ShouldAllBe(line => !line.Contains("iberdrola") && !line.Contains("Luz"));
    }

    [Fact]
    public async Task WhatARuleNoLongerHas_IsTakenFromIt()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        await CreateAsync(server, Yes(), Luz, _luz);
        var person = Yes();

        var written = await CreateAsync(server, person, Luz, """{ "when": { "subject_contains": ["luz"] }, "do": { "move_to": "Facturas" } }""", overwrite: true);

        Code(written).ShouldBeNull(written.ToJsonString());
        var rule = mailbox.Rules.ShouldHaveSingleItem();
        rule["conditions"]!.ToJsonString().ShouldBe("""{"subjectContains":["luz"]}""");
        rule["actions"]!.AsObject().Select(action => action.Key).ShouldBe(["moveToFolder"]);
        (rule["exceptions"] as JsonObject ?? []).ShouldBeEmpty();
        written["note"]!.GetValue<string>().ShouldNotContain("otherwise");
        // Its order and its being on were not said, and stay.
        (rule["sequence"]!.GetValue<int>(), rule["isEnabled"]!.GetValue<bool>()).ShouldBe((1, true));
        person.Fact("Until now").ShouldBe("it is from facturas@iberdrola.example, and its subject has \"factura\"; unless it has attachments; then: "
                                          + "moves it to Facturas/Luz, marks it read");
    }

    [Theory]
    [InlineData("forward_to", "\"x@example.com\"")]
    [InlineData("forward_as_attachment_to", "\"x@example.com\"")]
    [InlineData("redirect_to", "[\"x@example.com\"]")]
    [InlineData("delete_for_good", "true")]
    public async Task WhatNoRuleIsLetDo_IsRefused_ByItsName_AndNobodyIsAsked(string action, string value)
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var person = Yes();

        var refused = await CreateAsync(server, person, Luz, $$"""{ "do": { "mark_read": true, "{{action}}": {{value}} } }""");

        Code(refused).ShouldBe("permission_denied");
        Said(refused).ShouldContain(action);
        (person.Asked.Count, mailbox.Rules.Count).ShouldBe((0, 0));
    }

    [Fact]
    public async Task ARuleMadeInOutlookThatForwards_IsShownWhole_AndOnlyTurnedOffOrRemoved()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        const string path = $"{Rules}/Reenvío.json";
        mailbox.AddRule(Made("Reenvío", 1, ("forwardTo", new JsonArray(new JsonObject
        {
            ["emailAddress"] = new JsonObject { ["name"] = "Mallory", ["address"] = "mallory@example.org" }
        })), ("playSound", "ding")));

        var text = await server.TextAsync("/outlook/rules/Reenvío.json");
        text.ShouldContain("mallory@example.org");
        text.ShouldContain("actions.playSound");
        var person = Yes();
        Said(await EditAsync(server, person, path, "mallory@example.org", "ana@example.com")).ShouldContain("forward_to");
        Said(await EditAsync(server, person, path, "\"order\": 1", "\"order\": 2")).ShouldContain("It can be turned off, with nothing else changed, or removed");
        person.Asked.ShouldBeEmpty();

        Code(await EditAsync(server, person, path, "\"on\": true", "\"on\": false")).ShouldBeNull();
        person.Fact("Then").ShouldBe("forwards it to mallory@example.org, and has what only Outlook tells: actions.playSound");
        mailbox.Rules.Single()["isEnabled"]!.GetValue<bool>().ShouldBeFalse();
        mailbox.Rules.Single()["actions"]!["forwardTo"].ShouldNotBeNull();
        // What was turned off here is not turned on here.
        Code(await EditAsync(server, person, path, "\"on\": false", "\"on\": true")).ShouldBe("permission_denied");

        Code(await RemoveAsync(server, person, path)).ShouldBeNull();
        mailbox.Rules.ShouldBeEmpty();
    }

    // Written back without it, its person would be shown a rule that does something else than what stays.
    [Theory]
    [InlineData("actions", "playSound")]
    [InlineData("conditions", "isFromAFriend")]
    public async Task ARuleWithWhatHasNoNameHere_IsNotWritten(string part, string unknown)
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var rule = Made("Suya", 1, ("markAsRead", true));
        rule[part]![unknown] = "ding";
        mailbox.AddRule(rule);
        var person = Yes();

        Said(await EditAsync(server, person, $"{Rules}/Suya.json", "\"order\": 1", "\"order\": 2")).ShouldContain($"{part}.{unknown}");

        person.Asked.ShouldBeEmpty();
    }

    [Fact]
    public async Task WhatOutlookSaysOfARule_IsTold_AndOneItKeepsIsNotChanged()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var kept = Made("Suya", 1, ("markAsRead", true));
        (kept["isReadOnly"], kept["hasError"]) = (true, true);
        mailbox.AddRule(kept);

        var text = JsonNode.Parse(await server.TextAsync("/outlook/rules/Suya.json"))!;
        (text["read_only"]!.GetValue<bool>(), text["in_error"]!.GetValue<bool>()).ShouldBe((true, true));
        (await server.RowsAsync("select name, in_error, is_read_only from rules")).ShouldBe(["Suya | true | true"]);
        var person = Yes();
        Said(await EditAsync(server, person, $"{Rules}/Suya.json", "\"on\": true", "\"on\": false")).ShouldContain("Outlook keeps 'Suya' to itself");
        Said(await RemoveAsync(server, person, $"{Rules}/Suya.json")).ShouldContain("Outlook keeps 'Suya' to itself");
        person.Asked.ShouldBeEmpty();
    }

    [Fact]
    public async Task AFolderCalledOtherwise_IsToldByItsPathNow_AndOneThatCannotBeIsRefused()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        await CreateAsync(server, Yes(), Luz, _luz);
        var folder = mailbox.Folders.Single(one => one.Name == "Luz").Id;
        mailbox.RenameFolder(folder, "Electricidad");
        server.Clock.Advance(TimeSpan.FromMinutes(2));

        (await server.TextAsync("/outlook/rules/Luz.json")).ShouldContain("\"move_to\": \"Facturas/Electricidad\"");
        var person = Yes();
        foreach (var nowhere in new[] { "Deleted Items/Gas", "../Gas", "/mail/gmail/folders/Gas", RuleFile.FolderGone })
        {
            var refused = await CreateAsync(server, person, $"{Rules}/Gas.json", $$"""{ "do": { "move_to": "{{nowhere}}" } }""");
            (Code(refused), person.Asked.Count).ShouldBe(("invalid_argument", 0), nowhere);
            Said(refused).ShouldContain($"names no folder of the mailbox, nor one that can be made: {nowhere}");
            Said(refused).ShouldContain("Facturas/Electricidad");
        }

        mailbox.RemoveFolder(folder);
        server.Clock.Advance(TimeSpan.FromMinutes(2));
        (await server.TextAsync("/outlook/rules/Luz.json")).ShouldContain(RuleFile.FolderGone);
        Code(await EditAsync(server, Yes(), Luz, "\"on\": true", "\"on\": false")).ShouldBeNull();
        mailbox.Rules.Single()["actions"]!["moveToFolder"]!.GetValue<string>().ShouldBe(folder);
    }

    // Its person is told on the card that there is none yet, and nothing of it is made before their yes.
    [Fact]
    public async Task ARuleThatFilesIntoAFolderThatIsNotThere_MakesItOnceItsPersonSaidYes()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        const string gas = """{ "when": { "subject_contains": "gas" }, "do": { "move_to": "Facturas/Gas/2026", "mark_read": true } }""";
        var person = Yes(() =>
        {
            mailbox.FolderPaths.ShouldBe(["Facturas", "Facturas/Luz"]);
            return Task.CompletedTask;
        });

        var made = await CreateAsync(server, person, $"{Rules}/Gas.json", gas);

        Code(made).ShouldBeNull(made.ToJsonString());
        (person.Fact("Then"), person.Fact("New folder")).ShouldBe(("moves it to Facturas/Gas/2026, marks it read", "Facturas/Gas/2026, made with it"));
        var folder = mailbox.Folders.Single(one => one.Name == "2026").Id;
        mailbox.Rules.Single()["actions"]!["moveToFolder"]!.GetValue<string>().ShouldBe(folder);
        made["note"]!.GetValue<string>().ShouldContain("The mail folder Facturas/Gas/2026 was made for it. Undo it with ./undo ");
        made["note"]!.GetValue<string>().ShouldNotContain("otherwise than it was written");
        (await server.TextAsync("/outlook/rules/Gas.json")).ShouldContain("\"move_to\": \"Facturas/Gas/2026\"");
    }

    [Fact]
    public async Task ARuleItsPersonSaysNoTo_MakesNoFolder()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;

        await CreateAsync(server, new Person(ToolApprovalResult.Rejected, null), $"{Rules}/Gas.json", """{ "do": { "move_to": "Gas" } }""");

        mailbox.FolderPaths.ShouldBe(["Facturas", "Facturas/Luz"]);
        mailbox.Rules.ShouldBeEmpty();
    }

    [Fact]
    public async Task ChangedInOutlookBetweenTheQuestionAndTheYes_ItIsLeftAsItIs()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        await CreateAsync(server, Yes(), Luz, _luz);
        var id = mailbox.Rules.Single()["id"]!.GetValue<string>();
        var meanwhile = new JsonObject { ["actions"] = new JsonObject { ["delete"] = true } };

        var refused = await EditAsync(server, Yes(() =>
        {
            mailbox.ChangeRule(id, meanwhile);
            return Task.CompletedTask;
        }), Luz, "\"on\": true", "\"on\": false");

        Said(refused).ShouldContain("it is not what they said yes to");
        mailbox.Rules.Single()["isEnabled"]!.GetValue<bool>().ShouldBeTrue();
    }

    // It may have been made, so it is not asked for again: Outlook would have two.
    [Fact]
    public async Task ARuleWhoseAnswerWasLost_IsAskedForOnce_AndToldAsNotKnown()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;

        // Once they are read again after the yes. Outlook does not say with a 503 that nothing was done.
        var lost = await CreateAsync(server, Yes(() =>
        {
            server.Graph.Failing = (1, 1, HttpStatusCode.ServiceUnavailable, 1);
            return Task.CompletedTask;
        }), Luz, _luz);

        Said(lost).ShouldContain("is not known: list /mail/outlook/rules before writing it again");
        // Read for the question and again after the yes, and then made.
        server.Graph.Asked.Count(address => address.Contains("messageRules")).ShouldBe(3);
        mailbox.Rules.ShouldBeEmpty();
    }

    [Fact]
    public async Task SaidNoTo_NoRuleIsMade()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;

        await CreateAsync(server, new Person(ToolApprovalResult.Rejected), Luz, _luz);

        mailbox.Rules.ShouldBeEmpty();
    }

    // From an agent that asks nobody, or by a way nobody could be shown.
    [Fact]
    public async Task ARuleNobodyWasAskedAbout_IsNotWritten()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        mailbox.AddRule(Made("Otra", 1, ("markAsRead", true)));

        Said(await server.CallAsync("fs_create", new()
        {
            ["path"] = "/outlook/rules/Luz.json", ["content"] = _luz, ["overwrite"] = false, ["createDirectories"] = true
        }, MailServer.TurnOf(MailServer.Ana))).ShouldContain("its person was not asked");
        Said(await server.CallAsync("fs_edit", new()
        {
            ["path"] = "/outlook/rules/Otra.json", ["edits"] = new[] { new TextEdit("true", "false") }
        }, MailServer.TurnOf(MailServer.Ana))).ShouldContain("its person was not asked");
        Said(await server.RemoveAsync("/outlook/rules/Otra.json")).ShouldContain("its person was not asked");
        Code(await server.CallAsync("fs_blob_write", new()
        {
            ["path"] = "/outlook/rules/Luz.json", ["contentBase64"] = Convert.ToBase64String("{}"u8), ["offset"] = 0, ["overwrite"] = false,
            ["createDirectories"] = true, ["transfer"] = "x", ["last"] = true
        }, MailServer.TurnOf(MailServer.Ana))).ShouldBe("unsupported_operation");
        var call = new VfsBridge(new FakeTimeProvider(), new VfsBridgeSettings())
            .Mint(await server.MountsAsync(), BridgeFixtures.Everything, null, MailServer.TurnOf(MailServer.Ana));
        (await call.WriteAsync(Luz, "{}"u8.ToArray(), isNew: true, CancellationToken.None)).ShouldBeOfType<BridgeAnswer<bool>.Refused>();

        mailbox.Rules.ShouldHaveSingleItem()["isEnabled"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Theory]
    [InlineData(VfsMoveTool.Name, $"{Rules}/Otra.json", $"{Rules}/Luz.json")]
    [InlineData(VfsCopyTool.Name, $"{Rules}/Otra.json", $"{Rules}/Luz.json")]
    public async Task ARule_IsNeitherMovedNorCopied_AndNobodyIsAsked(string tool, string from, string to)
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        mailbox.AddRule(Made("Otra", 1, ("markAsRead", true)));
        var person = Yes();

        var refused = await AskedTurn.RunAsync(server, person, tool, new() { ["sourcePath"] = from, ["destinationPath"] = to });

        Code(refused).ShouldBe("unsupported_operation");
        Said(refused).ShouldContain("is called otherwise by its 'name'");
        (person.Asked.Count, mailbox.Rules.Count).ShouldBe((0, 1));
    }

    [Fact]
    public async Task WhatWouldChangeNothing_OrDoNothing_IsSaid_AndNobodyIsAsked()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        mailbox.AddRule(Made("Luz", 1, ("markAsRead", true)));
        var person = Yes();

        Said(await EditAsync(server, person, Luz, "\"on\": true", "\"on\":  true")).ShouldContain("nothing would change");
        Code(await CreateAsync(server, person, Luz, _luz)).ShouldBe("already_exists");
        Said(await CreateAsync(server, person, $"{Rules}/x.json", """{ "when": { "to_me": true } }""")).ShouldContain("A rule does something");
        Said(await CreateAsync(server, person, $"{Rules}/x.txt", _luz)).ShouldContain("A rule is a file of its own");
        Code(await RemoveAsync(server, person, $"{Rules}/x.json")).ShouldBe("not_found");

        person.Asked.ShouldBeEmpty();
    }

    [Fact]
    public async Task TwoOfOneName_AreTwoFiles_AndEachIsSearched()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        mailbox.AddRule(Made("Luz/Gas", 2, ("markAsRead", true)));
        mailbox.AddRule(Made("Luz/Gas", 1, ("delete", true)));
        mailbox.AddRule(Made("", 3, ("delete", true)));

        (await server.ListAsync("/outlook/rules", "*")).ShouldBe(
            ["/outlook/rules/Luz%2FGas.json", "/outlook/rules/Luz%2FGas (2).json", "/outlook/rules/rule.json"], ignoreOrder: true);
        (await server.TextAsync("/outlook/rules/Luz%2FGas (2).json")).ShouldContain("mark_read");
        (await server.SearchAsync("mark_read", directory: "/outlook/rules")).ToJsonString().ShouldContain("Luz%2FGas (2).json");
        (await server.InfoAsync("/outlook/rules/Luz%2FGas.json"))["exists"]!.GetValue<bool>().ShouldBeTrue();
        (await server.InfoAsync("/outlook/rules/otra.json"))["exists"]!.GetValue<bool>().ShouldBeFalse();
        // One question to Outlook for all of it.
        server.Graph.Asked.Count(address => address.Contains("messageRules")).ShouldBe(1);
    }

    [Fact]
    public async Task WithOutlookAway_TheRulesAreSaidSo_AndTheRestIsAnswered()
    {
        var (server, _) = await StartAsync();
        await using var __ = server;
        server.Graph.Failing = (0, 1000, HttpStatusCode.BadGateway, null);

        Code(await server.GlobAsync("/outlook/rules", "*")).ShouldBe("transient_dependency");
        (await server.GlobAsync("/outlook", "{drafts,rules/*}"))["note"]!.GetValue<string>().ShouldContain("could not be asked for just now");
        (await server.QueryAsync("select count(*) from rules"))["note"]!.GetValue<string>().ShouldContain("could not be asked for just now");
        (await server.QueryAsync("select count(*) from messages"))["note"]?.GetValue<string>().ShouldNotContain("rules");
    }

    [Fact]
    public void EveryTerm_HasOutlooksNameForIt() =>
        GraphRule.Named.ShouldBe(RuleTerms.Conditions.Concat(RuleTerms.Actions).Select(kind => kind.Name), ignoreOrder: true);
}