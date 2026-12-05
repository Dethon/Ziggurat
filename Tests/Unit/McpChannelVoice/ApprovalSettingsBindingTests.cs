using Infrastructure.Judgments;
using McpChannelVoice.Settings;
using Microsoft.Extensions.Configuration;
using Shouldly;
using Tests.Integration.McpServers;

namespace Tests.Unit.McpChannelVoice;

public class ApprovalSettingsBindingTests
{
    // Every bar the spec names ships in the voice server's own appsettings, readable from
    // production, beside the judge that answers them.
    [Fact]
    public void Bind_ShippedAppSettings_CarriesTheJudgeAndEveryBar()
    {
        var settings = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(McpServerRegistrations.RepoRoot, "McpChannelVoice/appsettings.json"))
            .Build()
            .Get<VoiceSettings>()!;

        settings.OpenRouter.ApiKey.ShouldBeEmpty();
        settings.TypeSafe.ApiUrl.ShouldBe("https://openrouter.ai/api/");
        settings.TypeSafe.Model.ShouldBe("typesafe/jev-1.14-20261014");
        settings.Approval.Judgment.ShouldBe(new ApprovalJudgmentSettings
        {
            Enabled = true,
            DeadlineMs = 1000,
            Sure = 0.9,
            Counter = 0.1,
            Lean = 0.5
        });
        settings.Approval.Judgment.ShouldBe(new ApprovalJudgmentSettings());
    }
}