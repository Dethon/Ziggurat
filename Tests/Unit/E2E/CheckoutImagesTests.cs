using System.Text.RegularExpressions;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.Unit.E2E;

// How an image is built and what it is built from; what two checkouts' builds come to is
// Tests.Integration.Images.CheckoutImagesTests.
public sealed class CheckoutImagesTests : IDisposable
{
    private readonly string _checkout = Directory.CreateTempSubdirectory("checkout-images-unit-").FullName;

    // Testcontainers' ImageFromDockerfileBuilder posts to the Docker Engine /build endpoint,
    // which serves the legacy builder. That cache is disjoint from the one docker compose and
    // buildx use, and the legacy builder ignores --mount=type=cache, so every E2E rebuild
    // re-resolved NuGet from scratch and could never reuse a compose build. Driving the docker
    // CLI instead puts image builds on BuildKit and back on the shared cache.
    [Fact]
    public void CreateBuildCommand_ForAnyImage_RequestsBuildKit()
    {
        var command = CheckoutImages.CreateBuildCommand(_checkout, E2EImages.Agent, "source");

        command.FileName.ShouldBe("docker");
        command.Environment.ShouldContainKeyAndValue("DOCKER_BUILDKIT", "1");
    }

    [Fact]
    public void CreateBuildCommand_ForAnyImage_TargetsItsDockerfileContextAndOwnName()
    {
        var agent = CheckoutImages.CreateBuildCommand(_checkout, E2EImages.Agent, "source").Arguments;
        var runner = CheckoutImages.CreateBuildCommand(_checkout, E2EImages.AppsRunner, "source").Arguments;

        agent.ShouldStartWith("build ");
        agent.ShouldContain($"--file \"{Path.Combine(_checkout, "Agent/Dockerfile")}\"");
        agent.ShouldContain($"--tag \"{E2EImages.Agent.ImageNameIn(_checkout)}\"");
        agent.ShouldContain(
            $"--build-context \"base-sdk:latest=docker-image://{E2EImages.BaseSdk.ImageNameIn(_checkout)}\"");
        agent.TrimEnd('/', '"').ShouldEndWith(_checkout);
        runner.ShouldEndWith($"\"{Path.Combine(_checkout, "DockerCompose/apps-runner")}\"");
        runner.ShouldNotContain("--build-context");
    }

    // What a running stack goes by, and what every other checkout's build would move.
    [Fact]
    public void AnImagesName_IsItsCheckoutsAlone_AndNeverTheDeployments()
    {
        var elsewhere = Path.Combine(_checkout, "elsewhere");

        E2EImages.All.ShouldAllBe(image =>
            image.ImageNameIn(_checkout).EndsWith($"/{image.Name}:latest", StringComparison.Ordinal)
            && image.ImageNameIn(_checkout) != image.ImageNameIn(elsewhere));
        E2EImages.Agent.ImageNameIn(_checkout + Path.DirectorySeparatorChar).ShouldBe(E2EImages.Agent.ImageNameIn(_checkout));
    }

    // One Docker may serve several machines, and what is not here may be another's: what this one built says so.
    [Fact]
    public void OnlyThisMachinesImages_OfACheckoutThatIsGone_AreLeftOver()
    {
        var mine = Labels(CheckoutImages.CreateBuildCommand(Path.Combine(_checkout, "gone"), E2EImages.Agent, "source"));

        CheckoutImages.IsOfACheckoutGone(mine).ShouldBeTrue();
        CheckoutImages.IsOfACheckoutGone(Labels(CheckoutImages.CreateBuildCommand(_checkout, E2EImages.Agent, "source")))
            .ShouldBeFalse("it is here");
        CheckoutImages.IsOfACheckoutGone(new Dictionary<string, string>(mine) { [CheckoutImages.MachineLabel] = "another" })
            .ShouldBeFalse("another machine's");
        mine.Remove(CheckoutImages.MachineLabel);
        CheckoutImages.IsOfACheckoutGone(mine).ShouldBeFalse("nobody's");
    }

    private static Dictionary<string, string> Labels(DockerBuildCommand command) =>
        Regex.Matches(command.Arguments, "--label \"([^=]+)=([^\"]*)\"")
            .ToDictionary(label => label.Groups[1].Value, label => label.Groups[2].Value);

    // global.json pins the SDK band for every image built from base-sdk, so an edit to it must
    // force a rebuild the same way an edit to Domain/ does, of what is built on it too.
    [Theory]
    [InlineData("global.json")]
    [InlineData("lib/code.cs")]
    [InlineData("Base.Dockerfile")]
    [InlineData("app/deep/code.cs")]
    [InlineData("Leaf.Dockerfile")]
    [InlineData(".dockerignore")]
    public void AnEditToAnythingItIsBuiltFrom_IsAnotherSource(string edited)
    {
        var before = Source();

        Write(edited, "edited");

        Source().ShouldNotBe(before);
    }

    [Fact]
    public void AFileAddedRemovedOrRenamed_IsAnotherSource()
    {
        var before = Source();
        Write("app/added.cs", "");
        var added = Source();
        File.Move(Path.Combine(_checkout, "app/added.cs"), Path.Combine(_checkout, "app/renamed.cs"));
        var renamed = Source();
        File.Delete(Path.Combine(_checkout, "app/renamed.cs"));

        new[] { before, added, renamed }.Distinct().Count().ShouldBe(3);
        Source().ShouldBe(before);
    }

    // The Sugary image builds its app from Sugary.Client with its own `npm ci`, and .dockerignore
    // keeps the host's node_modules out of the context. An `npm install` on the host touches
    // thousands of files there, which would read as a source edit and rebuild the image for nothing.
    [Theory]
    [InlineData("app/node_modules/vite/index.js")]
    [InlineData("app/bin/Debug/app.dll")]
    [InlineData("app/obj/project.assets.json")]
    [InlineData("app/target/release/app")]
    [InlineData("elsewhere/code.cs")]
    public void WhatTheImageIsNotBuiltFrom_IsNoneOfItsSource(string written)
    {
        var before = Source();

        Write(written, "written");

        Source().ShouldBe(before);
    }

    // `dotnet format` in the pre-commit hook rewrites files whole, and a checkout's files are as old as it is.
    [Fact]
    public void TheSameCodeElsewhereOrTouched_IsTheSameSource()
    {
        var before = Source();
        Directory.EnumerateFiles(_checkout, "*", SearchOption.AllDirectories).ToList()
            .ForEach(file => File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(1)));

        Source().ShouldBe(before);
    }

    public void Dispose() => Directory.Delete(_checkout, recursive: true);

    private string Source()
    {
        foreach (var file in (string[])["global.json", "lib/code.cs", "Base.Dockerfile", "app/deep/code.cs", "Leaf.Dockerfile", ".dockerignore"])
        {
            if (!File.Exists(Path.Combine(_checkout, file)))
            {
                Write(file, "as it was");
            }
        }

        return CheckoutImages.SourceOf(_checkout, new E2EImageSpec(
            "leaf", "Leaf.Dockerfile", ["app"], new E2EImageSpec("base", "Base.Dockerfile", ["lib", "global.json"])));
    }

    private void Write(string path, string content)
    {
        var file = Path.Combine(_checkout, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
    }
}