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
# The news is what went on since the side chat last read the main chat (MainChatNews), the reply being written
# included, or "what is it doing now?" could not be answered.
#
# Unmeasured wording: the suite proves when it is sent and with what.
name: side_chat
purpose: A question asked in a side chat is answered there, without carrying on the main chat's task.
priority: ChannelOverride
budget: 400
placeholders: news
---

[By the host: this message was sent in a side chat, opened beside the main chat. Everything before the first message marked like this one is the main chat; it goes on by itself, and nobody there sees what is said here. Answer this message. Do not carry on, redo or take over what the main chat is working on, even if it looks unfinished. Your tools and files are the ones the main chat is using, so change something only if this message asks you to.]

<!-- part: news -->
[What has gone on in the main chat since, oldest first:
{{news}}
End of the main chat's news.]

<!-- part: news-so-far -->
[What has gone on in the main chat since, oldest first. Its reply is still being written, and this is as far as it has got:
{{news}}
End of the main chat's news.]
