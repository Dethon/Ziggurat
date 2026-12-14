using JetBrains.Annotations;

namespace Domain.DTOs.Channel;

// AcceptedAttachmentKinds is discovered from the model provider rather than configured, so it is
// stamped on the way into the catalogue and is null in configuration. Efforts is configured: the
// reasoning efforts this model takes beside the ones every model is offered
// (AgentConfigPatch.SupportedEfforts), null for a model with none of its own.
[PublicAPI]
public record PatchableModel(
    string Id,
    string Name,
    IReadOnlyList<AttachmentKind>? AcceptedAttachmentKinds = null,
    IReadOnlyList<string>? Efforts = null);