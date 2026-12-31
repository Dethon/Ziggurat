using Shouldly;
using Domain.DTOs.WebChat;

namespace Tests.Unit.Domain.DTOs.WebChat;

public sealed class AvatarHelperTests
{
    [Fact]
    public void GetInitials_TwoWords_ReturnsTwoUppercaseInitials()
    {
        AvatarHelper.GetInitials("Ada Lovelace").ShouldBe("AL");
    }
}