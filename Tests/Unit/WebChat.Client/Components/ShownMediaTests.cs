using Domain.DTOs.Channel;
using Shouldly;
using WebChat.Client.Components;
using WebChat.Client.Components.Chat;

namespace Tests.Unit.WebChat.Client.Components;

// What a tool call showed the model, as its header and section name it: pictures, the clip of a video
// it read, or both.
public sealed class ShownMediaTests
{
    private static AttachmentReference Picture(string id) =>
        new() { Id = id, FileName = $"{id}.png", MediaType = "image/png", SizeBytes = 1 };

    private static AttachmentReference Clip(string id) =>
        new() { Id = id, FileName = $"{id}.mp4", MediaType = "video/mp4", SizeBytes = 1 };

    [Fact]
    public void Pictures_AreCountedAsPictures()
    {
        ShownMedia.Count([Picture("a")]).ShouldBe("1 picture");
        ShownMedia.Count([Picture("a"), Picture("b")]).ShouldBe("2 pictures");
        ShownMedia.Section([Picture("a")]).ShouldBe("Picture");
        ShownMedia.Section([Picture("a"), Picture("b")]).ShouldBe("Pictures");
        ShownMedia.Glyph([Picture("a")]).ShouldBe(Icons.Image);
    }

    [Fact]
    public void AVideosClip_IsCountedAsAVideo()
    {
        ShownMedia.Count([Clip("a")]).ShouldBe("1 video");
        ShownMedia.Count([Clip("a"), Clip("b")]).ShouldBe("2 videos");
        ShownMedia.Section([Clip("a")]).ShouldBe("Video");
        ShownMedia.Section([Clip("a"), Clip("b")]).ShouldBe("Videos");
        ShownMedia.Glyph([Clip("a")]).ShouldBe(Icons.Video);
        ShownMedia.IsClip(Clip("a")).ShouldBeTrue();
    }

    [Fact]
    public void Both_AreEachCounted()
    {
        ShownMedia.Count([Picture("a"), Clip("b"), Picture("c")]).ShouldBe("2 pictures and 1 video");
        ShownMedia.Section([Picture("a"), Clip("b")]).ShouldBe("Pictures and video");
        ShownMedia.Glyph([Picture("a"), Clip("b")]).ShouldBe(Icons.Image);
    }
}