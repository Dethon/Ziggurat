using System.Text.Json.Nodes;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// A check is of the files of the conversation that ran it, and so is what it saw (AppChecksTests says how a check is run
// here).
public sealed class AppChecksOfCopiesTests : AppChecksBase
{
    private const string Report = "/glucose/.checks/latest/report.json";

    [Fact]
    public async Task ACheck_IsOfItsConversationsFiles_AndItsResultsAreItsAlone_UntilTheyArePublished()
    {
        await using var server = await StartAsync();
        var one = server.Conversation(AppsServer.Her, "one");
        var other = server.Conversation(AppsServer.Her, "other");
        await PublishAsync(one);
        await one.WriteAsync("/glucose/checks/says.js", "if (!document.body.innerText.includes('Uno')) throw new Error('not here'); return 'here';");
        await one.EditAsync("/glucose/index.html", "One", "Uno");
        await other.WriteAsync("/glucose/checks/says.js", "if (!document.body.innerText.includes('One')) throw new Error('not here'); return 'here';");

        var ran = await Task.WhenAll(one.RunAsync("glucose", "./check --viewport 800x600"), other.RunAsync("glucose", "./check --viewport 800x600"));

        ran.ShouldAllBe(said => said.Contains("assertions 1 passed and 0 failed"));
        var (ones, others) = (JsonNode.Parse((await one.ReadAsync(Report))!)!, JsonNode.Parse((await other.ReadAsync(Report))!)!);
        ones["origin"]!.GetValue<string>().ShouldNotBe(others["origin"]!.GetValue<string>());
        (await server.Conversation(AppsServer.Her, "third").ReadAsync(Report)).ShouldBeNull();

        var published = await one.RunAsync("glucose", "./publish");

        published.ShouldContain("its one check passed on this version");
        (await server.Conversation(AppsServer.Her, "third").ReadAsync(Report))!.ShouldContain(ones["origin"]!.GetValue<string>());
        (await other.ReadAsync(Report))!.ShouldContain(others["origin"]!.GetValue<string>());
        (await other.RunAsync("glucose", "./check --viewport 800x600 --failed")).ShouldStartWith("nothing ran: ");
    }

    // The files it checks become the served ones while it runs, and its conversation's own are gone: what it saw is of
    // those.
    [Fact]
    public async Task ACheckItsConversationPublishedUnder_LeavesItsResultsWithWhatWasPublished()
    {
        await using var agent = await HeldAgent.StartAsync();
        await using var server = await StartAsync(s => s with { AgentUrl = agent.Address });
        var one = server.Conversation(AppsServer.Her, "one");
        await PublishAsync(one);
        await one.WriteAsync("/glucose/checks/reads.js", "await apps.read('/sugary/README.md'); return 'read';");

        var running = one.RunAsync("glucose", "./check --viewport 800x600");
        await Eventually.Until(() => agent.Held == 1, "the assertion is reading");
        await one.RunAsync("glucose", "./publish");
        agent.Release();
        await running;

        (await server.Conversation(AppsServer.Her, "third").ReadAsync(Report))!.ShouldContain("checks/reads.js");
        (await one.RunAsync("glucose", "./publish")).ShouldContain("its one check passed on this version");
    }

    private static async Task PublishAsync(AppsConversation conversation)
    {
        await conversation.WriteAsync("/glucose/app.json", AppsServer.Manifest());
        await conversation.WriteAsync("/glucose/index.html", "<!doctype html><html lang=\"en\"><title>Glucose</title><h1>One</h1></html>");
        await conversation.RunAsync("glucose", "./publish");
    }
}