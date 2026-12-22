using System.Reflection;
using System.Text.RegularExpressions;
using DotNet.Testcontainers.Containers;
using Moq;
using Shouldly;

namespace Tests.Unit;

// Docker Desktop groups whatever carries a compose project label under that project's name, so the
// suite's containers only stay together while every fixture asks for its builder the same way. A
// raw `new ContainerBuilder(...)` anywhere still works and still passes its own test — it just
// lands loose in the container list next to whatever else is running on the machine.
public class TestContainersTests
{
    [Fact]
    public void Container_BuiltThroughTheHelper_CarriesTheZigguratTestsProjectLabel()
    {
        var builder = TestContainers.Container("redis:7-alpine");

        LabelsOf(builder).ShouldContainKeyAndValue(TestContainers.ProjectLabel, TestContainers.ProjectName);
    }

    [Fact]
    public void Network_BuiltThroughTheHelper_CarriesTheZigguratTestsProjectLabel()
    {
        var builder = TestContainers.Network();

        LabelsOf(builder).ShouldContainKeyAndValue(TestContainers.ProjectLabel, TestContainers.ProjectName);
    }

    // The suite starts the reaper itself (ReaperStart) and turns Testcontainers' own off, and with it off
    // Testcontainers names no session on what it builds: nothing would be cleared up after a run that was
    // killed, and a disposed container would be stopped where it was removed.
    [Fact]
    public void ContainersAndNetworks_BuiltThroughTheHelper_CarryTheSessionTheReaperWatches_WithTestcontainersOwnReaperOff()
    {
        var session = DotNet.Testcontainers.Containers.ResourceReaper.DefaultSessionId.ToString("D");

        DotNet.Testcontainers.Configurations.TestcontainersSettings.ResourceReaperEnabled.ShouldBeFalse();
        LabelsOf(TestContainers.Container("redis:7-alpine"))
            .ShouldContainKeyAndValue(DotNet.Testcontainers.Containers.ResourceReaper.ResourceReaperSessionLabel, session);
        LabelsOf(TestContainers.Network())
            .ShouldContainKeyAndValue(DotNet.Testcontainers.Containers.ResourceReaper.ResourceReaperSessionLabel, session);
        TestContainers.LabelArgs("any").ShouldContain($"{DotNet.Testcontainers.Containers.ResourceReaper.ResourceReaperSessionLabel}={session}");
    }

    // Testcontainers allows Docker 15 s to answer its first look at a started container, whatever the wait
    // strategy allows: a Docker busy building images took longer, and the fixture failed.
    [Fact]
    public async Task AStartDockerWasTooBusyToAnswerFor_IsAskedForAgain()
    {
        var container = new Mock<IContainer>();
        var starts = 0;
        container.Setup(c => c.StartAsync(It.IsAny<CancellationToken>()))
            .Returns(() => ++starts < 3 ? Task.FromException(new TimeoutException()) : Task.CompletedTask);

        await container.Object.StartPatientlyAsync();

        starts.ShouldBe(3);
    }

    // Past that look, what ran out is the fixture's own wait: a broken container is said once, not waited for again.
    [Fact]
    public async Task AContainerThatStartedAndWasNeverReady_IsNotStartedAgain()
    {
        var container = new Mock<IContainer>();
        container.Setup(c => c.StartAsync(It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                container.Raise(c => c.Starting += null, EventArgs.Empty);
                return Task.FromException(new TimeoutException());
            });

        await Should.ThrowAsync<TimeoutException>(() => container.Object.StartPatientlyAsync());

        container.Verify(c => c.StartAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void EveryFixture_StartsItsContainersThroughTheHelper()
    {
        var offenders = SuiteSources()
            .Where(file => Regex.IsMatch(File.ReadAllText(file), @"\bIContainer\b|TestContainers\.Container\("))
            .SelectMany(file =>
            {
                // A fixture hosts servers of its own beside its containers.
                var hosted = Regex.Matches(File.ReadAllText(file), @"\bWebApplication\??\s+(\w+)")
                    .Select(match => match.Groups[1].Value)
                    .ToHashSet();
                return File.ReadLines(file)
                    .SelectMany((line, index) => Regex.Matches(line, @"\b(_?[a-z]\w*)\.StartAsync\(")
                        .Where(started => !hosted.Contains(started.Groups[1].Value))
                        .Select(_ => $"{Path.GetFileName(file)}:{index + 1}"));
            })
            .ToArray();

        offenders.ShouldBeEmpty("Start a container with StartPatientlyAsync: StartAsync gives a busy Docker 15 s and no more.");
    }

    [Fact]
    public void EveryFixture_AsksForItsContainersThroughTheHelper()
    {
        var offenders = SuiteSources()
            .SelectMany(file => File.ReadLines(file)
                .Select((line, index) => (line, number: index + 1))
                .Where(l => Regex.IsMatch(l.line, @"new (Container|Network)Builder\b"))
                .Select(l => $"{Path.GetFileName(file)}:{l.number}"))
            .ToArray();

        offenders.ShouldBeEmpty(
            $"Use TestContainers.Container/Network so the containers group under {TestContainers.ProjectName}.");
    }

    // A container the suite starts through the docker CLI inherits its image's labels, and the
    // images the fixtures reuse were built by `docker compose -p jackbot`, which stamps its own
    // project onto them. So a CLI-started container lands in the dev stack's group unless the run
    // says otherwise on the command line.
    [Fact]
    public void EveryDockerRun_PassesTheProjectLabelsOnTheCommandLine()
    {
        var offenders = SuiteSources()
            .Select(file => (file, text: File.ReadAllText(file)))
            .Where(f => Regex.IsMatch(f.text, @"""docker""") && Regex.IsMatch(f.text, @"""run"""))
            .Where(f => !f.text.Contains($"{nameof(TestContainers)}.{nameof(TestContainers.LabelArgs)}"))
            .Select(f => Path.GetFileName(f.file))
            .ToArray();

        offenders.ShouldBeEmpty(
            $"Pass TestContainers.LabelArgs so the containers group under {TestContainers.ProjectName}.");
    }

    // The clock here steps back by a second or more as WSL resyncs it, at times twice a minute. One that did
    // as a container started stamped its line from before the container's own creation, which is as far back
    // as Testcontainers' wait for a line reads: the WebChat stack waited out its five minutes on an agent
    // that was up, and every test on it failed.
    [Fact]
    public async Task ALine_IsFound_ThoughTheClockSteppedBackToBeforeItsContainerWasCreated()
    {
        var created = new DateTime(2026, 12, 1, 22, 49, 39, 718, DateTimeKind.Utc);
        var logged = created.AddMilliseconds(-200);
        var container = new Mock<IContainer>();
        container.SetupGet(c => c.CreatedTime).Returns(created);
        container.Setup(c => c.GetLogsAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime since, DateTime _, bool _, CancellationToken _) =>
                (logged >= since ? "Application started. Press Ctrl+C to shut down." : "", ""));

        (await new TestContainers.UntilLogged("Application started").UntilAsync(container.Object)).ShouldBeTrue();
        (await new TestContainers.UntilLogged("Never said").UntilAsync(container.Object)).ShouldBeFalse();
    }

    // Testcontainers' own reads only from the container's creation, by a clock that steps back.
    [Fact]
    public void EveryWaitForALine_IsTheHelpers()
    {
        SuiteSources()
            .Where(file => File.ReadAllText(file).Contains(".UntilMessageIsLogged(", StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .ShouldBeEmpty($"Use {nameof(TestContainers)}.{nameof(TestContainers.Logged)}.");
    }

    private static IEnumerable<string> SuiteSources()
    {
        var root = Path.GetDirectoryName(typeof(TestContainersTests).Assembly.Location)!;
        var tests = new DirectoryInfo(root);
        while (tests is not null && tests.Name != "Tests")
        {
            tests = tests.Parent;
        }

        tests.ShouldNotBeNull();
        return Directory.EnumerateFiles(tests.FullName, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                        && Path.GetFileName(f) != $"{nameof(TestContainers)}.cs"
                        && Path.GetFileName(f) != $"{nameof(TestContainersTests)}.cs");
    }

    private static IEnumerable<Type> Hierarchy(Type type)
    {
        for (var t = type; t is not null; t = t.BaseType)
        {
            yield return t;
        }
    }

    // The builders keep their configuration on a protected member; reading it back is the only way
    // to assert the label without starting a container.
    private static IReadOnlyDictionary<string, string> LabelsOf(object builder)
    {
        // Declared on both the builder and its base with different return types, so ask type by
        // type from the most derived and take the first.
        var property = Hierarchy(builder.GetType())
            .Select(t => t.GetProperty(
                "DockerResourceConfiguration",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .FirstOrDefault(p => p is not null)
            ?? throw new InvalidOperationException($"{builder.GetType().Name} exposes no configuration.");

        var configuration = property.GetValue(builder)!;
        return (IReadOnlyDictionary<string, string>)configuration.GetType()
            .GetProperty("Labels")!
            .GetValue(configuration)!;
    }
}