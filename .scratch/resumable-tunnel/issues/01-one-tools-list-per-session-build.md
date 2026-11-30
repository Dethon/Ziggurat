# 01: A session build asks each server for its tools once

**What to build:** Building a session sends each server one `tools/list`. The agent's tools and its mounts' operations both come from that answer. See the spec's "One `tools/list` per session build".

**Blocked by:** None. Can start immediately.

**Status:** ready-for-agent

- [ ] A test counts the JSON-RPC methods a real filesystem server receives while a session is built. It fails first with two `tools/list` requests, then passes with one. It also covers two servers, and one server with two filesystems.
- [ ] `McpClientManager` exposes one record per dialled server: client, server, tools, whether it is a machine, and its offline facts. Discovery takes those records, and the separate client list and set it took before are gone. Nothing matches clients to tools by position.
- [ ] Capabilities, operations, mount order, shadowing, machine-address refusals and tool order do not change, and the existing tests for them pass.
- [ ] A build with `noTools` still mounts nothing. A server without mounts still gets one `tools/list`.
- [ ] Tests that call discovery directly go through one shared helper rather than each building the records.
