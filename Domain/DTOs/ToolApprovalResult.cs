namespace Domain.DTOs;

// Installed pages send these as numbers: a new answer goes last.
public enum ToolApprovalResult
{
    Rejected,
    Approved,
    ApprovedAndRemember,
    AutoApproved,

    // A yes to this call that also waives every later approval of the conversation for its asker
    // (IApprovalWaivers).
    ApprovedForConversation
}

public static class ToolApprovalResultExtensions
{
    public static bool LetsThrough(this ToolApprovalResult result) =>
        result is ToolApprovalResult.Approved or ToolApprovalResult.ApprovedAndRemember
            or ToolApprovalResult.AutoApproved or ToolApprovalResult.ApprovedForConversation;
}