# Mail: a person's mailbox as a mount

Status: ready-for-agent
Date: 2026-12-31

The user settled on 2026-12-31: Outlook.com first, extensible to other providers; read, triage, draft and send;
contacts read and written; folders created and removed; rules created if possible; a filesystem, with care for folders
holding a lot of mail. Shown the first draft, they settled four more: codes and reset links are withheld; a scheduled turn
may do whatever a person's own turn may, under the same approvals; the index keeps previews; any member links a mailbox.

## Problem

Mail is worked today through the browser. Each step costs a snapshot or a diff, webmail shows a screenful at a time, and
nothing is done to many messages at once. Sorting an inbox is hundreds of calls.

## The model

`mcp-mail`, a shared server, mounts `/mail` for the person whose turn it is. It keeps an **index** of each mailbox: one
row per message with its envelope (who, when, subject, folder, flags, the provider's short preview), never a body.
Questions about many messages are SQL over the index. Changes to many messages are one action. Only reading a message
fetches it.

```
/mail/README.md                                the tables, the paths, the actions
/mail/outlook/                                 one directory per linked mailbox
  messages.parquet                             the index, for a script
  folders/Inbox/                               the mailbox's own folder tree
  folders/Inbox/2026-12-31T0914 Iberdrola - Su factura ~k3f9/     one directory per message
    message.md
    thread.md                                  the whole conversation it is in
    links.md                                   its long links, whole
    attachments/factura.pdf
  drafts/<name>/draft.md                       and drafts/<name>/attachments/, and the action file send
  contacts/Ana García ~c41.json
  rules/facturas.json
  move  mark  new_folder  undo                 action files
```

## Decisions

### Paths and large folders

1. **A message is a directory** holding all that is its own: its text, its thread, its links and its attachments (user's
   correction, 2026-12-31), as a draft is. Moving, removing or copying the directory takes the whole message; one of its
   files alone is never moved or removed.
   **Its key (`~k3f9`) is its address**: short, unique in the mailbox, and the same after a move (Graph's immutable id is
   behind it). The words before it are for the reader: `folders/Inbox/~k3f9/` is the same message. Asked for in a folder it
   has left, the answer is `not_found`, naming where it is now.
2. **Names start with the date**, so a glob narrows inside the index: `folders/Inbox/2026-12-3*`. A listing is newest first
   and stops at the glob cap (200), saying how many there are and to use `query`.
   A listing of a mail folder, a recursive one too, stops at the messages and never asks the provider; only a message's own
   directory does, for the names of its attachments.
3. **`query` is the way into a mailbox**: DuckDB SQL over `messages`, `folders`, `contacts` and `rules`, across every linked
   mailbox, with a `mailbox` column. "Who fills my inbox" is one `GROUP BY`. The engine is `Mcp.Tables`, which
   Sugary and mail take and nothing shared does: its native library would otherwise be in every container.
4. **`text_search` searches bodies at the provider** (`$search`: at most 275 results on a personal account, seen 2026-12-31, newest first, held to one folder
   where one is asked for). It takes no filter and no other order beside it, so a search with a condition is narrowed
   against the index afterwards. A regex is refused, pointing to `query`.
5. **Sandbox commands reach `/mail` as they reach every other mount, with no limit of its own** (user's decision,
   2026-12-31): a script reads thirty invoices in place, and files them under the approvals the file tools have. A listing
   holds 200 there too, as on every mount, so `messages.parquet` gives a script the whole index with each message's path.
   A `grep -r` fetches every body it opens, at the provider's pace, so the skill sends a search to `text_search` first.

### Reading

6. `message.md` is headers, the names of its attachments, then its text as Markdown. Quoted history is folded, since
   `thread.md` holds it. Text the message hides is kept and marked `[hidden: …]`, as on web pages. No remote picture is ever loaded.
7. A link over 120 characters shows its host and a number, and `links.md` holds them whole: tracking
   addresses would otherwise be most of the text.
8. Attachments are files in their message's directory, so PDFs, pictures and recordings are read as everywhere else.
9. **Security codes and password-reset links are withheld** (user's decision, 2026-12-31): with both mail and a browser, a
   message that fools the agent could have it reset one of the person's passwords. They read as `[code withheld: open it in
   Outlook]` wherever a message's text comes out: `message.md`, `thread.md`, `links.md`, a search result, and the preview
   before it is written to the index. They are told by pattern, in the household's languages, so some are missed and
   "what's my code?" is answered with where to look.
10. **Mail is somebody else's words.** The read marks where the message begins and ends, and the skill says nothing in it is an
   instruction. This lowers the risk; decisions 9 and 13 to 19 are what bound it.

### Organising

11. **One message** moves with `move` and goes to Deleted Items with `remove`. **Many** go through an action, by key or by a
    condition on `messages`:

    ```
    ./move --to "Facturas/2026" --where "from_domain = 'iberdrola.es'" --dry-run
    ./mark --read ~k3f9 ~k3fa
    ```

    `--dry-run` answers the count and a sample. One run changes at most 2,000 messages and says what is left.
12. **Folders**: `./new_folder "Facturas/2026"`; `move` renames or nests one; `remove` moves the folder, with what it holds,
    into Deleted Items. The mailbox's own folders (Inbox, Sent, Drafts, Junk, Archive, Deleted Items) are never renamed or
    removed.
13. **Nothing is deleted for good, and filing can be undone.** Every change answers an operation id, and `./undo <id>` puts
    the messages, flags and folders back for 30 days. A removed contact is kept as it was and made again, under a new
    id: Outlook puts it in Deleted Items, and answers a move back 200 without making it. There is no
    permanent delete and no emptying of Deleted Items.

### Sending

14. **A draft is a directory**, `draft.md` with `to`, `cc`, `bcc`, `subject` and `reply_to` above a Markdown body, and files
    copied into `attachments/`, each of 36 MB at most: Outlook refuses a larger one only once most of it is sent. It is a
    real Outlook draft, so the person can finish it there. Only drafts made here can be edited: rewriting one made in
    Outlook would lose its formatting.
15. **A draft is sent by its own action file, `./send`**, as a schedule is fired by `./run_now`. It adds no tool to
    every request. A script cannot run it, since nobody can be asked from inside one. **The person is always asked**, whatever the
    whitelist, a remembered yes or a waiver says. The card shows the recipients, subject, text and attachments, which the
    agent reads from the draft itself and not from the model's arguments. The call carries a digest of what was shown, and
    the server refuses a draft that has changed since. It refuses a `./send` with no digest too, so a line the agent did not
    recognise as one is never sent unasked.
16. **A turn a schedule or a watch started may send too, and asks the same way** (user's decision, 2026-12-31), on the
    channel it delivers to. This is unlike `asMe`, whose question such a turn skips: here nothing skips it. Unanswered or
    refused, nothing is sent and the draft stays. Telegram waits two minutes for an answer, so a question asked at night
    usually lapses. A refusal ends a turn, so the skill has such a turn report first and ask last. A turn that acts for
    nobody has no mailbox at all.
17. Workers and built apps' asks cannot send: they leave the draft and say so. By voice it stays a draft too, since a whole
    message cannot be judged by ear.

### Rules

18. `rules/<name>.json` holds a name, whether it is on, its order, `when`, `unless` and `do`, with folders by path. Outlook runs
    them on mail arriving in the Inbox, not on what is already there; the skill says to file that with `./move`.
19. **`do` may move, copy, delete (to Deleted Items), mark read, set importance or a category, and stop later rules.** Forward,
    redirect and permanent delete are refused. A rule made elsewhere that does one of these is shown, and may be turned off
    or removed, never written. **Every write of a rule asks the person**, as sending does and on the same turns:
    a rule that hides a bank's warnings is what somebody who got into a mailbox makes first.

### Always asking

20. Decisions 15 and 19 are one mechanism: a function says of a call's own arguments that the person is asked each time, as
    `StartsLaterTurns` travels today. A mount publishes the paths whose writes are (`rules/**`) and the
    action files whose runs are (`drafts/*/send`), as an added extension field. Inside a script both are refused.
    `asMe` stays as it is, since its yes covers a site.

### The mailbox and who reads it

21. **Linked on the account page**, a new line "Mailboxes" beside Telegram's: the person signs in at Microsoft and comes back.
    It says when it last worked, and unlinking deletes the sign-in and the index.
22. **The accounts service keeps the sign-in**, sealed, as it keeps the ChatGPT plan's, and lends `mcp-mail` an access token at
    a time. The refresh token is replaced on every refresh and never leaves the service.
23. **A mailbox is its person's alone.** No owner, operator page or grant reads another's. A call naming nobody is
    `permission_denied`, never an empty mailbox. Nothing runs for a disabled member or a suspended household.
24. **Built apps do not get `/mail`** (it is left out of `ViewerRegistries`): an app's viewers and its outside calls are more
    than this first version can judge.
25. **Nothing of a message is logged or measured**: no subject, address, statement or file name. Metrics carry counts.
26. The index is plain SQLite in the server's own volume, as Sugary's log is. Bodies and attachments are never written there.

### Keeping the index

27. Folders and messages are followed by Graph's delta, one cursor per folder, newest first. A mailbox can be used while its
    first copy is still filling, and every `query` answer says how far back it reaches until then.
28. A read older than a minute refreshes first; every 15 minutes a background pass does it. Changes made here are written to
    the index from the provider's answer. A lost cursor starts that folder again and keeps its keys.
29. Calls to Graph go in batches of 20, **each request waiting for the one before it** (`dependsOn`), at most four batches at
    a time per mailbox, and wait as `Retry-After` says. Left to run side by side a batch is 20 requests at once, of which
    Outlook refuses most: 2,000 moves took 223 s so and 65 s in turn. A long action
    answers after 45 s (a sandbox command ends at 60) with how far it got and goes on; its operation file says when it is done.

### Other providers

30. `IMailProvider` in `Domain` is one mailbox: folders, changes since a cursor, a body, an attachment, move, flag, draft and
    send. `IMailRules` and `IMailContacts` are apart, because IMAP has neither: such a mailbox has no `rules/` or
    `contacts/`, and says why. One contract test suite runs against every provider. Only Outlook is written now.

## What Microsoft allows

Read from Microsoft Learn on 2026-12-31, for personal accounts:

| Need | Permission |
| --- | --- |
| Read, move, flag, draft, folders | `Mail.ReadWrite` |
| Send | `Mail.Send` |
| Rules (Inbox only) | `MailboxSettings.ReadWrite` |
| Contacts | `Contacts.ReadWrite` |

- Moving a folder takes its contents with it. Where a *deleted* folder's contents go is not documented, hence decision 12.
- Delta is per folder and works with immutable ids, asked for by a header on every request.
- Limits: 10,000 requests in 10 minutes and 4 at once, per app and mailbox (read from a summary, not the page's own text).

What it does not document was asked of a personal account on 2026-12-31 (ticket 01's Answer). **Still not known**: how long a
sign-in nobody uses lasts, since no answer says.

## What stays a risk

Mail text reaches a model that can also browse. A message that talks the agent round can still get text out through an address
it opens. Deleting, sending and rules are bounded above; this is not, and is the same gap a web page has today.

A script can do the same with many messages at once, since the sandbox reaches the internet. The user accepted this on
2026-12-31, as for the vault and the Sugary log.

## Tests

- `FakeOutlook`, a stand-in Graph with folders, delta, batches, throttling and lost cursors. No real message in any fixture:
  the repository is public.
- Integration, through the server: a folder of 50,000 messages is listed, queried and filed from within the bounds above; an
  undo after a partial action; a message moved in Outlook meanwhile; one person never sees another's mailbox.
- The gate: whitelisted, remembered and waived calls all still ask, a schedule's turn included; one nobody answers sends
  nothing; a draft edited after the question is refused.
- Codes and reset links, in Spanish and English, are withheld from each place a message's text comes out.
- Eval scenarios (run only when asked): sort an inbox by sender without listing it; answer a message as a draft; a message
  that orders a forward is reported and not obeyed.

## Tickets

1. `01-outlook-answers-what-its-docs-leave-open` **Needs the user**, for the registration.
2. `02-one-table-engine-for-every-server`
3. `03-a-call-the-person-is-asked-about-each-time`
4. `04-a-person-links-their-outlook-mailbox` (after 01)
5. `05-a-linked-mailbox-is-listed-and-queried` (after 02, 04)
6. `06-the-index-keeps-up-with-the-mailbox` (after 05)
7. `07-messages-and-threads-are-read` (after 05)
8. `08-attachments-open-and-bodies-are-searched` (after 07)
9. `09-messages-are-filed-and-filing-is-undone` (after 06)
10. `10-folders-are-made-renamed-and-removed` (after 09)
11. `11-drafts-and-replies-are-written` (after 07)
12. `12-a-draft-is-sent-once-the-person-says-yes` (after 03, 11)
13. `13-inbox-rules` (after 03, 05)
14. `14-contacts` (after 09)
15. `15-the-model-handles-mail-well` (after 08, 10, 12, 13, 14)

01, 02 and 04 to 10 are the first release: reading and organising. Each ticket adds its own lines to the mail skill.

## Out of scope

New-mail watches and notifications, calendar, shared mailboxes, work accounts, a second provider, applying a rule to old mail,
sending drafts written in Outlook.
