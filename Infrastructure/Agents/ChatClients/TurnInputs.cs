using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs.Channel;

namespace Infrastructure.Agents.ChatClients;

// The one answer to what a turn may show its model. A file is read once and shown on every send after, so
// file_read asks when it reads and a send when it is made (docs/adr/0029), each of the model it runs on and
// of who would answer it just then: between the two a patch moves a turn to another model, and a plan is left
// alone for a while. Nothing of either is kept here.
//
// writesSoundDown: whether there is a model to hear a sound for one that is not played it (ISoundListener).
public sealed class TurnInputs(
    ModelAccess access, IModelCapabilityCatalog? catalogue = null, LemonadeHost? box = null, bool writesSoundDown = false)
{
    // A host that knows nothing of its models.
    public static TurnInputs Permissive { get; } = new(new ModelAccess(OpenRouter: true, Plan: null));

    // plan: the household's ChatGPT plan where the request goes to it first; null where it has none, or where
    // the request is made again without it. hasLine: whether the conversation has a line of its own to the plan.
    public ModelInputs Of(string model, ChatGptPlanPayment? plan, bool hasLine = false) =>
        LemonadeModelId.IsLemonade(model) ? OnTheBox(model) : Hosted(model, plan, hasLine);

    // A plan takes neither sound nor video, so both are for a request OpenRouter answers. One read while it did
    // is left out of what the plan is sent, never a reason to ask OpenRouter instead: the conversation is cached
    // with the plan, and read anew there a long one costs more than the clip is worth.
    private ModelInputs Hosted(string model, ChatGptPlanPayment? plan, bool hasLine)
    {
        var listed = AsListed(model, catalogue?.GetAcceptedAttachmentKinds(model));
        var byOpenRouter = plan?.Takes(model) != true && access.OpenRouterServes(model);
        return listed with
        {
            Video = byOpenRouter && listed.Video,
            // No attachment kind, so it is asked on its own.
            Audio = byOpenRouter && catalogue?.AcceptsAudio(model) != false,
            OnChatGptPlan = hasLine && plan?.TakesOnItsLine(model) == true,
            SoundWrittenDown = writesSoundDown
        };
    }

    // Answered by the box that has the model. A box's wire takes no audio part, so a recording is named and not
    // sent; and nothing of a turn on it goes anywhere else, a sound to be written down included.
    private ModelInputs OnTheBox(string model) =>
        AsListed(model, box?.ModelOf(model)?.AcceptedAttachmentKinds) with { Audio = false };

    // Permissive wherever the catalogue is silent, the same rule AttachmentCapability states: what a model takes
    // is discovered from the provider, and a lookup that has not answered yet must not remove the feature from
    // everyone.
    private static ModelInputs AsListed(string model, IReadOnlyList<AttachmentKind>? kinds) => kinds is null
        ? ModelInputs.Everything(model)
        : new ModelInputs(
            model, kinds.Contains(AttachmentKind.Image), kinds.Contains(AttachmentKind.Video), kinds.Contains(AttachmentKind.Document));
}