using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Infrastructure.Agents.ChatClients;
using Moq;
using Shouldly;

namespace Tests.Unit.Infrastructure.Agents.ChatClients;

// The pictures of the main chat's messages a side chat reads are the main chat's: found there, and never let go of.
public class BesideReadImageStoreTests
{
    private static readonly ReadImage _picture = new() { VirtualPath = "/a.png", MediaType = "image/png", Bytes = [1, 2, 3] };

    private readonly Mock<IReadImageStore> _kept = new();

    [Fact]
    public async Task APictureTheMainChatRead_IsFoundUnderItsConversation_AndDeletedOnlyUnderTheSideChats()
    {
        _kept.Setup(s => s.GetAsync("main", "c1", It.IsAny<CancellationToken>())).ReturnsAsync(_picture);
        var beside = new BesideReadImageStore(_kept.Object, "main");

        (await beside.GetAsync("side", "c1", CancellationToken.None)).ShouldBe(_picture);
        (await beside.GetAsync("side", "c2", CancellationToken.None)).ShouldBeNull();
        await beside.DeleteAsync("side", "c1", CancellationToken.None);

        _kept.Verify(s => s.DeleteAsync("side", "c1", It.IsAny<CancellationToken>()));
        _kept.Verify(s => s.DeleteAsync("main", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}