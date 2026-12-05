using McpChannelVoice.Settings;
using Microsoft.Extensions.Configuration;
using Shouldly;
using Tests.Integration.McpServers;

namespace Tests.Unit.McpChannelVoice;

public class ApprovalSettingsBindingTests
{
    // The voice server's appsettings ships in the public repo: its OpenRouter key comes from the
    // environment, never the file.
    [Fact]
    public void Bind_ShippedAppSettings_CarriesNoKey()
    {
        var settings = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(McpServerRegistrations.RepoRoot, "McpChannelVoice/appsettings.json"))
            .Build()
            .Get<VoiceSettings>()!;

        settings.OpenRouter.ApiKey.ShouldBeEmpty();
    }
}