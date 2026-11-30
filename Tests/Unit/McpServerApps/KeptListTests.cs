using McpServerApps.Store;
using Shouldly;

namespace Tests.Unit.McpServerApps;

// An app deleted between a list being read and written stays deleted.
public class KeptListTests
{
    [Fact]
    public async Task AnAppsDirectoryThatIsGone_IsNeverMadeAgain()
    {
        var app = Path.Combine(Path.GetTempPath(), "apps-tests", Guid.NewGuid().ToString("N"));

        (await KeptList.WriteAsync(Path.Combine(app, "state"), ["kept"], CancellationToken.None)).ShouldBeFalse();
        (await KeptList.ReadAsync<string>(Path.Combine(app, "state"), CancellationToken.None)).ShouldBeNull();

        Directory.Exists(app).ShouldBeFalse();
    }
}