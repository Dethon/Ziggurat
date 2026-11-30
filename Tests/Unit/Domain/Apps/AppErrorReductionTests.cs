using Domain.Apps;
using Shouldly;

namespace Tests.Unit.Domain.Apps;

// What the server keeps of a write another member's browser reported: the operation, the envelope's code, and
// each end's mount point only where one of the origin's granted write patterns names that mount, so a path
// below it, or a mount the app only reads, never reaches the author.
public class AppErrorReductionTests
{
    private static readonly IReadOnlyList<string> _writes = ["/ha/light.*/turn_*", "/notes/lists/**", "/timers"];

    [Theory]
    [InlineData("/ha/light.kitchen/turn_on", "/ha")]
    [InlineData("/timers/pasta", "/timers")]
    [InlineData("/notes/her-lentils.md", "/notes")]
    [InlineData("/hab/light.kitchen/turn_on", null)]
    [InlineData("/sugary/meals", null)]
    [InlineData(null, null)]
    public void AWritesPath_IsKeptAsItsMount_OnlyWhereAWritePatternNamesIt(string? path, string? kept) =>
        AppErrorReduction.Write(Write("create", path), _writes).Path.ShouldBe(kept);

    [Fact]
    public void AMovesDestination_IsKeptAsItsMount_AndItsEnvelopeAsItsCode() =>
        AppErrorReduction.Write(Write("move", "/vault/her-lentils.md", "/notes/lists/her-lentils.md"), _writes)
            .ShouldBe(new AppErrorWrite
            {
                Operation = "move", Destination = "/notes",
                Envelope = new AppErrorEnvelope { ErrorCode = "permission_denied" }
            });

    [Fact]
    public void NoGrantedWrites_KeepNoMount() =>
        AppErrorReduction.Write(Write("move", "/notes/a.md", "/timers/b"), []).ShouldBe(new AppErrorWrite
        {
            Operation = "move", Envelope = new AppErrorEnvelope { ErrorCode = "permission_denied" }
        });

    private static AppErrorWrite Write(string operation, string? path, string? destination = null) => new()
    {
        Operation = operation, Path = path, Destination = destination,
        Envelope = new AppErrorEnvelope { ErrorCode = "permission_denied", Message = "her lentils", Hint = "her lentils" }
    };
}