namespace Domain.DTOs.Mail;

// What came of a change asked of whoever keeps a mailbox: of a draft, a rule or a contact.
public enum ChangeEnd
{
    Done,

    // It is not there any more, or a draft no more: sent, thrown away or erased.
    Gone,

    // It is not as it was read, so it was left as somebody has it now.
    Changed,

    // Its provider will not have it so.
    Refused,

    // Its provider takes nothing more for now, and did nothing.
    NotNow,

    // It was asked for, and nobody answered whether it was done.
    Unknown
}