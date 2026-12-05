//! `sandbox-launcher serve -- <server command...>` is the sandbox container's entrypoint (as
//! root); `sandbox-launcher unit` is one exec, started by the launcher itself, which starts
//! `sandbox-launcher exec` inside the conversation's session, whose first process is
//! `sandbox-launcher session`.

use std::collections::HashMap;

#[cfg(target_os = "linux")]
fn main() {
    use sandbox_runtime::{launcher, session, unit};

    let args: Vec<String> = std::env::args().collect();
    let vars: HashMap<String, String> = std::env::vars().collect();
    let code = match args.get(1).map(String::as_str) {
        Some(stage @ ("unit" | "exec")) => match unit::config_from_env(&vars) {
            Some(config) if stage == "unit" => unit::route(&config),
            Some(config) => unit::run(&config),
            None => {
                eprintln!("sandbox-launcher {stage}: missing configuration");
                2
            }
        },
        Some("session") => match (args.get(2), args.get(3)) {
            (Some(held), Some(join)) => session::hold(held.as_ref(), join.as_ref()).unwrap_or_else(|e| {
                eprintln!("sandbox-launcher session: {e}");
                1
            }),
            _ => {
                eprintln!("sandbox-launcher session: missing configuration");
                2
            }
        },
        Some("serve") => {
            let server_command = args.iter().skip_while(|a| *a != "--").skip(1).cloned().collect();
            let number = |name: &str, default: u32| vars.get(name).and_then(|v| v.parse().ok()).unwrap_or(default);
            let config = launcher::LauncherConfig {
                puid: number("PUID", 1654),
                pgid: number("PGID", 1654),
                server_uid: number("SANDBOX_SERVER_UID", 1700),
                daemon_uid: number("SANDBOX_DAEMON_UID", 1701),
                home: "/home/sandbox_user".into(),
                // McpServerSandbox's WorkspacesDir and WorkspaceDir, kept in step by hand.
                workspaces: "/workspaces".into(),
                workspace: "/workspace".into(),
                // McpServerSandbox's TmpsDir and TmpDir, kept in step by hand.
                tmps: "/run/sandbox/tmp".into(),
                tmp: "/tmp".into(),
                sessions: "/run/sandbox/sessions".into(),
                socket: "/run/sandbox/launcher.sock".into(),
                server_command,
            };
            launcher::serve(config).unwrap_or_else(|e| {
                eprintln!("sandbox-launcher: {e}");
                1
            })
        }
        _ => {
            eprintln!("usage: sandbox-launcher serve -- <server command...> | sandbox-launcher unit");
            2
        }
    };
    std::process::exit(code);
}

#[cfg(not(target_os = "linux"))]
fn main() {
    let _: HashMap<String, String> = HashMap::new();
    eprintln!("sandbox-launcher runs on Linux only");
    std::process::exit(2);
}
