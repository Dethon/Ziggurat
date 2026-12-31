using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Domain.Contracts;
using Domain.DTOs.Mail;
using Domain.Tools.Mail.Rules;

namespace McpServerMail.Outlook;

// The rules of one Outlook mailbox, all of which run on its inbox.
public sealed class OutlookRules(GraphCalls graph) : IMailRules
{
    private const string At = "me/mailFolders/inbox/messageRules";

    public async Task<IReadOnlyList<MailRule>> AllAsync(CancellationToken ct)
    {
        var rules = new List<MailRule>();
        for (var at = At; at is not null;)
        {
            var answer = (await graph.AskAsync([new GraphCall(at)], ct))[0];
            var page = answer.IsSuccess ? answer.As<GraphPage<GraphRule>>() : throw OutlookMailbox.Unavailable(answer);
            rules.AddRange((page.Value ?? []).Select(rule => rule.AsRule()));
            at = page.NextLink;
        }

        return rules;
    }

    public Task<RuleAnswer> MakeAsync(MailRule rule, CancellationToken ct) =>
        AskAsync(new GraphCall(At) { Method = HttpMethod.Post, Body = GraphRule.Written(was: null, rule), Makes = true, Once = true }, ct);

    public Task<RuleAnswer> ChangeAsync(MailRule was, MailRule rule, CancellationToken ct) =>
        AskAsync(new GraphCall(AtOf(rule.Id)) { Method = HttpMethod.Patch, Body = GraphRule.Written(was, rule), Makes = true }, ct);

    public Task<RuleAnswer> RemoveAsync(string id, CancellationToken ct) => AskAsync(new GraphCall(AtOf(id)) { Method = HttpMethod.Delete }, ct);

    private static string AtOf(string id) => $"{At}/{Uri.EscapeDataString(id)}";

    private async Task<RuleAnswer> AskAsync(GraphCall call, CancellationToken ct)
    {
        var answer = (await graph.AskAsync([call], ct))[0];
        return answer.WasTurnedAway ? new RuleAnswer(ChangeEnd.NotNow)
            : answer.IsSuccess ? new RuleAnswer(ChangeEnd.Done, call.Method == HttpMethod.Delete ? null : answer.As<GraphRule>().AsRule())
            : new RuleAnswer(OutlookMailbox.EndOf(answer), Code: answer.Code);
    }
}

internal sealed record GraphRule(
    string Id, string? DisplayName, int? Sequence, bool? IsEnabled, bool? HasError, bool? IsReadOnly, JsonElement? Conditions,
    JsonElement? Exceptions, JsonElement? Actions)
{
    private const string Size = "withinSizeRange";

    // Each term (RuleTerms) by Outlook's own name for it. The two of a size are one thing there.
    private static readonly IReadOnlyDictionary<string, string> _conditions = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["from"] = "fromAddresses", ["to"] = "sentToAddresses", ["from_contains"] = "senderContains", ["to_contains"] = "recipientContains",
        ["subject_contains"] = "subjectContains", ["body_contains"] = "bodyContains", ["subject_or_body_contains"] = "bodyOrSubjectContains",
        ["header_contains"] = "headerContains", ["categories"] = "categories", ["has_attachments"] = "hasAttachments",
        ["importance"] = "importance", ["sensitivity"] = "sensitivity", ["flagged_for"] = "messageActionFlag", ["to_me"] = "sentToMe",
        ["only_to_me"] = "sentOnlyToMe", ["cc_me"] = "sentCcMe", ["to_or_cc_me"] = "sentToOrCcMe", ["not_to_me"] = "notSentToMe",
        ["is_automatic_reply"] = "isAutomaticReply", ["is_automatic_forward"] = "isAutomaticForward",
        ["is_meeting_request"] = "isMeetingRequest", ["is_meeting_response"] = "isMeetingResponse",
        ["is_delivery_failure"] = "isNonDeliveryReport", ["is_read_receipt"] = "isReadReceipt", ["is_signed"] = "isSigned",
        ["is_encrypted"] = "isEncrypted", ["is_voicemail"] = "isVoicemail", ["is_approval_request"] = "isApprovalRequest",
        ["is_restricted"] = "isPermissionControlled"
    };

    private static readonly IReadOnlyDictionary<string, string> _actions = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["move_to"] = "moveToFolder", ["copy_to"] = "copyToFolder", ["delete"] = "delete", ["mark_read"] = "markAsRead",
        ["importance"] = "markImportance", ["categories"] = "assignCategories", ["stop"] = "stopProcessingRules",
        ["forward_to"] = "forwardTo", ["forward_as_attachment_to"] = "forwardAsAttachmentTo", ["redirect_to"] = "redirectTo",
        ["delete_for_good"] = "permanentDelete"
    };

    // Every term there is, so that one added without its name here is a failing test and not a condition nobody applies.
    internal static IEnumerable<string> Named => _conditions.Keys.Concat([RuleTerms.MinSize, RuleTerms.MaxSize]).Concat(_actions.Keys);

    [JsonIgnore]
    private IEnumerable<(string Part, JsonElement? Said, IReadOnlyDictionary<string, string> Names)> Parts =>
        [("conditions", Conditions, _conditions), ("exceptions", Exceptions, _conditions), ("actions", Actions, _actions)];

    public MailRule AsRule() => new(Id, DisplayName ?? "", Sequence ?? 0, IsEnabled ?? false)
    {
        When = Terms(Conditions, _conditions, RuleTerms.Conditions),
        Unless = Terms(Exceptions, _conditions, RuleTerms.Conditions),
        Do = Terms(Actions, _actions, RuleTerms.Actions),
        Unknown =
        [
            .. from part in Parts
            from said in Said(part.Said)
            where said.Name != Size && !part.Names.Values.Contains(said.Name)
            select $"{part.Part}.{said.Name}"
        ],
        IsInError = HasError ?? false,
        IsReadOnly = IsReadOnly ?? false
    };

    // What of it is another than it was, or all of it. What a rule no longer has is said to be nothing, since a part left
    // out may be read as left alone.
    public static JsonObject Written(MailRule? was, MailRule rule)
    {
        var written = new JsonObject();
        if (was?.Name != rule.Name)
        {
            written["displayName"] = rule.Name;
        }

        if (was?.Order != rule.Order)
        {
            written["sequence"] = rule.Order;
        }

        if (was?.IsOn != rule.IsOn)
        {
            written["isEnabled"] = rule.IsOn;
        }

        foreach (var (part, before, now, names, kinds) in new[]
                 {
                     ("conditions", was?.When, rule.When, _conditions, RuleTerms.Conditions),
                     ("exceptions", was?.Unless, rule.Unless, _conditions, RuleTerms.Conditions),
                     ("actions", was?.Do, rule.Do, _actions, RuleTerms.Actions)
                 })
        {
            var said = Written(now, names, kinds);
            var had = Written(before ?? [], names, kinds);
            if (JsonNode.DeepEquals(said, had))
            {
                continue;
            }

            foreach (var gone in had.Select(one => one.Key).Where(name => !said.ContainsKey(name)).ToList())
            {
                said[gone] = null;
            }

            written[part] = said;
        }

        return written;
    }

    private static JsonObject Written(IReadOnlyList<RuleTerm> terms, IReadOnlyDictionary<string, string> names, IReadOnlyList<RuleTermKind> kinds)
    {
        var written = new JsonObject(
            from kind in kinds
            from term in terms
            where term.Name == kind.Name && names.ContainsKey(kind.Name)
            select KeyValuePair.Create(names[kind.Name], Written(kind, term)));
        var (least, most) = (SizeOf(terms, RuleTerms.MinSize), SizeOf(terms, RuleTerms.MaxSize));
        if (least is not null || most is not null)
        {
            // Both are asked for, and a rule that names one is of any size on the other side.
            written[Size] = new JsonObject { ["minimumSize"] = least ?? 0, ["maximumSize"] = most ?? int.MaxValue };
        }

        return written;
    }

    private static int? SizeOf(IReadOnlyList<RuleTerm> terms, string name) =>
        terms.FirstOrDefault(term => term.Name == name) is { } term ? int.Parse(term.Values[0], CultureInfo.InvariantCulture) : null;

    private static JsonNode? Written(RuleTermKind kind, RuleTerm term) => kind.Takes switch
    {
        RuleValue.Flag => true,
        RuleValue.OneOf or RuleValue.Folder => term.Values[0],
        RuleValue.People => new JsonArray([.. term.Values.Select(address => new JsonObject { ["emailAddress"] = new JsonObject { ["address"] = address } })]),
        _ => new JsonArray([.. term.Values.Select(value => (JsonNode)value)])
    };

    private static IReadOnlyList<RuleTerm> Terms(JsonElement? part, IReadOnlyDictionary<string, string> names, IReadOnlyList<RuleTermKind> kinds)
    {
        var said = Said(part).ToDictionary(one => one.Name, one => one.Value, StringComparer.Ordinal);
        return
        [
            .. from kind in kinds
            where names.ContainsKey(kind.Name) && said.ContainsKey(names[kind.Name])
            select new RuleTerm(kind.Name, ValuesOf(kind, said[names[kind.Name]])),
            .. said.TryGetValue(Size, out var size)
                ? new[] { (Name: RuleTerms.MinSize, Of: "minimumSize", Any: 0), (Name: RuleTerms.MaxSize, Of: "maximumSize", Any: int.MaxValue) }
                    .Where(side => size.TryGetProperty(side.Of, out var kilobytes) && kilobytes.TryGetInt32(out var of) && of != side.Any)
                    .Select(side => new RuleTerm(side.Name, [size.GetProperty(side.Of).GetRawText()]))
                : []
        ];
    }

    // What a rule has of a part: Outlook may name all it could have, those it has not as nothing, false or none.
    private static IEnumerable<JsonProperty> Said(JsonElement? part) =>
        part is { ValueKind: JsonValueKind.Object } said
            ? said.EnumerateObject().Where(one => !one.Name.StartsWith('@') && one.Value.ValueKind switch
            {
                JsonValueKind.Null or JsonValueKind.False => false,
                JsonValueKind.Array => one.Value.GetArrayLength() > 0,
                JsonValueKind.String => one.Value.GetString()!.Length > 0,
                _ => true
            })
            : [];

    private static IReadOnlyList<string> ValuesOf(RuleTermKind kind, JsonElement value) => kind.Takes switch
    {
        RuleValue.Flag => ["true"],
        RuleValue.People => [.. value.EnumerateArray().Select(one => one.GetProperty("emailAddress").GetProperty("address").GetString() ?? "")],
        _ => value.ValueKind == JsonValueKind.Array ? [.. value.EnumerateArray().Select(one => one.GetString() ?? "")] : [value.GetString() ?? ""]
    };
}