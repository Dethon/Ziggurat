//! A conversation's session: the pid namespace all its commands run in, so a command sees and
//! signals its own conversation's processes and nobody else's, and a later command can still stop
//! what an earlier one left running.
//!
//! A pid namespace lives as long as its first process, and a unit lives for one exec, so the first
//! process is a holder of its own: it does nothing but reap, and exits once nothing else is left.
//! Later execs of the same conversation join it. Two locks keep that honest:
//!
//! - **the holder's**, held for its whole life and released by the kernel when it dies, so "is
//!   there a session" is never answered from a recorded pid alone (pids are reused);
//! - **the join lock**, held by whoever is entering until its command's unit is inside, and taken by
//!   the holder before it exits: an exec never joins a namespace that is on its way out.
//!
//! The process that enters is changed for good — its children are born in the namespace, and it
//! can start no thread afterwards — which is why a unit does it in a process that then only spawns
//! and waits.

use std::fs::{self, File, OpenOptions};
use std::io::{self, BufRead, BufReader, Read, Seek, Write};
use std::os::fd::{AsRawFd, FromRawFd, OwnedFd};
use std::os::unix::fs::{DirBuilderExt, OpenOptionsExt};
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::time::Duration;

use crate::privilege::keep_only_the_name_of_root;
use crate::protocol::ConversationKey;

/// How often a holder looks whether it is alone. Nothing waits on it: an empty session costs one
/// idle process until the next look.
const LOOK_EVERY: Duration = Duration::from_millis(200);

/// A kill is the kernel's to carry out; this only bounds one that somehow is not.
const ENDS_WITHIN: Duration = Duration::from_secs(10);

/// At boot: nothing of the sessions a stopped container had is left but their lock files.
pub fn keep(dir: &Path) -> io::Result<()> {
    let _ = fs::remove_dir_all(dir);
    fs::DirBuilder::new().recursive(true).mode(0o700).create(dir)
}

/// Held until the command's unit is inside the session; dropping it lets an empty session end.
pub struct Entered {
    _join: File,
}

/// Puts the calling process's future children in the conversation's session, making the session
/// if it has none. The caller must be single-threaded and start no thread afterwards.
pub fn enter(dir: &Path, conversation: &ConversationKey) -> io::Result<Entered> {
    let join = lock_file(&join_path(dir, conversation))?;
    lock(&join, libc::LOCK_EX)?;
    let held_at = dir.join(format!("{}.held", conversation.as_str()));
    let mut held = lock_file(&held_at)?;

    let joined = match living_holder(&mut held)? {
        Some(holder) => join_session(&holder)?,
        None => false,
    };
    if !joined {
        start_holder(&mut held, &held_at, &join_path(dir, conversation))?;
    }
    Ok(Entered { _join: join })
}

/// Ends the conversation's session, if it has one, and everything running in it: the holder is the
/// namespace's first process, and the kernel kills the rest with it. `gone` runs once nothing is
/// left, with the join lock still held, so no exec of the conversation starts while its directories
/// are being removed. The lock files stay: one removed under a waiting exec would let two
/// sessions be made for one conversation.
pub fn end<T>(dir: &Path, conversation: &ConversationKey, gone: impl FnOnce() -> T) -> io::Result<T> {
    let join = lock_file(&join_path(dir, conversation))?;
    lock(&join, libc::LOCK_EX)?;
    let mut held = lock_file(&dir.join(format!("{}.held", conversation.as_str())))?;
    if let Some(holder) = living_holder(&mut held)? {
        let sent = unsafe {
            libc::syscall(libc::SYS_pidfd_send_signal, holder.as_raw_fd(), libc::SIGKILL, std::ptr::null::<libc::siginfo_t>(), 0)
        };
        // One that ended between the look and the kill is as gone as one killed.
        if sent != 0 && io::Error::last_os_error().raw_os_error() != Some(libc::ESRCH) {
            return Err(io::Error::last_os_error());
        }
        // A killed process reads as ended on its descriptor; its lock is free by then.
        let mut ended = libc::pollfd { fd: holder.as_raw_fd(), events: libc::POLLIN, revents: 0 };
        if unsafe { libc::poll(&mut ended, 1, ENDS_WITHIN.as_millis() as libc::c_int) } != 1 {
            return Err(io::Error::other("the conversation's session did not end"));
        }
    }
    Ok(gone())
}

/// Every conversation whose session is alive: a lock file whose lock somebody holds. One that
/// ended left its files behind, and is not there.
pub fn living(dir: &Path) -> Vec<String> {
    let held = |name: &str| {
        lock_file(&dir.join(format!("{name}.held"))).and_then(|file| try_lock(&file)).is_ok_and(|free| !free)
    };
    fs::read_dir(dir)
        .map(|entries| {
            entries
                .filter_map(Result::ok)
                .filter_map(|entry| entry.file_name().to_str()?.strip_suffix(".held").map(String::from))
                .filter(|name| held(name))
                .collect()
        })
        .unwrap_or_default()
}

// Whether the caller's children are now born in the holder's namespace. A holder that was killed
// between the look and the join (nothing of ours does that, an operator's `kill` can) answers
// ESRCH: there is no session then, and one is started.
fn join_session(holder: &OwnedFd) -> io::Result<bool> {
    if unsafe { libc::setns(holder.as_raw_fd(), libc::CLONE_NEWPID) } == 0 {
        return Ok(true);
    }
    match io::Error::last_os_error() {
        gone if gone.raw_os_error() == Some(libc::ESRCH) => Ok(false),
        refused => Err(refused),
    }
}

fn join_path(dir: &Path, conversation: &ConversationKey) -> PathBuf {
    dir.join(format!("{}.join", conversation.as_str()))
}

// The session's holder as a descriptor, if one is alive. Its lock is tried on both sides of opening
// the pid it recorded: held both times, the holder lived throughout (nobody else can start one
// while the join lock is ours), so the pid was its own when it was opened.
fn living_holder(held: &mut File) -> io::Result<Option<OwnedFd>> {
    if try_lock(held)? {
        lock(held, libc::LOCK_UN)?;
        return Ok(None);
    }
    let mut recorded = String::new();
    held.rewind()?;
    held.read_to_string(&mut recorded)?;
    let Ok(pid) = recorded.trim().parse::<libc::pid_t>() else {
        return Err(io::Error::other("a session is held and names no holder"));
    };
    let opened = unsafe { libc::syscall(libc::SYS_pidfd_open, pid, 0) };
    let holder = (opened >= 0).then(|| unsafe { OwnedFd::from_raw_fd(opened as libc::c_int) });
    if try_lock(held)? {
        lock(held, libc::LOCK_UN)?;
        return Ok(None);
    }
    holder.map(Some).ok_or_else(|| io::Error::other("the session's holder cannot be opened"))
}

// A namespace of its own for what the caller starts next, and the holder as the first of them. The
// holder's pid is recorded here, by its parent: inside the namespace it is 1 to itself.
fn start_holder(held: &mut File, held_at: &Path, join_at: &Path) -> io::Result<()> {
    if unsafe { libc::unshare(libc::CLONE_NEWPID) } == -1 {
        return Err(io::Error::last_os_error());
    }
    let mut holder = Command::new(std::env::current_exe()?)
        .arg("session")
        .arg(held_at)
        .arg(join_at)
        .env_clear()
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::inherit())
        .spawn()?;
    let mut ready = String::new();
    BufReader::new(holder.stdout.take().expect("piped")).read_line(&mut ready)?;
    if ready.trim() != "ready" {
        return Err(io::Error::other("the session's holder did not start"));
    }
    held.set_len(0)?;
    held.rewind()?;
    write!(held, "{}", holder.id())?;
    held.flush()
}

/// The holder itself (`sandbox-launcher session`): the namespace's first process. It keeps its lock
/// for life, reaps what is orphaned to it, and exits when it is alone and no exec is on its way in.
///
/// It stays root in name and nothing else. A later exec joins the namespace through it, and the
/// kernel lets a process join only what it could trace: the container holds no CAP_SYS_PTRACE, so a
/// holder of any other uid is one no unit can ever join (EPERM, found on the real image).
pub fn hold(held_at: &Path, join_at: &Path) -> io::Result<i32> {
    let held = lock_file(held_at)?;
    lock(&held, libc::LOCK_EX)?;
    let join = lock_file(join_at)?;

    std::env::set_current_dir("/")?;
    // The one thread of a process that has started none.
    unsafe { keep_only_the_name_of_root()? };

    println!("ready");
    io::stdout().flush()?;

    loop {
        reap();
        if alone() && try_lock(&join)? {
            if alone() {
                // Its own lock first, by hand: both would go when the process does, in an order
                // nothing here chooses, and an exec let in while this one still read as held would
                // join a namespace that is already gone.
                lock(&held, libc::LOCK_UN)?;
                return Ok(0);
            }
            lock(&join, libc::LOCK_UN)?;
        }
        std::thread::sleep(LOOK_EVERY);
    }
}

fn reap() {
    let mut status = 0;
    while unsafe { libc::waitpid(-1, &mut status, libc::WNOHANG) } > 0 {}
}

// Signal 0 to everybody: the kernel counts every process this one can see but itself, which in the
// namespace it is first of is everything in it, and answers ESRCH when it counted none. Whether it
// may signal them does not change the count.
fn alone() -> bool {
    unsafe { libc::kill(-1, 0) == -1 && io::Error::last_os_error().raw_os_error() == Some(libc::ESRCH) }
}

fn lock_file(at: &Path) -> io::Result<File> {
    OpenOptions::new().read(true).write(true).create(true).truncate(false).mode(0o600).open(at)
}

fn lock(file: &File, how: libc::c_int) -> io::Result<()> {
    loop {
        if unsafe { libc::flock(file.as_raw_fd(), how) } == 0 {
            return Ok(());
        }
        let refused = io::Error::last_os_error();
        if refused.kind() != io::ErrorKind::Interrupted {
            return Err(refused);
        }
    }
}

// Whether the lock was free, and is now ours.
fn try_lock(file: &File) -> io::Result<bool> {
    match lock(file, libc::LOCK_EX | libc::LOCK_NB) {
        Ok(()) => Ok(true),
        Err(e) if e.kind() == io::ErrorKind::WouldBlock => Ok(false),
        Err(e) => Err(e),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn dir(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("sessions-{name}-{}", std::process::id()));
        keep(&dir).unwrap();
        dir
    }

    // A lock is one open's, so a second open of the same file stands in for another process here.
    #[test]
    fn a_session_nobody_holds_has_no_living_holder() {
        let dir = dir("free");
        let mut held = lock_file(&dir.join("jonas.7.held")).unwrap();

        let holder = living_holder(&mut held).unwrap();
        let free_again = try_lock(&held).unwrap();
        let _ = fs::remove_dir_all(&dir);

        assert!(holder.is_none());
        assert!(free_again, "the look left the session locked");
    }

    #[test]
    fn a_held_session_is_joined_by_the_pid_it_recorded() {
        let dir = dir("held");
        let at = dir.join("jonas.7.held");
        let mut holder = lock_file(&at).unwrap();
        lock(&holder, libc::LOCK_EX).unwrap();
        write!(holder, "{}", std::process::id()).unwrap();
        let mut held = lock_file(&at).unwrap();

        let found = living_holder(&mut held).unwrap();
        let _ = fs::remove_dir_all(&dir);

        assert!(found.is_some());
    }

    // A holder that died took its lock with it, whatever pid the file still names: that pid may
    // be anybody's by now.
    #[test]
    fn a_pid_left_by_a_dead_holder_is_not_joined() {
        let dir = dir("stale");
        let at = dir.join("jonas.7.held");
        fs::write(&at, std::process::id().to_string()).unwrap();
        let mut held = lock_file(&at).unwrap();

        let found = living_holder(&mut held).unwrap();
        let _ = fs::remove_dir_all(&dir);

        assert!(found.is_none());
    }

    // An ended session leaves its lock files, which are not a session.
    #[test]
    fn only_a_held_session_is_living() {
        let dir = dir("living");
        let holder = lock_file(&dir.join("jonas.7.held")).unwrap();
        lock(&holder, libc::LOCK_EX).unwrap();
        fs::write(dir.join("jonas.8.held"), "4242").unwrap();
        fs::write(dir.join("jonas.7.join"), "").unwrap();

        let found = living(&dir);
        let _ = fs::remove_dir_all(&dir);

        assert_eq!(found, vec!["jonas.7".to_string()]);
    }

    #[test]
    fn boot_leaves_no_session_behind() {
        let dir = dir("boot");
        fs::write(dir.join("jonas.7.held"), "4242").unwrap();

        keep(&dir).unwrap();
        let left = fs::read_dir(&dir).unwrap().count();
        let _ = fs::remove_dir_all(&dir);

        assert_eq!(left, 0);
    }
}
