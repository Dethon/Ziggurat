# 03: One dialler reaches public addresses only

**What to build:** A prefactor. The check browser's egress rule (resolve a name once, require every address to be public, dial one of those addresses and never the name again) becomes one dialler in the apps server. The egress proxy uses it, and an HTTP client can be built on it for push sends and background fetches. Checks behave as before. See the spec's "Fetching".

**Blocked by:** None (can start immediately)

**Status:** done

- [x] The egress proxy uses the dialler and its tests pass with no change to what they expect.
- [x] An HTTP client on the dialler verifies TLS against the name, and uses no proxy from the environment, no automatic redirect and no cookies.
- [x] Through the client: a private, loopback, link-local or Docker address is refused, as are an IPv4 address written as IPv6 and a name resolving to both public and private addresses. A name that would answer differently the second time reaches only the address that was judged.
- [x] The network stays replaceable in tests, as it is for the egress proxy.
- [x] The apps rules name the dialler as the one way this server reaches an address an app chose.

## Comments

**Done (2026-11-30).** What later tickets build on:

- `PublicDialler.DialAsync(host, port, ct)` answers `Dialled.Reached(Stream)`, `NotPublic`, `Unresolved` or
  `Unanswered`. `CreateHandler()` is the handler for an HTTP client. It, `IEgressNetwork` and `EgressAddresses` are in
  `McpServerApps/Egress`. The dialler is registered whether or not the checks' browser has a proxy.
- `HttpClient` wraps what a connection throws, so a refused address is an `HttpRequestException` whose
  `InnerException` is a `NotPublicAddressException`. Its message names the host, so it goes into no log.
- Pooled connections keep the address they were judged on. A new connection is judged afresh. The response's size
  and time are not bounded here: 09 does that for a fetch, and 04 for a push.
- HTTP/3 does not use the connect callback, so a request must never ask for version 3. `HttpClient` does not by default.
- The egress proxy's tests expect what they did. Only their construction changed, and their arranged network is now
  the shared `ArrangedNetwork`, whose `Reaches` sends each dial to a server the test runs.
