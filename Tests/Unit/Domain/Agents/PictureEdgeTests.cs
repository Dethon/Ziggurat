using Domain.Agents;
using Shouldly;

namespace Tests.Unit.Domain.Agents;

// Each is the start of a 3100 by 64 picture an encoder wrote, up to where its size is stated.
public class PictureEdgeTests
{
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAADBwAAABACAIAAACMORI=";
    private const string Gif = "R0lGODlhHAxAAPcfMQAAACQAAEgAAGwAAJAAALQAANg=";
    private const string LossyWebp = "UklGRpQBAABXRUJQVlA4IIgBAADwLACdASocDEAAPpE=";
    private const string LosslessWebp = "UklGRiwAAABXRUJQVlA4TCAAAAAvG8wPAAdQwAIWsP8=";
    private const string ExtendedWebp = "UklGRsgBAABXRUJQVlA4WAoAAAAQAAAAGwwAPwAAQUw=";
    private const string Jpeg =
        "/9j/4AAQSkZJRgABAgAAAQABAAD//gAQTGF2YzYwLjMxLjEwMgD/2wBDAAgEBAQEBAUFBQUFBQYGBgYGBgYGBgYGBgYHBwcICAgHBwcG"
        + "BgcHCAgICAkJCQgICAgJCQoKCgwMCwsODg4RERT/xABKAAEAAAAAAAAAAAAAAAAAAAAAAQEAAAAAAAAAAAAAAAAAAAAAEAEAAAAAAAAA"
        + "AAAAAAAAAAAAEQEAAAAAAAAAAAAAAAAAAAAA/8AAEQgAQAwc";

    [Theory]
    [InlineData(Png)]
    [InlineData(Gif)]
    [InlineData(LossyWebp)]
    [InlineData(LosslessWebp)]
    [InlineData(ExtendedWebp)]
    [InlineData(Jpeg)]
    public void TheLongerSide_IsReadFromWhatTheFileStates(string start) =>
        PictureEdge.Of(Convert.FromBase64String(start)).ShouldBe(3100);

    // A file cut short, or that is no picture this reads, says nothing of its size and is sent as it is.
    [Theory]
    [InlineData(Png)]
    [InlineData(Gif)]
    [InlineData(LossyWebp)]
    [InlineData(LosslessWebp)]
    [InlineData(ExtendedWebp)]
    [InlineData(Jpeg)]
    public void AFileCutShort_StatesNone(string start)
    {
        var bytes = Convert.FromBase64String(start);

        // The last bytes of each may be past its size, and none of the first eight are of it.
        Enumerable.Range(0, bytes.Length).Select(length => PictureEdge.Of(bytes[..length])).ToHashSet()
            .ShouldBeSubsetOf([null, 3100]);
        PictureEdge.Of(bytes[..8]).ShouldBeNull();
        PictureEdge.Of("not a picture at all, whatever its name says"u8).ShouldBeNull();
    }
}