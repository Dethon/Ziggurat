using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Unit;

// Whether a test's Lemonade may be handed the NVIDIA card, read off what `docker info` says its
// runtimes are, as scripts/smoke-stack.sh reads it.
public class NvidiaGpuTests
{
    [Fact]
    public void ARuntimeListNamingNvidia_HasTheCard() =>
        NvidiaGpu.InRuntimes("""{"io.containerd.runc.v2":{"path":"runc"},"nvidia":{"path":"nvidia-container-runtime"},"runc":{"path":"runc"}}""")
            .ShouldBeTrue();

    [Theory]
    [InlineData("""{"io.containerd.runc.v2":{"path":"runc"},"runc":{"path":"runc"}}""")]
    [InlineData("")]
    public void ARuntimeListWithoutIt_DoesNot(string runtimes) => NvidiaGpu.InRuntimes(runtimes).ShouldBeFalse();

    // What Docker answers a container that asks for a card WSL has lost, however deep the fixture wrapped it.
    [Theory]
    [InlineData("could not select device driver \"nvidia\" with capabilities: [[gpu]]")]
    [InlineData("failed to create task: OCI runtime create failed: nvidia-container-cli: initialization error: nvml error: driver not loaded")]
    public void ARefusalToHandTheCardOver_IsTheCardWithheld(string dockers) =>
        NvidiaGpu.Withheld(new InvalidOperationException("the container could not be started", new IOException(dockers))).ShouldBeTrue();

    [Fact]
    public void AnyOtherFailureToStart_IsNot() =>
        NvidiaGpu.Withheld(new TimeoutException("the health check never answered")).ShouldBeFalse();
}