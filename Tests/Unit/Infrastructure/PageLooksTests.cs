using Domain.Contracts;
using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Moq;
using Shouldly;

namespace Tests.Unit.Infrastructure;

public class PageLooksTests
{
    [Fact]
    public async Task APage_IsBetterSeen_ForItsControlsWithoutANameAlone()
    {
        // No control is a table, a tab's panel or a menu's checkbox, and a page cannot name one by a line it writes.
        (await LookAsync([new(0, "table"), new(0, "tabpanel"), new(0, "tablist"), new(0, "menuitemcheckbox"), _export]))
            .ShouldBeNull();
        (await LookAsync([Unnamed("button"), Unnamed("link"), Unnamed("tab"), _export]))
            .ShouldBe(new PageLook(PageLookReason.Unnamed, 3));
        (await LookAsync([new(0, "button"), new(0, "link"), new(1, "menuitem")]))
            .ShouldBe(new PageLook(PageLookReason.Unnamed, 3));

        // A form's own button is an input that says what it is by its value; one of blanks says nothing.
        (await LookAsync([.. Enumerable.Repeat(Unnamed("button") with { Value = "Send" }, 4)])).ShouldBeNull();
        (await LookAsync([.. Enumerable.Repeat(Unnamed("button") with { Value = "" }, 4)]))
            .ShouldBe(new PageLook(PageLookReason.Unnamed, 4));

        // An odd icon is on most pages, and among many named controls three are odd ones.
        (await LookAsync([Unnamed("button"), Unnamed("link"), _export])).ShouldBeNull();
        (await LookAsync([Unnamed("button"), Unnamed("link"), Unnamed("tab"), .. Enumerable.Repeat(_export, 7)])).ShouldBeNull();
    }

    private static readonly SnapshotNode _export = new(0, "button", "Export") { Ref = 9 };

    private static SnapshotNode Unnamed(string role) => new(0, role) { Ref = 1, State = ["disabled"] };

    private static Task<PageLook?> LookAsync(IReadOnlyList<SnapshotNode> nodes) => PageLooks.OfAsync(
        new BoundedPage(Mock.Of<IPage>(p => p.MainFrame == Mock.Of<IFrame>()), TimeProvider.System), new PageSnapshot(nodes));
}