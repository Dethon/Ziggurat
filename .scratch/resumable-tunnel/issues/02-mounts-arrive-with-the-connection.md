# 02: A server's mounts arrive with the connection

**What to build:** A server with mounts declares them in the `com.herfluffness/filesystem` extension of `server/discover`, and the agent mounts them without another request. Old servers and old agents still use the resources. See the spec's "Mount descriptors in `server/discover`".

**Blocked by:** 01: A session build asks each server for its tools once

**Status:** ready-for-agent

- [ ] `AddFileSystemResource<TBackend>` registers the extension and the resource from one description. No server's `ConfigModule` changes, and a server with two filesystems lists both in registration order.
- [ ] A test counting methods at a real server sees no `resources/list` or `resources/read` **for mounts**. Skills may still send theirs, so the test tells the two apart.
- [ ] A description is built once per backend, however many stateless requests arrive. Each request gets its own dictionary, so changing one never changes another.
- [ ] The other capabilities a server declares, or the SDK adds, are unchanged, and so are servers without mounts.
- [ ] A server without the extension mounts exactly as today. An extension with no `mounts` array logs a warning and uses the resources. One unreadable entry in a valid list is skipped and logged, and the rest mount. A connection on an older protocol revision uses the resources.
- [ ] Unions, shell reach, the landing target, the workspace, occupied names, `operations` (still limited to the listed tools) and edit matching come out the same by either route. Both routes use one parser.
- [ ] An outpost that declares a mount outside its machine address is refused by either route, so the extension grants nothing.
- [ ] `FileSystemServerConformanceTests` checks, for every server, that the extension equals its resources and does not change between two reads.
- [ ] `virtual-filesystem.md` states the contract: one description, two ways to publish it, fields only ever added, and the resource kept for older agents.
