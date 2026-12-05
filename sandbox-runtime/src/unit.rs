//! One exec, start to finish, in two processes of its own. The launcher hands the first the server's
//! connection as stdin and stdout and goes back to accepting. That one (`route`) reads the request,
//! enters the conversation's session and starts the second inside it; the second (`run`) does the
//! work: the answer is written to the connection, and the server hanging up on it is the
//! cancellation.
//!
//! Processes of their own because namespaces change the caller: the launcher's accept loop must
//! stay in the container's, and a process that entered a pid namespace is not itself in it, only
//! its children are. So the one that does the work — a subreaper that kills by what `/proc` shows
//! it, with a daemon that checks its callers the same way — is born inside, where every pid it
//! reads is one it can act on.

use std::collections::HashMap;
use std::ffi::CString;
use std::io::{self, BufRead, BufReader, Read, Write};
use std::os::fd::{AsRawFd, FromRawFd};
use std::os::unix::net::UnixStream;
use std::os::unix::process::CommandExt;
use std::path::Path;
use std::process::{Child, ChildStderr, ChildStdout, Command, Stdio};
use std::time::{Duration, Instant};

use crate::output::CappedOutput;
use crate::privilege::{become_identity, Identity};
use crate::proctree;
use crate::protocol::{ConversationKey, Dropped, ExecFailure, ExecRequest, ExecResponse, Kept, Request};
use crate::served::Served;

pub struct UnitConfig {
    pub puid: u32,
    pub pgid: u32,
    pub server_uid: u32,
    pub daemon_uid: u32,
    pub home: String,
    pub workspaces: String,
    pub workspace: String,
    pub tmps: String,
    pub tmp: String,
    pub sessions: String,
    pub groups: Vec<libc::gid_t>,
}

/// Once the tree is dead its pipes close; this only bounds a holder that somehow survived.
const DRAIN_AFTER_KILL: Duration = Duration::from_secs(2);

enum Ending {
    Finished,
    TimedOut,
    Cancelled,
}

/// The launcher's child: reads the request for whose it is, and hands it on to a unit started
/// inside that conversation's session. It starts no thread, before or after entering.
pub fn route(config: &UnitConfig) -> i32 {
    // fd 0 and fd 1 are the same socket; one handle reads, the other writes.
    let connection = unsafe { UnixStream::from_raw_fd(0) };
    let mut answer = unsafe { UnixStream::from_raw_fd(1) };

    let mut line = String::new();
    if BufReader::new(&connection).read_line(&mut line).unwrap_or(0) == 0 {
        return 1;
    }
    let request = match serde_json::from_str::<Request>(&line) {
        Ok(Request::Exec(request)) => request,
        Ok(Request::List) => return say(&mut answer, &Kept { conversations: kept(config) }),
        Ok(Request::Drop { conversation }) => {
            return match drop_conversation(config, &conversation) {
                Ok(()) => say(&mut answer, &Dropped { dropped: true }),
                Err(e) => fail(&mut answer, &format!("cannot drop the conversation: {e}")),
            }
        }
        Err(e) => return fail(&mut answer, &format!("unreadable request: {e}")),
    };

    // Before the session, so a session this makes is born in the conversation's cgroup.
    if let Err(e) = crate::cgroup::enter(&request.conversation) {
        return fail(&mut answer, &format!("cannot bound the conversation: {e}"));
    }
    if crate::cgroup::full(&request.conversation) {
        return end_full(config, &request.conversation, &mut answer);
    }
    let entered = match crate::session::enter(Path::new(&config.sessions), &request.conversation) {
        Ok(entered) => entered,
        Err(e) => return fail(&mut answer, &format!("cannot enter the conversation's session: {e}")),
    };
    // The request goes down a pipe, never the command line: it carries the bridge token, and a
    // command line is readable by every process that can see this one.
    let inside = std::env::current_exe().and_then(|exe| Command::new(exe).arg("exec").stdin(Stdio::piped()).spawn());
    drop(entered);
    let mut inside = match inside {
        Ok(inside) => inside,
        Err(e) if e.raw_os_error() == Some(libc::EAGAIN) => return end_full(config, &request.conversation, &mut answer),
        Err(e) => return fail(&mut answer, &format!("cannot start the command's unit: {e}")),
    };
    // Written once the unit is reading: a request can be longer than a pipe holds.
    let handed = inside.stdin.take().expect("piped").write_all(line.as_bytes());
    let ended = inside.wait();
    match (handed, ended) {
        (Ok(()), Ok(status)) => exit_code(status),
        // It answered nothing it could have been asked.
        (Err(e), _) | (_, Err(e)) => fail(&mut answer, &format!("cannot run the command: {e}")),
    }
}

// The conversation is at its bound of processes, or near enough that a command would start and
// then fail at its first fork — the command that would stop what fills it included. Left so, the
// conversation could not be used again: everything it runs is ended, and the next command finds room.
fn end_full(config: &UnitConfig, conversation: &ConversationKey, answer: &mut UnixStream) -> i32 {
    match crate::session::end(Path::new(&config.sessions), conversation, || ()) {
        Ok(()) => fail(
            answer,
            "this conversation had as many processes running as it may have, so nothing more could start. \
             Everything it was running has been stopped; run the command again.",
        ),
        Err(e) => fail(
            answer,
            &format!("this conversation has as many processes running as it may have, and they could not be stopped: {e}"),
        ),
    }
}

fn say<T: serde::Serialize>(answer: &mut UnixStream, said: &T) -> i32 {
    let mut json = serde_json::to_string(said).expect("an answer always serializes");
    json.push('\n');
    let _ = answer.write_all(json.as_bytes());
    0
}

// Every conversation the sandbox keeps anything of: a workspace, a /tmp, or a living session.
// The directories that keep them are closed to the server, which is why it has to ask.
fn kept(config: &UnitConfig) -> Vec<String> {
    let names = |store: &String| {
        std::fs::read_dir(store)
            .map(|entries| entries.filter_map(Result::ok).filter_map(|e| e.file_name().into_string().ok()).collect::<Vec<_>>())
            .unwrap_or_default()
    };
    let mut all: Vec<String> = [names(&config.workspaces), names(&config.tmps), crate::session::living(Path::new(&config.sessions))]
        .concat()
        .into_iter()
        .filter(|name| ConversationKey::try_from(name.clone()).is_ok())
        .collect();
    all.sort();
    all.dedup();
    all
}

// A conversation that is gone leaves nothing: what ran for it is killed, then its workspace and
// its /tmp are removed, with no exec of it let in between. A link the server left under its name
// is removed as a link: nothing here follows one.
fn drop_conversation(config: &UnitConfig, conversation: &ConversationKey) -> io::Result<()> {
    crate::session::end(Path::new(&config.sessions), conversation, || {
        [&config.workspaces, &config.tmps].iter().try_for_each(|store| {
            let own = Path::new(store).join(conversation.as_str());
            match std::fs::symlink_metadata(&own) {
                Ok(meta) if meta.is_dir() => std::fs::remove_dir_all(&own),
                Ok(_) => std::fs::remove_file(&own),
                Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(()),
                Err(e) => Err(e),
            }
        })
    })??;
    crate::cgroup::leave(conversation);
    Ok(())
}

/// The unit inside the session: the request on stdin, the server's connection on stdout.
pub fn run(config: &UnitConfig) -> i32 {
    let connection = unsafe { UnixStream::from_raw_fd(1) };
    let mut answer = match connection.try_clone() {
        Ok(answer) => answer,
        Err(_) => return 1,
    };

    let mut line = String::new();
    if io::stdin().lock().read_line(&mut line).unwrap_or(0) == 0 {
        return 1;
    }
    let request: ExecRequest = match serde_json::from_str(&line) {
        Ok(request) => request,
        Err(e) => return fail(&mut answer, &format!("unreadable request: {e}")),
    };

    if let Err(e) = isolate() {
        return fail(&mut answer, &format!("cannot isolate the command: {e}"));
    }

    // What the file tools wrote is in the home, a workspace or a conversation's /tmp, and is named
    // where it is on disk.
    [&config.home, &config.workspaces, &config.tmps]
        .iter()
        .for_each(|root| crate::home::adopt(Path::new(root), &request.adopt, config.server_uid, config.puid, config.pgid));

    // The conversation's own workspace at the name everybody uses, or no command: without it the
    // name is the image's empty directory, and a command would take that for its home.
    let workspace = crate::workspace::open(Path::new(&config.workspaces), &request.workspace, config.puid, config.pgid)
        .and_then(|own| crate::workspace::mount(&own, &config.workspace));
    if let Err(e) = workspace {
        return fail(&mut answer, &format!("cannot mount the conversation's workspace: {e}"));
    }
    // Its own /tmp, on the same terms: the container's is every conversation's, and a command
    // that found that one would leave what it made where any other could read it. The session's,
    // as its processes are, so a fire has its own even in its writer's workspace.
    let tmp = crate::workspace::open(Path::new(&config.tmps), &request.conversation, config.puid, config.pgid)
        .and_then(|own| crate::workspace::mount(&own, &config.tmp));
    if let Err(e) = tmp {
        return fail(&mut answer, &format!("cannot mount the conversation's /tmp: {e}"));
    }

    let executed = execute(config, &request, &connection, &mut answer);
    eprintln!("{}", record(&request.conversation, &executed));
    match executed {
        Ok(Some(response)) => {
            let mut json = serde_json::to_string(&response).expect("a response always serializes");
            json.push('\n');
            let _ = answer.write_all(json.as_bytes());
            0
        }
        // Nobody is listening for an answer to a cancelled call, and a missing working directory
        // was already answered.
        Ok(None) => 0,
        Err(e) => fail(&mut answer, &format!("cannot run the command: {e}")),
    }
}

/// One line per exec on the unit's stderr, which is the container's log: whose command it was and
/// how it ended. Never the command or its output, which may carry what its conversation would not
/// want kept.
fn record(conversation: &ConversationKey, executed: &io::Result<Option<ExecResponse>>) -> String {
    let ending = match executed {
        Ok(Some(response)) if response.timed_out => format!("timed-out ms={}", response.duration_ms),
        Ok(Some(response)) => format!("exit={} ms={}", response.exit_code, response.duration_ms),
        // Cancelled, or its working directory was missing: either way the command gave no result.
        Ok(None) => "no-result".to_string(),
        Err(e) => format!("failed: {e}"),
    };
    format!("sandbox-launcher: exec conversation={} {ending}", conversation.as_str())
}

fn deadline(started: Instant, timeout_seconds: u64) -> io::Result<Instant> {
    started
        .checked_add(Duration::from_secs(timeout_seconds))
        .ok_or_else(|| io::Error::new(io::ErrorKind::InvalidInput, format!("a timeout of {timeout_seconds}s is out of range")))
}

fn fail(answer: &mut UnixStream, error: &str) -> i32 {
    fail_with(answer, error, None)
}

fn fail_with(answer: &mut UnixStream, error: &str, code: Option<&str>) -> i32 {
    let mut json = serde_json::to_string(&ExecFailure { error: error.to_string(), code: code.map(String::from) }).unwrap();
    json.push('\n');
    let _ = answer.write_all(json.as_bytes());
    1
}

// A private mount namespace, so what this exec mounts nobody else sees; a `/proc` of the session's
// own in it, since the container's shows another namespace's pids and every process there is; and
// the unit a subreaper, so every process the command leaves behind is still the unit's to kill.
fn isolate() -> io::Result<()> {
    unsafe {
        if libc::unshare(libc::CLONE_NEWNS) == -1 {
            return Err(io::Error::last_os_error());
        }
        let root = CString::new("/").unwrap();
        if libc::mount(std::ptr::null(), root.as_ptr(), std::ptr::null(), libc::MS_REC | libc::MS_PRIVATE, std::ptr::null()) == -1 {
            return Err(io::Error::last_os_error());
        }
        let (proc_fs, at) = (c"proc", c"/proc");
        let flags = libc::MS_NOSUID | libc::MS_NODEV | libc::MS_NOEXEC;
        if libc::mount(proc_fs.as_ptr(), at.as_ptr(), proc_fs.as_ptr(), flags, std::ptr::null()) == -1 {
            return Err(io::Error::last_os_error());
        }
        if libc::prctl(libc::PR_SET_CHILD_SUBREAPER, 1, 0, 0, 0) == -1 {
            return Err(io::Error::last_os_error());
        }
    }
    Ok(())
}

fn execute(
    config: &UnitConfig,
    request: &ExecRequest,
    connection: &UnixStream,
    answer: &mut UnixStream,
) -> io::Result<Option<ExecResponse>> {
    // The other mounts, served for this call only. A daemon that cannot mount costs the command its
    // view of them, never the command itself: it runs, and its stderr says why /vfs is missing.
    let (served, unserved) = match &request.bridge {
        Some(grant) => match Served::start(grant, &request.cwd, config.puid, config.pgid, config.daemon_uid) {
            Ok(served) => (Some(served), None),
            Err(e) => (None, Some(format!("sandbox-launcher: the other mounts are not served to this command: {e}\n"))),
        },
        None => (None, None),
    };
    let mut served = served;
    let spare = served.as_ref().map(Served::pid);

    // Asked here, in the exec's own namespace: a directory under /vfs exists nowhere else.
    if !std::path::Path::new(&request.cwd).is_dir() {
        if let Some(served) = served {
            served.finish();
        }
        fail_with(answer, &format!("no such working directory: {}", request.cwd), Some("not_found"));
        return Ok(None);
    }

    let identity = Identity {
        uid: config.puid,
        gid: config.pgid,
        groups: config.groups.clone(),
        cwd: Some(CString::new(request.cwd.clone())?),
        umask: 0o002,
    };

    let started = Instant::now();
    let mut command = Command::new("bash");
    command
        .arg("-lc")
        .arg(&request.command)
        .env_clear()
        .envs(&request.env)
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped());
    unsafe {
        command.pre_exec(move || {
            // Its own process group first, while still root, so the kill can name the group.
            if libc::setsid() == -1 {
                return Err(io::Error::last_os_error());
            }
            become_identity(&identity)
        });
    }
    let deadline = deadline(started, request.timeout_seconds)?;
    let mut child = command.spawn()?;

    let mut stdout = CappedOutput::new(request.output_cap_bytes);
    let mut stderr = CappedOutput::new(request.output_cap_bytes);
    if let Some(note) = &unserved {
        stderr.push(note.as_bytes());
    }
    let mut out = child.stdout.take();
    let mut err = child.stderr.take();
    // A command whose output could not be read is still the unit's to end: it is killed as a
    // cancelled one is, and the failure is answered once nothing of it is left.
    let (ending, status, unread) = match pump(&mut child, &mut out, &mut err, &mut stdout, &mut stderr, connection, deadline) {
        Ok((ending, status)) => (ending, status, None),
        Err(e) => (Ending::Cancelled, None, Some(e)),
    };

    match ending {
        Ending::TimedOut => {
            // Revoked first, so what the kill flushes reaches the mount as dropped, never applied.
            if let Some(served) = served.as_mut() {
                served.revoke();
            }
            kill_tree(&mut child, spare);
            drain(&mut out, &mut err, &mut stdout, &mut stderr, Instant::now() + DRAIN_AFTER_KILL);
        }
        // The agent completed its token as the call unwound, but nothing here waits on that race:
        // revoked first, exactly as a timeout is.
        Ending::Cancelled => {
            if let Some(served) = served.as_mut() {
                served.revoke();
            }
            kill_tree(&mut child, spare);
        }
        Ending::Finished => {}
    }

    // The daemon's last commits land before the answer, so the exec result's change list is whole.
    if let Some(served) = served {
        served.finish();
    }
    reap_orphans();
    if let Some(e) = unread {
        return Err(e);
    }
    if matches!(ending, Ending::Cancelled) {
        return Ok(None);
    }

    let timed_out = matches!(ending, Ending::TimedOut);
    Ok(Some(ExecResponse {
        truncated: stdout.truncated() || stderr.truncated(),
        stdout: stdout.into_text(),
        stderr: stderr.into_text(),
        exit_code: if timed_out { -1 } else { status.unwrap_or(-1) },
        timed_out,
        duration_ms: started.elapsed().as_millis() as u64,
    }))
}

// Reads both streams until the command and everything holding its pipes are gone, the deadline
// passes, or the server hangs up. The pipes, not the shell's exit, end a normal run: output a
// background job is still writing belongs to this call, and the deadline still bounds it.
fn pump(
    child: &mut Child,
    out: &mut Option<ChildStdout>,
    err: &mut Option<ChildStderr>,
    stdout: &mut CappedOutput,
    stderr: &mut CappedOutput,
    connection: &UnixStream,
    deadline: Instant,
) -> io::Result<(Ending, Option<i32>)> {
    let mut status: Option<i32> = None;
    let mut buffer = [0u8; 8192];
    let watch = exit_watch(child);

    loop {
        if status.is_none() {
            status = child.try_wait()?.map(exit_code);
        }
        if out.is_none() && err.is_none() && status.is_some() {
            return Ok((Ending::Finished, status));
        }

        let now = Instant::now();
        if now >= deadline {
            return Ok((Ending::TimedOut, status));
        }

        let watching = status.is_none() && watch.is_some();
        let wait_ms = wait_ms(deadline, now, watching);
        let mut fds = vec![libc::pollfd { fd: connection.as_raw_fd(), events: libc::POLLRDHUP, revents: 0 }];
        if let Some(w) = watch.as_ref().filter(|_| watching) {
            fds.push(libc::pollfd { fd: w.as_raw_fd(), events: libc::POLLIN, revents: 0 });
        }
        if let Some(o) = out.as_ref() {
            fds.push(libc::pollfd { fd: o.as_raw_fd(), events: libc::POLLIN, revents: 0 });
        }
        if let Some(e) = err.as_ref() {
            fds.push(libc::pollfd { fd: e.as_raw_fd(), events: libc::POLLIN, revents: 0 });
        }
        let ready = unsafe { libc::poll(fds.as_mut_ptr(), fds.len() as libc::nfds_t, wait_ms) };
        if ready == -1 {
            let e = io::Error::last_os_error();
            if e.kind() == io::ErrorKind::Interrupted {
                continue;
            }
            return Err(e);
        }

        if fds[0].revents & (libc::POLLRDHUP | libc::POLLHUP | libc::POLLERR) != 0 {
            return Ok((Ending::Cancelled, status));
        }

        read_ready(&fds, out, stdout, &mut buffer);
        read_ready(&fds, err, stderr, &mut buffer);
    }
}

// The command's exit as a descriptor the poll can wait on (a pidfd), so a command whose pipes closed
// before it exited is answered the moment it ends. None where the kernel offers none; the wait
// then ticks instead.
fn exit_watch(child: &Child) -> Option<std::os::fd::OwnedFd> {
    let fd = unsafe { libc::syscall(libc::SYS_pidfd_open, child.id() as libc::pid_t, 0) };
    (fd >= 0).then(|| unsafe { std::os::fd::OwnedFd::from_raw_fd(fd as libc::c_int) })
}

// How long one poll may wait: until the deadline when the command's exit can wake it, otherwise a
// short tick, since nothing else would tell the loop the command is gone.
fn wait_ms(deadline: Instant, now: Instant, watching_exit: bool) -> libc::c_int {
    let left = deadline.saturating_duration_since(now).as_millis();
    (if watching_exit { left } else { left.min(50) }).min(libc::c_int::MAX as u128) as libc::c_int
}

// Reads `stream` where the poll found it ready; one that is closed, or was not polled, is left.
fn read_ready<R: Read + AsRawFd>(fds: &[libc::pollfd], stream: &mut Option<R>, sink: &mut CappedOutput, buffer: &mut [u8]) {
    let ready = stream.as_ref().is_some_and(|s| fds.iter().any(|p| p.fd == s.as_raw_fd() && p.revents != 0));
    if ready {
        read_into(stream, sink, buffer);
    }
}

fn read_into<R: Read>(stream: &mut Option<R>, sink: &mut CappedOutput, buffer: &mut [u8]) {
    match stream.as_mut().map(|s| s.read(buffer)) {
        Some(Ok(0)) | Some(Err(_)) => *stream = None,
        Some(Ok(n)) => sink.push(&buffer[..n]),
        None => {}
    }
}

fn drain<A: Read + AsRawFd, B: Read + AsRawFd>(
    out: &mut Option<A>,
    err: &mut Option<B>,
    stdout: &mut CappedOutput,
    stderr: &mut CappedOutput,
    until: Instant,
) {
    let mut buffer = [0u8; 8192];
    while (out.is_some() || err.is_some()) && Instant::now() < until {
        let mut fds: Vec<libc::pollfd> = [out.as_ref().map(|o| o.as_raw_fd()), err.as_ref().map(|e| e.as_raw_fd())]
            .into_iter()
            .flatten()
            .map(|fd| libc::pollfd { fd, events: libc::POLLIN, revents: 0 })
            .collect();
        if unsafe { libc::poll(fds.as_mut_ptr(), fds.len() as libc::nfds_t, 50) } <= 0 {
            continue;
        }
        read_ready(&fds, out, stdout, &mut buffer);
        read_ready(&fds, err, stderr, &mut buffer);
    }
}

fn exit_code(status: std::process::ExitStatus) -> i32 {
    use std::os::unix::process::ExitStatusExt;
    status.code().unwrap_or_else(|| 128 + status.signal().unwrap_or(0))
}

// The command's group first, then every descendant the subreaper collected, until none is left:
// a process can fork between the listing and the kill, so one pass is not enough. The call's
// daemon is the unit's child too, and is spared: its last commits still have to land.
fn kill_tree(child: &mut Child, spare: Option<i32>) {
    unsafe {
        libc::kill(-(child.id() as i32), libc::SIGKILL);
    }
    let me = std::process::id() as i32;
    for _ in 0..10 {
        let living: Vec<i32> = proctree::descendants(me, &proctree::read_parents())
            .into_iter()
            .filter(|&pid| Some(pid) != spare)
            .collect();
        if living.is_empty() {
            break;
        }
        living.iter().for_each(|&pid| unsafe {
            libc::kill(pid, libc::SIGKILL);
        });
        reap_orphans();
    }
    let _ = child.wait();
}

// Orphans the subreaper inherited are its to wait for, or they linger as zombies until it exits.
fn reap_orphans() {
    let mut status = 0;
    while unsafe { libc::waitpid(-1, &mut status, libc::WNOHANG) } > 0 {}
}

/// The unit's configuration, as the launcher passes it in the environment.
pub fn config_from_env(vars: &HashMap<String, String>) -> Option<UnitConfig> {
    let number = |name: &str| vars.get(name)?.parse::<u32>().ok();
    Some(UnitConfig {
        puid: number("PUID")?,
        pgid: number("PGID")?,
        server_uid: number("SANDBOX_SERVER_UID")?,
        daemon_uid: number("SANDBOX_DAEMON_UID")?,
        home: vars.get("SANDBOX_HOME")?.clone(),
        workspaces: vars.get("SANDBOX_WORKSPACES")?.clone(),
        workspace: vars.get("SANDBOX_WORKSPACE")?.clone(),
        tmps: vars.get("SANDBOX_TMPS")?.clone(),
        tmp: vars.get("SANDBOX_TMP")?.clone(),
        sessions: vars.get("SANDBOX_SESSIONS")?.clone(),
        groups: vars
            .get("SANDBOX_COMMAND_GROUPS")?
            .split(',')
            .filter_map(|g| g.parse().ok())
            .collect(),
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn conversation() -> ConversationKey {
        ConversationKey::try_from("jonas.7_003a42".to_string()).unwrap()
    }

    fn ended(exit_code: i32, timed_out: bool) -> io::Result<Option<ExecResponse>> {
        Ok(Some(ExecResponse {
            stdout: "what the command said".into(),
            stderr: String::new(),
            exit_code,
            timed_out,
            truncated: false,
            duration_ms: 12,
        }))
    }

    #[test]
    fn an_exec_is_recorded_by_its_conversation_and_how_it_ended() {
        assert_eq!(record(&conversation(), &ended(3, false)), "sandbox-launcher: exec conversation=jonas.7_003a42 exit=3 ms=12");
        assert_eq!(record(&conversation(), &ended(-1, true)), "sandbox-launcher: exec conversation=jonas.7_003a42 timed-out ms=12");
        assert_eq!(record(&conversation(), &Ok(None)), "sandbox-launcher: exec conversation=jonas.7_003a42 no-result");
    }

    // The timeout is a number off the socket. One no clock can hold is refused before anything is
    // started, rather than panicking with a command already running and nothing left to end it.
    #[test]
    fn a_timeout_no_clock_can_hold_is_refused() {
        let now = Instant::now();

        assert_eq!(deadline(now, 60).unwrap(), now + Duration::from_secs(60));
        assert!(deadline(now, u64::MAX).is_err());
    }

    fn readable(fd: &std::os::fd::OwnedFd, within_ms: libc::c_int) -> bool {
        let mut pollfd = libc::pollfd { fd: fd.as_raw_fd(), events: libc::POLLIN, revents: 0 };
        unsafe { libc::poll(&mut pollfd, 1, within_ms) == 1 }
    }

    // The command's exit wakes the wait itself, so a command whose pipes closed before it exited is
    // answered the moment it does, not on the next tick of a 50 ms poll.
    #[test]
    fn the_exit_watch_wakes_when_the_command_ends_and_not_before() {
        let mut child = std::process::Command::new("sleep").arg("30").spawn().unwrap();
        let watch = exit_watch(&child).expect("pidfd_open");

        let before = readable(&watch, 0);
        child.kill().unwrap();
        let after = readable(&watch, 5_000);
        let _ = child.wait();

        assert!(!before, "readable while the command still ran");
        assert!(after, "not readable once the command ended");
    }

    #[test]
    fn with_an_exit_watch_the_wait_runs_to_the_deadline_and_without_one_it_ticks() {
        let now = Instant::now();

        assert_eq!(wait_ms(now + Duration::from_secs(10), now, true), 10_000);
        assert_eq!(wait_ms(now + Duration::from_secs(10), now, false), 50);
        assert_eq!(wait_ms(now + Duration::from_millis(20), now, false), 20);
    }

    // A command that closed its output and went on running still ends the call with its own code.
    #[test]
    fn a_command_that_closed_its_pipes_early_still_answers_its_exit_code() {
        let mut child = std::process::Command::new("sh")
            .args(["-c", "exec >&- 2>&-; sleep 0.2; exit 7"])
            .stdout(std::process::Stdio::piped())
            .stderr(std::process::Stdio::piped())
            .spawn()
            .unwrap();
        let (mut out, mut err) = (child.stdout.take(), child.stderr.take());
        let (mut stdout, mut stderr) = (CappedOutput::new(1024), CappedOutput::new(1024));
        let (connection, _server) = UnixStream::pair().unwrap();

        let (ending, status) =
            pump(&mut child, &mut out, &mut err, &mut stdout, &mut stderr, &connection, Instant::now() + Duration::from_secs(10)).unwrap();

        assert!(matches!(ending, Ending::Finished));
        assert_eq!(status, Some(7));
    }
}
