using System.Net;
using System.Text.RegularExpressions;
using Accounts.Sessions;
using Domain.DTOs.Admin;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.DTOs.Tunnel;
using Domain.Exceptions;
using Domain.Monitor;
using Domain.Prompts;
using Microsoft.Playwright;
using Shouldly;

namespace Tests.Smoke;

public sealed partial class StackSmokeTests
{
    // Each run makes a household of its own, so a rerun starts fresh and needs nothing resumed.
    [SkippableFact]
    public async Task AHouseholdTheOperatorCreates_IsAnsweredByTheAgentItsOwnerNamed_UntilItIsSuspended()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        var tag = Guid.NewGuid().ToString("N")[..4];
        var (household, owner) = await KeyedHouseholdAsync(tag);

        var name = $"Smoke Butler {tag}";
        var agents = await AdminAsync<AdminSaved<AdminAgents>>(HttpMethod.Put, stack.MainHost,
            AdminProtocol.Agent(AgentTemplates.Jonas), owner, new AgentEdit(name, null));
        agents.Value.Agents.ShouldContain(a => a.Id == AgentTemplates.Jonas && a.Name == name);
        agents.Warning.ShouldBeNull();

        await InChatAsync(name, async page =>
        {
            await SayAsync(page, $"Smoke {tag}: reply with one short sentence.");
            await Assertions.Expect(page.Locator(".chat-message.assistant .message-content").First)
                .Not.ToBeEmptyAsync(new LocatorAssertionsToBeEmptyOptions { Timeout = 180_000 });
            await Assertions.Expect(page.Locator(".chat-message.error")).ToHaveCountAsync(0);
            await Assertions.Expect(page.Locator(".chat-message.assistant:not(.error) .message-content").First)
                .Not.ToBeEmptyAsync();

            var suspended = await AdminAsync<AdminSaved<HouseholdSuspension>>(HttpMethod.Put, stack.DashboardHost,
                AdminProtocol.Suspension(household), stack.OperatorSession, new HouseholdSuspension(true));
            suspended.Value.Suspended.ShouldBeTrue();
            suspended.Warning.ShouldBeNull();

            // Told at once, not at its next turn: the page opens a fresh connection, which the session check
            // refuses. A turn that still reached the agent is refused there too (ChatMonitorDelegationTests).
            await Assertions.Expect(page).ToHaveURLAsync(new Regex("/accounts/account"), new PageAssertionsToHaveURLOptions { Timeout = 60_000 });
            await Assertions.Expect(page.Locator("body")).ToContainTextAsync(SessionCheck.SuspendedNotice);

            var refused = await SendAsync(HttpMethod.Get, stack.MainHost, "/", owner, "text/html");
            refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await refused.Content.ReadAsStringAsync()).ShouldContain(SessionCheck.SuspendedNotice);

            // Resumed, the notice goes back to the chat by itself.
            var resumed = await AdminAsync<AdminSaved<HouseholdSuspension>>(HttpMethod.Put, stack.DashboardHost,
                AdminProtocol.Suspension(household), stack.OperatorSession, new HouseholdSuspension(false));
            resumed.Value.Suspended.ShouldBeFalse();
            await Assertions.Expect(page).ToHaveURLAsync(new Regex("^(?!.*/accounts/)"),
                new PageAssertionsToHaveURLOptions { Timeout = 90_000 });
            await Assertions.Expect(page.GetByPlaceholder("Message", new PageGetByPlaceholderOptions { Exact = true })).ToBeVisibleAsync(
                new LocatorAssertionsToBeVisibleOptions { Timeout = 60_000 });
        }, owner);
    }

    // An owner invite opened after its maker's demotion made somebody an owner after the fact.
    [SkippableFact]
    public async Task AnInviteADemotedOwnerMinted_OpensNothing_UntilTheyAreAnOwnerAgain()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        var tag = Guid.NewGuid().ToString("N")[..4];
        var (pablo, session) = await SmokeStack.HomePersonAsync($"Smoke Pablo {tag}", AdminMember.Owner);
        var invite = await AdminAsync<AdminSaved<MemberLink>>(HttpMethod.Post, stack.MainHost, AdminProtocol.MemberInvites,
            session, new MemberInvite($"Smoke Zoe {tag}", AdminMember.Owner));
        var path = new Uri(invite.Value.Url).PathAndQuery;
        (await SendAsync(HttpMethod.Get, stack.MainHost, path, null, "text/html")).StatusCode.ShouldBe(HttpStatusCode.OK);

        try
        {
            await AdminAsync<AdminSaved<AdminMembers>>(HttpMethod.Put, stack.MainHost, AdminProtocol.Member(pablo),
                stack.OperatorSession, new MemberEdit(AdminMember.Member));
            (await SendAsync(HttpMethod.Get, stack.MainHost, path, null, "text/html")).StatusCode.ShouldBe(HttpStatusCode.Gone);

            await AdminAsync<AdminSaved<AdminMembers>>(HttpMethod.Put, stack.MainHost, AdminProtocol.Member(pablo),
                stack.OperatorSession, new MemberEdit(AdminMember.Owner));
            (await SendAsync(HttpMethod.Get, stack.MainHost, path, null, "text/html")).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        finally
        {
            await SendAsync(HttpMethod.Post, stack.MainHost, AdminProtocol.DisableMember(pablo), stack.OperatorSession, "application/json");
        }
    }

    // The stack's key stub refuses a key with "refused" in it and finds the provider down for one with
    // "unreachable".
    [SkippableFact]
    public async Task AKeyTheProviderRefuses_IsNotSaved_AndOneItCannotAsk_IsSavedUnchecked()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        var tag = Guid.NewGuid().ToString("N")[..4];
        var created = await AdminAsync<AdminSaved<OwnerLink>>(HttpMethod.Post, stack.DashboardHost, AdminProtocol.Households,
            stack.OperatorSession, new NewHousehold($"Smoke Keys {tag}", $"Smoke Keys Owner {tag}"));
        var owner = await SmokeStack.SessionOfAsync(created.Value.UserId);

        var (status, answer) = await AdminRawAsync(HttpMethod.Put, stack.MainHost, AdminProtocol.OpenRouterKey, owner,
            new OpenRouterKey($"sk-or-v1-smoke-refused-{tag}-0000000000"));
        status.ShouldBe(HttpStatusCode.BadRequest, answer);
        answer.ShouldContain("was not saved");

        var unreachable = await AdminAsync<AdminSaved<HouseholdKeys>>(HttpMethod.Put, stack.MainHost, AdminProtocol.OpenRouterKey,
            owner, new OpenRouterKey($"sk-or-v1-smoke-unreachable-{tag}-000000"));
        unreachable.Value.OpenRouter!.State.ShouldBe(KeyState.Unchecked);
        unreachable.Warning.ShouldNotBeNull();
    }

    // On a key the stub could not check and OpenRouter refuses. Such an error was filed as the
    // deployment's, hiding a household's failed turns from its operator.
    [SkippableFact]
    public async Task AHouseholdsFailedTurn_IsFiledUnderThatHousehold()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        var since = DateTimeOffset.UtcNow;
        var tag = Guid.NewGuid().ToString("N")[..4];
        var created = await AdminAsync<AdminSaved<OwnerLink>>(HttpMethod.Post, stack.DashboardHost, AdminProtocol.Households,
            stack.OperatorSession, new NewHousehold($"Smoke Failing {tag}", $"Smoke Failing Owner {tag}"));
        var owner = await SmokeStack.SessionOfAsync(created.Value.UserId);
        var household = created.Value.HouseholdId;
        (await AdminAsync<AdminSaved<HouseholdKeys>>(HttpMethod.Put, stack.MainHost, AdminProtocol.OpenRouterKey,
            owner, new OpenRouterKey($"sk-or-v1-smoke-unreachable-{tag}-000000"))).Value.OpenRouter!.State
            .ShouldBe(KeyState.Unchecked);

        await InChatAsync(null, async page =>
        {
            await SayAsync(page, $"Smoke {tag}: reply with one short sentence.");
            await Assertions.Expect(page.Locator(".chat-message.error"))
                .ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 180_000 });
        }, owner);

        await Eventually.Until(async () => (await ErrorsAsync(household, since))
                .Any(e => e.ErrorType == nameof(TurnRefusedException)),
            "the refused turn's error, under the household",
            TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(2));
        (await ErrorsAsync("deployment", since)).ShouldNotContain(e => e.ErrorType == nameof(TurnRefusedException));
    }

    // A second kit vault, on a credential minted on the household's Servers page. The home's vault holds
    // a note of the same name with another word, so the household's word proves which vault was read.
    [SkippableFact]
    public async Task AHouseholdThatSetUpItsOwnVault_HasItsAgentReadItThroughItsOwnTunnel()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        await KitConnectedAsync();
        var tag = Guid.NewGuid().ToString("N")[..4];
        var (_, owner) = await KeyedHouseholdAsync(tag);
        var minted = await AdminAsync<AdminSaved<MintedServerCredential>>(HttpMethod.Post, stack.MainHost, AdminProtocol.Servers,
            owner, new ServerAddition("vault"));
        // No warning: the mint was announced, so the household's next turn reads the vault as set up.
        minted.Warning.ShouldBeNull();
        await SmokeStack.StartHouseholdVaultAsync(minted.Value.Credential);
        // Asked through the owner's own Servers page, as they would watch it connect.
        await Eventually.Until(async () => (await AdminReadAsync<AdminServers>(stack.MainHost, AdminProtocol.Servers, owner))
                .Servers.Any(server => server is { Name: "vault", Connection: ServerConnection.Connected }),
            "the household's vault connected through its tunnel", TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(2));

        var note = $"smoke-{tag}.md";
        var households = $"house{Guid.NewGuid():N}"[..17];
        var homes = $"home{Guid.NewGuid():N}"[..17];
        await File.WriteAllTextAsync(Path.Combine(HouseholdVault, note), $"{households}\n");
        await File.WriteAllTextAsync(Path.Combine(KitVault, note), $"{homes}\n");

        await InChatAsync(AgentTemplates.Named(AgentTemplates.Jonas)!.Name, async page =>
        {
            await SayAsync(page, $"Smoke {tag}: read the note {note} in the vault and reply with the one word written in it, nothing else.");

            await Assertions.Expect(page.Locator(".chat-message.assistant:not(.error) .message-content", new PageLocatorOptions { HasText = households }).First)
                .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 180_000 });
            await Assertions.Expect(page.Locator(".chat-message.error")).ToHaveCountAsync(0);
            await Assertions.Expect(page.Locator(".chat-message", new PageLocatorOptions { HasText = homes })).ToHaveCountAsync(0);
        }, owner);
    }

    // The kit's forwarder, started on the credential the Servers page mints, in front of a stand-in box.
    [SkippableFact]
    public async Task AHouseholdsKitLemonadeBox_IsOfferedInItsOwnPickerAlone()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        var tag = Guid.NewGuid().ToString("N")[..4];
        var (_, owner) = await KeyedHouseholdAsync(tag);
        var saved = await AdminAsync<AdminSaved<HouseholdKeys>>(HttpMethod.Put, stack.MainHost, AdminProtocol.LemonadeBox,
            owner, LemonadeBox.Kit);
        saved.Value.Lemonade.ShouldNotBeNull().ThroughKit.ShouldBeTrue();
        var minted = await AdminAsync<AdminSaved<MintedServerCredential>>(HttpMethod.Post, stack.MainHost, AdminProtocol.Servers,
            owner, new ServerAddition(HouseholdServerNames.Lemonade));

        await SmokeStack.StartHouseholdLemonadeAsync(minted.Value.Credential);

        await Eventually.Until(async () => (await AdminReadAsync<HouseholdKeys>(stack.MainHost, AdminProtocol.Keys, owner))
                .Lemonade is { Connection: ServerConnection.Connected },
            "the household's Lemonade forwarder connected through its tunnel", TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(2));
        await InChatAsync(null, async page =>
        {
            // The agent asks each box for its models every minute and the picker hears of a change by
            // the registration that follows: a reload asks again.
            await Eventually.Until(async () =>
                {
                    await page.ReloadAsync();
                    return await ModelMenuAsync(page) is var offered && offered.Any(m => m.Contains(SmokeStack.KitLemonadeModel));
                },
                "the box's model in the household's model menu", TimeSpan.FromMinutes(3), TimeSpan.FromSeconds(5));
        }, owner);
        await InChatAsync(null, async page =>
            (await ModelMenuAsync(page)).ShouldNotContain(m => m.Contains(SmokeStack.KitLemonadeModel)));
    }

    private static async Task<IReadOnlyList<string>> ModelMenuAsync(IPage page)
    {
        await page.Locator(".agent-config-trigger:visible").First.ClickAsync();
        await page.Locator(".agent-config-combo-trigger:visible").First.ClickAsync();
        await Assertions.Expect(page.Locator(".agent-config-item:visible").First).ToBeVisibleAsync();
        return await page.Locator(".agent-config-item-name:visible").AllInnerTextsAsync();
    }

    // A voice agent from the template under a name of the household's own, and a second kit voice server
    // dialling a test satellite of its own: the sum is answered and a one-minute timer rings there.
    [SkippableFact]
    public async Task AHouseholdsOwnVoice_IsAnsweredByItsOwnVoiceAgent_AndItsTimerRingsOnItsSatellite()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        var since = DateTimeOffset.UtcNow;
        var tag = Guid.NewGuid().ToString("N")[..4];
        var (household, owner) = await KeyedHouseholdAsync(tag);
        var name = $"Smoke Voice {tag}";
        var added = await AdminAsync<AdminSaved<AdminAgents>>(HttpMethod.Post, stack.MainHost, AdminProtocol.Agents,
            owner, new AgentAddition(AgentTemplates.Nabu, name));
        // The id the voice server addresses, whatever the agent is called.
        added.Value.Agents.ShouldContain(a => a.Id == AgentTemplates.Nabu && a.Name == name);
        added.Warning.ShouldBeNull();

        var heard = await SmokeStack.AskHouseholdVoiceAsync(await VoiceCredentialAsync(owner), household, refused: false);
        heard.ShouldContain("answered 7x8: yes");
        heard.ShouldContain("the timer rang on the satellite: yes");

        await Eventually.Until(async () => (await UsageAsync(household, since))
                .Any(u => u.AgentId == AgentTemplates.Nabu && u.AgentName == name && u.Sender == SmokeStack.HouseholdSatellite),
            $"{name}'s spoken answers counted under the household", TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(2));
        (await UsageAsync(stack.Home, since)).ShouldNotContain(u => u.Sender == SmokeStack.HouseholdSatellite);
    }

    // Rather than the satellite waiting out its reply in silence; voice's own Spanish ("…no tiene un
    // agente de voz…") is what is listened for.
    [SkippableFact]
    public async Task AHouseholdsOwnVoice_WithNoVoiceAgent_HearsTheRefusalAloud()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        var since = DateTimeOffset.UtcNow;
        var tag = Guid.NewGuid().ToString("N")[..4];
        var (household, owner) = await KeyedHouseholdAsync(tag);

        var heard = await SmokeStack.AskHouseholdVoiceAsync(await VoiceCredentialAsync(owner), household, refused: true);
        heard.ShouldContain("heard the refusal: yes");

        await Eventually.Until(async () => (await ErrorsAsync(household, since))
                .Any(e => e.ErrorType == ChatMonitor.AgentNotFoundErrorType && e.Message.Contains(ChannelIds.Voice)),
            "the voice turn refused for the agent the household lacks, under the household",
            TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(2));
    }

    private async Task<string> VoiceCredentialAsync(string owner)
    {
        var minted = await AdminAsync<AdminSaved<MintedServerCredential>>(HttpMethod.Post, stack.MainHost, AdminProtocol.Servers,
            owner, new ServerAddition(HouseholdServerNames.Voice));
        minted.Warning.ShouldBeNull();
        return minted.Value.Credential;
    }

    // Its owner signed in by mint-session in place of a passkey, its OpenRouter key the deployment's on
    // this machine's stack alone, so its turns are real and cost a cheap model call each.
    private async Task<(string Household, string Owner)> KeyedHouseholdAsync(string tag)
    {
        var created = await AdminAsync<AdminSaved<OwnerLink>>(HttpMethod.Post, stack.DashboardHost, AdminProtocol.Households,
            stack.OperatorSession, new NewHousehold($"Smoke Household {tag}", $"Smoke Owner {tag}"));
        var owner = await SmokeStack.SessionOfAsync(created.Value.UserId);

        var keys = await AdminAsync<AdminSaved<HouseholdKeys>>(HttpMethod.Put, stack.MainHost, AdminProtocol.OpenRouterKey,
            owner, new OpenRouterKey(SmokeStack.DeploymentOpenRouterKey()));
        keys.Value.OpenRouter!.State.ShouldBe(KeyState.Working);
        keys.Value.NeedsOpenRouterKey.ShouldBeFalse();
        // No warning: the save was announced, so the agent reads the household with its key.
        keys.Warning.ShouldBeNull();
        return (created.Value.HouseholdId, owner);
    }
}