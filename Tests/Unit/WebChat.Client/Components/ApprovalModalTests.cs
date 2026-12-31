using Domain.DTOs;
using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using WebChat.Client.Components;
using WebChat.Client.Contracts;
using WebChat.Client.State;
using WebChat.Client.State.Approval;
using WebChat.Client.State.Topics;
using WebChat.Client.State.UserIdentity;

namespace Tests.Unit.WebChat.Client.Components;

public sealed class ApprovalModalTests
{
    [Fact]
    public async Task ACallThatSaysWhatItWouldDo_IsShownByThat_AndNotByItsArguments()
    {
        var html = await RenderAsync(new CallPreview("Send this message?", [new CallPreviewFact("To", "ana@example.com")])
        {
            Text = "Hi <b>Ana</b>,\nThursday works.", LeftOut = 1200
        });

        html.ShouldContain("Send this message?");
        html.ShouldContain("ana@example.com");
        html.ShouldContain("Hi &lt;b&gt;Ana&lt;/b&gt;,&#xA;Thursday works.");
        html.ShouldContain(CallPreview.NotShown(1200));
        html.ShouldNotContain("the model's own words");
    }

    [Fact]
    public async Task ACallThatDoesNot_IsShownByItsArguments()
    {
        var html = await RenderAsync(shows: null);

        html.ShouldContain("the model&#x27;s own words");
        html.ShouldNotContain("approval-preview");
    }

    private static async Task<string> RenderAsync(CallPreview? shows)
    {
        var dispatcher = new Dispatcher();
        using var approvals = new ApprovalStore(dispatcher);
        dispatcher.Dispatch(new ShowApproval("topic-1", new ToolApprovalRequestMessage("approval-1",
        [
            new ToolApprovalRequest(null, "domain__filesystem__exec", new Dictionary<string, object?> { ["command"] = "the model's own words" })
            {
                Screen = [ExecScreenCodes.EachTime], Shows = shows
            }
        ])));
        await using var services = new ServiceCollection()
            .AddSingleton(approvals)
            .AddSingleton(new UserIdentityStore(dispatcher))
            .AddSingleton(new TopicsStore(dispatcher))
            .AddSingleton(new ApprovalResponder(Mock.Of<IApprovalService>(), dispatcher))
            .AddSingleton<IDispatcher>(dispatcher)
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);
        return await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<ApprovalModal>()).ToHtmlString());
    }
}