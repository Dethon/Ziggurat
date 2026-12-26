using Domain.Contracts;
using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Moq;
using Shouldly;

namespace Tests.Unit.Infrastructure;

public class PageLooksTests
{
    // A table is a tab only by its first letters, and a menu's checkbox has a name.
    [Theory]
    [InlineData("- table\n- table\n- tabpanel\n- tablist\n- menuitemcheckbox \"Bold\" [ref=e-1]\n- button \"Export\" [ref=e-2]", null)]
    [InlineData("- button [ref=e-1]\n- link [ref=e-2]\n- tab [ref=e-3]\n- button \"Export\" [ref=e-4]", PageLookReason.Unnamed)]
    [InlineData("- button\n- link\n- menuitem", PageLookReason.Unnamed)]
    public async Task APage_IsBetterSeen_ForItsControlsWithoutANameAlone(string snapshot, PageLookReason? reason) =>
        ((await PageLooks.OfAsync(new BoundedPage(Mock.Of<IPage>(p => p.MainFrame == Mock.Of<IFrame>()), TimeProvider.System), snapshot))
            ?.Reason).ShouldBe(reason);
}