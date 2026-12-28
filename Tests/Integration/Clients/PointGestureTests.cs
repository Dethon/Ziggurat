using Domain.Contracts;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// A click at a point is a click: what is answered of one on a ref is answered of it too, which it was not while
// each had a run of its own.
[Collection(PlaywrightCollections.IsolatedSessionsF)]
public class PointGestureTests(IsolatedSessionBrowserFixture fixture)
{
    private const string Drawing =
        "position:absolute;left:0;top:0;width:200px;height:100px;background:#ccc";

    [Trait("Category", "External")]
    [SkippableFact]
    public Task APromptAccepted_IsGivenTheValue() => HermeticPage.WithMarkupAsync(
        fixture,
        $"""
         <div style="{Drawing}" onclick="document.getElementById('said').textContent = 'Named ' + prompt('Name it')"></div>
         <p id="said" style="position:absolute;top:200px"></p>
         """,
        async (sessionId, _) =>
        {
            var named = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, Value: "Receipts") { Point = new PagePoint(20, 20), AcceptDialog = true });

            named.Dialogs.ShouldBe([new PageDialog("prompt", "Name it", Accepted: true)]);
            named.Snapshot.ShouldNotBeNull().ShouldContain("Named Receipts");
        });

    // A card's own window says "declined" in its frame, and that is the document the text of was not read.
    [Trait("Category", "External")]
    [SkippableFact]
    public Task WhatTheFrameItLandedInSays_IsTold() => HermeticPage.WithMarkupAsync(
        fixture,
        $"""
         <iframe style="position:absolute;left:0;top:0;width:400px;height:300px;border:0"
                 srcdoc="<div style='{Drawing}' onclick='said.textContent = `Card declined`'></div><p id='said' style='position:absolute;top:200px'></p>"></iframe>
         """,
        async (sessionId, _) =>
        {
            // Injected, its frame is still to load: a click before it has lands on nothing.
            await Eventually.Until(
                async () => await fixture.Browser.EvaluateOnSessionAsync<bool>(
                    sessionId, "() => !!document.querySelector('iframe').contentDocument?.getElementById('said')"),
                "the card's frame to load");

            var paid = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId) { Point = new PagePoint(20, 20) });

            paid.Status.ShouldBe(WebActionStatus.Success, paid.ErrorMessage);
            paid.Snapshot.ShouldNotBeNull().ShouldContain("Card declined");
        });
}