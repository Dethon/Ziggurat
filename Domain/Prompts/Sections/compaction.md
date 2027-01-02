---
# What a model is asked when its conversation is summarised, and what it reads in place of what the
# summary covers (CompactedConversation, OpenRouterChatClient). Never part of any agent's
# instructions: the ask is the last message of one request nobody reads but the host, and the summary
# is read as a note where the conversation it stands for was.
#
# The ask says twice what it is not (the person's reply, the turn's end) because the turn it lands in
# was told the opposite a few messages up: persistent mode's rules say a reply with no call ends the
# turn and that none may only report. The list is what a resumed turn was seen to need on Codex,
# whose compaction this follows: the request in the person's words, what is done and where it lives,
# what failed, and the next step.
#
# What the summary is read after, word for word, is the person's own latest messages (Codex keeps
# them the same way): the part that says so is picked where any were kept, and the plain one where
# none were. A message too long for what is left of their budget is cut in the middle, at "cut".
#
# Ahead of both stand the texts of the skills the covered part had loaded ('skills'), as they were: the
# base prompt says a loaded skill's text stays in the conversation and is never loaded again, and the
# host never offers one the conversation holds, so a summary that took the text away left the model
# without it for good. A message of its own, so that it reads the same after the next summary.
#
# The to-do list the covered part left stands after either, as its last answer gave it ('todos'): what is
# done and what is left is the one thing a summary must not blur, and a model wrote it down exactly.
#
# At the end of either comes 'kept-in-full' where the turn's own file tools reach the conversation as it was
# (ConversationFileSystem). The mounts section lists it from the first turn, since it calls its list
# complete and any other path out of reach: this part says when there is use for it.
#
# Unmeasured wording: the suite proves when it is asked and how the answer is read back.
name: compaction
purpose: A conversation too long to keep sending whole is summarised by its own model, which then reads the summary in place of what it covers.
priority: ChannelOverride
budget: 400
placeholders: summary, skills, todos, root, search, read
---

[By the host: this conversation has grown too long to keep sending whole. Your next reply is not read by the person and does not end their turn: it takes the place of everything above as your own record of it, and you carry on from it afterwards. Call no tool. Write the handoff you would want if you had to resume this work knowing nothing else:

- what the person asked for, in their own words where the words matter, and every preference, limit and correction they gave;
- what has been done and decided, and why, with the paths, names, commands and values needed to pick it up;
- what was tried and did not work, so it is not tried again;
- where the work stands right now, and what you were about to do next;
- what is still weak or unverified.

Be specific and complete rather than short. Leave out pleasantries and whatever a later step replaced.]

<!-- part: summarised -->
[By the host: the conversation up to this point was too long to send whole. What follows is the summary you wrote of all of it, your work so far included. Carry on from it: do not redo what it says is done, and read a file again rather than trust a detail you are unsure of.]

{{summary}}

<!-- part: summarised-after-words -->
[By the host: the conversation up to this point was too long to send whole. The person's messages just above are the latest they wrote in it, word for word: any older are left out, and the oldest kept may be cut short. What follows is the summary you wrote of all of it, your work so far included. Carry on from it: do not redo what it says is done, and read a file again rather than trust a detail you are unsure of.]

{{summary}}

<!-- part: kept-in-full -->
[By the host: this conversation is also kept in full, one text file per turn under `{{root}}`, the highest number the latest: what was said, and each of your calls with what it answered. When you need something the summary leaves out (an exact value, an error's words, what the person said), look for it there with `{{search}}`, or read a turn with `{{read}}`, before you ask the person again or answer from memory.]

<!-- part: skills -->
[By the host: the skills loaded in the part of this conversation you read below as a summary, each word for word. They are still loaded: do not load them again.]

{{skills}}

<!-- part: todos -->
[By the host: your to-do list as it stood at the end of the part of this conversation you read above as a summary. Go on from it, by the same numbers, unless you have changed it since.]

{{todos}}

<!-- part: cut -->
[… the host cut the middle of this message …]
