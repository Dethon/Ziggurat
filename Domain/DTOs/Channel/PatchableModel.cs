using System.Text.Json.Serialization;
using JetBrains.Annotations;

namespace Domain.DTOs.Channel;

// AcceptedAttachmentKinds is discovered from the model provider rather than configured, so it is
// stamped on the way into the catalogue and is null in configuration. Efforts is configured: the
// reasoning efforts this model takes beside the ones every model is offered
// (AgentConfigPatch.SupportedEfforts), null for a model with none of its own. CompactAtTokens is
// configured too and the agent's alone to read, so never said to a client: the size a conversation on
// this model is summarised at where that is not the deployment's (openRouter.compactAtTokens), and so is
// ContextTokens: what the model holds, where that is less than the deployment sends (openRouter.maxContextTokens).
[PublicAPI]
public record PatchableModel(
    string Id,
    string Name,
    IReadOnlyList<AttachmentKind>? AcceptedAttachmentKinds = null,
    IReadOnlyList<string>? Efforts = null,
    [property: JsonIgnore] int? CompactAtTokens = null,
    [property: JsonIgnore] int? ContextTokens = null);