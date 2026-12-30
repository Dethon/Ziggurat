using Domain.Apps;
using Domain.DTOs.Channel;
using Shouldly;

namespace Tests.Unit.Domain.Apps;

// Which built app a request is for, read from its Host alone: the label under the apps domain is
// `<slug>-<id>` for the published app, `<slug>-<id>-preview` for its shared working files and that with a
// conversation's name after it for that conversation's; only the id and the name decide, so a renamed
// app's old links still open it.
public class AppOriginTests
{
    private const string Domain = "apps.example";

    [Theory]
    [InlineData("glucose-today-k3x9p2.apps.example", "k3x9p2", false)]
    [InlineData("glucose-today-k3x9p2-preview.apps.example", "k3x9p2", true)]
    [InlineData("GLUCOSE-TODAY-K3X9P2.Apps.Example", "k3x9p2", false)]
    [InlineData("glucose-today-k3x9p2.apps.example:8443", "k3x9p2", false)]
    [InlineData("glucose-today-k3x9p2.apps.example.", "k3x9p2", false)]
    // A slug that itself ends in -preview, or carries a six-character part, is still read by the id.
    [InlineData("my-preview-k3x9p2.apps.example", "k3x9p2", false)]
    [InlineData("my-preview-k3x9p2-preview.apps.example", "k3x9p2", true)]
    [InlineData("abcdef-k3x9p2.apps.example", "k3x9p2", false)]
    [InlineData("a-b-c-k3x9p2-preview.apps.example", "k3x9p2", true)]
    public void ALabelUnderTheAppsDomain_IsReadByItsId(string host, string id, bool preview)
    {
        var origin = AppOrigin.Parse(host, Domain);

        origin.ShouldNotBeNull();
        origin.Id.ShouldBe(id);
        origin.Preview.ShouldBe(preview);
    }

    [Theory]
    [InlineData("glucose-today-k3x9p2-preview-hq2m0ab.apps.example", "k3x9p2", "hq2m0ab")]
    [InlineData("my-preview-k3x9p2-preview-hq2m0ab.apps.example", "k3x9p2", "hq2m0ab")]
    [InlineData("glucose-today-k3x9p2-preview.apps.example", "k3x9p2", null)]
    // Its last part is an id, which no name is as short as.
    [InlineData("my-preview-hq2m0a.apps.example", "hq2m0a", null)]
    public void APreviewsLabel_NamesWhoseItIs(string host, string id, string? copy)
    {
        var origin = AppOrigin.Parse(host, Domain).ShouldNotBeNull();

        (origin.Id, origin.Copy).ShouldBe((id, copy));
    }

    [Theory]
    [InlineData("glucose-today-k3x9p2-hq2m0ab.apps.example")]
    [InlineData("glucose-today-k3x9p2-preview-a1b2c3d.apps.example")]
    [InlineData("glucose-today-k3x9p2-preview-hq2m0abc.apps.example")]
    [InlineData("k3x9p2.apps.example")]
    [InlineData("-k3x9p2.apps.example")]
    [InlineData("glucose-today.apps.example")]
    [InlineData("glucose-today-k3x9p2x.apps.example")]
    [InlineData("glucose-today-k3x9p.apps.example")]
    [InlineData("glucose-today-k3x9p2-draft.apps.example")]
    [InlineData("glucose_today-k3x9p2.apps.example")]
    [InlineData("glucose-today-k3x9p2.preview.apps.example")]
    [InlineData("a.glucose-today-k3x9p2.apps.example")]
    [InlineData("apps.example")]
    [InlineData("glucose-today-k3x9p2.apps.example.evil")]
    [InlineData("glucose-today-k3x9p2.otherapps.example")]
    [InlineData("")]
    public void AnythingElse_IsNoApp(string host) => AppOrigin.Parse(host, Domain).ShouldBeNull();

    // What the server makes of its own origins reads back to them, the longest a slug may be in one label still.
    [Fact]
    public void EveryOrigin_ReadsBackFromItsHost()
    {
        var name = WorkingCopyName.Of(new ConversationRef("jonas", "one"));
        var slug = new string('a', 40);

        new[] { AppOrigin.Published("k3x9p2"), AppOrigin.PreviewOf("k3x9p2", null), AppOrigin.PreviewOf("k3x9p2", name) }
            .ShouldAllBe(origin => AppOrigin.Parse(origin.HostOf("glucose-today", Domain), Domain) == origin);
        AppOrigin.PreviewOf("k3x9p2", name).Label(slug).Length.ShouldBeLessThanOrEqualTo(63);
        AppOrigin.Parse(new Uri(BuiltAppId.Link("glucose-today", "k3x9p2", Domain)).Authority, Domain).ShouldBe(AppOrigin.Published("k3x9p2"));
    }

    // Never read as a commit's hash, whichever conversation it is of, and each conversation's own.
    [Fact]
    public void AWorkingCopysName_IsItsConversationsAlone_AndNoHash()
    {
        var names = Enumerable.Range(0, 200).Select(i => WorkingCopyName.Of(new ConversationRef("jonas", $"{i}"))).ToList();

        names.ShouldAllBe(name => WorkingCopyName.IsValid(name) && name[0] > 'f');
        names.Distinct().Count().ShouldBe(names.Count);
        WorkingCopyName.Of(new ConversationRef("jonas", "1")).ShouldBe(names[1]);
        WorkingCopyName.Of(new ConversationRef("other", "1")).ShouldNotBe(names[1]);
    }
}