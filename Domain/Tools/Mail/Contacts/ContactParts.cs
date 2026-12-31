using System.Globalization;
using Domain.DTOs.Mail;
using Domain.DTOs.Tables;

namespace Domain.Tools.Mail.Contacts;

// What a contact is read and written in. Each is a part of its file under contacts/ and a column of the table by the same
// name.
public static class ContactParts
{
    public const string Name = "name";
    public const string Emails = "emails";
    public const string Company = "company";

    // What a postal address says, in the order its values have.
    public static IReadOnlyList<string> OfAnAddress { get; } = ["street", "postal_code", "city", "region", "country"];

    public static IReadOnlyList<ContactPartKind> All { get; } =
    [
        new(Name, ContactValue.Text, "how they are listed"),
        new("given_name", ContactValue.Text, "their first name"),
        new("middle_name", ContactValue.Text, "their middle name"),
        new("surname", ContactValue.Text, "their family names"),
        new("nickname", ContactValue.Text, "what they are called"),
        new("title", ContactValue.Text, "as Dr."),
        new("suffix", ContactValue.Text, "as Jr."),
        new(Emails, ContactValue.Emails, "their mail addresses"),
        new("mobile", ContactValue.Text, "their mobile phone"),
        new("home_phones", ContactValue.Several, "their phones at home"),
        new("work_phones", ContactValue.Several, "their phones at work"),
        new("chat_addresses", ContactValue.Several, "where they are written to in a chat"),
        new(Company, ContactValue.Text, "whom they work for, or the company itself"),
        new("department", ContactValue.Text, "where in it"),
        new("job_title", ContactValue.Text, "as what"),
        new("profession", ContactValue.Text, "their trade"),
        new("office", ContactValue.Text, "where their desk is"),
        new("manager", ContactValue.Text, "whom they answer to"),
        new("assistant", ContactValue.Text, "who assists them"),
        new("home_address", ContactValue.Address, "where they live"),
        new("work_address", ContactValue.Address, "where they work"),
        new("other_address", ContactValue.Address, "another address of theirs"),
        new("birthday", ContactValue.Day, "a day, as 1990-05-01"),
        new("partner", ContactValue.Text, "whom they live with"),
        new("children", ContactValue.Several, "their children"),
        new("website", ContactValue.Text, "their page"),
        new("notes", ContactValue.Text, "what else its person noted of them"),
        new("categories", ContactValue.Several, "the categories they are in")
    ];

    // What a reader knows it by.
    public static string LabelOf(MailContact contact) =>
        new[] { Name, Company, Emails, "notes" }.SelectMany(contact.Of).Select(value => value.Trim()).FirstOrDefault(value => value.Length > 0) ?? "contact";

    // A part as one cell of the table.
    public static object? Cell(ContactPartKind kind, MailContact contact) => (kind.Takes, contact.Of(kind.Name)) switch
    {
        (_, []) => null,
        (ContactValue.Day, [var day, ..]) => DateOnly.ParseExact(day, ContactFile.DayFormat, CultureInfo.InvariantCulture),
        (ContactValue.Address, var says) => string.Join(", ", says.Where(part => part.Length > 0)),
        (_, var values) => string.Join("; ", values)
    };
}

public enum ContactValue
{
    Text,
    Several,
    Emails,

    // A postal one.
    Address,
    Day
}

public sealed record ContactPartKind(string Name, ContactValue Takes, string Says)
{
    public ColumnType Column => Takes == ContactValue.Day ? ColumnType.Date : ColumnType.Text;
}