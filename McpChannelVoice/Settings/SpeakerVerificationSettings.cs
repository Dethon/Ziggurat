namespace McpChannelVoice.Settings;

public record SpeakerVerificationSettings
{
    // Master switch. Also effectively off while the voices folder holds no profiles.
    public bool Enabled { get; init; }
    public string ModelPath { get; init; } = "/app/models/speaker-embedding.onnx";
    public string VoicesPath { get; init; } = "/voices";
    // The cosine a voice must reach to be let in, rising with how much speech there was from the Short bar at
    // MinVerifySpeechMs to the full one at FullThresholdSpeechMs. One set for a capture as heard and for a voice
    // extracted from one. ReDimNet2+ on fifteen enrolment takes of two people, each left out of its own profile and
    // cut to length, and on 38 strangers (2026-12-30); the 5th percentile of the person's own score and the 95th of
    // the strangers':
    //                          0.8 s        1.2 s        2 s          3 s
    //   quiet                  0.52  0.33   0.60  0.35   0.68  0.38   0.70  0.38
    //   extracted, 10 dB over  0.25  0.36   0.33  0.38   0.45  0.43   0.54  0.44   (strangers: at 5 dB)
    //   extracted,  5 dB over  0.06         0.15         0.32         0.45
    // A room with a noise of its own is tuned per satellite (SatelliteConfig.Verification) from what Tse.AuditDir
    // keeps of it.
    public double SimilarityThreshold { get; init; } = 0.45;
    public double ShortSpeechSimilarityThreshold { get; init; } = 0.35;
    public int FullThresholdSpeechMs { get; init; } = 3000;
    // Below this much gate-classified speech a wake's turn is let through whatever its voice: short real commands
    // must stay safe.
    public int MinVerifySpeechMs { get; init; } = 800;
    // The cosine to *name* the speaker, whose account the turn is then for, above the accept bar and rising with it.
    // Between the two a capture is admitted and stays the voice guest's: a person's only when sure. With these, one
    // stranger in a hundred is named, and no command of either person's was taken for the other's.
    public double IdentifyThreshold { get; init; } = 0.50;
    public double ShortSpeechIdentifyThreshold { get; init; } = 0.40;
    // Minimum best-minus-runner-up cosine gap before naming: with two enrolled voices scoring close,
    // naming the top one is a guess. Auto-satisfied with a single enrolled profile (no runner-up).
    public double IdentifyMargin { get; init; } = 0.10;
    // Early-close window: a capture still running at this mark is speaker-verified on the audio so
    // far, and an unknown voice (e.g. background TV that latched) is rejected immediately instead
    // of holding the mic open to trailing silence or the max-utterance cap. Enrolled voices and
    // sub-MinVerifySpeechMs captures keep going, so real commands are never truncated. 0 disables.
    public int EarlyVerifyMs { get; init; } = 5000;
}