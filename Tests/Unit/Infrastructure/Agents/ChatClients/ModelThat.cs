using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Infrastructure.Agents.ChatClients;

namespace Tests.Unit.Infrastructure.Agents.ChatClients;

// What a test's model takes, told to its client as a provider's catalogue tells a deployment's.
internal static class ModelThat
{
    public static TurnInputs Takes(
        bool images = true, bool video = true, bool documents = true, bool audio = true, bool soundWrittenDown = false) =>
        Takes(
            _ =>
            [
                .. images ? [AttachmentKind.Image] : Array.Empty<AttachmentKind>(),
                .. video ? [AttachmentKind.Video] : Array.Empty<AttachmentKind>(),
                .. documents ? [AttachmentKind.Document] : Array.Empty<AttachmentKind>()
            ],
            audio, soundWrittenDown);

    public static TurnInputs Takes(
        Func<string, IReadOnlyList<AttachmentKind>> kinds, bool audio = true, bool soundWrittenDown = false) =>
        new(new ModelAccess(OpenRouter: true, Plan: null), new Listed(kinds, audio), writesSoundDown: soundWrittenDown);

    private sealed class Listed(Func<string, IReadOnlyList<AttachmentKind>> kinds, bool audio) : IModelCapabilityCatalog
    {
        public IReadOnlyList<AttachmentKind> GetAcceptedAttachmentKinds(string modelId) => kinds(modelId);

        public bool AcceptsAudio(string modelId) => audio;
    }
}