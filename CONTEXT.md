# Ziggurat

An AI agent reachable over several transports, with its own tools, memory and
observability. This file is the glossary: what each term means here, and which
near-synonyms not to use for it. It holds no implementation detail.

## Observability

**Metrics publisher**:
The fire-and-forget thing a caller holds to record a metric. Publishing through it
cannot fail, cannot block and cannot be observed.
_Avoid_: metrics client, metrics writer, telemetry publisher

**Metric sink**:
The transport a metrics publisher drains into. Sending through a sink is a real
network operation that may fail.
_Avoid_: metrics backend, metrics transport, metrics exporter

## Metrics dashboard

**Metric family**:
One kind of metric as the dashboard shows it: the events it lists, the breakdown it
charts, and the choices the user has made about how to see them. Each family gets its
own page, and a family is the unit anything about the dashboard is added or changed in.
_Avoid_: metric type, metric category, page

**Breakdown**:
A metric family's numbers grouped by one dimension over one date range. It is what a
family's chart draws, and a family only ever has one at a time — choosing differently
replaces it.
_Avoid_: grouping, chart data, aggregation

**Dimension**:
What a breakdown groups by: who sent it, which model, which stage, which satellite. It
says how to split the numbers up and never what the numbers are.
_Avoid_: group by, facet, axis

**Aggregation**:
How a set of durations is reduced to one number — the average, a percentile, the
largest, or how many there were. It is a separate choice from which quantity is being
measured, and where both apply they are chosen independently.
_Avoid_: metric, statistic, rollup

## Client live connection

These terms apply to both browser clients, the chat client and the metrics
dashboard. They share the vocabulary and not the code: each client has its own
implementation, and `docs/adr/0008-the-two-browser-clients-stay-separate.md`
records why. Terms marked _chat client only_ describe something the dashboard
does not have.

**Live connection**:
The client's single ongoing link to its hub. It outlives any one transport
instance: it survives being torn down and built again, and while it is live the
client receives server pushes.
_Avoid_: connection service, hub client, socket

**Hub connection**:
One transport instance underneath a live connection. It is disposable and gets
replaced whole; nothing outside the live connection holds one across a replacement.
_Avoid_: connection, channel, socket

**Rebuild**:
Throwing away the hub connection and building a new one. Everything bound to the
old instance is gone afterwards.
_Avoid_: reconnect, restart, refresh

**Reconnect**:
The transport restoring itself without being replaced. The same hub connection
comes back, so anything bound to it is still bound.
_Avoid_: rebuild, retry

**Becoming live**:
The moment the client can talk to the server again, whether it got there by a
rebuild or a reconnect. Callers that must recover after an interruption care about
this, never about which of the two happened.
_Avoid_: connected event, online

**Connection epoch**:
How many times the client has become live. Two epochs being different is the only
reliable way to tell that an interruption happened, because a recovery can start
and finish without anyone observing a disconnected state in between.
_Avoid_: generation, connection id, sequence number

**Catch-up**:
Re-reading whatever arrived while the client was not listening, so that what is on
screen is true again. It is needed because a hub only pushes what happens while
someone is attached and never replays a gap. It never runs on the first
connection, where ordinary start-up loads the same data.
_Avoid_: reload, refresh, resync, backfill

**Session recovery** (chat client only):
The work that has to happen every time the client becomes live again for the
server to treat it as the same user in the same space: identifying the user,
rejoining the space, re-sending the push subscription. It never runs on the first
connection, where ordinary start-up does that work with the extra steps the first
connection needs. It re-establishes an identity and is a separate job from
catch-up, which re-reads data.
_Avoid_: reconnection handler, resubscribe, rehydrate

**Hub call** (chat client only):
Something the client asks the server to do over the live connection and waits on:
fetching topics, sending a message, answering an approval. It goes in the opposite
direction to a server push, and unlike a push it can only happen while the
connection is live.
_Avoid_: invoke, request, RPC, server call

**Not live** (chat client only):
The answer a hub call gives when it could not be made, because the client was
between connections or still getting one up. It is one of the two things any hub
call can come back with, the other being the server's own answer, and it never
means the server said no.
_Avoid_: disconnected, offline, failed, null

## Conversation

**Turn**:
One message the agent answers, and everything that comes back from it. It is what
waits its place in a conversation, what decides where its replies go, and what
reports how long the answer took. A conversation runs one at a time.
_Avoid_: message, request, exchange, prompt

**Turn key**:
What a turn is dispatched under, so a reply can say which turn it answers. Every
reply of a turn carries it back, and the receiving side compares rather than infers:
a conversation outlives a turn, so asking the conversation gives the wrong answer
whenever an answer is late, an announcement arrives mid-conversation, or a device
reconnects. Every turn has one, whether the channel it came from supplied it or not.
_Avoid_: message id, correlation id, stream id, request id

**Line**:
A conversation's messages in the order they were kept. A turn reads it as it starts and
leaves its own on it as it ends, and nothing of a turn still running is on it. It is not
all there for the same reader: a failed turn is on the line for the person who asked and
hidden from the model. A turn is not alone on it either, since a schedule may deliver
into the conversation while a person's turn runs.
_Avoid_: history, transcript, log, thread

**Chat command**:
A message that steers the conversation instead of being answered by it. It never
reaches the agent and produces no reply, so it is not a turn. It also never waits
behind one: stopping a turn is itself a command, and it is useless unless it arrives
while the turn it stops is still running.
_Avoid_: control message, instruction, slash command

**Conversation group**:
Every message for one conversation and one agent, taken as a single thing. The
agent, the history it restored and the conversation its replies land in belong to
the group rather than to any one turn, and none of it exists until the group's first
turn does — a group that only ever carries commands builds nothing.
_Avoid_: session, thread, conversation

**Delivery identity**:
The conversation a turn's replies actually land in, which is not always the one its
message came from. Everything the turn produces is filed under it: the history it
appends to, the approvals it raises, the events it reports. The rule is to name a
conversation someone can open, so a scheduled task fires under the conversation it
delivered into and not under the schedule.
_Avoid_: conversation id, target conversation, delivery key

**Conversation identity**:
The one identity a conversation goes by, in every spelling at once: the topic a
client opens and the address the agent's replies come back under are the same
identity written two ways. It is authored in one place, so translating between its
spellings is never a caller's job, and a value that does not parse as one is not a
broken identity — it is some other channel's address passing through.
_Avoid_: conversation id, composite key, chat-and-thread pair

**Topic**:
The lasting record of one conversation: what it is called, when it began, when it was
last written to, and how much of it has been read. It is what a row in the chat client
is, and it is what everything about retention acts on. A conversation group is its
runtime counterpart and never outlives the process, so a topic outlives every group that
ever ran on it.
_Avoid_: conversation, thread, chat, session

**Side chat**:
A conversation opened beside another, its **main chat**, to ask something without interrupting it. It knows
all that was said there, and reads with each message what went on there since, a running reply's finished
steps included; nothing said in it reaches the main chat unless a person adds it. It is a topic of its own,
kept under the main chat and in no list of topics, and it is deleted with it. A side chat has none of its own.
_Avoid_: fork, thread, sub-chat, btw

**Review copy**:
A conversation another channel opened, shown on the review host as well so it can be
read afterwards: what was sent, with its files, and what came back. The channel that
opened it stays where the conversation lives — its id is the delivery identity — and
the review host only shows it, as a topic over that same conversation. The channel
asks for one per message; it never names where it goes.
_Avoid_: mirror, review topic, shadow conversation

## Topic lifecycle

**Topic index**:
The ordered record of a space's topics, most recently written first. It decides which
topics the list shows and which are archived (those archived by hand are kept in an
ordering of their own beside it), and it is the only way the list is ever read — a topic
missing from it does not exist to anyone looking. Where a row stands in the ordinary list
is its place, not the index's.
_Avoid_: topic list, recency index, sorted set

**Place**:
Where a topic stands in one person's ordinary list. It is by when the topic began, newest
first, until that person moves it, and nothing written to a topic changes it. The archive
and a search have no places: they are by last write.
_Avoid_: position, sort order, pin

**Archived**:
Out of the ordinary list, whole and readable. A topic is archived once its last write is
old enough, which is where it sits in the index and nothing it has been told, or sooner
because somebody **archived it by hand**, which is. Either way writing to it makes it
current again in the same act; one archived by hand can also be moved back, until its age
would archive it anyway. It is archived for everyone who lists it, moves neither its last
write nor its purge, and costs the ordinary list nothing.
_Avoid_: hidden, soft delete, inactive

**Purge**:
A topic ceasing to exist because nothing wrote to it for long enough. It is never a
decision taken about a particular topic and leaves no record behind, and it takes
everything belonging to that topic at once: its history, what it is searched by, and the
files sent to it.
_Avoid_: delete, expire, cleanup, retention sweep

## Chat streaming

**Topic stream** (chat client only):
A topic's one reply in flight, from the page taking it up to its single ending. Every page takes
a reply up the same way, the one that sent the message included. A topic has at most one, and it
ends exactly once however it ends: the reply finishing, the stop button, or the topic being deleted.
_Avoid_: active stream, streaming state, stream session

**Stream lease** (chat client only):
What whoever took a topic stream up holds. It is the only way to add to that stream or
end it, and a stale one can do neither — once the topic has moved on to another
reply, the lease on the old one no longer speaks for it.
_Avoid_: stream handle, stream token, stream id

**Page conversation** (chat client only):
The page's own copy of one conversation: the messages it shows and where they came from — read from
the hub, kept by this device on the last visit, or written here. It alone decides whether something
that arrives is a message it shows already, where a new one goes, and whether what came replaces
what is shown or goes on from it. It is a copy: the conversation itself is the agent's.
_Avoid_: message list, message cache, message pipeline

**Open conversation** (chat client only):
The conversation on screen, of one agent in one space. A new one is open before anything of it exists,
and stays the same one when its first words or file make a topic of it. It is left when another takes
its place, when the agent or the space changes, or when it is deleted, and a microphone open for it
closes with it.
_Avoid_: current topic, active chat, selected conversation

## Chat attachments

**Attachment**:
A file a person sends as part of a turn. It is part of what they said rather than
something added on their behalf, so it is never decoration, and it reaches the model
as content of the same message as the text. A turn may carry attachments and no text
at all.
_Avoid_: upload, file, media, blob

**Attachment reference**:
What stands in for an attachment everywhere the bytes are not wanted: where the file
rests, what kind it is, what it is called and how large it is. It is what a
conversation's history keeps, so reading a history costs the same whether or not
files were ever sent.
_Avoid_: file id, attachment metadata, pointer, handle

**Upload store**:
Where an attachment's bytes rest between being sent and being read, for a channel that
would otherwise have nowhere to keep them. It is a holding area and not a place anyone
works: nothing is edited there, nothing is found there by looking, its contents are
reached only by naming a reference, and what it holds is eventually swept. A channel
whose transport already keeps the file has none.
_Avoid_: attachment store, staging mount, uploads folder

**Hydration**:
Putting bytes back where a reference to them sits, on the way to the model and never
on the way in, whoever put the reference there — a person who sent an attachment, or
the model itself reading an image off a mount. It reaches back the whole conversation:
only a request's pictures past the newest hundred, or past 20 MB of them, become
placeholders, under the providers' own caps. A reference whose bytes are gone hydrates to a placeholder naming
the file.
_Avoid_: rehydration, inlining, resolving, expansion

**Tool result**:
What a tool answered a call with: its words, and the pictures, clips and sounds it
announces, whose bytes rest elsewhere. It reads the same while its turn runs and once
its conversation is read back, to the model and to whoever is shown the call.
_Avoid_: tool output, tool response, envelope (one announcement inside it)

**Read image**:
An image the model asked for and was shown, whatever it was read from — a file on a
mount, a picture on a page. It is not an attachment — nobody sent it, and the model
asked for it — so it arrives inside the tool result that answered the read, never as
part of what a person said. Its bytes rest with the agent rather than with a channel,
on a clock of their own, and what it was read from outlives it: an image that is no
longer in view can always be asked for again.
_Avoid_: attachment, inline image, viewed file, screenshot

**Landing**:
Putting an attachment into a sandbox as a real file, so the model can run something against it
rather than only look at it. It happens once, on the way in, and only where the agent has a
mount with a workspace; an attachment that cannot be landed is still what the person said.
_Avoid_: copying, staging, syncing, saving

**Attachment capability**:
Whether a model accepts a kind of attachment at all. It belongs to the model and not
to the agent or the conversation, so it changes when the model does, and it is always
asked of the model the turn will actually run on.
_Avoid_: modality support, model features, vision support

## Dictation

**Dictation**:
One run of a microphone that ends as words. It is never a message and never becomes
one: the audio lives only until the words are out of it, nothing keeps it afterwards,
and what is finally sent cannot be told apart from typing. A person holding a button
in the chat client and a person recording in Telegram are both dictating. It may also
end with nothing said, the audio thrown away before any words are asked of it, which
is not a failure and leaves no trace at all.
_Avoid_: voice message, audio message, recording, voice note

**Transcript**:
The words a stretch of audio turns out to hold, and the only part of it anything
downstream ever sees. It carries no trace of the audio — not how long it was, how loud
it was, or that there was audio at all.
_Avoid_: transcription, recognition result, speech text

**Latched dictation**:
A dictation carrying on with nothing held down. It is the same dictation and not a new
one: the same audio keeps accumulating under the same clock, and only the way it can end
changes, from letting go to pressing. The chat client and the speech typist both have it;
in the speech typist it is a setting rather than something reached mid-dictation, so a
binding either latches or is held and never both in one press. There the target window
also stops being pinned: a latched dictation survives a window change, and its words
follow the focus.
_Avoid_: locked recording, hands-free, toggle mode

## Speech typing

These terms describe a dictation that ends in a person's own keyboard instead of a
conversation. A speech typist dictates in exactly the sense above — the word is not
reserved for the channels — and these are the parts of it the channels have no need
of, because a channel has one place for words to go and a desktop has as many as
there are windows.

**Speech typist**:
A program on a person's own machine that turns their dictations into typing in
whatever they were already working in. It belongs to no conversation and reaches no
agent: nothing it produces is a message, and it remembers nothing once the words are
out.
_Avoid_: dictation client, voice keyboard, dictation app

**Binding**:
A key a person holds to dictate, together with the language the words are expected in
and the vocabulary they should be spelled by. Several exist at once, and choosing one
is choosing all of it — there is no mode to be in and nothing to switch.
_Avoid_: hotkey, shortcut, keybind, profile

**Segment**:
A stretch of one dictation, cut where the person paused, that is turned into words on
its own and typed the moment it is ready. It is a part of the dictation and never a
dictation itself: it inherits the binding, it is understood in the light of the
segment before it, and its words join the ones already typed.
_Avoid_: chunk, fragment, piece, utterance

**Injection**:
Words arriving in another program as though the person had typed them there. Nothing
downstream can tell that they did not, which is what makes it injection rather than
delivery.
_Avoid_: paste, output, send keys, emit

**Target window**:
The window a held dictation was begun in front of, and the only one its words are
allowed to arrive in. A held dictation whose target stops being the one in front ends
where it is, with the rest of its words unsaid — words in the wrong window are worse
than missing ones. A latched dictation has no target: its words follow the focus.
_Avoid_: focused window, active window, foreground

## Channel connection

**Connection generation**:
One unbroken run of the agent's link to a channel, from the moment it is established
to the moment it drops. Anything the agent learned about the channel by asking it
belongs to that run and no other, because the next run may be talking to a different
process.
_Avoid_: session, connection instance, epoch

**Not connected**:
The state a channel link is in before its first connection and for the whole of a
reconnect. It is not one behaviour: each thing a caller can ask for answers it in the
way its own caller needs, and which way that is belongs to the question rather than to
the state.
_Avoid_: disconnected, offline, dead

## Memory

**Decoration**:
Everything prepended to a user turn on its way to the model that the user did not
type: who sent it, from where, when, what alert they dismissed, and what the agent
remembers about them. It exists only on the copy sent to the model and is never
persisted.
_Avoid_: prefix, envelope, wrapper

**Recall block**:
The decoration that carries remembered facts. The model is told to look for it by
name.
_Avoid_: memory context, memory prefix

**Extraction window**:
The slice of conversation the memory extractor reads, rendered with turn markers so
the extractor knows which turn is the current one.
_Avoid_: context window, history slice

**Memory anchor**:
The point in a conversation's persisted history that an extraction window is cut at.
It is taken before the current turn is persisted, so it excludes the turn that
produced it.
_Avoid_: anchor index, offset, cursor

**Unremembered user**:
A user with no stored memory entries. They may still have a personality profile, and
their turns are still considered for extraction, so they can stop being one at any
turn — except on a turn addressed to the Lemonade chat host, which is never extracted
from and so can never be the turn that enrols them. A user here is an account: a turn
acting for none, such as the voice guest's, is not an unremembered user but nobody,
and nothing is recalled for it or extracted from it.
_Avoid_: user with no memories, new user, memoryless user, "skip recall" user

## Voice satellite

**Satellite connection**:
One run of the hub's link to a satellite, from the moment it dials to the moment
it has finished unwinding. It is the thing that runs: nothing outside it holds a
reference to it, and a drop ends it for good — the next attempt is a new one.
_Avoid_: satellite session, link, socket

**Satellite session**:
The satellite as something the rest of the hub can address. Callers that have
nothing to do with the wire — a reply being spoken, an announcement, an alarm —
find it by satellite id and use it to queue audio, send a control event or read
the current turn. It lives exactly as long as one satellite connection, but it is
reached from the outside rather than run.
_Avoid_: satellite connection, satellite state

**Wake announcement**:
What the satellite tells the hub when its own wake detection fires: how loud the
wake word was, how confident it was, what triggered it, and how loud the room was
just before. Every part of it is optional, because it comes from a peer with no
schema and older firmware sends none of it.
_Avoid_: wake signal, wake event, wake metadata

**Wake turn**:
The turn a wake announcement opens. It is the only turn whose loudness is worth
recording, because it is the only one the user announced by speaking the wake word.
_Avoid_: first turn, initial capture

**Follow-up turn**:
A turn the hub opens by itself after a reply, with the microphone live and no wake
word. It has no wake announcement of its own and never will.
_Avoid_: continuation, second turn

**Capture**:
The satellite's microphone while it is open, from the moment the hub starts listening
to the moment it stops and says what the room sounded like. It knows nothing about
turns: a wake turn and a follow-up turn each open one, and so does a spoken question,
which is not a turn at all. It always ends, once, whatever becomes of the satellite.
_Avoid_: recording, mic session, utterance

**Spoken question**:
A question the agent asks aloud in the middle of a turn, such as an approval, and what
came of it: an answer, somebody else's voice, silence, or that nobody can be said to
have been asked. Only a question heard to its end can be met with silence.
_Avoid_: approval prompt, voice prompt

**Satellite identity**:
Which satellite something is about, said once: the satellite itself, the room it is
in, and the person it belongs to. Everything the hub reports about a satellite names
it this way, so a report cannot name two of the three and forget the last.
_Avoid_: satellite id, room, device info

**Reply speaker**:
The one thing that turns an agent's answer into audio on a satellite — deciding what
is a speakable segment, having it synthesised, queueing it, and reporting how it went.
It serves both a live answer and one delivered to a satellite that was not listening
when it was written.
_Avoid_: reply handler, send reply, TTS pipeline

## Satellite playback

**Playback queue**:
The one place audio waits its turn to be heard on a satellite. Only one thing is
audible at a time, so everything anyone wants spoken there — a reply, an
announcement, an alarm, a prompt, an earcon — goes through it and is heard in the
order it accepted them.
_Avoid_: playback loop, audio channel, speaker

**Playback job**:
One stretch of audio handed to the queue to be heard as a unit, along with what kind
of thing it is. The kind is what the queue reads to decide how much of that kind it
will hold at once and how it is treated on the way out.
_Avoid_: playback item, utterance, segment

**Playback outcome**:
The single fact about a job that ends it. Every job accepted or turned away gets
exactly one, and never more: it was heard to the end, it was cut short, it broke, it
was turned away, or the connection died before it could be heard. Whoever queued the
job learns it from that one fact and nothing else.
_Avoid_: playback result, callback, completion

**Refusal**:
An operation declined outright with a stated reason. A refusal is not a failure: the
caller is told why, and nothing was attempted. Two places use the word. The playback
queue refuses a job so it never waits and is never heard, for three reasons — the
satellite is gone, the queue already holds as much of that kind as it will, or a
low-priority job arrived while anything was queued. The media library refuses a file
operation that a live download owns, for five reasons — reading text that is not a
status file, reading a rendered status file as bytes, landing anything inside a live
download's directory, moving any of that directory out, and deleting a path that is
neither a download nor its status file.
_Avoid_: rejection, drop, error

**Preemption**:
A high-priority job cutting the line. Everything already queued when it arrived is
cut short as well, not just whatever was audible at that moment, so an alarm is heard
next rather than after the rest of an answer.
_Avoid_: cancellation, interruption, barge-in

**Drain**:
A job being heard all the way to its end. It means the satellite finished playing,
not that the hub finished sending — the hub is always done sending first, because the
satellite plays at real time.
_Avoid_: completion, finish, flush

## MCP server hosting

**MCP host**:
The three things every MCP server in the repo has, whatever else it does: its own
settings available to everything it registers, a server, and an HTTP transport.
_Avoid_: server host, web host, bootstrap

**Tool server**:
An MCP server that offers the agent things to call — tools, prompts, filesystem
mounts — and nothing the agent can be pushed from. It only ever answers.
_Avoid_: mcp server, backend server, resource server

**Channel server**:
An MCP server the agent can be pushed from. A person or an event reaches the agent
through it, and a reply comes back the same way.
_Avoid_: transport server, gateway

**Dual-role server**:
A server that is both at once: it offers the agent tools and it can also raise
something with the agent unprompted. Its channel-protocol tools are hidden from the
model.
_Avoid_: hybrid server, mixed server

**Alert**:
A timer that came due or an alarm, ringing until somebody dismisses it or its rounds run out: a
timer's in two minutes, an alarm's in half an hour unless it was written shorter or longer.
It rings on the satellites it names, and on its people's chat clients and Telegram where none
of those can be heard or can say what it is about, or where nobody stopped a glucose alarm on them
for three minutes. Dismissed in one place it ends everywhere: on a satellite by anyone at home, on
a channel by any one of its people, and a timer by anyone at home who asks the agent.
_Avoid_: notification, announcement (that is said once and needs no dismissal), reminder

**Outbound surface**:
A channel server's ability to carry a reply back to a person. Direction is named from
the agent's side, so a reply travelling agent → channel → person is outbound. A
dual-role server that only ever raises alerts has no outbound surface: it accepts the
reply and drops it.
_Avoid_: inbound surface, reply channel, delivery path

**Mount identity**:
The one name a filesystem mount is known by. Its resource address, its mount point
and the name it publishes to the agent all come from it, so they cannot disagree.
_Avoid_: mount name, filesystem name, mount point

**Move-out check**:
The question a mount answers before a path leaves it. A move between two mounts is a
copy followed by a delete of the source, so the mount losing the path is never asked
to move anything and its own refusals never run. The check asks it first, before any
byte is streamed, and a mount with nothing to say allows it.
_Avoid_: move guard, cross-mount guard, pre-move check

## Virtual filesystem

**Virtual path**:
A mount point followed by a path under it. It is the only coordinate system that crosses
the tool boundary: the only spelling the filesystem prompt teaches, the only one the
registry resolves, and the only one that may appear in a tool's answer. Anything the model
reads out of a response can be passed straight back into another tool.
_Avoid_: full path, absolute path, mount-relative path

**Backend coordinates**:
How a backend spells a path to itself — container-absolute for a disk root, mount-relative
with or without a leading slash elsewhere. Backends disagree with each other, and that is
fine on the wire. It must never appear in a response the model sees.
_Avoid_: real path, physical path, native path

**Transfer**:
A copy or a move across any two virtual paths — same mount or not, file or directory. It is
one operation with one answer, and it is not a backend's native copy or move: those work
inside one mount, while a transfer may span two, recurse a directory and report what
happened to each entry.
_Avoid_: copy, move, cross-mount copy, file operation

**Arriving file**:
A file on its way to a mount from another, which comes in parts. Until the part that says it is the
last it is no file of the mount's: nothing lists, reads or prints it, and what is at its path stays
as it was. One nobody finishes is dropped an hour after its last part, or sooner for later ones to
the same place.
_Avoid_: partial file, temp file, upload, staged file

**Workspace**:
The one directory under a mount where a file put there stays there. It is a claim the mount
makes about itself rather than something a caller finds by trying, and most mounts have none —
having one says the mount is somewhere work can be done, not merely read.
_Avoid_: home directory, writable root, scratch space

**Landing target**:
A mount's claim that attachments may be put into it. It is a separate claim from being able to
run commands: a mount can be somewhere work is done without being somewhere a person's files
belong.
_Avoid_: landing mount, attachment destination, sandbox mount

## Web browsing

**Browse session**:
The pages kept open on the model's behalf, with their history and everything they have
been asked. It is what makes a second call to the same page cheaper than the first and
what makes a sequence of actions add up, and it goes quiet on its own after long enough
idle — so anything that only means something inside it stops meaning anything then.
_Avoid_: browser session, page handle, browsing context

**Tab**:
One page a browse session holds open, reached only through the refs it stamped — the
model never sees a tab, it names what it wants and the want finds its page. A session
keeps a few and quietly lets go of the one longest untouched, so a tab closing is
ordinary housekeeping rather than an error, and asking again is how it comes back.
_Avoid_: window, page slot, browser tab

**Bot wall**:
What a site puts in a page's place to tell people from programs, known by whoever made it and by
what gets past it: some clear themselves, some are one button to press, some are a person's to
answer, and some have already refused. It is not the page, so what it says is never read as the
page's words, nor its status as the page's answer. Only a page that may be asked for again is taken
past one; a wall an action led to is told as it stands.
_Avoid_: captcha page, gate, challenge, block page

**Element ref**:
A short handle standing for one thing on the page a person could act on. It is issued
by the snapshot that found it, finds its way back to the tab that stamped it, and is
superseded when that tab's page is replaced or read afresh — so it is a coordinate and
not an address: nothing outside can be reached with one, and the same element seen later
is a different ref, never a reused one. Acting on a page does not by itself unmake the
handles on it, or a form could not be filled a field at a time.
_Avoid_: selector, element id, locator, node id

**Image ref**:
An element ref's counterpart for a picture: what `view_image` is asked for, spelled
apart from the refs that name things to act on. The two are separate namespaces because
a ref's shape is what says which tool it was meant for — a tool given the other kind can
refuse it by name instead of failing to find it. It lives as long as the tab that
stamped it still shows the page that was browsed.
_Avoid_: image id, image handle, picture ref

**Image entry**:
What a browsed page says about a picture in the place the picture sits: its ref, and
the best name the page gives it. It stands where the image stood because position is
part of what an image is about, and it is what the model reads to decide whether the
picture is worth asking for. A picture too small to be about anything gets no entry
and no ref.
_Avoid_: image listing, image catalogue, thumbnail, image placeholder

**Hidden part**:
Text a page holds and does not show now: a closed menu or tab, a notice for another case. It is
read in its place with the rest, and marked once, however much is in it. What is only out of view,
below the fold or behind a cookie wall, is shown; so is what is written for a screen reader.
_Avoid_: invisible text, collapsed content

**Label**:
The best name a page gives a picture: the words its image entry speaks, and the words
the note that replaces a fetched picture uses. One picture, one label — the entry and
the note must say the same words, or the tool reads as having fetched something else.
It is chosen from what the page offers about the picture — a description, a caption, a
link's words, a filename — none of which is the label itself, only where one may come from.
_Avoid_: caption, alt text, image name

## Households

**Household**:
The people who share one Ziggurat: their agents, spaces, keys and shared data. Every person
belongs to exactly one, and nothing a household shares is visible to another. The code calls it
a tenant, and the operator's own is the home household.
_Avoid_: tenant (in prose), family, account, organisation

**Household configuration**:
What a household is, kept by the accounts service in versioned sections — its settings, agents,
keys, features and spaces — with its secrets sealed under a key of its own. A server reads only
its own section of the calling household's configuration.
_Avoid_: tenant settings, household config file, profile

**Shared server**:
A server the deployment runs for every household, answering each call for the household its
verified token names.
_Avoid_: cloud server, common server, global server

**Own server**:
A server a household runs at its own site, which reaches the deployment only through its tunnel.
The home household's web search, vault, library, sandbox, printer, Home Assistant and voice are
own servers.
_Avoid_: home-only server, private server, tenant server, remote server

**Set up** (an own server):
A household has set up an own server of a name when it holds a live tunnel credential minted for
that name, a machine's never counting; whether it is connected right now is another question. A
household's agents reach only the own servers it set up, and are never told of the others.
_Avoid_: enabled, configured, installed (for an own server)

**Tunnel**:
The one outbound connection an own server keeps open to the deployment, inside which every call
to it, every notification from it, every page it serves and every back-call it makes travels. The
deployment never dials a household's address.
_Avoid_: reverse proxy, VPN, outpost connection, link

**Paused** (of a tunnel):
A tunnel whose connection has dropped and that its server may still carry on over another. It is the
same tunnel throughout: its calls wait, and it closes only if nobody carries it on in time or one end
says that it is over.
_Avoid_: offline, disconnected, reconnecting (an own server that is offline has no tunnel)

**Relay**:
The end of every tunnel inside the deployment: it admits a tunnel by its credential, routes the
agent's calls and a person's pages into it, and lets through only the back-calls on its allowlist.
_Avoid_: hub, gateway, broker

**Back-call**:
A request an own server makes to the deployment, carried back over its tunnel and allowed only to
a short list of deployment services.
_Avoid_: callback, upcall, reverse call

**Tenant kit**:
The compose file the repo ships for a household to run its own servers (`TenantKit/`), with their
helpers and a Redis of its own, holding no deployment secret: each server holds the tunnel credential
minted for it. The home household runs it beside the deployment.
_Avoid_: household compose, edge stack, site bundle

**State move**:
The one-off that carries what a household's own servers kept in the deployment's Redis — remembered
logins, one-time links, download routing — into its tenant kit's, when its servers move there.
_Avoid_: migration (that is the household migration), sync, import

**Agent template**:
A shipped agent definition a household's agent starts from; a household changes its name and
custom instructions.
_Avoid_: default agent, base agent, preset

**App admission**:
Whether an app behind the proxy lets a request in, decided once for every app: the person the
accounts service's assertion names for the app's channel, refused as signed out without one and as
forbidden when the person lacks what the app asks. Each app only says how it answers each.
_Avoid_: auth middleware, gate (for the decision), login check

**Household agent catalogue**:
A household's agents as a channel shows and checks them for a person of it: the household's own
agents on the models it runs them on, with what the deployment decides about models. A household's
own channel server is told its household's catalogue; a channel the deployment dials serves every
household and is told the home's agents, never read as a household's list.
_Avoid_: agent catalog (for a household's), registered catalogue (for a household's), agent list

## Built apps

**Built app**:
A small web app an agent built for a person, kept by the apps server with its history and served on
an origin of its own. It reads the household, and changes what it was granted to, as whoever is
viewing it.
_Avoid_: app (alone: that is an app behind the proxy, such as WebChat or Sugary), site, widget, mini-app

**Visual**:
A page an agent made and showed that the chat draws in the reply itself. It runs no script and loads
nothing, so it is a thing to look at: one that is used, or kept up to date, is a built app.
_Avoid_: widget, artifact, embed, canvas

**App manifest**:
A built app's `app.json`: its name and colour, the directory it serves, what it reads, writes, asks with
and fetches, and its background script. Writing one is how a built app is created.
_Avoid_: config, package.json, web manifest (the apps server makes that one from it)

**Working copy**:
A published app's files as one conversation has changed them: made at its first write there, its own until
it publishes, seen by no other. A side chat shares its conversation's.
_Avoid_: branch, draft, checkout, fork

**Preview**:
A built app's files as one conversation sees them, published or not, served on an origin of that
conversation's own to the app's author alone.
_Avoid_: draft, staging, dev build

**Page call**:
What a built app's page asks of its own origin beyond its files, as whoever is viewing it: to read or
write the household, ask the assistant, tell its viewer something or keep what they pick, or report an
error. A check's page makes them too: its reads and asks are real, and what any would change is made
nowhere.
_Avoid_: API call, request (alone), tool call (that is an agent's)

**Page tool**:
A function of a built app's page that one of its asks offers the assistant, which may call it on the way to
its answer. The page carries each call out, as its viewer; the whole loop is one ask.
_Avoid_: custom tool, callback, tool (alone: that is an agent's or a server's)

**Check**:
One run of a built app's preview in the apps server's own browser, as the person whose turn asked for
it, reported back into the app as screenshots, what the page logged and refused, and its own
assertions.
_Avoid_: test run, smoke test, lint

**Background script**:
What a built app does while it is closed: one file of its served commit, run on an interval as each
person who turned that app's notifications on. It reads as that person, remembers one value for them, and tells
them what its own code decides to, never a model's reply. It changes nothing.
_Avoid_: worker (the app's service worker is another thing), cron job, schedule, watch

**Apps runner**:
Where a built app's background script runs: a container of its own holding nothing, which runs one
script at a time with no permissions and makes none of the calls it asks for itself.
_Avoid_: sandbox (the household's, where the model's commands run), worker, executor

**App space**:
A household space whose page is a built app an owner shared, found by every member in the space
switcher. It holds no conversations, and its app cannot be deleted while it is one.
_Avoid_: shared app, public app, app topic

**Approved reach**:
The mount points and outside origins an owner approved when sharing a built app as an app space.
While it is shared, the published app is granted what its manifest asks only within that reach; what
a later publish asks beyond it waits on an owner.
_Avoid_: permissions, grants, scopes (alone)

**App sign-in**:
The trip through the accounts service that gives a built app's origin a session of its own for the
person signed in to Ziggurat, without a second passkey prompt.
_Avoid_: handoff (web browsing's login handoff is another thing), SSO, login

## Outposts

**Outpost**:
A filesystem on a real machine that opens its own tunnel to the deployment, rather than being
configured into it: an own server of its household whose credential was minted for
`outpost-<NAME>`. It is the only mount whose existence is decided by the machine it lives on, so
it can be absent for reasons that are nobody's fault, and the only one presented as a separate
machine at `outpost:<NAME>` rather than as a branch of the agent's own tree.
_Avoid_: remote filesystem, host filesystem, satellite, node

**Open outpost**:
An outpost whose tunnel is open: what used to be its registration. It is there while the tunnel
lives and gone when it closes — switched off, out of network, replaced by its own reconnect or its
credential revoked — and is offered only to its own household's agents.
_Avoid_: outpost registration, registration entry, lease, session

**Jailed outpost**:
An outpost that refuses every path outside its working directory. It is still mounted at the
machine's root, so jailing changes what an operation will do and never what a path is called.
_Avoid_: chrooted, restricted mount, sandboxed outpost

**Shadowed outpost**:
An outpost whose mount point is already another's, and which is therefore not mounted at all.
Outposts are addressed as `outpost:<NAME>`, apart from the tree every other mount shares, so a
machine named like a mount sits beside it; and a household holds one tunnel per server name, so
two of its machines cannot answer to one NAME — a second opening replaces the first. What is left
is a binary publishing a NAME other than the one its credential was minted for: the first mounted
always wins.
_Avoid_: duplicate mount, conflicting outpost, rejected registration

## The shell over the mounts

**Action file**:
An executable entry a mount serves, run and never read: `/timers/dismiss`, a schedule's `run_now`,
each Home Assistant service. It has no `.sh` and no contents anyone can open; it runs as
`./<name>` from its directory, or by its path from any script inside a sandbox command, and
answers with the action's own output and exit code.
_Avoid_: script, action script, `.sh` file

**Bridge**:
The agent endpoint that answers a sandbox command's file operations, one request per operation,
for one call. It decides what each operation means — through the calling session's registry, as
the file tool would — so the daemon serving the mounts in the sandbox decides nothing.
_Avoid_: proxy, FUSE backend, file server

**Call token**:
The bridge's per-call capability: minted by the exec tool for one exec, bound to the session's
registry, its approval context and the mounts it serves, and completed when the exec returns.
Revoked before a kill, so whatever the kill flushes is recorded as dropped rather than applied.
_Avoid_: session token, bridge key, credential

**Held file**:
A new file a command made, kept in the call's cache until it is renamed onto a path, an action
runs, or the command ends — so a temp-then-rename writer never commits its temp file. Deletes
are held the same way.
_Avoid_: buffered file, pending write, temp file

## Watches

**Watch**:
A standing instruction the agent leaves behind: when what it watches meets a condition — an
entity in the home, or a person's glucose as Sugary reads their sensor — its effects happen, in
order. Two keepers hold them, side by side under `/watchers`: a home watch is a Home Assistant
automation the home runs, a glucose watch is Sugary's, judged on every reading of that person's
sensor; which one keeps a watch is decided by its triggers. A watch outlives the conversation that
created it and fires each time its condition starts, until it is removed. Any agent can see and
change any home watch; a glucose watch is shown only to the person whose sensor it watches, whoever
wrote it and whoever may read everyone's Sugary log. A watch that needs an agent to fire fires on
the agent that created it, as the person whose turn last wrote it.
_Avoid_: automation, trigger, rule, alert, subscription

**Watch keeper**:
Who holds the watches of one kind and answers for them: the home for home watches, Sugary for
glucose watches. It says which watches a caller may see, judges a write and keeps it; what the
file is, and what it leaves out, is the same whoever keeps it.
_Avoid_: watch engine, watch store, watch provider

**Effect**:
One thing a watch does when it fires; a watch lists one or more. There are three
kinds: a prompt the creating agent runs, an announcement rung with no agent involved — spoken
in the home, or for a glucose watch an alarm on the household's satellites, and on the person's
chat and Telegram where none can ring it — and a home action performed with no agent involved,
which only a home watch has. The announcement and the home action happen the instant the watch
fires; the prompt takes as long as the agent does.
_Avoid_: action (that is the home-action kind), consequence, handler

## Sugary

**Edit**:
One change of a Sugary record, from the sheet that opens on it, or the tap that makes it, to the
server's answer. It sends what was changed beside what it opened with; when somebody else changed the
same thing meanwhile nothing is saved, and it goes on from the record as it is now, without what was
typed. Refused over something else in the log, such as a session already running or a meal deleted, it
keeps what was typed, and the list behind it is read again.
_Avoid_: form state, draft (that is a new meal not saved yet), stale save (for the edit itself)

## Linked mailboxes

**Mailbox**:
A person's own email account at a provider, linked by them from their account page and read for
them alone. One person may link several, and nobody else's agent, owner or operator opens one.
_Avoid_: email account, inbox (one folder of it), linked account

**Mail index**:
What is kept here of a mailbox, to answer questions about thousands of messages at once: who
wrote, when, about what, where each message lies, and how its text begins. The text itself is
never in it, and is asked of the provider each time somebody reads.
_Avoid_: mail cache, mail database, sync store

**Message key**:
The short name a message is found by for good (`~k3f9`), whatever folder it lies in and however
often it moves. It is given here and means nothing to the provider. A contact has one too.
_Avoid_: message id (the provider's), number

**Mail operation**:
One change made to a mailbox from here, with what was where before it, so that it can be put
back. Moving a thousand messages is one operation, and undoing it is another.
_Avoid_: batch, job, transaction

**Mail draft**:
A message written here that nobody has received. It lies among the person's drafts at the
provider, where they may change it, finish it or send it themselves, and what they changed there
is never written over. Not a meal's draft, nor a prompt being typed.
_Avoid_: unsent message, outgoing message

**Seal**:
What a person's yes is good for: exactly the draft, or the rule, they were shown. Changed since,
it is asked about again.
_Avoid_: approval token, signature, hash

**Withheld**:
Kept from the agent on purpose where a message is read: a security code, or a link that resets
a password or signs somebody in. The person sees it at the provider.
_Avoid_: redacted, censored, hidden (that is text a message hides from its own reader)

## Home Assistant

**Setup index**:
The one-page account of the home the mount serves as a file: every entity under its
room, the actions each class admits, the watches that exist and the rooms a voice can
reach. It is built when it is read and read when a home task begins, so it is never
older than the task and never carried in the prompt.
_Avoid_: setup summary, entity list, home index, catalog dump

## Media library

**Live download**:
A download the download manager still knows about. While it is live it owns its
directory and everything in it, which is what every refusal on the media library is
asking about. When it ends, it stops owning anything: what is left is ordinary files.
_Avoid_: active torrent, running download, download task

**Status file**:
The live state of one download, shown as a file. It is a view rendered when asked, so
it can be read and nothing else — copying or writing it would produce a stale snapshot
under a name that still looks live.
_Avoid_: status.json, virtual file, progress file

**Leftover**:
A file or directory left where a download used to be, after the download itself is
gone. It is an ordinary file: it can be listed, read and removed like any other, and
it is never mistaken for a status file.
_Avoid_: orphan, stale download, ghost

## Agents

**Agent definition**:
The configured description of an agent. It is long-lived and shared, and says
nothing about any one conversation.
_Avoid_: agent config, agent profile

**Agent spec**:
Everything needed to build one running agent, resolved from a definition at the
moment it is built. It carries the conversation it belongs to and the identities it
will report under, so no two running agents share one.
_Avoid_: agent options, agent config, agent definition

**Subagent**:
An agent that another agent spawns for one task. Its run is kept under the parent's
conversation, because it acts on the parent's behalf, and the parent can carry it on. A long
run is **paused** now and then, still at work, for the parent to look at how it goes: a pause
is neither a failure nor a deadline. A subagent reaches outposts only when its parent and
its own definition both allow it, so it is never more privileged than the agent that spawned
it.
_Avoid_: child agent, worker, nested agent

## Models

**Patchable model**:
A model a person may pick for a conversation in place of the agent's own, from the list the
agent offers. Each turn carries the pick, which changes nothing about the agent, and a model
outside the list is never honoured.
_Avoid_: model override, selectable model, alternative model

**Side request**:
A model asked something on a person's behalf with no turn behind it: what a conversation holds worth
remembering, what a night makes of a person's memories. Whoever pays for that person's turns pays for
it, its cost is listed under them, and it ends in an answer or in a failure somebody is told of, never
in an empty answer.
_Avoid_: background call, helper call, utility prompt

**Lemonade chat host**:
A machine on the local network running Lemonade that serves chat models, reached by
an address that is configuration and nothing else. It is neither the deployment's
Lemonade, which embeds for memory recall, nor the tenant kit's `lemonade-speech`, which is a
household's whisper and Kokoro: this one is somebody's own box, and it may not be there. With no address configured it does not
exist. When it is unreachable a turn that asked for it fails, and nothing answers in
its place. A turn addressed to it is never extracted from, reachable or not.
_Avoid_: lemonade, local model server, local LLM host, second Lemonade

**Lemonade model**:
A chat model the Lemonade chat host says it has, offered as a patchable model to every
agent that offers any. It is discovered, never declared: which ones exist, what they
accept and how much context they hold come from asking the host, and a host that
cannot be asked offers none. Wherever the model is named it is marked as the host's,
so a chart or a log never mistakes it for a hosted-provider model.
_Avoid_: local model, lemonade patchable, GGUF model

## Prompt

**Base prompt**:
The sections that are in an agent's instructions on every turn, assembled in a
fixed order from what its servers and definition declare. It is what the model
knows before it decides what to do; it never changes shape mid-conversation.
_Avoid_: system prompt, standing sections, static prompt, core prompt

**Prompt document**:
A section's or a skill's words as a text file shipped in the repo: a small header
carrying its declaration — a section's purpose, band, budget, audience, conflicts and
claims, or a skill's description, budgets, server and claims — over the words, and
named parts for words the host adds or swaps in. The manifest is read from them.
_Avoid_: prompt file, prompt template (a template is an agent's)

**Placeholder**:
A named hole, `{{name}}`, in a prompt document's words that the host fills with what
only it knows — the date, the agent's name, the language, the satellites, the mounts.
The document lists its placeholders and the host names what it fills, so neither can
drop one without the other failing.
_Avoid_: variable, slot, token

**Skill**:
A body of guidance loaded when a request calls for it — by the model, or ahead of
it by a **preload** — offered by the tool server whose tools it explains and granted
by the agent definition. Only its name and description sit in the base prompt; the
body arrives as a tool result — or, preloaded, in a note from the host — and stays
in the conversation like any other. A skill teaches how to do a task, never which
task to do — the choosing rules stay in the base prompt.
_Avoid_: lazy section, on-demand prompt, guide, playbook

**Trigger claim**:
The claim a skill's description makes: that a request of a named kind gets it
loaded, whoever loads it. It is declared beside the description and cited by every
scenario of that task family, so a skill nobody loads is a red description, not a
red body; the scorecard says which loader it was.
_Avoid_: activation, routing rule, skill match

**Preload**:
A skill put into the conversation by the host before the model's first call,
because a typed judgment of the request against the skills' descriptions was
confident. The thread records it exactly as a load by the model would have left
it, together with the reads the body orders in the same turn; the model is sent a
note from the host in that record's place, never a call it did not make. It is
never made twice for one skill, and its absence — an unsure, late or missing
judgment — is simply the model loading for itself.
_Avoid_: pre-load by channel, skill suggestion, hint, auto-load

## Behavioural evaluation

**Claim**:
One falsifiable statement a prompt section makes about what the agent will do —
"a duration under four hours becomes a timer, never a calendar alarm". It is
declared beside the prose that teaches it and cited by the scenarios that test it,
so a claim nobody tests is visible rather than assumed. Distinct from a **prompt
rule**, which names a topic one section legislates so another can override it; a
rule is a subject, a claim is an assertion.
_Avoid_: rule, requirement, behaviour, invariant

**Scenario**:
One user request run against a real model with the deployment's own agent
definition, together with everything that must hold afterwards. It names the
claims it exercises, so the claim and its witness are linked in both directions.
_Avoid_: test case, eval, example, fixture

**Guard**:
A scenario's declaration that it asserts a claim it cannot evidence: the behaviour
held with the teaching prose deleted, so passing proves the model rather than the
prose. A guarded claim is tested — the scenario reddens if the behaviour drifts —
but is never cited.
_Avoid_: regression guard, exemption, watch

**Exemption**:
A declared claim nothing tests, with the reason as a kind the scorecard can count.
It is the backlog in the open: closing one costs whatever its kind names, and a
claim any scenario touches — citing or guarding — never sits here.
_Avoid_: waiver, exclusion, skip list

**Recording**:
What one run of a scenario produced: every tool invocation in sequence with its
arguments and result, and the final reply. Every assertion reads the recording and
nothing else, so what a scenario checks does not depend on where a tool lives.
_Avoid_: transcript, trace, log, capture

**Permitted set**:
The tool calls a scenario tolerates — the ones it requires plus the ones it
explicitly allows. A call outside the set is an unnecessary call by definition,
which is what makes "it did nothing extra" something a test can decide.
_Avoid_: allowlist, whitelist, expected calls
