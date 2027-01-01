using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs.Mail;
using Domain.Tools.Mail.Contacts;

namespace McpServerMail.Outlook;

// The contacts of one Outlook mailbox.
public sealed class OutlookContacts(GraphCalls graph) : IMailContacts
{
    private const string At = "me/contacts";
    private const string Folders = "me/contactFolders";
    private const int PageSize = 250;

    // Outlook lists those of its own folder of contacts alone, and those of each folder a person made by itself.
    public async Task<IReadOnlyList<MailContact>> AllAsync(CancellationToken ct)
    {
        var found = new Dictionary<string, MailContact>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        IReadOnlyList<(string Contacts, string Folders)> places = [(At, Folders)];
        while (places.Count > 0)
        {
            foreach (var contact in await PagesAsync<JsonElement>([.. places.Select(place => $"{place.Contacts}?{GraphContact.Asked}&$top={PageSize}")], ct))
            {
                var read = GraphContact.AsContact(contact);
                found[read.Id] = read;
            }

            places =
            [
                .. (await PagesAsync<GraphContactFolder>([.. places.Select(place => $"{place.Folders}?$select=id")], ct))
                    .Where(folder => seen.Add(folder.Id))
                    .Select(folder => $"{Folders}/{Uri.EscapeDataString(folder.Id)}")
                    .Select(at => ($"{at}/contacts", $"{at}/childFolders"))
            ];
        }

        return [.. found.Values];
    }

    public Task<ContactAnswer> MakeAsync(MailContact contact, CancellationToken ct) =>
        AskAsync(new GraphCall(At) { Method = HttpMethod.Post, Body = GraphContact.Written(new MailContact(""), contact), Makes = true, Once = true }, ct);

    public Task<ContactAnswer> ChangeAsync(MailContact was, MailContact contact, CancellationToken ct) =>
        AskAsync(new GraphCall(AtOf(was.Id)) { Method = HttpMethod.Patch, Body = GraphContact.Written(was, contact), Makes = true }, ct);

    // One removed is thrown away, and removed again is gone for good, where its person would look for it.
    public Task<ContactAnswer> RemoveAsync(string id, CancellationToken ct) =>
        AskAsync(new GraphCall(AtOf(id)) { Method = HttpMethod.Delete, Once = true }, ct);

    private static string AtOf(string id) => $"{At}/{Uri.EscapeDataString(id)}";

    private async Task<ContactAnswer> AskAsync(GraphCall call, CancellationToken ct)
    {
        var answer = (await graph.AskAsync([call], ct))[0];
        return answer.WasTurnedAway ? new ContactAnswer(ChangeEnd.NotNow)
            : answer.IsSuccess ? new ContactAnswer(ChangeEnd.Done, call.Method == HttpMethod.Delete ? null : GraphContact.AsContact(answer.Body))
            : new ContactAnswer(OutlookMailbox.EndOf(answer), Code: answer.Code);
    }

    // Everything these list, each to its last page.
    private async Task<IReadOnlyList<T>> PagesAsync<T>(IReadOnlyList<string> addresses, CancellationToken ct)
    {
        var all = new List<T>();
        for (var left = addresses; left.Count > 0;)
        {
            var pages = (await graph.AskAsync([.. left.Select(at => new GraphCall(at))], ct))
                .Select(answer => answer.IsSuccess ? answer.As<GraphPage<T>>() : throw OutlookMailbox.Unavailable(answer))
                .ToList();
            all.AddRange(pages.SelectMany(page => page.Value ?? []));
            left = [.. pages.Select(page => page.NextLink).OfType<string>()];
        }

        return all;
    }
}

internal sealed record GraphContactFolder(string Id);

internal static class GraphContact
{
    // Written at this time of the day, a birthday is that day wherever it is read.
    private const string AtMidday = "T11:59:00Z";

    // Each part (ContactParts) by Outlook's own name for it.
    private static readonly IReadOnlyDictionary<string, string> _names = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["name"] = "displayName", ["given_name"] = "givenName", ["middle_name"] = "middleName", ["surname"] = "surname", ["nickname"] = "nickName",
        ["title"] = "title", ["suffix"] = "generation", ["emails"] = "emailAddresses", ["mobile"] = "mobilePhone", ["home_phones"] = "homePhones",
        ["work_phones"] = "businessPhones", ["chat_addresses"] = "imAddresses", ["company"] = "companyName", ["department"] = "department",
        ["job_title"] = "jobTitle", ["profession"] = "profession", ["office"] = "officeLocation", ["manager"] = "manager",
        ["assistant"] = "assistantName", ["home_address"] = "homeAddress", ["work_address"] = "businessAddress", ["other_address"] = "otherAddress",
        ["birthday"] = "birthday", ["partner"] = "spouseName", ["children"] = "children", ["website"] = "businessHomePage",
        ["notes"] = "personalNotes", ["categories"] = "categories"
    };

    // In the order of ContactParts.OfAnAddress.
    private static readonly IReadOnlyList<string> _ofAnAddress = ["street", "postalCode", "city", "state", "countryOrRegion"];

    // Every part there is, so that one added without its name here is a failing test and not one silently lost.
    public static IEnumerable<string> Named => _names.Keys;

    public static string Asked { get; } = $"$select={string.Join(',', _names.Values)}";

    public static MailContact AsContact(JsonElement said) => new(said.GetProperty("id").GetString()!)
    {
        Parts =
        [
            .. from kind in ContactParts.All
            where said.TryGetProperty(_names[kind.Name], out _)
            let values = ValuesOf(kind, said.GetProperty(_names[kind.Name]))
            where values.Count > 0
            select new ContactPart(kind.Name, values)
        ]
    };

    // What of it is another than it was, and its name: left out, Outlook makes one up of the rest (as documented).
    public static JsonObject Written(MailContact was, MailContact contact) => new(
        from kind in ContactParts.All
        let now = contact.Of(kind.Name)
        where !now.SequenceEqual(was.Of(kind.Name)) || kind.Name == ContactParts.Name && now.Count > 0
        select KeyValuePair.Create(_names[kind.Name], Written(kind, now, ContactParts.LabelOf(contact))));

    private static JsonNode? Written(ContactPartKind kind, IReadOnlyList<string> values, string called) => kind.Takes switch
    {
        ContactValue.Several => new JsonArray([.. values.Select(value => (JsonNode)value)]),
        ContactValue.Emails => new JsonArray([.. values.Select(value => new JsonObject { ["address"] = value, ["name"] = called })]),
        // Whole, since an address is taken in place of the one there was.
        ContactValue.Address => new JsonObject(_ofAnAddress.Select((part, at) =>
            KeyValuePair.Create(part, values.ElementAtOrDefault(at) is { Length: > 0 } says ? (JsonNode?)says : null))),
        _ when values.Count == 0 => null,
        ContactValue.Day => $"{values[0]}{AtMidday}",
        _ => values[0]
    };

    // As ContactFile reads them back.
    private static IReadOnlyList<string> ValuesOf(ContactPartKind kind, JsonElement said) => kind.Takes switch
    {
        ContactValue.Address => _ofAnAddress
            .Select(part => said.ValueKind == JsonValueKind.Object && said.TryGetProperty(part, out var says) ? TextOf(says) : "")
            .ToList() is var parts && parts.Any(part => part.Length > 0) ? parts : [],
        ContactValue.Several or ContactValue.Emails => said.ValueKind != JsonValueKind.Array ? []
            :
            [
                .. said.EnumerateArray()
                    .Select(one => one.ValueKind == JsonValueKind.Object ? one.TryGetProperty("address", out var address) ? TextOf(address) : "" : TextOf(one))
                    .Where(value => value.Length > 0)
            ],
        ContactValue.Day => said.ValueKind == JsonValueKind.String && said.TryGetDateTimeOffset(out var day)
            ? [day.UtcDateTime.ToString(ContactFile.DayFormat, CultureInfo.InvariantCulture)]
            : [],
        _ => TextOf(said) is { Length: > 0 } text ? [text] : []
    };

    private static string TextOf(JsonElement said) => said.ValueKind == JsonValueKind.String ? said.GetString()!.ReplaceLineEndings("\n").Trim() : "";
}