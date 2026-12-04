using Domain.Prompts;
using Domain.Tools.Sugary.Pantry;
using Shouldly;

namespace Tests.Unit.Domain.Sugary;

// What a pantry food's turn says to the agent: its own instructions on the turn, since the agent's
// served prompt is about estimating meals, and what she gave in the words a meal's turn uses.
public class PantryFoodTurnTests
{
    [Fact]
    public void APantryTurn_SaysItIsOneFoodToKeep_NotAMealToEstimate()
    {
        PantryFoodTurn.Text(new PantryFoodInput(1, null, "en")).ShouldStartWith(
            "This turn is not a meal to estimate: it is one food to keep in the person's pantry.");
    }

    [Fact]
    public void APantryTurn_AsksForANutritionTableToBeTranscribed_AndThePieceForAFoodCountedByIt()
    {
        var text = PantryFoodTurn.Text(new PantryFoodInput(1, null, "en"));

        text.ShouldContain("When a nutrition table shows in a photo, transcribe its carbohydrate row");
        text.ShouldContain("- portionCarbs: for a food counted by the piece");
        SugaryPrompt.Prompt.ShouldNotContain("portionCarbs");
    }

    [Fact]
    public void HerWords_ReachTheTurn_UnderTheirOwnHeading()
    {
        PantryFoodTurn.Text(new PantryFoodInput(0, "  bizcocho de yogur casero  ", "es"))
            .ShouldContain("There is no photo, only the description below.\n\nThe person's description:\nbizcocho de yogur casero");
    }

    [Theory]
    [InlineData(1, false, "One photo of the food is attached.")]
    [InlineData(3, false, "3 photos of the same food are attached.")]
    [InlineData(0, true, "A video of the food is attached. If you are shown still frames instead, they were taken from that video.")]
    [InlineData(2, true, "2 photos of the same food are attached. A video of the same food is attached too. If you are shown still frames instead, they were taken from that video.")]
    public void WhatSheSent_IsSaid(int photos, bool filmed, string said)
    {
        PantryFoodTurn.Text(new PantryFoodInput(photos, null, "en", filmed)).ShouldContain(said);
    }

    [Theory]
    [InlineData("es", "Spanish")]
    [InlineData(null, "English")]
    public void APantryTurn_EndsInTheAppsLanguage(string? language, string named)
    {
        PantryFoodTurn.Text(new PantryFoodInput(1, "pan", language)).ShouldEndWith($"Write name and note in {named}.");
    }
}