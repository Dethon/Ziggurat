# 03: A page's schedules and watches fire as the viewer

**What to build:** A schedule or watch a page writes runs later as the viewer. The agent signs a delegation for a page's write as it does for a person's turn, and still refuses one for an ask's call. The two are told apart by whether the call belongs to a turn: a page write belongs to no conversation, an ask's call to its app turn's. A schedule or watch a page leaves that names no delivery goes to the household's default delivery (`DeliverySettings`), never to the `apps` channel. See spec "The agent's write" and user stories 5-7 and 49.

**Blocked by:** 02

**Status:** ready-for-agent

- [ ] `DelegatedWrites.MayBeLeftBy` (or its successor) refuses an ask's call and allows a page's write; `DelegatedWritesTests` pins both, plus a turn on another channel.
- [ ] Over the wire: a page creates a schedule under the building agent; the stored schedule carries a delegation as the viewer, and its fire runs as the viewer, delivered to the default channels.
- [ ] Over the wire: a page creates a home watch; it carries the delegation, and its fire with no delivery named goes to the default channels.
- [ ] An app turn's (ask's) schedule or watch write is still refused, with today's message, by both the tool pipeline and the backend.
