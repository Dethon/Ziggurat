using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

public class McpVaultServerTests(McpVaultServerFixture fixture) : IClassFixture<McpVaultServerFixture>
{
    [Fact]
    public async Task FsReadTool_WithValidFile_ReturnsContent()
    {
        fixture.CreateFile("test-read.md", "# Hello World");

        var client = await McpClient.CreateAsync(
            McpTestSecret.Transport(fixture.McpEndpoint),
            cancellationToken: CancellationToken.None);

        var result = await client.CallToolAsync(
            "fs_read",
            new Dictionary<string, object?>
            {
                ["path"] = "test-read.md"
            },
            cancellationToken: CancellationToken.None);

        result.ShouldNotBeNull();
        var text = result.Content.OfType<TextContentBlock>().First().Text;
        text.ShouldContain("Hello World");

        await client.DisposeAsync();
    }
}