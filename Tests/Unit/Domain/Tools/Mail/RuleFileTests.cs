using System.Text.Json.Nodes;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Mail;
using Domain.Tools;
using Domain.Tools.Mail.Rules;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Mail;

public class RuleFileTests
{
    private static readonly IReadOnlyDictionary<string, string> _folders = new Dictionary<string, string> { ["Facturas"] = "f-1", ["Facturas/Luz"] = "f-2" };

    private static FsResult<RuleFile> Parse(string content, MailRule? was = null) =>
        RuleFile.Parse(content, path => _folders.GetValueOrDefault(path), "The folders are: Facturas, Facturas/Luz.", was);

    private static string Write(MailRule rule) => RuleFile.Write(rule, id => _folders.FirstOrDefault(folder => folder.Value == id).Key);

    private static RuleTerm Any(RuleTermKind kind) => new(kind.Name, kind.Takes switch
    {
        RuleValue.Flag => ["true"],
        RuleValue.Number => ["12"],
        RuleValue.OneOf => [kind.Choices[0]],
        RuleValue.Folder => ["f-2"],
        RuleValue.People => ["ana@example.com"],
        RuleValue.PartsOfAddresses => ["@iberdrola.es", "ana"],
        _ => ["uno", "a \"b\" é"]
    });

    [Fact]
    public void EveryTerm_IsReadBackAsItIsWritten()
    {
        var rule = new MailRule("r-1", "Luz", 4, IsOn: false)
        {
            When = [.. RuleTerms.Conditions.Select(Any)], Unless = [.. RuleTerms.Conditions.Select(Any)], Do = [.. RuleTerms.Actions.Select(Any)]
        };

        Parse(Write(rule)).TryGetValue(out var read, out var error).ShouldBeTrue(error?.Message);

        (read!.Name, read.Order, read.IsOn).ShouldBe(("Luz", 4, false));
        Write(rule with { When = read.Conditions!, Unless = read.Exceptions!, Do = read.Actions! }).ShouldBe(Write(rule));
    }

    [Fact]
    public void TheExample_IsARule()
    {
        Parse(RuleFile.Example.Replace("Facturas/Luz", "Facturas")).TryGetValue(out var read, out var error).ShouldBeTrue(error?.Message);
        read!.Actions!.Select(term => term.Name).ShouldBe(["move_to", "mark_read"]);
        (read.Name, read.Order, read.IsOn).ShouldBe((null, null, null));
    }

    // One value stands for a list of one.
    [Fact]
    public void AValueByItself_IsAListOfOne()
    {
        Parse("""{ "when": { "from": "Ana <ana@example.com>", "subject_contains": "luz", }, "do": { "delete": true } }""")
            .TryGetValue(out var read, out var error).ShouldBeTrue(error?.Message);
        read!.Conditions!.Select(term => (term.Name, term.Values.Single())).ShouldBe([("from", "ana@example.com"), ("subject_contains", "luz")]);
    }

    [Theory]
    [InlineData("""not json""", "this is none")]
    [InlineData("""[]""", "one JSON object")]
    [InlineData("""{ "then": {} }""", "no 'then'")]
    [InlineData("""{ "on": "yes" }""", "true or false")]
    [InlineData("""{ "order": 0 }""", "whole number from 1")]
    [InlineData("""{ "name": 3 }""", "'name' is a text")]
    [InlineData("""{ "when": ["x"] }""", "'when' is an object")]
    [InlineData("""{ "when": { "sender": "x" } }""", "There is no 'sender' in 'when'. There is from, to, from_contains")]
    [InlineData("""{ "when": { "from": "iberdrola.es" } }""", "'iberdrola.es' is none. For a part of one, as a domain, there are from_contains")]
    [InlineData("""{ "when": { "from_contains": "Banco Ñandú" } }""", "looks at the address, and never at the name")]
    [InlineData("""{ "unless": { "to_contains": ["ana", "ñandu"] } }""", "'ñandu' is in none")]
    [InlineData("""{ "when": { "has_attachments": false } }""", "put it in 'unless'")]
    [InlineData("""{ "when": { "importance": "urgent" } }""", "is one of low, normal, high")]
    [InlineData("""{ "when": { "min_size_kb": "10 MB" } }""", "whole number of KB")]
    [InlineData("""{ "when": { "subject_contains": [] } }""", "is empty")]
    [InlineData("""{ "when": { "subject_contains": [""] } }""", "is a text")]
    [InlineData("""{ "when": {}, "when": {} }""", "this is none")]
    [InlineData("""{ "do": { "move_to": "Luz" } }""", "names no folder of the mailbox, nor one that can be made: Luz. The folders are: Facturas")]
    [InlineData("""{ "do": { "move_to": "(a folder no longer there)" } }""", "names no folder of the mailbox")]
    public void WhatIsNoRule_IsRefused_NamingWhatIsWrong(string content, string said)
    {
        Parse(content).TryGetValue(out _, out var error).ShouldBeFalse();
        error!.ErrorCode.ShouldBe(ToolError.Codes.InvalidArgument);
        error.Message.ShouldContain(said);
    }

    // As Outlook has them, in capitals, they would not be found by whoever edits the file as they wrote it.
    [Fact]
    public void APartOfAnAddress_IsInSmallLetters()
    {
        Parse("""{ "when": { "from_contains": "@Iberdrola.ES" } }""").TryGetValue(out var read, out var error).ShouldBeTrue(error?.Message);

        read!.Conditions!.Single().Values.ShouldBe(["@iberdrola.es"]);
    }

    // Its person's own, made in Outlook, which another change of the rule leaves as it is.
    [Fact]
    public void APartNoAddressHas_ThatTheRuleHadAlready_IsKept()
    {
        var rule = new MailRule("r-1", "Ana", 1, IsOn: true) { When = [new RuleTerm("from_contains", ["ana lópez"])], Do = [new RuleTerm("mark_read", ["true"])] };

        Parse(Write(rule), rule).TryGetValue(out var read, out var error).ShouldBeTrue(error?.Message);

        read!.Conditions!.Single().Values.ShouldBe(["ana lópez"]);
    }

    // One a folder of which is gone can be written back, to be turned off.
    [Fact]
    public void AFolderNoLongerThere_IsToldSo_AndReadBackAsWhatItWas()
    {
        var rule = new MailRule("r-1", "Luz", 1, IsOn: true) { Do = [new RuleTerm("move_to", ["f-gone"])] };

        JsonNode.Parse(Write(rule))!["do"]!["move_to"]!.GetValue<string>().ShouldBe(RuleFile.FolderGone);

        Parse(Write(rule), rule).TryGetValue(out var read, out var error).ShouldBeTrue(error?.Message);
        read!.Actions!.Single().Values.ShouldBe(["f-gone"]);
    }

    [Fact]
    public void WhatOutlookSaysOfARule_IsTold_AndNotWritten()
    {
        var rule = new MailRule("r-1", "Luz", 1, IsOn: true)
        {
            Do = [new RuleTerm("delete", ["true"])], IsInError = true, IsReadOnly = true, Unknown = ["actions.playSound"]
        };

        var written = JsonNode.Parse(Write(rule))!;

        (written["in_error"]!.GetValue<bool>(), written["read_only"]!.GetValue<bool>(), written["only_in_outlook"]![0]!.GetValue<string>())
            .ShouldBe((true, true, "actions.playSound"));
        Parse(Write(rule)).TryGetValue(out _, out var error).ShouldBeTrue(error?.Message);
    }

    [Fact]
    public void InWords_ARuleSaysWhatItRunsOn_AndWhatItDoes()
    {
        var rule = new MailRule("r-1", "Luz", 1, IsOn: true)
        {
            When = [new RuleTerm("subject_contains", ["factura", "recibo"]), new RuleTerm("from", ["a@example.com", "b@example.com"])],
            Unless = [new RuleTerm("to_me", ["true"]), new RuleTerm("importance", ["high"])],
            Do = [new RuleTerm("stop", ["true"]), new RuleTerm("move_to", ["f-2"]), new RuleTerm("categories", ["Casa", "Luz"])]
        };

        RuleWords.Of(rule, _ => "Facturas/Luz").ShouldBe(new RuleWords(
            "it is from a@example.com or b@example.com, and its subject has \"factura\" or \"recibo\"",
            "it is marked of high importance, or it is to this address",
            "moves it to Facturas/Luz, puts it in the category \"Casa\" and \"Luz\", lets no later rule run on it"));
        RuleWords.Of(rule with { When = [], Unless = [], Unknown = ["actions.playSound"] }, _ => "x").Sentence
            .ShouldBe("always: every message that arrives; then: moves it to x, puts it in the category \"Casa\" and \"Luz\", lets no later rule run on it, "
                      + "and has what only Outlook tells: actions.playSound");
    }
}