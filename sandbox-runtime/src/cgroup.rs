//! A bound on each conversation inside the container's own: one cgroup per conversation, holding
//! its session and every command run for it, with half of what the container has of memory and of
//! processes. A conversation that runs away then costs itself and never the others' commands or
//! the server.
//!
//! Docker hands the container its cgroup mounted read-only; with CAP_SYS_ADMIN it remounts
//! writable. A cgroup with children under control may hold no processes of its own, so what runs
//! at boot is moved into `base` first. `conversations` is closed to everybody but root: its
//! children are named by conversation, and a command has no business reading who else is here.

use std::ffi::CString;
use std::fs;
use std::io;
use std::os::unix::fs::PermissionsExt;
use std::path::{Path, PathBuf};

use crate::protocol::ConversationKey;

const ROOT: &str = "/sys/fs/cgroup";
const CONTROLLERS: &str = "+memory +pids";

fn conversations() -> PathBuf {
    Path::new(ROOT).join("conversations")
}

/// At boot, before anything is started. An error leaves the conversations bounded together by the
/// container alone, which the caller says out loud.
pub fn prepare() -> io::Result<()> {
    // Only in a cgroup namespace of the container's own, where the root is the container's cgroup.
    // Sharing the host's, this would remount the host's hierarchy and move the host's processes.
    if fs::read_to_string("/proc/self/cgroup")?.trim() != "0::/" {
        return Err(io::Error::other("the container does not have a cgroup namespace of its own"));
    }

    let root = CString::new(ROOT).expect("no NUL");
    let flags = libc::MS_REMOUNT | libc::MS_NOSUID | libc::MS_NODEV | libc::MS_NOEXEC;
    if unsafe { libc::mount(std::ptr::null(), root.as_ptr(), std::ptr::null(), flags, std::ptr::null()) } == -1 {
        return Err(io::Error::last_os_error());
    }

    let base = Path::new(ROOT).join("base");
    make(&base)?;
    fs::read_to_string(Path::new(ROOT).join("cgroup.procs"))?
        .lines()
        // One that ended since the list was read has nowhere to be moved.
        .try_for_each(|pid| match fs::write(base.join("cgroup.procs"), pid) {
            Err(e) if e.raw_os_error() != Some(libc::ESRCH) => Err(e),
            _ => Ok(()),
        })?;
    fs::write(Path::new(ROOT).join("cgroup.subtree_control"), CONTROLLERS)?;

    make(&conversations())?;
    fs::set_permissions(conversations(), fs::Permissions::from_mode(0o700))?;
    fs::write(conversations().join("cgroup.subtree_control"), CONTROLLERS)
}

/// Puts the calling process, and so everything it starts, in the conversation's cgroup, making it
/// if the conversation has none. Where boot could not prepare, nothing is bounded and nothing fails.
pub fn enter(conversation: &ConversationKey) -> io::Result<()> {
    // Read rather than found: the file is there as soon as the directory is, prepared or not.
    let prepared = fs::read_to_string(conversations().join("cgroup.subtree_control")).is_ok_and(|on| on.contains("pids"));
    if !prepared {
        return Ok(());
    }

    let own = conversations().join(conversation.as_str());
    // The sweep removes a cgroup nothing is in, and may do so between its making and its entering.
    let mut tries = 0;
    loop {
        let entered = make(&own)
            .and_then(|()| bound(&own, "memory.max"))
            .and_then(|()| bound(&own, "pids.max"))
            .and_then(|()| fs::write(own.join("cgroup.procs"), "0"));
        match entered {
            Err(e) if e.kind() == io::ErrorKind::NotFound && tries < 3 => tries += 1,
            entered => return entered,
        }
    }
}

/// A command needs a shell, the daemon and whatever it starts; with fewer processes than this left
/// to the conversation it would start and then fail at its first fork.
const ROOM_A_COMMAND_NEEDS: u64 = 32;

/// Whether the conversation is so near its bound of processes that a command could not work.
/// False wherever that cannot be read: an unbounded conversation is never full.
pub fn full(conversation: &ConversationKey) -> bool {
    let own = conversations().join(conversation.as_str());
    let read = |file: &str| fs::read_to_string(own.join(file)).ok()?.trim().parse::<u64>().ok();
    matches!((read("pids.max"), read("pids.current")), (Some(most), Some(now)) if most.saturating_sub(now) < ROOM_A_COMMAND_NEEDS)
}

/// Removes the conversation's cgroup once nothing is in it; one still in use stays.
pub fn leave(conversation: &ConversationKey) {
    let _ = fs::remove_dir(conversations().join(conversation.as_str()));
}

/// Removes every conversation's cgroup that nothing is in: a session that ended left one behind,
/// and each fire is a conversation of its own.
pub fn sweep() {
    if let Ok(entries) = fs::read_dir(conversations()) {
        entries.filter_map(Result::ok).filter(|e| e.path().is_dir()).for_each(|e| {
            let _ = fs::remove_dir(e.path());
        });
    }
}

// Half of what the container has, so one conversation at its bound leaves the other half to the
// rest. A container with no bound of its own gives none to halve.
fn bound(own: &Path, limit: &str) -> io::Result<()> {
    match fs::read_to_string(Path::new(ROOT).join(limit))?.trim().parse::<u64>() {
        Ok(whole) => fs::write(own.join(limit), half(whole).to_string()),
        Err(_) => Ok(()),
    }
}

fn half(whole: u64) -> u64 {
    (whole / 2).max(1)
}

fn make(dir: &Path) -> io::Result<()> {
    match fs::create_dir(dir) {
        Err(e) if e.kind() != io::ErrorKind::AlreadyExists => Err(e),
        _ => Ok(()),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_conversation_gets_half_and_never_nothing() {
        assert_eq!(half(8 << 30), 4 << 30);
        assert_eq!(half(2048), 1024);
        assert_eq!(half(1), 1);
    }
}
