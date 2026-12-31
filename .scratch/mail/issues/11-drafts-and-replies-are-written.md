# Drafts and replies are written

Status: done
Blocked by: 07

## What

"Draft an answer saying Thursday works" leaves a draft the person can finish here or in Outlook.

- `drafts/<name>/draft.md` holds the recipients, the subject, what it replies to and a Markdown body; files are copied into
  `attachments/`.
- A reply keeps its thread and quotes what it answers, as Outlook would.
- Only drafts made here can be edited. One made in Outlook is read, and an edit is refused with the reason.
- `remove` puts a draft in Deleted Items.

## Done when

- [x] A new message, a reply and a reply to all appear in Outlook's Drafts as a person would expect them, Markdown drawn
      as formatting.
- [x] An edit changes that draft and makes no second one.
- [x] A file from another mount is attached, small and over 3 MB; one over the limit is refused with the limit.
- [x] An address that is not one is refused when the draft is written, naming it.
- [x] A draft finished or sent in Outlook meanwhile is not written over.

## Seen on the real Outlook, 2026-12-31

- A reply to all goes to its sender and everybody else it went to, its person left out, with the copied ones copied. It keeps the
  conversation, brings the inline pictures, and quotes under a rule of its own; its text is written, read back and changed as the
  file has it, and the quote is not in the file.
- A small file is attached in one call, listed and detached. **Detaching was refused** (`ReturnPreferHeaderNotAllowed`) until no
  removal asked for a minimal answer, which Outlook gives of changes alone.
