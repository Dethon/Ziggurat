using Shouldly;
using WebChat.Client.Components.Admin;

namespace Tests.Unit.WebChat.Client.Components;

// The languages the settings page offers by name. One saved before the page offered a list, or through the API,
// is offered as it is saved: a picker without it would show another, and save that one.
public sealed class HouseholdLanguagesTests
{
    [Fact]
    public void ASavedLanguageThePageDoesNotName_IsOfferedByItsTag() =>
        HouseholdLanguages.With("tlh").ShouldContain(("tlh", "tlh"));

    [Theory]
    [InlineData(null)]
    [InlineData("es")]
    public void NothingIsAdded_ForNoLanguageOrOneItNames(string? saved) =>
        HouseholdLanguages.With(saved).ShouldBe(HouseholdLanguages.All);

    [Fact]
    public void EachLanguage_IsOfferedOnce() =>
        HouseholdLanguages.All.Select(l => l.Tag).ShouldBeUnique();
}