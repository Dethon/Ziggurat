# 03: One dialler reaches public addresses only

**What to build:** A prefactor. The check browser's egress rule (resolve a name once, require every address to be public, dial one of those addresses and never the name again) becomes one dialler in the apps server. The egress proxy uses it, and an HTTP client can be built on it for push sends and background fetches. Checks behave as before. See the spec's "Fetching".

**Blocked by:** None (can start immediately)

**Status:** ready-for-agent

- [ ] The egress proxy uses the dialler and its tests pass with no change to what they expect.
- [ ] An HTTP client on the dialler verifies TLS against the name, and uses no proxy from the environment, no automatic redirect and no cookies.
- [ ] Through the client: a private, loopback, link-local or Docker address is refused, as are an IPv4 address written as IPv6 and a name resolving to both public and private addresses. A name that would answer differently the second time reaches only the address that was judged.
- [ ] The network stays replaceable in tests, as it is for the egress proxy.
- [ ] The apps rules name the dialler as the one way this server reaches an address an app chose.
