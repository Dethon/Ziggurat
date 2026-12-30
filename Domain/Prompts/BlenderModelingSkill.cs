namespace Domain.Prompts;

// The doing rules of making a 3D model, loaded when a request makes or corrects one. It ships with the
// sandbox, whose image carries the Blender it works with (docs/adr/0039).
// Its words and claims are Skills/blender-modeling.md; this is the handle the server and the scenarios hold.
public static class BlenderModelingSkill
{
    public const string Name = "blender-modeling";

    private static readonly PromptDocument _document = PromptDocuments.Skill(Name);

    // The whole trigger: the one line about this skill that is in every turn.
    public static readonly string Description = _document.AsSkill().Description;

    public static readonly string Body = _document.Text;

    public static readonly SkillText Text = new(Name, Description, Body);

    public static readonly PromptClaim LoadsForAModel =
        _document.Claim("blender-modeling.loads-for-a-model");

    public static readonly PromptClaim LookedAtBeforeItIsShown =
        _document.Claim("blender-modeling.looked-at-before-it-is-shown");

    public static readonly PromptClaim BareNeutralBodyFirst =
        _document.Claim("blender-modeling.bare-neutral-body-first");

    public static readonly PromptClaim ReviewedByFreshEyes =
        _document.Claim("blender-modeling.reviewed-by-fresh-eyes");

    public static readonly PromptClaim AWorseCorrectionIsUndone =
        _document.Claim("blender-modeling.a-worse-correction-is-undone");

    public static readonly PromptClaim OpensAsItRenders =
        _document.Claim("blender-modeling.opens-as-it-renders");
}