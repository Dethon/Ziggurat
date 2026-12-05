using Domain.DTOs.Channel;

namespace Domain.Agents;

// What the model one send resolved to can take beside text, asked per send rather than per agent:
// a config patch can move a single turn onto a model that takes less than the agent's own does.
// The model is named so a refusal can say which one is refusing.
// Audio is asked apart from the kinds: no person's recording is sent as bytes, only a read's clip.
public sealed record ModelInputs(string Model, bool Images, bool Video, bool Documents, bool Audio = true)
{
    public static ModelInputs Everything(string model) => new(model, true, true, true);

    // Whether the file goes to this model as bytes. Anything else is named to it and left to the sandbox.
    public bool Takes(AttachmentReference attachment) => AttachmentKinds.ForMediaType(attachment.MediaType) switch
    {
        AttachmentKind.Image => Images,
        AttachmentKind.Document => Documents,
        AttachmentKind.Video => Video && ClipStills.IsClip(attachment),
        _ => false
    };
}