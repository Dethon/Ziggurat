using Domain.Contracts;
using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Moq;
using Shouldly;

namespace Tests.Unit.Infrastructure;

// A page's dialog is answered at once (Playwright holds the page until it is) and told to whoever
// acted: every one was once accepted unseen, so a site's "Delete this?" was a yes nobody gave.
public partial class TabProtocolTests
{
    private static Mock<IDialog> Dialog(string type, string message)
    {
        var dialog = new Mock<IDialog>();
        dialog.SetupGet(d => d.Type).Returns(type);
        dialog.SetupGet(d => d.Message).Returns(message);
        return dialog;
    }

    // A page that alerts on a timer between two calls: every one was kept, and told in the next envelope.
    [Fact]
    public async Task APageThatKeepsAsking_IsToldByItsLastDialogs()
    {
        var (ctx, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();
        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));

        var outcome = await manager.OnCurrentTabAsync("s1", StampPolicy.None, cx =>
        {
            Enumerable.Range(1, BrowserTab.MaxDialogsKept + 15).ToList()
                .ForEach(n => pages[0].RaiseDialog(Dialog("alert", $"Tick {n}")));
            return Task.FromResult(cx.TakeDialogs());
        });

        var told = outcome.ShouldBeOfType<TabOutcome<IReadOnlyList<PageDialog>>.Ran>().Result;
        told.Count.ShouldBe(BrowserTab.MaxDialogsKept);
        told[^1].Message.ShouldBe($"Tick {BrowserTab.MaxDialogsKept + 15}");
    }

    [Theory]
    [InlineData("confirm")]
    [InlineData("prompt")]
    public async Task AQuestionNobodyAnswered_IsCancelled_AndTold(string type)
    {
        var (ctx, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();
        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));
        var asked = Dialog(type, "Delete this?");

        var outcome = await manager.OnCurrentTabAsync("s1", StampPolicy.None, cx =>
        {
            pages[0].RaiseDialog(asked);
            return Task.FromResult(cx.TakeDialogs());
        });

        asked.Verify(d => d.DismissAsync(), Times.Once);
        asked.Verify(d => d.AcceptAsync(It.IsAny<string?>()), Times.Never);
        outcome.ShouldBeOfType<TabOutcome<IReadOnlyList<PageDialog>>.Ran>().Result
            .ShouldBe([new PageDialog(type, "Delete this?", Accepted: false)]);
    }

    [Fact]
    public async Task AQuestionTheWorkSaidYesTo_IsAccepted_WithItsText()
    {
        var (ctx, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();
        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));
        var asked = Dialog("prompt", "Name it");

        var outcome = await manager.OnCurrentTabAsync("s1", StampPolicy.None, cx =>
        {
            cx.AcceptDialogs("Receipts");
            pages[0].RaiseDialog(asked);
            return Task.FromResult(cx.TakeDialogs());
        });

        asked.Verify(d => d.AcceptAsync("Receipts"), Times.Once);
        outcome.ShouldBeOfType<TabOutcome<IReadOnlyList<PageDialog>>.Ran>().Result
            .ShouldBe([new PageDialog("prompt", "Name it", Accepted: true)]);
    }

    [Fact]
    public async Task AYes_LastsOnlyTheWorkThatGaveIt()
    {
        var (ctx, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();
        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));
        await manager.OnCurrentTabAsync("s1", StampPolicy.None, cx =>
        {
            cx.AcceptDialogs(null);
            return Task.FromResult(true);
        });
        var later = Dialog("confirm", "Pay now?");

        pages[0].RaiseDialog(later);

        later.Verify(d => d.DismissAsync(), Times.Once);
        later.Verify(d => d.AcceptAsync(It.IsAny<string?>()), Times.Never);
    }

    // An alert has one answer, and leaving is what the navigation behind a beforeunload meant.
    [Theory]
    [InlineData("alert")]
    [InlineData("beforeunload")]
    public async Task ANotice_IsAcknowledged_AndTold(string type)
    {
        var (ctx, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();
        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));
        var notice = Dialog(type, "Saved.");

        pages[0].RaiseDialog(notice);
        var outcome = await manager.OnCurrentTabAsync("s1", StampPolicy.None, cx => Task.FromResult(cx.TakeDialogs()));

        notice.Verify(d => d.AcceptAsync(It.IsAny<string?>()), Times.Once);
        outcome.ShouldBeOfType<TabOutcome<IReadOnlyList<PageDialog>>.Ran>().Result
            .ShouldBe([new PageDialog(type, "Saved.", Accepted: true)]);
    }

    [Fact]
    public async Task DialogsAreToldOnce()
    {
        var (ctx, pages) = TabPoolFakes.CreateContext();
        await using var manager = new BrowserSessionManager();
        await manager.BrowseAsync("s1", "https://a.test/", ctx.Object, _ => Task.FromResult(true));
        pages[0].RaiseDialog(Dialog("alert", "Saved."));

        await manager.OnCurrentTabAsync("s1", StampPolicy.None, cx => Task.FromResult(cx.TakeDialogs()));
        var again = await manager.OnCurrentTabAsync("s1", StampPolicy.None, cx => Task.FromResult(cx.TakeDialogs()));

        again.ShouldBeOfType<TabOutcome<IReadOnlyList<PageDialog>>.Ran>().Result.ShouldBeEmpty();
    }
}