//! What each conversation has its own of — its workspace, and its /tmp, kept the same way
//! elsewhere: a directory of its own under the one that keeps them all, which a
//! command finds mounted at a single name, the same for everybody. The keeping directory is the
//! server's alone to enter and nobody's to list, so a command reaches no workspace but the one
//! mounted for it, and the server's own walks from the container's root find none.
//!
//! The server may write in the keeping directory, and the server parses everything the agent sends:
//! so a workspace is held by descriptor, never followed by name, before root owns, opens or mounts it.

use std::ffi::CString;
use std::fs;
use std::io;
use std::os::unix::ffi::OsStrExt;
use std::os::unix::fs::{DirBuilderExt, MetadataExt, PermissionsExt};
use std::path::Path;

use crate::home::Entry;
use crate::protocol::ConversationKey;

/// Enter and create, never list: the server reaches a workspace by its name, and a walk of the
/// container's root passes this by.
const KEPT: u32 = 0o300;

/// As every directory a command and the server share (`home::shared_mode`), and nobody else's.
const OWN: u32 = 0o2770;

/// At boot: the keeping directory is the server's, closed to commands, and whatever the server
/// left unadopted in a workspace when the container stopped becomes the command user's.
pub fn keep(store: &Path, server_uid: u32, puid: u32, pgid: u32) -> io::Result<()> {
    fs::create_dir_all(store)?;
    if let Ok(kept) = Entry::hold(libc::AT_FDCWD, store.as_os_str(), store.to_path_buf()) {
        kept.names().iter().for_each(|name| crate::home::share(&store.join(name), server_uid, puid, pgid));
    }
    let path = CString::new(store.as_os_str().as_bytes())?;
    if unsafe { libc::chown(path.as_ptr(), server_uid, 0) } == -1 {
        return Err(io::Error::last_os_error());
    }
    fs::set_permissions(store, fs::Permissions::from_mode(KEPT))
}

/// The conversation's own directory, made if this is its first command, the command user's either
/// way: a file tool may have made it first, as the server.
pub fn open(store: &Path, conversation: &ConversationKey, puid: u32, pgid: u32) -> io::Result<Entry> {
    let own = store.join(conversation.as_str());
    match fs::DirBuilder::new().mode(OWN).create(&own) {
        Err(e) if e.kind() != io::ErrorKind::AlreadyExists => return Err(e),
        _ => {}
    }
    let held = Entry::hold(libc::AT_FDCWD, own.as_os_str(), own.clone())?;
    if !held.meta.is_dir() {
        return Err(io::Error::new(io::ErrorKind::InvalidInput, format!("{} is not a directory", own.display())));
    }
    if held.meta.uid() != puid || held.meta.gid() != pgid {
        held.chown(Some(puid), Some(pgid))?;
    }
    if held.meta.mode() & 0o7777 != OWN {
        held.chmod(OWN)?;
    }
    Ok(held)
}

/// Mounted at the name everybody uses, in the calling exec's namespace alone.
pub fn mount(own: &Entry, at: &str) -> io::Result<()> {
    let source = CString::new(own.by_descriptor())?;
    let target = CString::new(at)?;
    let mounted = unsafe { libc::mount(source.as_ptr(), target.as_ptr(), std::ptr::null(), libc::MS_BIND, std::ptr::null()) };
    if mounted == -1 {
        return Err(io::Error::last_os_error());
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn store(name: &str) -> std::path::PathBuf {
        let store = std::env::temp_dir().join(format!("workspaces-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&store);
        fs::create_dir_all(&store).unwrap();
        store
    }

    fn key(text: &str) -> ConversationKey {
        ConversationKey::try_from(text.to_string()).unwrap()
    }

    // The first command of a conversation makes its workspace, and a later one finds the same one:
    // shared with the server through the group, closed to everybody else.
    #[test]
    fn a_workspace_is_made_once_and_shared_with_the_group_alone() {
        let store = store("made");
        let me = fs::metadata(&store).unwrap();

        let first = open(&store, &key("jonas.7"), me.uid(), me.gid()).unwrap().meta.ino();
        fs::write(store.join("jonas.7/kept"), b"").unwrap();
        let again = open(&store, &key("jonas.7"), me.uid(), me.gid()).unwrap().meta.ino();
        let mode = fs::metadata(store.join("jonas.7")).unwrap().mode() & 0o7777;
        let kept = store.join("jonas.7/kept").exists();
        let _ = fs::remove_dir_all(&store);

        assert_eq!(first, again);
        assert_eq!(mode, OWN);
        assert!(kept);
    }

    // A file tool can reach the directory first and makes it as the server makes directories; the
    // launcher puts it right before a command lives in it.
    #[test]
    fn a_workspace_the_server_made_first_is_put_right() {
        let store = store("server-made");
        let me = fs::metadata(&store).unwrap();
        fs::create_dir(store.join("jonas.7")).unwrap();
        fs::set_permissions(store.join("jonas.7"), fs::Permissions::from_mode(0o755)).unwrap();

        open(&store, &key("jonas.7"), me.uid(), me.gid()).unwrap();
        let mode = fs::metadata(store.join("jonas.7")).unwrap().mode() & 0o7777;
        let _ = fs::remove_dir_all(&store);

        assert_eq!(mode, OWN);
    }

    // The server can write where the workspaces are kept. A link it left under a conversation's
    // name is not a workspace: root would otherwise own and mount whatever the link names.
    #[test]
    fn a_link_where_a_workspace_belongs_is_refused_and_what_it_names_untouched() {
        let store = store("link");
        let victim = store.join("victim");
        fs::create_dir(&victim).unwrap();
        fs::set_permissions(&victim, fs::Permissions::from_mode(0o700)).unwrap();
        std::os::unix::fs::symlink(&victim, store.join("jonas.7")).unwrap();
        let me = fs::metadata(&store).unwrap();

        let opened = open(&store, &key("jonas.7"), me.uid(), me.gid());
        let mode = fs::metadata(&victim).unwrap().mode() & 0o7777;
        let _ = fs::remove_dir_all(&store);

        assert!(opened.is_err());
        assert_eq!(mode, 0o700);
    }

    #[test]
    fn the_keeping_directory_cannot_be_listed_and_can_be_entered_by_name() {
        let store = store("kept");
        let me = fs::metadata(&store).unwrap();
        fs::create_dir(store.join("jonas.7")).unwrap();
        // Only root may give a directory away; the test's own group stands in for root's.
        let kept = fs::set_permissions(&store, fs::Permissions::from_mode(KEPT));
        let listed = fs::read_dir(&store).is_ok();
        let entered = store.join("jonas.7").is_dir();
        fs::set_permissions(&store, fs::Permissions::from_mode(0o700)).unwrap();
        let _ = fs::remove_dir_all(&store);

        assert!(kept.is_ok());
        // Root lists anything, so the claim is only checkable as somebody else.
        assert!(!listed || me.uid() == 0);
        assert!(entered);
    }
}
