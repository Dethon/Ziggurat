using Domain.DTOs.Admin;
using Shouldly;
using WebChat.Client.Components.Admin;

namespace Tests.Unit.WebChat.Client.Components;

public class AgentAppsTextTests
{
    [Fact]
    public void TheAppsThatStopWithAnAgent_AreNamed()
    {
        AgentAppsText.Of(new AdminAgentApps(["Lights"]))
            .ShouldBe("The app it built, Lights, will stop reading and writing: an app cannot be moved to another agent.");
        AgentAppsText.Of(new AdminAgentApps(["Carbs", "Lights", "Shopping"]))
            .ShouldBe("The apps it built, Carbs, Lights and Shopping, will stop reading and writing: an app cannot be moved to another agent.");
    }

    // None is worth no words; not known is, or its owner takes it for none.
    [Fact]
    public void AnAgentThatBuiltNone_SaysNothing_AndOneWhoseAppsAreUnknownSaysSo()
    {
        AgentAppsText.Of(new AdminAgentApps([])).ShouldBeNull();
        AgentAppsText.Of(new AdminAgentApps(null))
            .ShouldBe("The apps it built could not be looked up just now. Any there are will stop reading and writing: an app cannot be moved to another agent.");
    }
}