using System.Net;
using System.Text.Json.Nodes;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Tools.FileSystem.Bridge;
using Domain.Tools.Mail.Contacts;
using Infrastructure.Agents;
using McpServerMail.Outlook;
using McpServerMail.Settings;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit.Domain.Tools.FileSystem.Bridge;

namespace Tests.Integration.Mail;

public class MailContactsTests
{
    private const string Contacts = "/outlook/contacts";

    private static async Task<(MailServer Server, GraphMailbox Mailbox)> StartAsync(Func<MailSettings, MailSettings>? configure = null)
    {
        var server = await MailServer.StartAsync(configure);
        var mailbox = server.Links.Link(MailServer.Ana).Mailbox;
        await server.CopyAsync();
        return (server, mailbox);
    }

    private static JsonObject Ana(string name = "Ana García", string mobile = "+34 600") => new()
    {
        ["displayName"] = name, ["givenName"] = "Ana", ["mobilePhone"] = mobile, ["birthday"] = "1990-05-01T11:59:00Z",
        ["emailAddresses"] = new JsonArray(new JsonObject { ["name"] = "Anita", ["address"] = "ana@example.com" }),
        ["homeAddress"] = new JsonObject { ["street"] = "Calle Mayor 1", ["postalCode"] = "28013", ["city"] = "Madrid" },
        // Not shown here, and not to be lost.
        ["fileAs"] = "García, Ana"
    };

    private static Task<JsonNode> CreateAsync(MailServer server, string file, string content, bool overwrite = false) =>
        server.CallAsync("fs_create", new()
        {
            ["path"] = $"{Contacts}/{file}", ["content"] = content, ["overwrite"] = overwrite, ["createDirectories"] = true
        }, MailServer.TurnOf(MailServer.Ana));

    private static Task<JsonNode> EditAsync(MailServer server, string path, string from, string to) =>
        server.CallAsync("fs_edit", new() { ["path"] = path, ["edits"] = new[] { new TextEdit(from, to) } }, MailServer.TurnOf(MailServer.Ana));

    private static string? Code(JsonNode answer) => (answer as JsonObject)?["errorCode"]?.GetValue<string>();

    private static string Said(JsonNode answer) => $"{answer["message"]} {answer["hint"]}";

    private static async Task<string> PathOfAsync(MailServer server, string name) =>
        (await server.RowsAsync($"select path from contacts where name = '{name}'")).ShouldHaveSingleItem()["/mail".Length..];

    private static string UndoIn(JsonNode answer) => answer["note"]!.GetValue<string>() is var note && note.IndexOf("./undo ", StringComparison.Ordinal) is > 0 and var at
        ? note[at..].Split(' ')[1]
        : throw new InvalidOperationException(answer.ToJsonString());

    [Fact]
    public async Task Contacts_AreListedReadQueriedAndSearched_FromEveryFolderOfThem()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        mailbox.ContactFolders.AddRange([("cf-family", GraphMailbox.OwnContacts), ("cf-cousins", "cf-family")]);
        mailbox.AddContact(Ana());
        mailbox.AddContact(new JsonObject { ["companyName"] = "Fontanería Ruiz", ["businessPhones"] = new JsonArray("91 1", "91 2") });
        mailbox.AddContact(new JsonObject { ["displayName"] = "Bruno" });
        mailbox.AddContact(new JsonObject { ["displayName"] = "Carla" }, "cf-family");
        mailbox.AddContact(new JsonObject { ["displayName"] = "Darío" }, "cf-cousins");

        (await server.ListAsync("/outlook", "*/")).ShouldContain("/outlook/contacts/");
        (await server.ListAsync(Contacts, "*")).Select(path => path[(Contacts.Length + 1)..path.LastIndexOf(" ~c", StringComparison.Ordinal)])
            .ShouldBe(["Ana García", "Bruno", "Carla", "Darío", "Fontanería Ruiz"]);
        (await server.ListAsync(Contacts, "*García*")).ShouldHaveSingleItem();
        (await server.RowsAsync("select name, given_name, emails, mobile, home_address, birthday from contacts where given_name = 'Ana'"))
            .ShouldBe(["Ana García | Ana | ana@example.com | +34 600 | Calle Mayor 1, 28013, Madrid | 1990-05-01"]);
        (await server.RowsAsync("select work_phones from contacts where company like 'Font%'")).ShouldBe(["91 1; 91 2"]);
        var path = await PathOfAsync(server, "Ana García");
        (await server.TextAsync(path)).ShouldBe("""
            {
              "name": "Ana García",
              "given_name": "Ana",
              "emails": [
                "ana@example.com"
              ],
              "mobile": "+34 600",
              "home_address": {
                "street": "Calle Mayor 1",
                "postal_code": "28013",
                "city": "Madrid"
              },
              "birthday": "1990-05-01"
            }

            """);
        (await server.InfoAsync(path))["size"]!.GetValue<long>().ShouldBe((await server.BytesAsync(path)).Length);
        (await server.SearchAsync("28013", directory: Contacts)).ToJsonString().ShouldContain("Ana Garc");
        (await server.InfoAsync($"{Contacts}/Ana García.json"))["exists"]!.GetValue<bool>().ShouldBeFalse();
        // Read once for all of it, and never for a question about mail.
        var asked = server.Graph.Asked.Count(address => address.Contains("contact", StringComparison.OrdinalIgnoreCase));
        await server.RowsAsync("select count(*) from messages");
        await server.ListAsync("/outlook", "**");
        await server.ListAsync(Contacts, "*");
        server.Graph.Asked.Count(address => address.Contains("contact", StringComparison.OrdinalIgnoreCase)).ShouldBe(asked);
        server.Logs.Messages.ShouldAllBe(line => !line.Contains("Garc") && !line.Contains("example.com"));
    }

    [Fact]
    public async Task ChangedInOutlook_ItIsSeenHere_UnderTheKeyItHad()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var id = mailbox.AddContact(Ana())["id"]!.GetValue<string>();
        mailbox.AddContact(new JsonObject { ["displayName"] = "Bruno" });
        var key = (await server.RowsAsync("select key from contacts where name = 'Ana García'")).Single();

        mailbox.ChangeContact(id, new JsonObject { ["displayName"] = "Ana G. López" });
        mailbox.RemoveContact(mailbox.Contacts.Single(contact => contact.It["displayName"]!.GetValue<string>() == "Bruno").It["id"]!.GetValue<string>());
        server.Clock.Advance(TimeSpan.FromMinutes(2));

        (await server.ListAsync(Contacts, "*")).ShouldBe([$"{Contacts}/Ana G. López {key}.json"]);
        (await server.TextAsync($"{Contacts}/{key}.json")).ShouldContain("Ana G. López");
    }

    [Fact]
    public async Task OneIsMade_AndUndone_AndMadeAgainByUndoingThat()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;

        var made = await CreateAsync(server, "Fontanero.json", """{ "emails": "ruiz@example.com", "work_phones": ["91 1"] }""");

        Code(made).ShouldBeNull(made.ToJsonString());
        var path = await PathOfAsync(server, "Fontanero");
        made["note"]!.GetValue<string>().ShouldStartWith($"It is /mail{path}. Undo it with ./undo ");
        var contact = mailbox.Contacts.ShouldHaveSingleItem().It;
        contact["displayName"]!.GetValue<string>().ShouldBe("Fontanero");
        contact["emailAddresses"]!.ToJsonString().ShouldBe("""[{"address":"ruiz@example.com","name":"Fontanero"}]""");

        var undone = await server.RunAsync($"./undo {UndoIn(made)}");
        mailbox.Contacts.ShouldBeEmpty();
        (await server.ListAsync(Contacts, "*")).ShouldBeEmpty();

        await server.RunAsync($"./undo {undone["operation"]}");
        mailbox.Contacts.ShouldHaveSingleItem().It["businessPhones"]!.ToJsonString().ShouldBe("""["91 1"]""");
        // By the path it had.
        (await server.TextAsync(path)).ShouldContain("ruiz@example.com");
        (await server.TextAsync($"/outlook/operations/{UndoIn(made)}.json")).ShouldContain("\"name\":\"Fontanero\",\"made\":true");
    }

    [Fact]
    public async Task AnEditOfOnePart_LeavesTheRestAsItWas_AndIsUndone()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        mailbox.AddContact(Ana());
        var before = mailbox.Contacts.Single().It.ToJsonString();
        var path = await PathOfAsync(server, "Ana García");

        var edited = await EditAsync(server, path, "+34 600", "+34 611");

        Code(edited).ShouldBeNull(edited.ToJsonString());
        edited["note"]!.GetValue<string>().ShouldNotContain("otherwise");
        mailbox.Contacts.Single().It.ToJsonString().ShouldBe(before.Replace("+34 600", "+34 611").Replace("\\u002B34 600", "\\u002B34 611"));

        await EditAsync(server, path, "\"city\": \"Madrid\"", "\"city\": \"Getafe\"");
        var address = mailbox.Contacts.Single().It["homeAddress"]!;
        (address["street"]!.GetValue<string>(), address["postalCode"]!.GetValue<string>(), address["city"]!.GetValue<string>())
            .ShouldBe(("Calle Mayor 1", "28013", "Getafe"));

        await server.RunAsync($"./undo {UndoIn(edited)}");
        // The city was changed since, which is another change of the same contact.
        mailbox.Contacts.Single().It["mobilePhone"]!.GetValue<string>().ShouldBe("+34 611");
    }

    [Fact]
    public async Task OneRemoved_IsPutBackWithAllThatIsShownOfIt_ByTheKeyItHad()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        mailbox.AddContact(Ana());
        var path = await PathOfAsync(server, "Ana García");
        var before = await server.TextAsync(path);

        var removed = await server.RemoveAsync(path);

        Code(removed).ShouldBeNull(removed.ToJsonString());
        mailbox.Contacts.ShouldBeEmpty();
        (await server.InfoAsync(path))["exists"]!.GetValue<bool>().ShouldBeFalse();
        // Read again meanwhile, and the server ended.
        server.Clock.Advance(TimeSpan.FromMinutes(2));
        (await server.ListAsync(Contacts, "*")).ShouldBeEmpty();
        await server.RestartAsync();

        await server.RunAsync($"./undo {UndoIn(removed)}");
        (await server.TextAsync(path)).ShouldBe(before);
        server.Clock.Advance(TimeSpan.FromMinutes(2));
        (await server.TextAsync(path)).ShouldBe(before);
        mailbox.Contacts.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ChangedByItsPersonSince_AnUndoLeavesItAsTheyHaveIt()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var id = mailbox.AddContact(Ana())["id"]!.GetValue<string>();
        var edited = await EditAsync(server, await PathOfAsync(server, "Ana García"), "+34 600", "+34 611");
        mailbox.ChangeContact(id, new JsonObject { ["displayName"] = "Ana", ["mobilePhone"] = "+34 622" });

        var undone = await server.RunAsync($"./undo {UndoIn(edited)}");

        undone["changed_since"]!.GetValue<int>().ShouldBe(1);
        mailbox.Contacts.Single().It["mobilePhone"]!.GetValue<string>().ShouldBe("+34 622");
    }

    [Fact]
    public async Task ChangedInOutlookAMomentAgo_AnEditIsOfWhatItSaysNow()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var id = mailbox.AddContact(Ana())["id"]!.GetValue<string>();
        var path = await PathOfAsync(server, "Ana García");
        mailbox.ChangeContact(id, new JsonObject { ["displayName"] = "Ana García", ["mobilePhone"] = "+34 622" });

        Code(await EditAsync(server, path, "+34 600", "+34 611")).ShouldNotBeNull();
        Code(await EditAsync(server, path, "+34 622", "+34 633")).ShouldBeNull();

        mailbox.Contacts.Single().It["mobilePhone"]!.GetValue<string>().ShouldBe("+34 633");
    }

    [Fact]
    public async Task WhereOutlookWritesItOtherwise_ItIsSaid_AndUndoneAllTheSame()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        mailbox.WritesAs = text => text.Replace("+34 ", "0034");

        var made = await CreateAsync(server, "Fontanero.json", """{ "mobile": "+34 600" }""");

        made["note"]!.GetValue<string>().ShouldContain("Outlook has it otherwise than it was written: read it.");
        (await server.TextAsync(await PathOfAsync(server, "Fontanero"))).ShouldContain("0034600");
        await server.RunAsync($"./undo {UndoIn(made)}");
        mailbox.Contacts.ShouldBeEmpty();
    }

    [Fact]
    public async Task TwoOfOneName_AreTwoFiles_AndTheSecondIsSaidSo()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        mailbox.AddContact(Ana());
        var first = await PathOfAsync(server, "Ana García");

        var made = await CreateAsync(server, "Ana García.json", """{ "mobile": "1" }""");

        made["note"]!.GetValue<string>().ShouldContain($"There is another of that name: /mail{first}.");
        (await server.ListAsync(Contacts, "Ana García*")).Count.ShouldBe(2);
    }

    [Fact]
    public async Task WrittenWhole_ItHasWhatIsSaidAlone_AndKeepsItsName()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        mailbox.AddContact(Ana());
        var file = (await PathOfAsync(server, "Ana García"))[(Contacts.Length + 1)..];

        Code(await CreateAsync(server, file, """{ "mobile": "1" }""")).ShouldBe("already_exists");
        Code(await CreateAsync(server, file, """{ "mobile": "1" }""", overwrite: true)).ShouldBeNull();

        (await server.TextAsync($"{Contacts}/{file}")).ShouldBe("{\n  \"name\": \"Ana García\",\n  \"mobile\": \"1\"\n}\n");
        var contact = mailbox.Contacts.Single().It;
        contact["emailAddresses"]!.AsArray().ShouldBeEmpty();
        contact["birthday"].ShouldBeNull();
        contact["fileAs"]!.GetValue<string>().ShouldBe("García, Ana");
    }

    [Theory]
    [InlineData("x.txt", """{ "mobile": "1" }""", "invalid_argument", "A contact is a file of its own")]
    [InlineData("Ana ~c1.json", """{ "mobile": "1" }""", "not_found", "A new one is given its key")]
    [InlineData("Ana.json", """{ "phone": "1" }""", "invalid_argument", "A contact has no 'phone'")]
    public async Task WhatIsNoContact_IsNotWritten(string file, string content, string code, string said)
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;

        var refused = await CreateAsync(server, file, content);

        Code(refused).ShouldBe(code);
        Said(refused).ShouldContain(said);
        mailbox.Contacts.ShouldBeEmpty();
    }

    // "overwritten" would have somebody look for the contact they lost.
    [Fact]
    public async Task ANewOneWrittenWithOverwrite_IsSaidToBeMade()
    {
        var (server, _) = await StartAsync();
        await using var __ = server;

        (await CreateAsync(server, "Eva.json", """{ "name": "Eva" }""", overwrite: true))["status"]!.GetValue<string>().ShouldBe("created");
        (await CreateAsync(server, (await PathOfAsync(server, "Eva")).Split('/')[^1], """{ "name": "Eva", "mobile": "1" }""", overwrite: true))["status"]!
            .GetValue<string>().ShouldBe("overwritten");
    }

    [Fact]
    public async Task MoreThanOutlookHolds_IsRefused_SayingHowManyItTakes()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var before = mailbox.Contacts.Count;

        var refused = await CreateAsync(server, "Eva.json", """{ "name": "Eva", "home_phones": ["1", "2", "3"] }""");

        (Code(refused), Said(refused).Contains("2 home_phones")).ShouldBe(("unsupported_operation", true), refused.ToJsonString());
        mailbox.Contacts.Count.ShouldBe(before);
    }

    [Fact]
    public async Task WhatChangesNothing_IsSaid_AndNothingIsAsked()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        mailbox.AddContact(Ana());
        var path = await PathOfAsync(server, "Ana García");

        Said(await EditAsync(server, path, "\"mobile\": ", "\"mobile\":")).ShouldContain("nothing would change");
        Said(await EditAsync(server, path, "+34 622", "+34 611")).ShouldNotBeEmpty();
        Said(await server.MoveAsync(path, $"{Contacts}/Anita.json")).ShouldContain("which edit changes");
        (await server.RunAsync("./mark --read --where \"true\" --dry-run"))["note"]?.GetValue<string>().ShouldNotContain("contact");
    }

    // Asked for again blindly there would be two of them.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneWhoseMakingWasNeverAnswered_IsLookedForBeforeItIsMadeAgain(bool isAgain)
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        const string said = """{ "mobile": "1" }""";
        var undo = "";
        if (isAgain)
        {
            await CreateAsync(server, "Fontanero.json", said);
            undo = UndoIn(await server.RemoveAsync(await PathOfAsync(server, "Fontanero")));
        }

        server.Graph.LosingAnswersTo = "me/contacts";
        var made = isAgain ? await server.RunAsync($"./undo {undo}") : await CreateAsync(server, "Fontanero.json", said);

        Code(made).ShouldBeNull(made.ToJsonString());
        mailbox.Contacts.ShouldHaveSingleItem();
        (await server.TextAsync(await PathOfAsync(server, "Fontanero"))).ShouldContain("\"mobile\": \"1\"");
        // What it came to is known, so it is undone as any other.
        await server.RunAsync($"./undo {(isAgain ? made["operation"]!.GetValue<string>() : UndoIn(made))}");
        mailbox.Contacts.ShouldBeEmpty();
    }

    [Fact]
    public async Task WithOutlookAway_WhatIsKeptAnswers_AndNothingIsChanged()
    {
        var (server, mailbox) = await StartAsync(settings => settings with { Filing = settings.Filing with { Tries = 0 } });
        await using var _ = server;
        mailbox.AddContact(Ana());
        var path = await PathOfAsync(server, "Ana García");
        server.Clock.Advance(TimeSpan.FromMinutes(2));
        server.Graph.Failing = (0, 1000, HttpStatusCode.BadGateway, null);

        var listed = await server.GlobAsync(Contacts, "*");
        listed["entries"]!.AsArray().Count.ShouldBe(1);
        listed["note"]!.GetValue<string>().ShouldContain("The contacts of /mail/outlook could not be brought up to date just now, so they are as they were at");
        (await server.QueryAsync("select count(*) from contacts"))["note"]!.GetValue<string>().ShouldContain("The contacts of /mail/outlook");
        var refused = await EditAsync(server, path, "+34 600", "+34 611");
        (Code(refused), Said(refused).Contains("so nothing was changed")).ShouldBe(("transient_dependency", true));
    }

    [Fact]
    public async Task NeverReadAndAway_ItIsSaid_AndTheRestIsListed()
    {
        var (server, _) = await StartAsync();
        await using var __ = server;
        server.Graph.Failing = (0, 1000, HttpStatusCode.BadGateway, null);

        Code(await server.GlobAsync(Contacts, "*")).ShouldBe("transient_dependency");
        (await server.GlobAsync("/outlook", "{drafts,contacts/*}"))["note"]!.GetValue<string>().ShouldContain("could not be asked for just now");
    }

    [Fact]
    public async Task AnothersContacts_AreNotThere()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        mailbox.AddContact(Ana());
        var path = await PathOfAsync(server, "Ana García");
        server.Links.Link(MailServer.Bruno, "bruno@outlook.example");

        (await server.RowsAsync("select name from contacts", MailServer.Bruno)).ShouldBeEmpty();
        (await server.InfoAsync(path, MailServer.Bruno))["exists"]!.GetValue<bool>().ShouldBeFalse();
    }

    // What a sandbox command writes there.
    [Fact]
    public async Task AScript_WritesOne()
    {
        var (server, mailbox) = await StartAsync();
        await using var _ = server;
        var call = new VfsBridge(new FakeTimeProvider(), new VfsBridgeSettings())
            .Mint(await server.MountsAsync(), BridgeFixtures.Everything, null, MailServer.TurnOf(MailServer.Ana));

        (await call.WriteAsync($"/mail{Contacts}/Fontanero.json", """{ "mobile": "1" }"""u8.ToArray(), isNew: true, CancellationToken.None))
            .ShouldBeOfType<BridgeAnswer<bool>.Ok>();

        mailbox.Contacts.ShouldHaveSingleItem().It["mobilePhone"]!.GetValue<string>().ShouldBe("1");
    }

    [Fact]
    public void EveryPart_HasOutlooksNameForIt() =>
        GraphContact.Named.ShouldBe(ContactParts.All.Select(kind => kind.Name), ignoreOrder: true);
}