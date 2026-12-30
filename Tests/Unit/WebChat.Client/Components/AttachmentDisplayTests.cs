using Domain.DTOs.Channel;
using Shouldly;
using WebChat.Client.Components.Chat;

namespace Tests.Unit.WebChat.Client.Components;

// What a message's attachments look like in the transcript. A filmed meal's review topic shows what
// a video model was sent: the clip, played where it sits, and her photos — never the stills taken
// from the clip, which WebChat is not even given a copy of (ADR 0046).
public sealed class AttachmentDisplayTests
{
    private static readonly AttachmentReference _photo = Reference("11-22/photo", "meal-1.jpg", "image/jpeg");
    private static readonly AttachmentReference _still1 = Reference("11-22/s1", "still-1-0.4s.jpg", "image/jpeg");
    private static readonly AttachmentReference _still2 = Reference("11-22/s2", "still-2-2.9s.jpg", "image/jpeg");
    private static readonly AttachmentReference _pdf = Reference("11-22/doc", "scan.pdf", "application/pdf");

    private static readonly AttachmentReference _clip = Reference("11-22/clip", "meal.mp4", "video/mp4") with
    {
        Stills = [_still1.Id, _still2.Id]
    };

    [Fact]
    public void AFilmedMeal_ShowsItsClipAsAClipAndItsPhotos_AndNoneOfTheClipsStills()
    {
        var shown = AttachmentDisplay.For([_photo, _clip, _still1, _still2]);

        shown.ShouldBe([
            new ShownAttachment(_photo, AttachmentShape.Thumbnail),
            new ShownAttachment(_clip, AttachmentShape.Clip)
        ]);
    }

    // Stills are only a clip's when a clip names them; with no clip on the message every picture is
    // somebody's photo and shows as one.
    [Fact]
    public void PicturesNoClipNames_ShowAsBefore()
    {
        var shown = AttachmentDisplay.For([_photo, _still1, _pdf]);

        shown.ShouldBe([
            new ShownAttachment(_photo, AttachmentShape.Thumbnail),
            new ShownAttachment(_still1, AttachmentShape.Thumbnail),
            new ShownAttachment(_pdf, AttachmentShape.Chip)
        ]);
    }

    // A thumbnail and a clip both need a download URL to render at all; a chip mints one only when
    // clicked.
    [Fact]
    public void ThumbnailsAndClips_AreTheOnesPreviewedAsTheyRender()
    {
        var shown = AttachmentDisplay.For([_photo, _clip, _pdf]);

        AttachmentDisplay.Previewed(shown).ShouldBe([_photo.Id, _clip.Id]);
    }

    // A recording plays where it sits, as a clip does: one the model read, or one somebody sent.
    [Fact]
    public void ARecording_PlaysWhereItSits()
    {
        var note = Reference("11-22/note", "note.mp3", "audio/mpeg");

        var shown = AttachmentDisplay.For([note, _pdf]);

        shown.ShouldBe([new ShownAttachment(note, AttachmentShape.Sound), new ShownAttachment(_pdf, AttachmentShape.Chip)]);
        AttachmentDisplay.Previewed(shown).ShouldBe([note.Id]);
    }

    // A page the agent showed is drawn where it sits, and fetches its own bytes as it is. The mark counts on a
    // page alone, and a page without it (one somebody sent, or shown before there was one) is a file.
    [Fact]
    public void APageMarkedAsAVisual_IsDrawnWhereItSits_AndNothingElseIs()
    {
        var page = Reference("11-22/week", "week.html", "text/html");
        var marked = page with { Visual = true };
        var picture = _photo with { Visual = true };

        var shown = AttachmentDisplay.For([marked, page, picture]);

        shown.ShouldBe([
            new ShownAttachment(marked, AttachmentShape.Visual),
            new ShownAttachment(page, AttachmentShape.Chip),
            new ShownAttachment(picture, AttachmentShape.Thumbnail)
        ]);
        AttachmentDisplay.Previewed(shown).ShouldBe([picture.Id]);
    }

    [Fact]
    public void NoAttachments_ShowNothing() => AttachmentDisplay.For(null).ShouldBeEmpty();

    private static AttachmentReference Reference(string id, string fileName, string mediaType) =>
        new() { Id = id, FileName = fileName, MediaType = mediaType, SizeBytes = 1 };
}