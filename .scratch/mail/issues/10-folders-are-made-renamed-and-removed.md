# Folders are made, renamed and removed

Status: ready-for-agent
Blocked by: 09

## What

The agent can reorganise the folder tree: `./new_folder` makes one, `move` renames or nests one, and `remove` puts one, with
all it holds, in Deleted Items. Each is an operation that can be undone.

## Done when

- [ ] A nested folder is made in one call, its missing parents with it.
- [ ] A renamed or nested folder keeps its messages, their keys and its own subfolders.
- [ ] A removed folder comes back whole by undo.
- [ ] The mailbox's own folders are never renamed, moved or removed, whatever language they are named in.
- [ ] A name already taken, and a folder moved into itself, are refused in words that say what to do.
