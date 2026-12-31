# Drafts and replies are written

Status: ready-for-agent
Blocked by: 07

## What

"Draft an answer saying Thursday works" leaves a draft the person can finish here or in Outlook.

- `drafts/<name>/draft.md` holds the recipients, the subject, what it replies to and a Markdown body; files are copied into
  `attachments/`.
- A reply keeps its thread and quotes what it answers, as Outlook would.
- Only drafts made here can be edited. One made in Outlook is read, and an edit is refused with the reason.
- `remove` puts a draft in Deleted Items.

## Done when

- [ ] A new message, a reply and a reply to all appear in Outlook's Drafts as a person would expect them, Markdown drawn
      as formatting.
- [ ] An edit changes that draft and makes no second one.
- [ ] A file from another mount is attached, small and over 3 MB; one over the limit is refused with the limit.
- [ ] An address that is not one is refused when the draft is written, naming it.
- [ ] A draft finished or sent in Outlook meanwhile is not written over.
