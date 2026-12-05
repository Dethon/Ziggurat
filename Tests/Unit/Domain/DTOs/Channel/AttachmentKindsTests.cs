using Domain.DTOs.Channel;
using Shouldly;

namespace Tests.Unit.Domain.DTOs.Channel;

// Some Android apps and Telegram clients name a JPEG image/jpg or image/pjpeg: still a photo, spelled the
// one way providers take wherever a reference is made.
public class AttachmentKindsTests
{
    [Theory]
    [InlineData("image/jpg")]
    [InlineData("image/pjpeg")]
    [InlineData("IMAGE/JPG")]
    public void AJpegUnderAnotherName_IsMadeAPhotoSpelledImageJpeg(string named)
    {
        AttachmentKinds.OrBytes(named).ShouldBe("image/jpeg");
        AttachmentKinds.IsImage(named).ShouldBeTrue();
    }

    [Theory]
    [InlineData("image/png")]
    [InlineData("application/zip")]
    [InlineData("image/heic")]
    public void AnyOtherType_IsKeptAsNamed(string named) =>
        AttachmentKinds.OrBytes(named).ShouldBe(named);

    [Fact]
    public void NoType_IsBytes() => AttachmentKinds.OrBytes(" ").ShouldBe(AttachmentKinds.Bytes);
}