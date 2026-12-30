using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Moq;
using Shouldly;
using WebChat.Client.Components.Admin;
using WebChat.Client.State.Admin;

namespace Tests.Unit.WebChat.Client.Components;

// What stays at the foot of an admin page: that there are changes to save, and how the last one came out. Every
// page used to answer at its top, off the screen of whoever saved its fourth row.
public sealed class AdminDockTests
{
    private static readonly AdminNotice _saved = new(AdminNoticeKind.Saved, "Saved.");

    [Fact]
    public async Task APageAsLoaded_OffersNothingToSave() =>
        (await RenderAsync(notice: null, unsaved: false)).ShouldNotContain("<button");

    [Fact]
    public async Task AChange_IsOfferedToBeSavedOrDiscarded()
    {
        var html = await RenderAsync(notice: null, unsaved: true);

        html.ShouldContain("Unsaved changes");
        html.ShouldContain("Save changes");
        html.ShouldContain("Discard");
    }

    // "Saved." beside a change made since would say it was saved too.
    [Fact]
    public async Task WhatWasSaved_IsNoLongerSaid_OnceThereIsAnotherChange()
    {
        (await RenderAsync(_saved, unsaved: false)).ShouldContain("role=\"status\"");
        (await RenderAsync(_saved, unsaved: true)).ShouldNotContain("Saved.");
    }

    // A refused save keeps the owner's change, so the reason and the way to try again stand together.
    [Fact]
    public async Task ARefusal_IsSaidBesideTheChangeItRefused()
    {
        var html = await RenderAsync(new AdminNotice(AdminNoticeKind.Refused, "Not saved.", ["No such zone."]), unsaved: true);

        html.ShouldContain("role=\"alert\"");
        html.ShouldContain("No such zone.");
        html.ShouldContain("Save changes");
    }

    private static async Task<string> RenderAsync(AdminNotice? notice, bool unsaved)
    {
        await using var services = new ServiceCollection()
            .AddSingleton<NavigationManager, StillNavigation>()
            .AddSingleton(Mock.Of<INavigationInterception>())
            .AddSingleton(Mock.Of<IJSRuntime>())
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);
        return await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<AdminDock>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(AdminDock.Notice)] = notice,
                [nameof(AdminDock.Unsaved)] = unsaved,
                [nameof(AdminDock.OnDiscard)] = EventCallback.Factory.Create(new object(), () => { })
            }))).ToHtmlString());
    }
}