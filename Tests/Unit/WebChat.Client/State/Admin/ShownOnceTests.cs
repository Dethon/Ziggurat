using Domain.DTOs.Admin;
using Shouldly;
using WebChat.Client.State;
using WebChat.Client.State.Admin;

namespace Tests.Unit.WebChat.Client.State.Admin;

// A link, a group code and a server's credential are shown until their page is left: the stores outlive the page,
// so one opened again showed the last secret to whoever was looking.
public sealed class ShownOnceTests
{
    [Fact]
    public void TheMembersPageOpenedAgain_ShowsNoLinkOrCodeItShowedBefore()
    {
        var dispatcher = new Dispatcher();
        using var store = new HouseholdMembersStore(dispatcher);
        dispatcher.Dispatch(new LoadHouseholdMembers());
        dispatcher.Dispatch(new MemberLinkMinted("An invite for Laura", new MemberLink("https://home.example/enroll#x", DateTimeOffset.UnixEpoch)));
        dispatcher.Dispatch(new TelegramGroupCodeMinted(new TelegramGroupCode("/bind x", DateTimeOffset.UnixEpoch)));
        dispatcher.Dispatch(new HouseholdMembersLoaded(new AdminMembers([])));
        store.State.Minted.ShouldNotBeNull();
        store.State.GroupCode.ShouldNotBeNull();

        dispatcher.Dispatch(new LoadHouseholdMembers());

        store.State.Minted.ShouldBeNull();
        store.State.GroupCode.ShouldBeNull();
    }

    [Fact]
    public void TheServersPageOpenedAgain_ShowsNoCredentialItShowedBefore()
    {
        var dispatcher = new Dispatcher();
        using var store = new HouseholdServersStore(dispatcher);
        dispatcher.Dispatch(new LoadHouseholdServers());
        dispatcher.Dispatch(new ServerCredentialMinted(new MintedServerCredential("voice", "c-1", "secret")));
        dispatcher.Dispatch(new HouseholdServersLoaded(new AdminServers([])));
        store.State.Minted.ShouldNotBeNull();

        dispatcher.Dispatch(new LoadHouseholdServers());

        store.State.Minted.ShouldBeNull();
    }
}