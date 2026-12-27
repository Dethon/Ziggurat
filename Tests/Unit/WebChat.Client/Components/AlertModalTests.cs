using Domain.DTOs.Voice;
using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Moq;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Components;
using WebChat.Client.State;
using WebChat.Client.State.Alert;

namespace Tests.Unit.WebChat.Client.Components;

public sealed class AlertModalTests
{
    // An alarm nobody stops rings for half an hour. A timer due meanwhile is seen, and stopped, beside it.
    [Fact]
    public async Task EveryAlertRinging_IsOnScreen_EachWithItsOwnDismiss()
    {
        var html = await RenderAsync(
            new AlertOfferedNotification("low", "Glucose is low", AnnounceKind.Alarm),
            new AlertOfferedNotification("pasta", "pasta is ready"));

        html.ShouldContain("Glucose is low");
        html.ShouldContain("pasta is ready");
        html.Split("btn-dismiss-alert").Length.ShouldBe(3);
        html.ShouldContain("data-alert-id=\"low\"");
        html.ShouldContain("data-alert-id=\"pasta\"");
    }

    [Fact]
    public async Task WithNothingRinging_NothingCoversTheScreen() =>
        (await RenderAsync()).Trim().ShouldBeEmpty();

    private static async Task<string> RenderAsync(params AlertOfferedNotification[] ringing)
    {
        var dispatcher = new Dispatcher();
        using var store = new AlertStore(dispatcher);
        ringing.ToList().ForEach(alert => dispatcher.Dispatch(new AlertRang(alert)));
        await using var services = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(new AlertDismisser(new FakeAlertService(), dispatcher))
            .AddSingleton(Mock.Of<IJSRuntime>())
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);
        return await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<AlertModal>()).ToHtmlString());
    }
}