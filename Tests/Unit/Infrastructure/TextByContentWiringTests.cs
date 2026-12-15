using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using Domain.Tools.Files;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Tests.Integration.McpServers;

namespace Tests.Unit.Infrastructure;

// What is text is told by what a file holds, so no server carries a list of the names it is: a study
// drafted in the sandbox had its icon.svg refused there and written as icon.xml (prod, 2026-12-14),
// and each kind added to a shared list only moved that to the next one. A list is a mount owner's own
// choice where there is one: the vault's setting, an outpost started with --ext.
public class TextByContentWiringTests
{
    // Drives the shipped sandbox module rather than constructing a backend, because the thing at risk
    // is the wiring. The root it is given is not on this machine, so a create that got past the name
    // stops at the directory that is not there, and writes nothing.
    [Fact]
    public async Task TheSandboxServer_TurnsNoNameAway()
    {
        var services = new ServiceCollection();
        McpServerRegistrations.Get("sandbox").Configure(services);
        await using var provider = services.BuildServiceProvider();

        var backend = provider.GetRequiredService<SandboxFileSystem>()
            .For(new FileSystemCaller(TestTurns.Of("7"), null));
        var answer = await backend.CreateAsync(
            "nowhere/notes.unheard-of", "content", overwrite: false, createDirectories: false, CancellationToken.None);

        answer.ShouldBeOfType<FsResult<FsCreateResult>.Err>().Error.ErrorCode.ShouldBe(ToolError.Codes.NotFound);
        backend.DescribeCreate.ShouldNotContain("extension");
    }
}