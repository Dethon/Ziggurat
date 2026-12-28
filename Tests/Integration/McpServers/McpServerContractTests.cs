using Domain.Channels;
using Domain.DTOs.Channel;
using Domain.Prompts;
using Infrastructure.Utils;
using Mcp.Hosting;
using Mcp.Hosting.Tunnel;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;
using Shouldly;

namespace Tests.Integration.McpServers;

// What every MCP server in the repo must have, however it is built: its own settings available to
// everything it registers, a server, an HTTP transport, one call-tool filter, and one gate on
// /mcp. Fourteen rows, each driving the ConfigModule that ships.
//
// Written as comparisons across servers rather than assertions about one, because the drift this
// pins was invisible precisely because nothing compared them: two servers disagreed about how
// configuration binds, five read a config source they do not have, and seven filters were missing
// the cancellation rule the other six treat as load-bearing.
public class McpServerContractTests
{
    public static TheoryData<string> Servers => McpServerRegistrations.Ids(McpServerRegistrations.All);

    // Everything the module registers reads its settings out of the container, so a server that
    // resolves a second instance would hand two halves of itself two different configurations.
    [Theory]
    [MemberData(nameof(Servers))]
    public async Task EveryServer_ResolvesItsSettingsAsASingleton(string id)
    {
        var row = McpServerRegistrations.Get(id);
        await using var server = new ConfiguredServer(row);

        var settings = server.Provider.GetService(row.Settings.GetType());

        settings.ShouldBeSameAs(row.Settings, $"{id} must register the settings it was handed");
        server.Provider.GetService(row.Settings.GetType())
            .ShouldBeSameAs(settings, $"{id} must register its settings as a singleton");
    }

    [Theory]
    [MemberData(nameof(Servers))]
    public async Task EveryServer_RegistersTheMcpHost(string id)
    {
        await using var server = new ConfiguredServer(McpServerRegistrations.Get(id));

        // Both halves are asserted on the descriptors the two calls add, not by resolving IOptions:
        // an IOptions<T> resolves to a default instance whether or not anyone configured it, so
        // resolving it would stay green against a module that never started a server at all.
        server.Services.ShouldContain(
            descriptor => descriptor.ServiceType == typeof(IConfigureOptions<McpServerOptions>),
            $"{id} must start an MCP server");
        server.Services.ShouldContain(
            descriptor => descriptor.ServiceType == typeof(IConfigureOptions<HttpServerTransportOptions>),
            $"{id} must add the HTTP transport");
    }

    // The gate comes with the host rather than with each server, so no server can be the one that
    // forgot it — and it guards with the secret the server's own settings carry. Asserted on the
    // registration because the behaviour over the wire is McpSecretGateTests', written once.
    [Theory]
    [MemberData(nameof(Servers))]
    public async Task EveryServer_GatesItsMcpEndpointBehindTheSecretItsSettingsCarry(string id)
    {
        var row = McpServerRegistrations.Get(id);
        await using var server = new ConfiguredServer(row);

        var gates = server.Services
            .Where(descriptor => descriptor.ServiceType == typeof(IStartupFilter))
            .Select(descriptor => descriptor.ImplementationInstance)
            .OfType<McpSecretGate>()
            .ToList();

        gates.Count.ShouldBe(1, $"{id} must have exactly one /mcp gate");
        gates[0].Secret.ShouldNotBeNullOrEmpty($"{id}'s row must configure a secret for this to mean anything");
        // A tunnelled server's secret is its tunnel credential, which the relay presents.
        var gate = ((IMcpHostSettings)row.Settings).Mcp;
        gates[0].Secret.ShouldBe(gate.Tunnel.IsConfigured ? gate.Tunnel.Credential : gate.SharedSecret,
            $"{id} must gate /mcp with the secret its settings carry");
    }

    // The outpost is not part of the deployment: its /mcp asks for the tunnel credential the relay
    // presents — never the deployment's secret, which a machine on somebody's desk does not have.
    [Fact]
    public async Task TheOutpost_GatesItsMcpEndpointBehindItsTunnelCredential()
    {
        await using var server = new ConfiguredServer(McpServerRegistrations.Get("outpost"));

        server.Services
            .Select(descriptor => descriptor.ImplementationInstance)
            .OfType<McpSecretGate>()
            .Single().Secret
            .ShouldBe(McpServerRegistrations.OutpostCredential);
    }

    // Holding a server's credential is not enough to act through it: every deployment server checks a
    // tool call's token, for the name its settings say the agent dials it at. Asserted on the
    // registration because the behaviour over the wire is CallTokenGateTests', written once.
    [Theory]
    [MemberData(nameof(DeploymentServers))]
    public async Task EveryDeploymentServer_ChecksCallTokensForTheNameItsSettingsCarry(string id)
    {
        var row = McpServerRegistrations.Get(id);
        await using var server = new ConfiguredServer(row);

        var gate = server.Provider.GetService<CallTokenGate>();

        gate.ShouldNotBeNull($"{id} must check every tool call's token");
        gate.Audience.ShouldNotBeNullOrEmpty($"{id}'s row must name the server for this to mean anything");
        gate.Audience.ShouldBe(((IMcpHostSettings)row.Settings).Mcp.Audience,
            $"{id} must check tokens for the name its settings carry");
    }

    // The outpost checks a tool call's token like every server, with the keys its tunnel delivers
    // rather than any it could be pointed at.
    [Fact]
    public async Task TheOutpost_ChecksCallTokensAgainstWhatItsTunnelDelivers()
    {
        await using var server = new ConfiguredServer(McpServerRegistrations.Get("outpost"));

        server.Provider.GetService<CallTokenGate>().ShouldNotBeNull("the outpost must check every tool call's token");
        server.Provider.GetService<TunnelTrust>().ShouldNotBeNull("the outpost checks tokens against its tunnel's keys");
    }

    public static TheoryData<string> DeploymentServers => McpServerRegistrations.Ids(
        McpServerRegistrations.All.Where(row => row.Id != "outpost"));

    // Two filters nested around each other is the failure this counts: the outer one converts the
    // very cancellation the inner deliberately rethrows, so a cancelled call comes back as an error
    // result the agent's pump will retry.
    [Theory]
    [MemberData(nameof(Servers))]
    public async Task EveryServer_HasExactlyOneCallToolFilter(string id)
    {
        await using var server = new ConfiguredServer(McpServerRegistrations.Get(id));

        (await McpServerProbe.CallToolFilterCountAsync(server.Services))
            .ShouldBe(1, $"{id} must have exactly one call-tool filter");
    }

    // A dual-role server answers the protocol tools whether or not it has anybody to speak to: most
    // raise something with the agent unprompted and drop what comes back, while Sugary hands the
    // reply to the app waiting on it. Either way the tools are there, and this row is where it is
    // stated.
    [Theory]
    [MemberData(nameof(DualRoleServers))]
    public async Task EveryDualRoleServer_AdvertisesTheChannelProtocolTools(string id)
    {
        await using var server = new ConfiguredServer(McpServerRegistrations.Get(id));

        var tools = server.Provider.GetServices<McpServerTool>()
            .Select(tool => tool.ProtocolTool.Name).ToList();

        tools.ShouldContain(ChannelProtocol.SendReplyTool, $"{id} must advertise send_reply");
        tools.ShouldContain(ChannelProtocol.RequestApprovalTool, $"{id} must advertise request_approval");
    }

    // A schedule's or a watch's fire names the channels it is delivered to by id, and the agent opens
    // its conversation there with create_conversation: a channel a person can name as a delivery and
    // that cannot open one takes the fire into nothing. Telegram was such a channel until pass 20
    // (a reminder "por Telegram" fired and reached nobody).
    [Theory]
    [InlineData("signalr")]
    [InlineData("telegram")]
    [InlineData("voice")]
    public async Task EveryChannelAFireIsDeliveredTo_AdvertisesCreateConversation(string id)
    {
        await using var server = new ConfiguredServer(McpServerRegistrations.Get(id));

        server.Provider.GetServices<McpServerTool>().Select(tool => tool.ProtocolTool.Name)
            .ShouldContain(ChannelProtocol.CreateConversationTool, $"{id} must advertise create_conversation");
    }

    // The agent asks the model's question only of a channel that advertises ask_question
    // (McpChannelConnection.AskQuestionAsync): the chat client's does, where a person answers in words.
    [Fact]
    public async Task TheChatClientsChannel_AdvertisesAskQuestion()
    {
        await using var server = new ConfiguredServer(McpServerRegistrations.Get("signalr"));

        server.Provider.GetServices<McpServerTool>().Select(tool => tool.ProtocolTool.Name)
            .ShouldContain(ChannelProtocol.AskQuestionTool);
    }

    // Telegram's does too: a person answers there by a button or in words of their own.
    [Fact]
    public async Task TheTelegramChannel_AdvertisesAskQuestion()
    {
        await using var server = new ConfiguredServer(McpServerRegistrations.Get("telegram"));

        server.Provider.GetServices<McpServerTool>().Select(tool => tool.ProtocolTool.Name)
            .ShouldContain(ChannelProtocol.AskQuestionTool);
    }

    // Telegram draws no tool answers, so a file a turn shows its person is sent there as the file.
    [Fact]
    public async Task TheTelegramChannel_AdvertisesSendFile()
    {
        await using var server = new ConfiguredServer(McpServerRegistrations.Get("telegram"));

        server.Provider.GetServices<McpServerTool>().Select(tool => tool.ProtocolTool.Name)
            .ShouldContain(ChannelProtocol.SendFileTool);
    }

    // One row per skill the manifest declares: the server it names publishes the index and the
    // skill's body. A server that stops shipping a skill its tools are taught by fails here, before
    // an agent finds the advertisement gone.
    [Theory]
    [MemberData(nameof(Skills))]
    public async Task EveryServer_ServesEverySkillTheManifestSaysItDoes(string skillName)
    {
        var declaration = PromptManifest.FindSkill(skillName)!;
        await using var server = new ConfiguredServer(McpServerRegistrations.Get(declaration.ServedBy["mcp-".Length..]));

        var addresses = server.Provider.GetServices<McpServerResource>()
            .Select(resource => resource.ProtocolResourceTemplate.UriTemplate)
            .ToList();

        addresses.Count(address => address == SkillServerResources.IndexAddress).ShouldBe(1,
            $"{declaration.ServedBy} must publish one skills index: a reader takes one, and never sees what a second names");
        addresses.ShouldContain(SkillServerResources.BodyAddress(skillName),
            $"{declaration.ServedBy} must publish the body of '{skillName}'");
    }

    public static TheoryData<string> Skills =>
        PromptManifest.Skills.Select(s => s.Name).Aggregate(new TheoryData<string>(), (data, name) =>
        {
            data.Add(name);
            return data;
        });

    public static TheoryData<string> DualRoleServers => McpServerRegistrations.Ids(
        McpServerRegistrations.All.Where(row => row.Role == McpServerRole.DualRole));

    // The Role column decides which rows the channel contract tests run over, so until now a row
    // mislabelled Tool simply dropped out of them and nothing went red. These two tests are the
    // column's own check: a channel row has an inbox and an emitter, a tool row has neither.
    [Theory]
    [MemberData(nameof(ChannelServers))]
    public async Task EveryChannelServer_RegistersTheInboxAndTheEmitter(string id)
    {
        await using var server = new ConfiguredServer(McpServerRegistrations.Get(id));

        server.Services.ShouldContain(
            descriptor => descriptor.ServiceType == typeof(ChannelInbox),
            $"{id} is a channel row, so it must register a ChannelInbox");
        server.Services.ShouldContain(
            descriptor => descriptor.ServiceType == typeof(ChannelNotificationEmitter),
            $"{id} is a channel row, so it must register a ChannelNotificationEmitter");
    }

    [Theory]
    [MemberData(nameof(ToolOnlyServers))]
    public async Task EveryToolOnlyServer_RegistersNoChannel(string id)
    {
        await using var server = new ConfiguredServer(McpServerRegistrations.Get(id));

        server.Services.ShouldNotContain(
            descriptor => descriptor.ServiceType == typeof(ChannelInbox),
            $"{id} is a tool row, so a ChannelInbox means the row is mislabelled");
        server.Services.ShouldNotContain(
            descriptor => descriptor.ServiceType == typeof(ChannelNotificationEmitter),
            $"{id} is a tool row, so an emitter means the row is mislabelled");
    }

    // A hub method may take a service of its own ([FromServices]) rather than widen the hub's
    // constructor; SignalR resolves it only when the method is called, so one the channel's module does
    // not register fails that call alone and nothing at start-up.
    [Fact]
    public async Task EveryServiceAChatHubMethodTakes_IsRegisteredByTheChannelsModule()
    {
        await using var server = new ConfiguredServer(McpServerRegistrations.Get("signalr"));
        var registered = server.Provider.GetRequiredService<IServiceProviderIsService>();

        var taken = typeof(global::McpChannelSignalR.Hubs.ChatHub).GetMethods()
            .SelectMany(method => method.GetParameters())
            .Where(parameter => parameter.IsDefined(typeof(Microsoft.AspNetCore.Mvc.FromServicesAttribute), inherit: false))
            .Select(parameter => parameter.ParameterType)
            .Distinct()
            .ToList();

        taken.ShouldNotBeEmpty();
        taken.Where(type => !registered.IsService(type)).ShouldBeEmpty();
    }

    public static TheoryData<string> ChannelServers =>
        McpServerRegistrations.Ids(McpServerRegistrations.ChannelServers);

    public static TheoryData<string> ToolOnlyServers => McpServerRegistrations.Ids(
        McpServerRegistrations.All.Where(row => row.Role == McpServerRole.Tool));

    // The SignalR module connects its Redis multiplexer eagerly, at
    // Configure time, and registers it as an instance singleton — which DI never disposes, in the
    // shipped server or here. There each instance lives exactly as long as the process; here a row
    // is configured once per theory case, so without this wrapper every case would leak a
    // multiplexer whose background reconnect loop runs until the test process exits.
    private sealed class ConfiguredServer : IAsyncDisposable
    {
        private ServiceProvider? _provider;

        public ConfiguredServer(McpServerRow row) => row.Configure(Services);

        public ServiceCollection Services { get; } = [];

        public ServiceProvider Provider => _provider ??= Services.BuildServiceProvider();

        // As a host disposes them: some of what a server registers has only that.
        public async ValueTask DisposeAsync()
        {
            await (_provider?.DisposeAsync() ?? ValueTask.CompletedTask);
            foreach (var instance in Services.Select(descriptor => descriptor.ImplementationInstance))
            {
                switch (instance)
                {
                    case IDisposable disposable:
                        disposable.Dispose();
                        break;
                    case IAsyncDisposable asyncDisposable:
                        await asyncDisposable.DisposeAsync();
                        break;
                }
            }
        }
    }
}