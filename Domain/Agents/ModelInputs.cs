using Domain.DTOs.Channel;

namespace Domain.Agents;

// What the model one send resolved to can take beside text, asked per send rather than per agent:
// a config patch can move a single turn onto a model that takes less than the agent's own does.
// The model is named so a refusal can say which one is refusing.
// Audio is asked apart from the kinds: no person's recording is sent as bytes, only a read's clip. Nor is
// a person's PDF (user's decision, 2026-12-05): Documents is asked of a PDF the model reads with file_read.
// OnChatGptPlan: whether the send is one a household's ChatGPT plan answers over its socket, which decides
// how much of all this it has room for (MediaLimits).
// SoundWrittenDown: whether a model that is not played a recording may have file_read write it down instead
// (ISoundListener).
public sealed record ModelInputs(
    string Model, bool Images, bool Video, bool Documents, bool Audio = true, bool OnChatGptPlan = false,
    bool SoundWrittenDown = false)
{
    public static ModelInputs Everything(string model = "The model") => new(model, true, true, true);

    // Whether the file goes to this model as bytes. Anything else is named to it and left to the sandbox.
    public bool Takes(AttachmentReference attachment) => AttachmentKinds.ForMediaType(attachment.MediaType) switch
    {
        AttachmentKind.Image => Images,
        AttachmentKind.Video => Video && ClipStills.IsClip(attachment),
        _ => false
    };
}