---
paths:
  - "Accounts/Mailboxes/**"
  - "Accounts/OAuth/**"
  - "Accounts/Pages/MailboxPages.cs"
  - "Accounts/Internal/MailboxesApi.cs"
  - "Domain/DTOs/Mail/**"
  - "Domain/Tools/Mail/**"
  - "McpServerMail/**"
  - "Tests/Integration/Fixtures/FakeOutlook.cs"
  - "Tests/Integration/Fixtures/FakeGraph.cs"
---

# Linked mailboxes

- **A mailbox is its person's alone** (user's decision, 2026-12-31): any member links their own with no owner's switch, and no owner, operator page or grant opens another's.
- **The refresh token never leaves accounts**; `mcp-mail` alone is lent an access token. It names the person instead of proving them, unlike a household's configuration, because it also reads mailboxes on a clock.
- A disabled member's or suspended household's mailbox is listed as `Stopped`, never left out: the mail server deletes what it kept of a mailbox it is no longer told of.
- **The callback's address is registered with Microsoft** (README, "Outlook mailboxes"): moving the route breaks every deployment's app.
- A sign-in is sealed for household + person + mailbox, under the household's data key: `rewrap-household-keys` opens each one too.

## The mail server

- **A message's key is its own for good**: found by it in any folder, never given to another message, and kept through a move or a folder copied again. Numbers begin at random per linked mailbox, since an old conversation may hold keys of an index that is gone.
- **No path of `/mail` leads an app to mail**: `SharedServers.KeptFromApps` keeps the server out of `ViewerRegistries` and gives it no name an ask could declare.
- **Nothing a person or a sender wrote reaches a log or a metric**: not a subject, an address, a folder's name or a statement. The mount says so of itself (`IsPersonal`), and the agent measures its failures by code alone.
- **Outlook is called through `GraphCalls` alone**: it holds each mailbox to four requests at once, sends several calls as a batch whose calls run in turn, and asks again only what was put off.
- **Security codes and links that reset a password or sign in are withheld** from every reader, the person's own agent included (user's decision, 2026-12-31): whoever writes to a mailbox may be talking to its agent.
- **No text of a message leaves unjudged**: `MessageText` is the one way to a body, and a subject and a preview are judged before they reach the index (`MailSecrets`). A body is never written to disk or a log.
- **What came attached is served as it is, and held in memory alone**; a message that came attached goes through `MessageText` as any other.
- What a sender wrote is told between lines that hold the message's key, the one thing in the file no sender knows.
- **A mailbox is written in its turn alone** (`MailUpkeep.InTurnAsync`), from its provider's own answer to a change, and never from a page read before it.
- **A change is asked for only where its message or folder is as the operation says it was**: that one rule keeps what its person moved since, and what an undo may touch.
- An operation's step is kept as asked before the provider is; one never answered is settled by the next whole reading of the mailbox, not asked again blindly. A restart ends what was going on.
- **A draft is its person's to finish in Outlook**: nothing here writes over what they changed there. A draft is written only where what it says is what was last written here (a digest is kept, never its text), and only as the version that was looked at (`If-Match`).
- **No rule that forwards, redirects or deletes for good is written or turned on here** (decided 2026-12-31), nor one with something `RuleTerms` has no name for. Made in Outlook, it can be turned off or removed.
- **Contacts are read whole, and only when somebody asks about them**: Graph documents their changes by the folder alone and says nothing of how one removed is told. `me/contacts` holds Outlook's own folder of them; those a person made are listed by themselves.
- A contact is kept whole in the index, notes included, unlike a message's text: it is its person's own words, and `./undo` puts it back for 30 days even where the deleted items were emptied. **One text is one contact** (`ContactFile`): it is what is kept, compared and undone.
- A contact made whose answer was lost is one of its name with a higher number than the operation: numbers only grow. A part added to `ContactParts` needs its provider's name (`GraphContact`).
- A rule is written with `create` and `edit` alone, sealed as a send is: by the rule as it was and as it would be. The rules are the provider's to answer and in no index.
- A term added to `RuleTerms` needs its provider's name (`GraphRule`), or it would be a condition nobody applies.
- **Sending and every write of a rule are asked about each time** (user's decision, 2026-12-31), whatever is whitelisted, remembered or waived, on a schedule's turn too. Workers, scripts, apps' asks and turns spoken to a satellite do neither. A contact asks as any other write.
- **Nothing is sent without the seal of what its person was shown** (`DraftToSend.Seal`): judged in the mailbox's turn against the draft as Outlook has it then. A send with none is refused, whoever asks.
- **A send is asked for once** (`GraphCall.Once`): again only after a 429. One whose answer was lost is asked about, never repeated, and `TriedAt` has the next question say so.
- The draft's own text is the first element of its HTML, found by its id (`IDraftHtml`), and is read back into Markdown from there. **What is written must read back the same**: `DraftHtmlTests` holds the two to each other.
- An address is judged here: Outlook takes any words for one and says nothing.
- A file on its way into a draft waits in the container's `/tmp`, which the compose file mounts in memory.
- **Steps of messages go many at once and in no order; those of folders one at a time, in theirs.** A step that stands on another is a folder's.
- The mailbox's own folders are told by `IsOwn` (Graph's `wellKnownName`), never by a name or by having a `Role`: Outlook has more of them than there are roles.
- A long action answers before a sandbox command's own end (`Filing.AnswerWithin` in the server's `appsettings.json`, 60 s in the sandbox).
- An answer older than it should be says so (`MailTrouble`, `RefreshedAt`); a provider that is away never fails a read.
- An `IMailProvider` answers `MailProviderContract`. `FakeGraph` answers as the real one was seen to; what it is taught, try on the test account first.

## Microsoft, as seen on 2026-12-31 with a personal account

- It consents to an app nobody verified, and answers no lifetime for the refresh token. A replaced one still refreshes.
- There is no address to end a sign-in at: only the person removes the app, on their Microsoft account.
- An ended sign-in is `invalid_grant`; a wrong or expired app secret is `invalid_client`, which linking again does not mend.
- A message erased for good still opens by its id, and **changing it brings it back**: only its folder's changes say that it left.
- **Two folders of one name are never side by side, whatever their case**: making one is 409, renaming 400 and moving **500 `ErrorMoveCopyFailed`**, as a folder moved into itself is. Moving one to the deleted items fails so where its name is there already. A folder's id, and its messages', stay through all of it; `msgfolderroot` is where to move one to the top.
- A move answers with the whole message, body included, whatever `$select` says; `Prefer: return=minimal` answers 204 with nothing. A folder that is gone is 404 `ErrorToFolderNotFound`, a message 404 `ErrorItemNotFound`.
- **A search answers the newest 275 messages, in one folder or in all, and says nothing of there being more**: `$top` and paging do not pass it. It reads attachments too (a CSV seen), ignores accents, and matches a bare word by how it begins but a quoted one whole.
- **A draft changed since it was read answers 412** to `If-Match` with its etag, and one asked without it is written over. Its HTML comes back as it was sent, ids and styles kept.
- A file over 3 MB goes in parts to an address of its own, **asked with no token**. 36 MB is taken; one of 40 is refused at the part that passes 37.5, never when it is begun.
- An attachment's `size` is its bytes and some 190 more, and `hasAttachments` is false for a message with only pictures in its text.
- Folder changes come newest first, 512 a page at most, and name only what changed; a message's size cannot be asked there. `/me/mailFolders/delta` answers every folder at any depth, with `wellKnownName`.
