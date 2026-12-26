using Domain.DTOs.Channel;
using Domain.DTOs.Sugary;
using Domain.Security;
using Domain.Security.Signing;
using Domain.Tools.HomeAssistant.Vfs;
using Domain.Tools.Sugary.Watches;
using Domain.Tools.Watches;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Watches;

// The exact text a watch is described by and its digest, for both engines, from both ends: the agent signs it as the
// write leaves, the server recomputes it from what it keeps when the watch fires. Delegations already stored verify
// against these bytes, so a change here makes every watch written before it fire for nobody.
public class WatchDelegationFormTests
{
    private const string Prompt = "Mira \\\"esto\\\" — it's < 70 & falling 🩸\\nTell her.";

    private const string Written =
        "\"Mira \\u0022esto\\u0022 \\u2014 it\\u0027s \\u003C 70 \\u0026 falling \\uD83E\\uDE78\\nTell her.\"";

    private static string Home(string deliverTo) => """
        {"name":"Low","triggers":[{"trigger":"numeric_state","entity_id":"sensor.x","below":70}],
         "effects":[{"kind":"prompt","prompt":"%PROMPT%"},
                    {"kind":"announce","text":"Low","target":{"all":true}},
                    {"kind":"actions","actions":[{"action":"light.turn_on"}]},
                    {"kind":"prompt","prompt":"Second"}]%DELIVERY%}
        """.Replace("%PROMPT%", Prompt).Replace("%DELIVERY%", deliverTo);

    private static string Glucose(string deliverTo) => """
        {"name":"Low","triggers":[{"trigger":"glucose","below":70}],
         "effects":[{"kind":"prompt","prompt":"%PROMPT%"},{"kind":"announce","text":"Low"},{"kind":"prompt","prompt":"Second"}]%DELIVERY%}
        """.Replace("%PROMPT%", Prompt).Replace("%DELIVERY%", deliverTo);

    private static readonly ConversationContext _onTelegram =
        new("jonas", "conv-1", "fran", new ReplyTarget("telegram", "conv-1"));

    private static readonly ConversationContext _onVoice =
        new("jonas", "conv-1", "fran", new ReplyTarget("voice", "conv-1", "kitchen-01"));

    private static readonly ConversationContext _onAPage =
        ConversationContext.OutsideATurnOf("jonas", IdentityClaims.Person("fran", "household", AppChannels.Apps, ["member"]));

    // What the file names, whose write it is, what the watch it replaces delivered to, and the delivery and digest signed.
    private static readonly IReadOnlyDictionary<string, (string Named, ConversationContext Writer, string? Kept, string DeliverTo, string Digest)>
        _writes = new Dictionary<string, (string, ConversationContext, string?, string, string)>
        {
            ["the file's own delivery"] = (""","deliverTo":["telegram","voice:office-01"]""", _onVoice, ""","deliverTo":["signalr"]""",
                """["telegram","voice:office-01"]""", "VGPM3Cx291Ze3sGadButjBwd-O4kxJHTcXlJO23RTtY"),
            ["the writer's channel"] = ("", _onTelegram, null, """["telegram"]""", "2flX2N_znO1hKqzyXMuPnYW9TXhMNwMdtNrhacIebrI"),
            ["the writer's satellite"] = ("", _onVoice, null, """["voice:kitchen-01"]""", "2_z7u1iez7Vb-CXEhnJtdOmESN3hNtzX8alJakwr304"),
            ["the replaced watch's"] = ("", _onVoice, ""","deliverTo":["signalr"]""", """["signalr"]""", "5J-LnD6tQ6_GSs7dfXRiF0kCCJ4rFHqDwzz8m-shEcs"),
            ["the writer's, replacing one naming none"] = ("", _onVoice, "", """["voice:kitchen-01"]""", "2_z7u1iez7Vb-CXEhnJtdOmESN3hNtzX8alJakwr304"),
            ["the writer's, for an empty list"] = (""","deliverTo":[]""", _onTelegram, null, """["telegram"]""", "2flX2N_znO1hKqzyXMuPnYW9TXhMNwMdtNrhacIebrI"),
            ["none, for a page"] = ("", _onAPage, null, "null", "7iF_hup0JpbqLwYv90hjlNBO1w1cDclYg8slLRdXboE")
        };

    public static IEnumerable<object[]> Writes() => _writes.Keys.SelectMany(IEnumerable<object[]> (delivery) =>
        [[HaWatchFileSystem.Name, delivery], [SugaryWatchFileSystem.Name, delivery]]);

    private static string Described(string deliverTo) =>
        $$"""{"agentId":"jonas","prompts":[{{Written}},"Second"],"deliverTo":{{deliverTo}}}""";

    [Theory]
    [MemberData(nameof(Writes))]
    public void AWrite_IsSignedAsTheseBytes(string filesystem, string delivery)
    {
        var (named, writer, kept, deliverTo, digest) = _writes[delivery];
        Func<string, string> file = filesystem == HaWatchFileSystem.Name ? Home : Glucose;

        var signed = DelegatedWrites.Of(
            filesystem, "/low/watch.json", file(named), kept is null ? null : file(kept), writer, TimeZoneInfo.Utc).ShouldNotBeNull();

        signed.Kind.ShouldBe("watch");
        signed.Id.ShouldBe("low");
        signed.Description.ShouldBe(Described(deliverTo));
        signed.Digest.ShouldBe(digest);
    }

    [Theory]
    [InlineData("telegram", "2flX2N_znO1hKqzyXMuPnYW9TXhMNwMdtNrhacIebrI")]
    [InlineData(null, "7iF_hup0JpbqLwYv90hjlNBO1w1cDclYg8slLRdXboE")]
    public void AStoredWatch_IsDescribedAsTheseBytes(string? deliverTo, string digest)
    {
        IReadOnlyList<string>? delivery = deliverTo is null ? null : [deliverTo];
        var spec = HaWatchSpec.Parse(Home("")) with { DeliverTo = delivery };
        var home = WatchDelegation.Of(new HaWatch(
            "low", spec, new HaWatchMetadata("jonas", spec.Effects, false, delivery, "fran", DateTimeOffset.UnixEpoch), null));
        var glucose = GlucoseWatchDelegation.Of(new StoredGlucoseWatch
        {
            Id = "low", SubjectUserId = "fran", WriterUserId = "fran", AgentId = "jonas",
            Spec = GlucoseWatchSpec.Parse(Glucose("")).ToJson(), DeliverTo = delivery
        });

        home.ShouldBe(glucose);
        home.Kind.ShouldBe("watch");
        home.Id.ShouldBe("low");
        home.Description.ShouldBe(Described(deliverTo is null ? "null" : $"[\"{deliverTo}\"]"));
        home.Digest.ShouldBe(digest);
    }
}