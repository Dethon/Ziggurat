using Domain.DTOs.Mail;
using Domain.Tools;
using Domain.Tools.Mail;
using Domain.Tools.Mail.Contacts;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Mail;

public class ContactFileTests
{
    private static MailContact Whole { get; } = new("")
    {
        Parts =
        [
            .. ContactParts.All.Select(kind => new ContactPart(kind.Name, kind.Takes switch
            {
                ContactValue.Address => ["Calle Mayor 1", "", "Madrid", "", "España"],
                ContactValue.Day => ["1990-05-01"],
                ContactValue.Emails => ["ana@example.com"],
                ContactValue.Several => ["uno", "a \"b\""],
                _ => ["é\nx"]
            }))
        ]
    };

    [Fact]
    public void EveryPart_IsReadBackAsItIsWritten()
    {
        ContactFile.Parse(ContactFile.Write(Whole)).TryGetValue(out var read, out var error).ShouldBeTrue(error?.Message);

        read!.Parts.Select(part => part.Name).ShouldBe(ContactParts.All.Select(kind => kind.Name));
        ContactFile.Write(read).ShouldBe(ContactFile.Write(Whole));
    }

    [Fact]
    public void TheExample_IsAContact() => ContactFile.Parse(ContactFile.Example).TryGetValue(out _, out var error).ShouldBeTrue(error?.Message);

    [Fact]
    public void APartWithNothingInIt_IsNotThere()
    {
        ContactFile.Parse("""
            { "name": " Ana ", "emails": "Ana <ana@example.com>", "mobile": null, "notes": "", "home_phones": [], "children": [""],
              "home_address": { "city": " " }, "birthday": "", }
            """).TryGetValue(out var read, out var error).ShouldBeTrue(error?.Message);

        read!.Parts.Select(part => $"{part.Name}: {string.Join('|', part.Values)}").ShouldBe(["name: Ana", "emails: ana@example.com"]);
    }

    [Theory]
    [InlineData("""x""", "this is none")]
    [InlineData("""[]""", "one JSON object")]
    [InlineData("""{ "phone": "1" }""", "A contact has no 'phone'. It has name, given_name")]
    [InlineData("""{ "mobile": 600 }""", "'mobile' is a text")]
    [InlineData("""{ "home_phones": [1] }""", "'home_phones' is a text, or several")]
    [InlineData("""{ "emails": ["ana@example.com", "ana"] }""", "'ana' is none")]
    [InlineData("""{ "birthday": "1 May 1990" }""", "'birthday' is a day, as 1990-05-01")]
    [InlineData("""{ "home_address": "Calle Mayor 1" }""", "'home_address' is an object of street, postal_code, city, region, country")]
    [InlineData("""{ "home_address": { "zip": "1" } }""", "'home_address' is an object of")]
    [InlineData("""{ "name": "a", "name": "b" }""", "this is none")]
    public void WhatIsNoContact_IsRefused_NamingWhatIsWrong(string content, string said)
    {
        ContactFile.Parse(content).TryGetValue(out _, out var error).ShouldBeFalse();
        error!.ErrorCode.ShouldBe(ToolError.Codes.InvalidArgument);
        error.Message.ShouldContain(said);
    }

    [Theory]
    [InlineData("Ana García ~c41f.json", 5235)]
    [InlineData("~C41F", 5235)]
    [InlineData("Ana García.json", null)]
    [InlineData("Ana~c41f.json", null)]
    [InlineData("Ana ~k41f.json", null)]
    public void AContactsFile_IsFoundByItsKeyAlone(string name, int? number) => MailNames.ContactIn(name).ShouldBe(number);

    [Fact]
    public void AContactsFile_IsCalledAsTheyAre_WithNothingAPathWouldRead() =>
        MailNames.ContactSegment(5235, "Ana/García ~c1 *").ShouldBe("Ana García c1 ~c41f.json");
}