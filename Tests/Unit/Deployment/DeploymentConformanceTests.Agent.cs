using Agent.App;
using Agent.Modules;
using Domain.DTOs.Channel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Tests.Unit.Deployment;

public partial class DeploymentConformanceTests
{
    // Both sides must name the same variable, and every server the shipped agent dials must have one.
    [Fact]
    public void TheAgent_HoldsEachDialledServersOwnCredential()
    {
        var compose = DeploymentFiles.Compose();
        var agent = compose.Service("agent").Environment;

        var mismatched = ShippedAgentSettings.DialledHosts()
            .Where(host => !agent.TryGetValue($"MCP__SECRETS__{host}", out var presented)
                           || !compose.Services.TryGetValue(host, out var server)
                           || server.Environment.GetValueOrDefault("MCP__SHAREDSECRET") != presented)
            .ToList();

        mismatched.ShouldBeEmpty();
    }

    // The agent refuses to start without a credential for a server it dials; a household's server is
    // named by its tunnel, which needs none. Built from its shipped settings under compose's environment.
    [Fact]
    public void TheShippedAgent_StartsWithTheCredentialsTheDeploymentHandsIt()
    {
        var environment = DeploymentFiles.Compose().Service("agent").Environment
            .ToDictionary(
                e => e.Key.Replace("__", ":", StringComparison.Ordinal),
                e => (string?)System.Text.RegularExpressions.Regex.Replace(e.Value, @"\$\{[^}]*\}", "local"));
        var settings = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(Tests.E2E.Fixtures.TestHelpers.FindSolutionRoot(), "Agent", "appsettings.json"))
            .AddInMemoryCollection(environment)
            .Build()
            .Get<global::Agent.Settings.AgentSettings>()!;

        Should.NotThrow(() => new ServiceCollection().AddLogging().AddAgent(settings));
    }

    // The key is generated on first start and kept across rebuilds; the one-shot step hands the volume
    // to the agent's user.
    [Fact]
    public void TheAgent_KeepsItsSigningKeyInAVolumeOfItsOwnThatItsUserOwns()
    {
        var compose = DeploymentFiles.Compose();
        var agent = compose.Service("agent");

        agent.Volumes.ShouldContain("./volumes/agent-keys:/keys");
        agent.Environment["SIGNING__KEYDIRECTORY"].ShouldBe("/keys");
        agent.Environment.ShouldNotContainKey("SIGNING__PRIVATEKEY");
        agent.User.ShouldBe("${PUID:-1654}:${PGID:-1654}");
        compose.Services.Values.Where(s => s.Name != "agent" && s.Name != "agent-volume")
            .ShouldNotContain(s => s.Volumes.Any(v => v.StartsWith("./volumes/agent-keys:", StringComparison.Ordinal)));
        compose.Service("agent-volume").Volumes.ShouldBe(["./volumes/agent-keys:/keys"]);
        agent.DependsOn.ShouldContain("agent-volume");
    }

    // A server told another name refuses every call as aimed elsewhere; one told no keys refuses every
    // call as unverifiable.
    [Fact]
    public void EveryServer_ChecksCallTokensForItsOwnNameAgainstTheAgentsKeys()
    {
        var compose = DeploymentFiles.Compose();
        var dialled = compose.Service("agent").Environment.Keys
            .Where(key => key.StartsWith("MCP__SECRETS__", StringComparison.Ordinal))
            .Select(key => key["MCP__SECRETS__".Length..])
            .ToList();

        dialled.ShouldNotBeEmpty();
        foreach (var server in dialled)
        {
            var environment = compose.Service(server).Environment;
            environment.GetValueOrDefault("MCP__AUDIENCE").ShouldBe(server, server);
            environment.GetValueOrDefault("MCP__AGENTKEYSURL").ShouldBe($"http://agent:8080{AgentKeysApi.Path}", server);
        }
    }

    // The agent's keys are fetched without a credential, so the proxy alone keeps them inside.
    [Fact]
    public void TheAgentsKeys_AreNeverRoutedThroughTheProxy()
    {
        var hosts = DeploymentFiles.Caddyfile().Hosts.Where(h => !h.Name.StartsWith('(')).ToList();

        hosts.ShouldNotBeEmpty();
        hosts.ShouldContain(h => h.Routes.Any(r => r.Upstream == "agent:8080"), "a host routes the agent's API");
        foreach (var host in hosts)
        {
            RouteFor(host, AgentKeysApi.Path)?.Upstream.ShouldNotBe("agent:8080", host.Name);
        }
    }

    // A voice topic is minted, and a prompt primed, for whoever the assertion names, with no credential beside it.
    [Theory]
    [InlineData(TopicMinting.Path)]
    [InlineData(PromptPriming.Path)]
    public void WhatAVoiceServerAsksTheAgent_IsNeverRoutedThroughTheProxy(string path)
    {
        var hosts = DeploymentFiles.Caddyfile().Hosts.Where(h => !h.Name.StartsWith('(')).ToList();

        hosts.ShouldNotBeEmpty();
        hosts.ShouldContain(h => h.Routes.Any(r => r.Upstream == "agent:8080"), "a host routes the agent's API");
        foreach (var host in hosts)
        {
            RouteFor(host, path)?.Upstream.ShouldNotBe("agent:8080", host.Name);
        }
    }
}