using Shouldly;
using WebChat.Client.Components.Chat;

namespace Tests.Unit.WebChat.Client.Components;

// Any answer that is one JSON object — a structured format the chat has no view of its own for — is
// drawn as an outline: its keys as labels, its lists as rows, empty and null parts left out.
public class JsonOutlineTests
{
    [Fact]
    public void AnObject_IsAnOutlineOfItsFields()
    {
        var outline = JsonOutline.Parse("""{"items":[{"name":"pasta","carbsPer100g":28,"note":null}],"notes":[],"done":true}""");

        outline.ShouldNotBeNull();
        outline.Select(n => n.Label).ShouldBe(["Items", "Done"]);
        var item = outline[0].Children.ShouldHaveSingleItem();
        item.Children.Select(c => (c.Label, c.Value)).ShouldBe([("Name", "pasta"), ("Carbs per 100g", "28")]);
        outline[1].Value.ShouldBe("yes");
    }

    // The model wrote it, and may have cut a string through an emoji: the rest of the answer is still read.
    [Fact]
    public void HalfOfACharacter_IsDrawnAsOneThatCouldNotBeRead()
    {
        var outline = JsonOutline.Parse("""{"dish":"Paella \ud83e","\ude00":"x"}""");

        outline.ShouldNotBeNull();
        outline.Select(n => n.Value).ShouldBe(["Paella \uFFFD", "x"]);
    }

    [Theory]
    [InlineData("Lisboa.")]
    [InlineData("{ not json")]
    public void AnythingButAnObject_IsNoOutline(string content) => JsonOutline.Parse(content).ShouldBeNull();
}