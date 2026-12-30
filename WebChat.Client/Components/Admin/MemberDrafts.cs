using Domain.DTOs.Admin;
using WebChat.Client.State.Admin;

namespace WebChat.Client.Components.Admin;

// The members page's fields: what the admin API answered — on opening and after every change — and
// the owner's edits in between. A refused change changed nothing, so the fields go back to what is
// saved rather than keep showing the edit under a row that says otherwise.
public sealed class MemberDrafts
{
    private readonly RowDrafts<AdminMember, MemberDraft> _drafts = new(member => member.Id, MemberDraft.Of);

    public MemberDraft For(AdminMember member) => _drafts.For(member);

    // What this page changed and nothing else: the role, sees-all, Sugary, WebChat and the Sugary log grant are saved
    // together, and a field sent as it was loaded would put back whatever another owner made it since
    // (Ana made Carlos an owner; Bea's page, still saying Member, ticked his sees-all and made him a
    // member again). Null when the page changed none of them: there is nothing to save.
    public MemberEdit? EditOf(AdminMember member)
    {
        var draft = For(member);
        var edit = new MemberEdit(
            draft.Role == member.Role ? null : draft.Role,
            draft.SeesAll == member.SeesAll ? null : draft.SeesAll,
            draft.ReadsSugaryLogs == member.ReadsSugaryLogs ? null : draft.ReadsSugaryLogs,
            draft.UsesSugary == member.UsesSugary ? null : draft.UsesSugary,
            draft.UsesWebChat == member.UsesWebChat ? null : draft.UsesWebChat);
        return edit.ChangesNothing ? null : edit;
    }

    public void Reset(AdminMembers members) => _drafts.Reset(members.Members);

    // What was asked of the member whose change was sent last; the others' edits were not in it.
    public void Answered(HouseholdMembersState state, string? sent)
    {
        if (state.Notice?.Kind == AdminNoticeKind.Refused && sent is not null)
        {
            _drafts.Forget(sent);
        }
    }
}

public sealed record MemberDraft
{
    public string Role { get; set; } = AdminMember.Member;
    public bool SeesAll { get; set; }
    public bool ReadsSugaryLogs { get; set; }
    public bool UsesSugary { get; set; }
    public bool UsesWebChat { get; set; }

    public static MemberDraft Of(AdminMember member) => new()
    {
        Role = member.Role, SeesAll = member.SeesAll, ReadsSugaryLogs = member.ReadsSugaryLogs, UsesSugary = member.UsesSugary,
        UsesWebChat = member.UsesWebChat
    };
}