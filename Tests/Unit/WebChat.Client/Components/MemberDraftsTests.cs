using Domain.DTOs.Admin;
using Shouldly;
using WebChat.Client.Components.Admin;
using WebChat.Client.State.Admin;

namespace Tests.Unit.WebChat.Client.Components;

// What a member's row shows in its fields: what the admin API answered, and the owner's edits in
// between. Inés, the household's only owner, made herself a member; the change was refused ("the
// household's last owner stays an enabled owner") and her row went on showing Member under the
// heading Owner, since nothing she was answered replaced her edit.
public class MemberDraftsTests
{
    private static readonly AdminMember _ines = new("ines", "Inés Rivas", AdminMember.Owner, false, false, false);

    private static AdminMembers Members => new([_ines]);

    [Fact]
    public void ARefusedChange_PutsTheFieldsBackToWhatIsSaved()
    {
        var drafts = new MemberDrafts();
        drafts.Reset(Members);
        drafts.For(_ines).Role = AdminMember.Member;

        drafts.Answered(new HouseholdMembersState
        {
            Members = Members, Notice = new AdminNotice(AdminNoticeKind.Refused, "The household's last owner stays an enabled owner.")
        }, _ines.Id);

        drafts.For(_ines).Role.ShouldBe(AdminMember.Owner);
    }

    [Fact]
    public void AnEditNothingAnswered_IsKept()
    {
        var drafts = new MemberDrafts();
        drafts.Reset(Members);
        drafts.For(_ines).SeesAll = true;

        drafts.Answered(new HouseholdMembersState { Members = Members }, _ines.Id);

        drafts.For(_ines).SeesAll.ShouldBeTrue();
    }

    // Two owners on the members page: Ana made Carlos an owner, then Bea — whose page still said
    // Member — ticked "Sees all conversations" for him and saved. The page sent the role it had
    // loaded beside the tick, and Carlos was a member again with nobody told. A save says only what
    // this page changed, so another owner's change to the other field stands.
    private static readonly AdminMember _carlos = new("carlos", "Carlos", AdminMember.Member, false, false, false);

    public static TheoryData<string, Action<MemberDraft>, MemberEdit> OneFieldEdits => new()
    {
        { "role", draft => draft.Role = AdminMember.Owner, new MemberEdit(AdminMember.Owner, null) },
        { "reads Sugary logs", draft => draft.ReadsSugaryLogs = true, new MemberEdit(ReadsSugaryLogs: true) },
        { "uses Sugary", draft => draft.UsesSugary = true, new MemberEdit(UsesSugary: true) },
        { "uses WebChat", draft => draft.UsesWebChat = true, new MemberEdit(UsesWebChat: true) },
    };

    [Theory]
    [MemberData(nameof(OneFieldEdits))]
    public void ASaveOfOneField_SendsThatFieldAlone(string _, Action<MemberDraft> change, MemberEdit sent)
    {
        var drafts = new MemberDrafts();
        drafts.Reset(new AdminMembers([_carlos]));
        change(drafts.For(_carlos));

        drafts.EditOf(_carlos).ShouldBe(sent);
    }

    [Fact]
    public void AFieldChangedAndChangedBack_IsNotSent()
    {
        var drafts = new MemberDrafts();
        drafts.Reset(new AdminMembers([_carlos]));
        drafts.For(_carlos).Role = AdminMember.Owner;
        drafts.For(_carlos).Role = AdminMember.Member;
        drafts.For(_carlos).SeesAll = true;

        drafts.EditOf(_carlos).ShouldBe(new MemberEdit(null, true));
    }

    [Fact]
    public void NothingChanged_IsNothingToSave()
    {
        var drafts = new MemberDrafts();
        drafts.Reset(new AdminMembers([_carlos]));
        drafts.For(_carlos).SeesAll = true;
        drafts.For(_carlos).SeesAll = false;

        drafts.EditOf(_carlos).ShouldBeNull();
    }

    // Rows are saved one at a time and one is open at a time, so an edit left in a closed row must outlive the
    // others' saves, or the page drops it with nobody looking at it.
    [Fact]
    public void SavingOneMember_KeepsTheEditWaitingOnAnother_AndARefusalPutsBackItsOwnAlone()
    {
        var drafts = new MemberDrafts();
        drafts.Reset(new AdminMembers([_ines, _carlos]));
        drafts.For(_ines).SeesAll = true;
        drafts.For(_carlos).UsesSugary = true;

        var saved = _carlos with { UsesSugary = true };
        drafts.Reset(new AdminMembers([_ines, saved]));

        drafts.EditOf(saved).ShouldBeNull();
        drafts.EditOf(_ines).ShouldBe(new MemberEdit(SeesAll: true));

        drafts.For(saved).Role = AdminMember.Owner;
        drafts.Answered(new HouseholdMembersState
        {
            Members = new AdminMembers([_ines, saved]), Notice = new AdminNotice(AdminNoticeKind.Refused, "No.")
        }, saved.Id);

        drafts.EditOf(saved).ShouldBeNull();
        drafts.EditOf(_ines).ShouldBe(new MemberEdit(SeesAll: true));
    }

    // Another owner changed the member meanwhile: the row shows what is saved now, not an edit made over what was.
    [Fact]
    public void AMemberSomebodyElseChangedMeanwhile_IsShownAsSavedNow()
    {
        var drafts = new MemberDrafts();
        drafts.Reset(new AdminMembers([_carlos]));
        drafts.For(_carlos).SeesAll = true;

        var changed = _carlos with { Role = AdminMember.Owner };
        drafts.Reset(new AdminMembers([changed]));

        drafts.For(changed).Role.ShouldBe(AdminMember.Owner);
        drafts.EditOf(changed).ShouldBeNull();
    }
}