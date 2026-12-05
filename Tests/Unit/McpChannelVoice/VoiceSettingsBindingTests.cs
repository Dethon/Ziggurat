using McpChannelVoice.Services.Stt;
using McpChannelVoice.Settings;
using Microsoft.Extensions.Configuration;
using Shouldly;

namespace Tests.Unit.McpChannelVoice;

public class VoiceSettingsBindingTests
{
    // The decode starts at the mark and has to finish inside the endpoint tail to be hidden, so the
    // shipped mark sits under the tail by more than a short command's decode (~0.65 s on ai370).
    [Fact]
    public void Bind_ShippedAppSettings_SpeculatesEarlyEnoughToHideADecodeInTheTail()
    {
        var settings = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(
                Tests.Integration.McpServers.McpServerRegistrations.RepoRoot, "McpChannelVoice/appsettings.json"))
            .Build()
            .Get<VoiceSettings>()!;

        settings.Stt.SpeculateAfterMs.ShouldBeGreaterThan(0);
        (settings.WyomingClient.TrailingSilenceMs - settings.Stt.SpeculateAfterMs).ShouldBeGreaterThanOrEqualTo(650);
    }

    [Fact]
    public void WithResolvedLocalityDefaults_SatelliteWithoutLocality_InheritsGlobal()
    {
        var settings = new VoiceSettings
        {
            Locality = "Madrid, Spain",
            Satellites = new() { ["kitchen-01"] = new() { Identity = "household", Room = "Kitchen" } }
        };

        var resolved = settings.WithResolvedLocalityDefaults();

        resolved.Satellites["kitchen-01"].Locality.ShouldBe("Madrid, Spain");
    }

    [Fact]
    public void WithResolvedLocalityDefaults_SatelliteWithLocality_KeepsOwn()
    {
        var settings = new VoiceSettings
        {
            Locality = "Madrid, Spain",
            Satellites = new()
            {
                ["office-01"] = new() { Identity = "household", Room = "Office", Locality = "Barcelona, Spain" }
            }
        };

        var resolved = settings.WithResolvedLocalityDefaults();

        resolved.Satellites["office-01"].Locality.ShouldBe("Barcelona, Spain");
    }

    [Fact]
    public void WithResolvedLocalityDefaults_NoGlobalDefault_LeavesSatelliteNull()
    {
        var settings = new VoiceSettings
        {
            Satellites = new() { ["kitchen-01"] = new() { Identity = "household", Room = "Kitchen" } }
        };

        var resolved = settings.WithResolvedLocalityDefaults();

        resolved.Satellites["kitchen-01"].Locality.ShouldBeNull();
    }

    [Fact]
    public void TranscriptionOptionsFactory_Create_CarriesRoomAndLocality()
    {
        var config = new SatelliteConfig
        {
            Identity = "household",
            Room = "Fran's office",
            Locality = "Valladolid, Spain"
        };

        var options = TranscriptionOptionsFactory.Create("fran-office-01", config, null, default);

        options.Room.ShouldBe("Fran's office");
        options.Locality.ShouldBe("Valladolid, Spain");
    }

    // Symmetric with the Language override: the factory carries only the satellite's value and a
    // null falls back to the global Stt.OpenAi.Prompt inside the backend.
    [Fact]
    public void TranscriptionOptionsFactory_NoSatellitePrompt_LeavesTheTemplateNull()
    {
        var config = new SatelliteConfig { Identity = "household", Room = "Kitchen" };

        TranscriptionOptionsFactory.Create("kitchen-01", config, null, default)
            .PromptTemplate.ShouldBeNull();
    }

    [Fact]
    public void TranscriptionOptionsFactory_SatellitePrompt_ReachesTheTemplate()
    {
        var config = new SatelliteConfig
        {
            Identity = "household",
            Room = "Kitchen",
            Stt = new SttOverrides { OpenAi = new OpenAiSttOverrides { Prompt = "room text" } }
        };

        TranscriptionOptionsFactory.Create("kitchen-01", config, null, default)
            .PromptTemplate.ShouldBe("room text");
    }
}