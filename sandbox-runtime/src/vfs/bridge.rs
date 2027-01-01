//! The agent's bridge as the daemon sees it. Paths are the daemon's view under /vfs, which is the
//! virtual path the file tools take (`/vault/notes/a.md`); `/` is the root listing the served mounts.

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Kind {
    File,
    Dir,
    /// An action file: executable-only, never opened.
    Action,
}

impl Kind {
    pub fn parse(kind: &str) -> Kind {
        match kind {
            "dir" => Kind::Dir,
            "action" => Kind::Action,
            _ => Kind::File,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Attr {
    pub kind: Kind,
    /// None where the mount cannot tell without rendering the file.
    pub size: Option<u64>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Entry {
    pub name: String,
    pub kind: Kind,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Listing {
    pub entries: Vec<Entry>,
    /// The mount's walk stopped before the directory ended.
    pub truncated: bool,
}

/// The working directory as one request: the attr of every step on the way to it, stopping at the
/// first that is not there or not allowed, and its listing where the last step is a directory. A
/// prefetch: what it carries is cached as if each had been asked, and what it lacks is asked as ever.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct Walk {
    pub steps: Vec<(String, Attr)>,
    pub listing: Option<Listing>,
}

/// What an action printed and how it ended.
#[derive(Debug, Clone, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ActionOutput {
    pub stdout: String,
    pub stderr: String,
    pub exit_code: i32,
}

/// The largest file the daemon will hold. It holds a file whole, in memory — what it read, and what
/// a command is writing until it commits — and a command names the size (`truncate -s 1T`), so
/// without a bound one syscall is an allocation that aborts the daemon. The agent's own ceiling
/// (`vfsBridge:maxFileBytes`) is the policy and sits below this; this is only what the daemon
/// refuses to try.
pub const MAX_FILE: u64 = 1 << 30;

/// A refusal, as the errno the kernel will be handed.
pub type Errno = i32;

pub trait Bridge: Send + Sync + 'static {
    fn attr(&self, path: &str) -> Result<Attr, Errno>;
    fn list(&self, path: &str) -> Result<Listing, Errno>;
    fn walk(&self, path: &str) -> Result<Walk, Errno>;
    fn read(&self, path: &str) -> Result<Vec<u8>, Errno>;

    /// The whole file, as the equivalent tool call would write it. `new` is the daemon's knowledge
    /// that nothing was at the path, which the bridge would otherwise need a round trip to learn.
    fn write(&self, path: &str, content: &[u8], new: bool) -> Result<(), Errno>;

    /// An empty directory, and the ones above it that are not there.
    fn mkdir(&self, path: &str) -> Result<(), Errno>;

    /// The remove tool's call: a file, or a directory and everything under it.
    fn delete(&self, path: &str) -> Result<(), Errno>;

    /// One rename, within a mount or across two: the bridge makes it the mount's move or a transfer.
    /// `overwrite` is the daemon's knowledge that something is at `to`, which the bridge judges as
    /// a write there.
    fn rename(&self, from: &str, to: &str, overwrite: bool) -> Result<(), Errno>;

    /// The command is about to be killed: what arrives from now on is dropped, and logged so.
    fn revoke(&self) -> Result<(), Errno>;

    /// An action file run from a script: the mount's exec on the action's directory.
    fn action(&self, path: &str, argv: &[String]) -> Result<ActionOutput, Errno>;
}

/// The bridge's errno names, as the agent spells them (`Errnos` in the bridge).
pub fn errno_named(name: &str) -> Errno {
    match name {
        "ENOENT" => libc::ENOENT,
        "EACCES" => libc::EACCES,
        "EROFS" => libc::EROFS,
        "EEXIST" => libc::EEXIST,
        "EINVAL" => libc::EINVAL,
        "ENOTSUP" => libc::ENOTSUP,
        "ETIMEDOUT" => libc::ETIMEDOUT,
        "ENOTEMPTY" => libc::ENOTEMPTY,
        "EISDIR" => libc::EISDIR,
        "ENOTDIR" => libc::ENOTDIR,
        "EFBIG" => libc::EFBIG,
        _ => libc::EIO,
    }
}
