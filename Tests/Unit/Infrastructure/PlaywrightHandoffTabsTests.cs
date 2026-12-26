using System.Text.Json;
using Domain.Contracts;
using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Moq;
using Shouldly;

namespace Tests.Unit.Infrastructure;

// A page in a person's hands can stop answering as any other can. It is theirs and stays open, but nothing they
// do with the view may wait on it for ever: a key it never took held the view's own reading of its socket, and what
// was asked of its fields kept every later view from starting.
public class PlaywrightHandoffTabsTests
{
    private readonly ArmedClock _clock = new();
    private readonly Mock<IPage> _page = new() { DefaultValue = DefaultValue.Mock };
    private readonly PlaywrightHandoffTabs _tabs;
    private readonly string _handoff;

    public PlaywrightHandoffTabsTests()
    {
        _page.Setup(p => p.MainFrame.EvaluateAsync<JsonElement>(It.IsAny<string>(), It.IsAny<object?>()))
            .Returns(new TaskCompletionSource<JsonElement>().Task);
        _page.Setup(p => p.Keyboard.DownAsync("a")).Returns(new TaskCompletionSource().Task);
        _tabs = new PlaywrightHandoffTabs(_ => throw new InvalidOperationException("no login is opened here"), _clock);
        _handoff = _tabs.TakeOver(_page.Object, _ => { });
    }

    private Task<IAsyncDisposable> ViewAsync() =>
        _tabs.StreamAsync(_handoff, _ => Task.CompletedTask, null, CancellationToken.None);

    [Fact]
    public async Task ANewerView_Starts_WhateverTheOlderOneStillAsksOfThePage()
    {
        await using var older = await ViewAsync();

        await using var newer = await ViewAsync().WaitAsync(TimeSpan.FromSeconds(10));

        _tabs.IsOpen(_handoff).ShouldBeTrue();
    }

    [Fact]
    public async Task AKeyThePageNeverTakes_IsOneLostKey()
    {
        var pressed = _tabs.SendInputAsync(_handoff, new HandoffInput.KeyDown("a"), CancellationToken.None);
        await _clock.AdvancePastAsync(BoundedPage.Deadline);

        await pressed.WaitAsync(TimeSpan.FromSeconds(10));

        _tabs.IsOpen(_handoff).ShouldBeTrue();
    }

    [Fact]
    public async Task AKeyThePageHasNotTaken_IsLetGoAsTheViewEnds()
    {
        using var view = new CancellationTokenSource();
        var pressed = _tabs.SendInputAsync(_handoff, new HandoffInput.KeyDown("a"), view.Token);

        await view.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(pressed.WaitAsync(TimeSpan.FromSeconds(10)));
    }
}