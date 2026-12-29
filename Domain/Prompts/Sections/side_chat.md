---
# What the model is told ahead of a message sent in a side chat (SideChatPrompt, TurnDecoration): a question asked
# beside the main chat, whose whole line the side chat's own begins with. Never part of any agent's instructions,
# which are every request's cached prefix, the main chat's too.
#
# With every message rather than the first alone: a side chat summarised since (CompactedConversation) would
# otherwise have forgotten that it is one, and gone on with the main chat's task. It says where the main chat ends,
# since nothing else in the line does, and that the task is still the main chat's, which the model has just read
# itself working on. The tools are not withheld, so it says when one may change something.
#
# What went on in the main chat since is there as its own messages (SideChatLine), after the first message under a
# heading of the host's (`news`), or the model would take them for its own work in the side chat. What a reply being
# written has said and called since its last finished step is no message yet, so it is told (`under-way`), or "what is
# it doing now?" could not be answered.
#
# Unmeasured wording: the suite proves when it is sent and with what.
name: side_chat
purpose: A question asked in a side chat is answered there, without carrying on the main chat's task.
priority: ChannelOverride
budget: 400
placeholders: said
---

[By the host: this message was sent in a side chat, opened beside the main chat. Everything before the first message marked like this one is the main chat, and so is what the host says went on there since; it goes on by itself, and nobody there sees what is said here. Answer this message. Do not carry on, redo or take over what the main chat is working on, even if it looks unfinished. Your tools and files are the ones the main chat is using, so change something only if this message asks you to.]

<!-- part: news -->
[By the host: what follows, up to the next message sent in the side chat, went on in the main chat meanwhile.]

<!-- part: rewritten -->
[The main chat was rewritten since you last read it. The last messages you had read there are gone from it, and what follows them above, if anything, stands in their place.]

<!-- part: replying -->
[The main chat's reply is still being written. The steps it has finished are above.]

<!-- part: under-way -->
[The main chat's reply is still being written. The steps it has finished are above, and since then it has got this far:
{{said}}
End of what the main chat has under way.]
