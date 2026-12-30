# A working copy per conversation

Status: in progress

Several conversations change the same built app at once, each publishing its own work.

## Before

One working tree per app, shared by every conversation: `./publish` commits another's half-done work, `./restore` takes
its edits away, an edit under a running `./check` voids what it says, and `app-run`/`app-build` share one copy unlocked.

## The model

- **Shared files** (`tree/`): what a conversation that changed nothing sees. Once the app is published they are the
  served commit's files, and only the server writes them. Before its first publish they are everybody's working files:
  there is no version yet to make a copy from.
- **Working copy** (`copies/<name>/`): one conversation's own files of a published app, at the same path `/apps/<slug>`.
  Made by its first change, from the served commit; gone when it publishes, when it is restored to the served version,
  or when its conversation is deleted. Keyed by `ConversationContext.Workspace`, so a side chat, and a fire of a
  schedule, work in the copy of the conversation they belong to.
- A copy has a **base**: the served commit it was made from. It is **behind** when another commit is served since.
- Its **name** is seven letters and digits, hashed from the conversation: the preview's address and `./restore` use it.
  It starts with a letter no hash has, so it is never read as a commit.

## Actions

- `./publish`: refused while behind, naming what is served; refused while conflict marks of an update are left. Else as
  today, of this conversation's files. Then the shared files are the published ones and the copy is gone. Nothing
  changed here: says so and serves what is served.
- `./update` (new): merges what is served since the base into the copy, three ways, and moves the base. Text conflicts
  are marked in the file (`<<<<<<< this conversation` … `>>>>>>> published`); where no mark can be left this
  conversation's file stays, and is named. What the files held is kept as a commit. A build's output (the served root,
  where the app's package.json has a build script or its .gitignore names the root) is not merged but taken out, so
  a publish is refused until it is built again.
- `./restore`: to the served version, ends the copy. To a commit, changes the files and leaves the base, but for a kept
  commit, whose own base comes with it. To another conversation's name, brings that copy's files and base here.
- `./rollback`: as today; this conversation's copy is not behind by it, every other one is.
- `./diff`: against the copy's base unless a revision is named.
- `./history`: also names this conversation's base, and the other conversations' unpublished copies.
- `./check`: on this conversation's files, at a preview origin of their own. Results and passes are the copy's; a
  publish hands them to the app.

## Addresses

`<slug>-<id>-preview-<name>` shows what that conversation sees; `<slug>-<id>-preview` the shared files.

## Sandbox

`app-run` and `app-build` work in `~/apps/<slug>`, the conversation's own workspace, one run at a time.

## What it keeps

- An app's size counts its repository, its shared files, and what each copy changed.
- The agent's sweep of gone conversations asks the apps server too, which answers for every household. It judges a
  household's store by everything its servers keep, since one server may keep only of the conversation that is gone.
- A copy whose conversation is gone leaves its unpublished work as a kept commit.
- Apps already on the volume: a tree that differs from the served commit is kept as a commit the first time the app is
  opened.

## Order

1. Working copies, `./update` and the publish refusal. 2. The sandbox's builds. 3. Previews and checks. 4. The sweep.
5. Skill, rules, glossary.
