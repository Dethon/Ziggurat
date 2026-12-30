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

    // The bars were measured together and are written down beside the numbers they come from.
    [Fact]
    public void Bind_ShippedAppSettings_JudgeVoicesByTheMeasuredBars()
    {
        var settings = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(
                Tests.Integration.McpServers.McpServerRegistrations.RepoRoot, "McpChannelVoice/appsettings.json"))
            .Build()
            .Get<VoiceSettings>()!;

        settings.SpeakerVerification.ShouldBe(new SpeakerVerificationSettings());
        settings.Tse.ShouldBe(new TseSettings { AuditDir = "" });
    }

    [Fact]
    public void Bind_ASatellitesOwnExtractionThreshold_IsItsRoomsAlone()
    {
        var settings = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Satellites:kitchen-01:Identity"] = "household",
                ["Satellites:kitchen-01:Room"] = "Kitchen",
                ["Satellites:kitchen-01:Tse:NoiseFloorThreshold"] = "120",
                ["Satellites:office-01:Identity"] = "household",
                ["Satellites:office-01:Room"] = "Office"
            })
            .Build()
            .Get<VoiceSettings>()!;

        settings.Satellites["kitchen-01"].ResolveTseNoiseFloorThreshold(settings.Tse).ShouldBe(120);
        settings.Satellites["office-01"].ResolveTseNoiseFloorThreshold(settings.Tse).ShouldBe(200);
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

        var options = TranscriptionOptionsFactory.Create(config);

        options.Room.ShouldBe("Fran's office");
        options.Locality.ShouldBe("Valladolid, Spain");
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

        TranscriptionOptionsFactory.Create(config)
            .PromptTemplate.ShouldBe("room text");
    }
}