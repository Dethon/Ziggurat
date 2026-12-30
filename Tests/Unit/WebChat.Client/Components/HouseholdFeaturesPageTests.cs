using Domain.DTOs.Household;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Moq;
using Shouldly;
using WebChat.Client.Pages.Admin;
using WebChat.Client.State;
using WebChat.Client.State.Admin;

namespace Tests.Unit.WebChat.Client.Components;

public sealed class HouseholdFeaturesPageTests
{
    // The answer arrives in a page already drawn, which draws itself once for every part of it that it follows.
    [Fact]
    public async Task TheFeatures_AreDrawnAsTheyArrive_WithNothingToSave()
    {
        var dispatcher = new global::WebChat.Client.State.Dispatcher();
        using var store = new HouseholdFeaturesStore(dispatcher);
        await using var services = new ServiceCollection()
            .AddSingleton<IDispatcher>(dispatcher)
            .AddSingleton(store)
            .AddSingleton<NavigationManager, StillNavigation>()
            .AddSingleton(Mock.Of<INavigationInterception>())
            .AddSingleton(Mock.Of<IJSRuntime>())
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);

        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var page = await renderer.RenderComponentAsync<HouseholdFeaturesPage>();
            dispatcher.Dispatch(new HouseholdFeaturesLoaded(new FeaturesSection { Timers = true }));
            return page.ToHtmlString();
        });

        html.ShouldContain("name=\"timers\"");
        html.ShouldNotContain("Unsaved changes");
    }
}