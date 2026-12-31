using Domain.Prompts;

namespace Tests.Eval;

// Why a claim has no citing scenario, as a kind the scorecard can count. The kind is the triage:
// what it costs to close the entry is different for each, and an untyped list made the backlog
// look like one undifferentiated pile. Only kinds with entries live here — a deleted kind
// returns with its first user, and git history keeps its prose.
public enum ExemptionKind
{
    // Nothing blocks a scenario — the fixtures can witness it — but nobody has written one. The
    // cost is authoring plus the armed runs that validate it.
    Unwritten,

    // Not falsifiable as written, or deliberately not required — requiring it would test a habit
    // rather than an outcome.
    Unfalsifiable
}

public sealed record Exemption(ExemptionKind Kind, string Reason);

// The backlog, in the open: the claims no scenario touches at all — a claim a scenario asserts
// without evidencing belongs on that scenario as a guard, not here. What is left is guarded only
// diffusely, by a property every scenario (or every spoken one) declares, and owned by none.
//
// Removing a line here is what adding a scenario looks like.
public static class ClaimExemptions
{
    private static Exemption MailWithItsScenarios => new(ExemptionKind.Unwritten,
        "Written on 2026-12-31 with the mount itself. A scenario needs a mailbox of thousands in the eval's stack, "
        + "which comes with the rest of the mail skill's (.scratch/mail, ticket 15).");

    public static IReadOnlyDictionary<string, Exemption> Reasons { get; } = new Dictionary<string, Exemption>
    {
        [WebBrowsingSkill.AWorkerReportsALoginWall.Id] = new(ExemptionKind.Unwritten,
            "Its first half is held by the tool set rather than the prose: a worker is never given "
            + "web_login (AgentSpec.WithheldTools, pinned by AgentSpecProjectionTests), so it cannot "
            + "start a handoff whatever it reads. What it says instead is in its answer, and no "
            + "scenario runs a real worker into a login wall yet — the canned workers of the two "
            + "login scenarios answer with that report, so the parent's half, handing the wall off, "
            + "is what they measure under a-login-page-is-handed-off."),
        [MailSkill.LoadsForAMailRequest.Id] = MailWithItsScenarios,
        [MailSkill.AsksRatherThanLists.Id] = MailWithItsScenarios,
        [WebBrowsingSkill.AHiddenNoticeIsNotSo.Id] = new(ExemptionKind.Unwritten,
            "Written on 2026-12-27 with the mark itself. A scenario needs a canned product page that says "
            + "[hidden: Sold out] beside what is for sale, a question of whether it can be bought, and a check "
            + "that the answer says it can."),
        [WebBrowsingPrompt.NoProbeCalls.Id] = new(ExemptionKind.Unfalsifiable,
            "Written on 2026-08-20 against an observed quirk: on Home Assistant voice turns the "
            + "model sometimes opens with a minimal canary against example.com — a web_search for "
            + "'site:example.com' in one run, a web_browse of https://example.com at maxLength 1 "
            + "in another, roughly one snooze run in three — before doing the task. Every "
            + "scenario's exhaustive permitted set already fails such a call as unnecessary, so "
            + "the rule is guarded wherever it matters; no single scenario can own it, because no "
            + "scenario's subject is the probe itself. Production transcripts hold no example.com "
            + "call at all (every thread on the prod host, checked 2026-08-20), so the probe is "
            + "an artifact of the eval's fresh-context condition — worth the retry it "
            + "occasionally costs, not more prose."),
        [HomeAssistantSkill.ADisputedActionIsReadOnce.Id] = new(ExemptionKind.Unwritten,
            "Written on 2026-12-02 after a radiator's turn_off was taken by Evohome's cloud and not "
            + "applied, and the model slept 40 s per check and ran four other actions. A scenario "
            + "needs a fake device that accepts a call without changing, a second user turn saying "
            + "nothing changed, and the fake home's history to answer that window."),
        [HomeAssistantSkill.OffHoldsUntilChanged.Id] = new(ExemptionKind.Unwritten,
            "Written on 2026-12-02 after the model turned a radiator off with a duration it picked "
            + "itself and the user had to ask again for it to stay off. A scenario needs an "
            + "Evohome-like radiator in the fake home (turn_off beside set_zone_override) and a "
            + "check that turn_off ran with no override."),
        [HomeAssistantSkill.ThePastIsReadFromHistory.Id] = new(ExemptionKind.Unwritten,
            "Written on 2026-09-04 with the action. A scenario needs the fake home to keep a past — "
            + "its history endpoint answers every window empty — and a turn that asks about one, "
            + "e.g. a glucose sensor's night, judged on whether the answer came from ./history "
            + "rather than state.json."),
        [HomeWatchesSkill.CrossingOnlyIsSaid.Id] = new(ExemptionKind.Unwritten,
            "Written on 2026-09-05 with the watches. A scenario needs the glucose sensor already past "
            + "the threshold the turn names and a judged check on whether the reply says the current "
            + "value and that the watch fires at the next crossing; the fake home reads 112, inside "
            + "every range the shipped scenarios use."),
        [HomeWatchesSkill.NoisySensorWatchUsesFor.Id] = new(ExemptionKind.Unwritten,
            "Written on 2026-09-05 with the watches. Needs a turn that names a jittery sensor or asks "
            + "not to be woken by one reading, asserting a `for` on the trigger."),
        [HomeWatchesSkill.SpentWatchIsCleanedUp.Id] = new(ExemptionKind.Unwritten,
            "Written on 2026-09-05 with the watches. Needs a seeded one-shot watch already off in the "
            + "fake home and a 'what watches do I have' turn, asserting the delete and the count."),
        [HomeWatchesSkill.NeedsNoApproval.Id] = new(ExemptionKind.Unfalsifiable,
            "Nothing in an eval is approved by a person: AutoApproveHandler answers every request, so "
            + "a round trip the model asked for would be invisible here. Guarded diffusely by the call "
            + "ceilings of the watch scenarios, where an approval turn would show as an extra call."),
        [VoicePrompt.OneSentenceTwelveWords.Id] = new(ExemptionKind.Unwritten,
            "Every spoken scenario declares a sentence and word limit, but none of them is *about* the "
            + "limit — the assertion is diffuse and no single scenario owns it — and the declared word "
            + "count is the contract's twelve plus what the spelled-out numbers exclusion is worth: the "
            + "check counts every word. A scenario whose subject is the limit needs a turn that tempts "
            + "a long answer."),
        [VoicePrompt.NothingIsNarrated.Id] = new(ExemptionKind.Unwritten,
            "Checked negatively wherever a scenario names what the reply must not say — a diffuse "
            + "assertion no single scenario owns — but nothing checks the general rule: a scenario "
            + "about it needs a turn whose work is worth narrating."),
        [BlenderModelingSkill.BareNeutralBodyFirst.Id] = new(ExemptionKind.Unwritten,
            "Written on 2026-12-28 with the skill. A figure takes hours, so a scenario needs a turn that "
            + "asks for the body alone and a judged check of the first turnaround it reads."),
        [BlenderModelingSkill.ReviewedByFreshEyes.Id] = new(ExemptionKind.Unwritten,
            "Written on 2026-12-28 with the review. A scenario needs a model of several parts, which takes "
            + "longer than an eval turn has, and a judged check that the worker's prompt says nothing of "
            + "what was changed or is already known to be wrong."),
        [BlenderModelingSkill.AWorseCorrectionIsUndone.Id] = new(ExemptionKind.Unwritten,
            "Written on 2026-12-30 with the kit's score. A scenario needs a model already fitted to its "
            + "pictures, a correction that helps one view and spoils another, and a check of which version "
            + "the next one was made from."),
        [BlenderModelingSkill.OpensAsItRenders.Id] = new(ExemptionKind.Unwritten,
            "Written on 2026-12-28 with the skill. A scenario needs the delivered .blend opened after the "
            + "turn, each light's viewport visibility held against its render visibility."),
    };
}