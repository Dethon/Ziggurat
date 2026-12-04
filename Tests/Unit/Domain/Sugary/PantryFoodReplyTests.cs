using Domain.Tools.Sugary.Estimation;
using Domain.Tools.Sugary.Pantry;
using Shouldly;

namespace Tests.Unit.Domain.Sugary;

// A food for her pantry, worked out by the model from her words, photos or clip: the numbers she
// will count it by from then on, or a refusal she can act on. Read as strictly as a label.
public class PantryFoodReplyTests
{
    private const string Weighed =
        """{"understood":true,"name":"Pan de pueblo","unit":"g","carbsPer100g":48,"portionGrams":60,"portionCarbs":null,"note":"Estimated for a rustic white loaf."}""";

    private const string ByThePiece =
        """{"understood":true,"name":"Croissant","unit":"g","carbsPer100g":null,"portionGrams":null,"portionCarbs":26,"note":null}""";

    [Fact]
    public void AFoodSheWeighs_IsItsCarbsPerHundred_WithItsUsualAmount()
    {
        PantryFoodReply.Read(Weighed).ShouldBe(new PantryFoodReading.Estimated(
            new PantryFood("Pan de pueblo", 48, "g", 60, null, "Estimated for a rustic white loaf.")));
    }

    [Fact]
    public void AFoodCountedByThePiece_IsTheCarbsOfOnePiece()
    {
        PantryFoodReply.Read(ByThePiece).ShouldBe(new PantryFoodReading.Estimated(
            new PantryFood("Croissant", null, "g", null, 26, null)));
    }

    // A food with both is weighed: the density is what the pantry counts a weighed food by.
    [Fact]
    public void AFoodWithADensityAndAPieceCount_IsWeighed()
    {
        var food = PantryFoodReply.Read(Weighed.Replace("\"portionCarbs\":null", "\"portionCarbs\":29"))
            .ShouldBeOfType<PantryFoodReading.Estimated>().Food;

        food.CarbsPer100g.ShouldBe(48);
        food.PortionCarbs.ShouldBeNull();
    }

    [Fact]
    public void ADrink_KeepsItsUnit_AndItsWordsAreTrimmed()
    {
        var food = PantryFoodReply.Read(
                """{"understood":true,"name":" Zumo de naranja ","unit":"ml","carbsPer100g":9,"portionGrams":200,"portionCarbs":null,"note":"  "}""")
            .ShouldBeOfType<PantryFoodReading.Estimated>().Food;

        food.ShouldBe(new PantryFood("Zumo de naranja", 9, "ml", 200, null, null));
    }

    // A usual amount the model could not give is none, never zero grams.
    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("5001")]
    public void AUsualAmountOutsideWhatThePantryKeeps_IsNone(string amount)
    {
        PantryFoodReply.Read(Weighed.Replace("\"portionGrams\":60", $"\"portionGrams\":{amount}"))
            .ShouldBeOfType<PantryFoodReading.Estimated>().Food.PortionGrams.ShouldBeNull();
    }

    [Theory]
    [InlineData("""{"understood":false,"name":null,"unit":"g","carbsPer100g":null,"portionGrams":null,"portionCarbs":null,"note":"That is a whole meal"}""")]
    [InlineData("""{"understood":true,"name":"  ","unit":"g","carbsPer100g":48,"portionGrams":null,"portionCarbs":null,"note":"That is a whole meal"}""")]
    [InlineData("""{"understood":true,"name":"Pan","unit":"g","carbsPer100g":null,"portionGrams":null,"portionCarbs":null,"note":"That is a whole meal"}""")]
    [InlineData("""{"understood":true,"name":"Pan","unit":"g","carbsPer100g":140,"portionGrams":null,"portionCarbs":null,"note":"That is a whole meal"}""")]
    [InlineData("""{"understood":true,"name":"Pan","unit":"g","carbsPer100g":-1,"portionGrams":null,"portionCarbs":null,"note":"That is a whole meal"}""")]
    [InlineData("""{"understood":true,"name":"Pan","unit":"g","carbsPer100g":null,"portionGrams":null,"portionCarbs":2500,"note":"That is a whole meal"}""")]
    [InlineData("""{"understood":false,"name":"Pan","unit":"g","carbsPer100g":48,"portionGrams":null,"portionCarbs":null,"note":" That is a whole meal "}""")]
    public void AFoodWithoutNumbersThePantryCanKeep_IsRefusedWithTheModelsReason(string reply)
    {
        PantryFoodReply.Read(reply).ShouldBe(new PantryFoodReading.NotUnderstood("That is a whole meal"));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"  \"")]
    public void ARefusalWithNoReason_GivesNone_ForTheAppToWordInHerLanguage(string note)
    {
        PantryFoodReply.Read(
                $$"""{"understood":false,"name":null,"unit":"g","carbsPer100g":null,"portionGrams":null,"portionCarbs":null,"note":{{note}}}""")
            .ShouldBe(new PantryFoodReading.NotUnderstood(null));
    }

    public static TheoryData<string, string> Unreadable => new()
    {
        { "prose", "Bread has about 48 g of carbohydrate per 100 g." },
        { "empty object", "{}" },
        { "a label's answer", """{"readable":true,"carbsPer100g":61.5,"unit":"g","servingGrams":25,"name":"Galletas","note":null}""" },
        { "the note missing", Weighed.Replace(",\"note\":\"Estimated for a rustic white loaf.\"", "") },
        { "a field it never asked for", Weighed.Replace("}", ""","insulin":"4 units"}""") },
        { "a number as text", Weighed.Replace("48", "\"48\"") },
        { "a unit outside the list", Weighed.Replace("\"g\"", "\"cl\"") },
        { "truncated", Weighed[..^5] }
    };

    [Theory]
    [MemberData(nameof(Unreadable))]
    public void AReplyOutsideTheSchema_IsRefusedWhole(string what, string reply)
    {
        Should.Throw<UnreadableEstimateException>(() => PantryFoodReply.Read(reply), what);
    }

    [Fact]
    public void TheSchema_IsOneStrictModeAccepts()
    {
        StrictSchema.Assert(PantryFoodSchema.Format.Schema);
        PantryFoodSchema.Format.Name.ShouldBe("pantry_food");
    }
}