using Domain.DTOs.Admin;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using WebChat.Client.Contracts;
using WebChat.Client.Models;
using WebChat.Client.State;
using WebChat.Client.State.Admin;
using WebChat.Client.State.Effects;

namespace Tests.Unit.WebChat.Client.State.Admin;

// The apps that stop with an agent, looked up as its removal is put to the owner: what the question names
// is always that agent's, and a lookup nobody answered is told as not known.
public sealed class AgentRemovalQuestionTests : IDisposable
{
    private readonly Dispatcher _dispatcher = new();
    private readonly Mock<IAdminService> _admin = new();
    private readonly Mock<IAccountService> _accounts = new();
    private readonly HouseholdAgentsStore _store;
    private readonly HouseholdAgentsEffect _effect;

    public AgentRemovalQuestionTests()
    {
        _store = new HouseholdAgentsStore(_dispatcher);
        _effect = new HouseholdAgentsEffect(_dispatcher, _admin.Object, _accounts.Object, NullLogger<HouseholdAgentsEffect>.Instance);
    }

    public void Dispose()
    {
        _effect.Dispose();
        _store.Dispose();
    }

    [Fact]
    public void AskingToRemoveAnAgent_LooksUpItsApps_AndNotTheOneAskedAboutBefore()
    {
        var chefs = Asked("chef");
        var nabus = Asked("nabu");
        _dispatcher.Dispatch(new LoadHouseholdAgentApps("chef"));
        _dispatcher.Dispatch(new LoadHouseholdAgentApps("nabu"));

        chefs.SetResult(new AdminAnswer<AdminAgentApps>.Answered(new AdminAgentApps(["Lights"])));

        _store.State.AppsOf.ShouldBe("nabu");
        _store.State.Apps.ShouldBeNull();

        nabus.SetResult(new AdminAnswer<AdminAgentApps>.Answered(new AdminAgentApps(["Timers"])));

        _store.State.Apps.ShouldNotBeNull().Names.ShouldBe(["Timers"]);
    }

    public static readonly TheoryData<AdminAnswer<AdminAgentApps>> NotAnswered =
    [
        new AdminAnswer<AdminAgentApps>.Unreachable(), new AdminAnswer<AdminAgentApps>.NotAllowed("No."),
        new AdminAnswer<AdminAgentApps>.Refused(new AdminRefusal("No.", []))
    ];

    [Theory]
    [MemberData(nameof(NotAnswered))]
    public void ALookupNobodyAnswered_IsNotKnown_AndNoNoticeOfItsOwn(AdminAnswer<AdminAgentApps> answer)
    {
        Asked("chef").SetResult(answer);

        _dispatcher.Dispatch(new LoadHouseholdAgentApps("chef"));

        _store.State.Apps.ShouldNotBeNull().Names.ShouldBeNull();
        _store.State.Notice.ShouldBeNull();
    }

    [Fact]
    public void ALookupOnAPageSignedOut_GoesToSignIn()
    {
        Asked("chef").SetResult(new AdminAnswer<AdminAgentApps>.SignedOut());

        _dispatcher.Dispatch(new LoadHouseholdAgentApps("chef"));

        _accounts.Verify(a => a.SendToSignIn(), Times.Once);
    }

    private TaskCompletionSource<AdminAnswer<AdminAgentApps>> Asked(string agentId)
    {
        var answer = new TaskCompletionSource<AdminAnswer<AdminAgentApps>>();
        _admin.Setup(a => a.GetAgentAppsAsync(agentId)).Returns(answer.Task);
        return answer;
    }
}