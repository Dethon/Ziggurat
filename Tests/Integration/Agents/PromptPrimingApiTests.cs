using System.Net;
using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.DTOs.Tunnel;
using Domain.Monitor;
using Domain.Security;
using global::Agent.App;
using Infrastructure.Clients.Topics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;

namespace Tests.Integration.Agents;

// A satellite's wake, asked as voice asks it — through its client, over HTTP, to the route as the agent maps
// it. Whose prompt is primed is the assertion's to say, as whose topic is minted is: it is that household's
// money.
[Trait("Category", "Integration")]
public sealed class PromptPrimingApiTests : IAsyncLifetime
{
    private const string Home = "home";
    private readonly List<ErrorEvent> _errors = [];
    private readonly Mock<IPromptPrimer> _primer = new();
    private WebApplication _app = null!;

    public async Task InitializeAsync()
    {
        var metrics = new Mock<IMetricsPublisher>();
        metrics.Setup(m => m.Publish(It.IsAny<MetricEvent>()))
            .Callback<MetricEvent>(e => _errors.AddRange(e is ErrorEvent error ? [error] : []));
        var households = new Mock<IAgentDefinitionProvider>();
        households.Setup(h => h.ForHouseholdAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string? household, CancellationToken _) =>
                new HouseholdAgents { Agents = [], VoiceAgent = $"voice-of-{household}" });

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services
            .AddSingleton(TestAssertions.Verifier())
            .AddSingleton(metrics.Object)
            .AddSingleton(households.Object)
            .AddSingleton(_primer.Object);
        _app = builder.Build();
        _app.MapPromptPriming();
        await _app.StartAsync();
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    // Without the question for its person, as a satellite's conversation is built.
    [Theory]
    [InlineData("", "voice-of-home")]
    [InlineData("jonas", "jonas")]
    public async Task AWake_PrimesTheAgentOfTheGuestsHousehold(string named, string primed)
    {
        await PrimeAsync(named, TestAssertions.OfGuest(Home, ChannelIds.Voice));

        _primer.Verify(p => p.PrimeAsync(primed, Home, ChannelIds.Voice, false, It.IsAny<CancellationToken>()), Times.Once);
    }

    public static TheoryData<string, string> Unbelieved => new()
    {
        { "forged", TestAssertions.Forged(new Account(Home, "alice"), ChannelIds.Voice) },
        { "for the chat client", TestAssertions.OfGuest(Home, ChannelIds.SignalR) },
        { "naming nobody", TestAssertions.OfNobody(ChannelIds.Voice) }
    };

    [Theory]
    [MemberData(nameof(Unbelieved))]
    public async Task AWakeWithoutABelievableAssertion_IsUnauthorizedAndPrimesNothing(string _, string assertion)
    {
        (await Should.ThrowAsync<HttpRequestException>(() => PrimeAsync("", assertion)))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        _primer.Invocations.ShouldBeEmpty();
        _errors.ShouldHaveSingleItem().ErrorType.ShouldBe(VoiceCaller.RefusedErrorType);
    }

    [Fact]
    public async Task AWakeThroughAnotherHouseholdsTunnel_IsForbiddenAndPrimesNothing()
    {
        (await Should.ThrowAsync<HttpRequestException>(
                () => PrimeAsync("", TestAssertions.OfGuest(Home, ChannelIds.Voice), through: "casa")))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        _primer.Invocations.ShouldBeEmpty();
        _errors.ShouldHaveSingleItem().ErrorType.ShouldBe(ChatMonitor.WrongHouseholdErrorType);
    }

    // Sent, a prompt is paid for: a satellite's server that hangs up leaves it to be heard out and counted.
    [Fact]
    public async Task AWakeWhoseServerHangsUp_LeavesThePrimingToFinish()
    {
        using var hungUp = new CancellationTokenSource();
        var began = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource();
        _primer.Setup(p => p.PrimeAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string _, string _, bool _, CancellationToken ct) =>
            {
                began.SetResult(ct);
                return release.Task;
            });

        var asked = PrimeAsync("", TestAssertions.OfGuest(Home, ChannelIds.Voice), ct: hungUp.Token);
        var priming = await began.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await hungUp.CancelAsync();
        await Eventually.Settle();

        priming.IsCancellationRequested.ShouldBeFalse();
        // The test server tells a caller that hung up nothing before the route is done.
        release.SetResult();
        await Should.ThrowAsync<OperationCanceledException>(() => asked);
    }

    private async Task PrimeAsync(string agentId, string assertion, string? through = null, CancellationToken ct = default)
    {
        using var http = _app.GetTestClient();
        if (through is not null)
        {
            http.DefaultRequestHeaders.Add(BackCallProtocol.HouseholdHeader, through);
        }

        await new AgentPromptsClient(http).PrimeAsync(new PromptPrimeRequest(agentId), assertion, ct);
    }
}