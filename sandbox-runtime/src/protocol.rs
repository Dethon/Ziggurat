//! What the sandbox server and the launcher say to each other over the launcher's socket: one
//! request line per connection, one response line back. Field names are the .NET side's
//! (`Infrastructure/Clients/Bash/LauncherRunner.cs`), camelCase on the wire.

use std::collections::BTreeMap;

use serde::{Deserialize, Serialize};

/// What the server asks of the launcher, named by `do`: a request that does not say which is
/// unreadable, as one that does not say whose is.
#[derive(Debug, Clone, PartialEq, Deserialize, Serialize)]
#[serde(tag = "do", rename_all = "camelCase")]
pub enum Request {
    Exec(Box<ExecRequest>),
    /// Every conversation the sandbox keeps anything of.
    List,
    /// A conversation that is gone: its session ended, its workspace and its /tmp removed.
    #[serde(rename_all = "camelCase")]
    Drop { conversation: ConversationKey },
}

#[derive(Debug, Clone, PartialEq, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Kept {
    pub conversations: Vec<String>,
}

#[derive(Debug, Clone, PartialEq, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Dropped {
    pub dropped: bool,
}

#[derive(Debug, Clone, PartialEq, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ExecRequest {
    /// Whose command this is. No default: a request that does not say is unreadable, never
    /// everybody's.
    pub conversation: ConversationKey,
    /// Whose workspace it runs in: the conversation's own, or for a fire the one its schedule or
    /// watch was written in. No default either: a home is never guessed.
    pub workspace: ConversationKey,
    pub command: String,
    /// Absolute, already jailed by the server: the launcher never decides containment.
    pub cwd: String,
    /// Already clamped by the server to its own maximum.
    pub timeout_seconds: u64,
    pub output_cap_bytes: usize,
    /// Exactly the command's environment. Nothing of the launcher's own is inherited.
    pub env: BTreeMap<String, String>,
    /// Where present, the call's other mounts are served at /vfs through the agent's bridge.
    #[serde(default)]
    pub bridge: Option<BridgeGrant>,
    /// What the server's file tools wrote since the last command, as full container paths: handed
    /// to PUID before this command runs (`home::adopt`).
    #[serde(default)]
    pub adopt: Vec<String>,
}

/// A conversation as the server spells it (`Domain/Channels/ConversationKey.cs`): one plain path
/// segment, held to that here as well, because it names a directory and reaches commands.
#[derive(Debug, Clone, PartialEq, Eq, Hash, Deserialize, Serialize)]
#[serde(try_from = "String", into = "String")]
pub struct ConversationKey(String);

impl ConversationKey {
    /// The server's own bound, which leaves room in a file name for whoever suffixes the key.
    const MAX_LENGTH: usize = 200;

    pub fn as_str(&self) -> &str {
        &self.0
    }
}

impl TryFrom<String> for ConversationKey {
    type Error = String;

    fn try_from(key: String) -> Result<Self, Self::Error> {
        let plain = |c: char| c.is_ascii_alphanumeric() || matches!(c, '_' | '.' | '-');
        let starts_plain = key.chars().next().is_some_and(|c| c.is_ascii_alphanumeric() || c == '_');
        if starts_plain && key.len() <= Self::MAX_LENGTH && key.chars().all(plain) {
            Ok(Self(key))
        } else {
            Err(format!("conversation {key:?} is not one plain path segment"))
        }
    }
}

impl From<ConversationKey> for String {
    fn from(key: ConversationKey) -> Self {
        key.0
    }
}

/// The call token, and where the bridge it opens answers. Handed to the call's daemon over its
/// stdin and to nothing the command can see.
#[derive(Debug, Clone, PartialEq, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct BridgeGrant {
    pub url: String,
    pub token: String,
    /// The mounts the call serves, named by the agent: the daemon's root without a round trip.
    /// Absent, the daemon lists the root through the bridge.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub served: Option<Vec<String>>,
}

#[derive(Debug, Clone, PartialEq, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ExecResponse {
    pub stdout: String,
    pub stderr: String,
    pub exit_code: i32,
    pub timed_out: bool,
    pub truncated: bool,
    pub duration_ms: u64,
}

/// A request the launcher could not run at all, as opposed to a command that ran and failed.
#[derive(Debug, Clone, PartialEq, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ExecFailure {
    pub error: String,
    /// `not_found` for a working directory missing from the exec's namespace; absent otherwise.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub code: Option<String>,
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_request_reads_the_servers_camel_case() {
        let line = r#"{"conversation":"jonas.7_003a42","workspace":"jonas.7_003a42","command":"echo hi","cwd":"/home/sandbox_user","timeoutSeconds":60,"outputCapBytes":65536,"env":{"HOME":"/home/sandbox_user"}}"#;

        let request: ExecRequest = serde_json::from_str(line).unwrap();

        assert_eq!(request.conversation.as_str(), "jonas.7_003a42");
        assert_eq!(request.command, "echo hi");
        assert_eq!(request.timeout_seconds, 60);
        assert_eq!(request.env["HOME"], "/home/sandbox_user");
        assert_eq!(request.bridge, None);
        assert!(request.adopt.is_empty());
    }

    #[test]
    fn a_request_says_what_it_asks_and_an_exec_reads_the_same_line_alone() {
        let exec = r#"{"do":"exec","conversation":"jonas.7","workspace":"jonas.7","command":"ls","cwd":"/","timeoutSeconds":5,"outputCapBytes":10,"env":{}}"#;

        assert!(matches!(serde_json::from_str::<Request>(exec).unwrap(), Request::Exec(e) if e.command == "ls"));
        assert_eq!(serde_json::from_str::<ExecRequest>(exec).unwrap().command, "ls");
        assert_eq!(serde_json::from_str::<Request>(r#"{"do":"list"}"#).unwrap(), Request::List);
        assert!(matches!(
            serde_json::from_str::<Request>(r#"{"do":"drop","conversation":"jonas.7"}"#).unwrap(),
            Request::Drop { conversation } if conversation.as_str() == "jonas.7"));
        assert!(serde_json::from_str::<Request>(r#"{"conversation":"jonas.7"}"#).is_err());
        assert!(serde_json::from_str::<Request>(r#"{"do":"drop","conversation":"../etc"}"#).is_err());
    }

    // No default: a server that forgot to say whose command this is must not have it run as
    // everybody's.
    #[test]
    fn a_request_naming_no_conversation_is_unreadable() {
        let line = r#"{"command":"ls","cwd":"/","timeoutSeconds":5,"outputCapBytes":10,"env":{}}"#;

        let error = serde_json::from_str::<ExecRequest>(line).unwrap_err().to_string();

        assert!(error.contains("conversation"), "{error}");
    }

    #[test]
    fn a_request_naming_no_workspace_is_unreadable() {
        let line = r#"{"conversation":"jonas.7","command":"ls","cwd":"/","timeoutSeconds":5,"outputCapBytes":10,"env":{}}"#;

        let error = serde_json::from_str::<ExecRequest>(line).unwrap_err().to_string();

        assert!(error.contains("workspace"), "{error}");
    }

    // The key names a directory and reaches commands, so it is held to one plain path segment here
    // too, whatever the server meant to send.
    #[test]
    fn a_conversation_that_is_not_one_plain_segment_is_unreadable() {
        for key in ["", ".", "..", "a/b", "../x", "-rf", ".hidden", "a b", "a\\u0000b", &"x".repeat(201)] {
            let line = format!(
                r#"{{"conversation":"{key}","workspace":"jonas.7","command":"ls","cwd":"/","timeoutSeconds":5,"outputCapBytes":10,"env":{{}}}}"#
            );

            assert!(serde_json::from_str::<ExecRequest>(&line).is_err(), "{key:?} was read as a conversation");
        }
    }

    #[test]
    fn a_request_may_carry_what_the_file_tools_wrote() {
        let line = r#"{"conversation":"jonas.7_003a42","workspace":"jonas.7_003a42","command":"ls","cwd":"/","timeoutSeconds":5,"outputCapBytes":10,"env":{},"adopt":["/home/sandbox_user/a.py"]}"#;

        let request: ExecRequest = serde_json::from_str(line).unwrap();

        assert_eq!(request.adopt, ["/home/sandbox_user/a.py"]);
    }

    #[test]
    fn a_request_may_carry_the_bridge() {
        let line = r#"{"conversation":"jonas.7_003a42","workspace":"jonas.7_003a42","command":"ls /vault","cwd":"/","timeoutSeconds":5,"outputCapBytes":10,"env":{},"bridge":{"url":"http://agent:8080/api/vfs-bridge","token":"t"}}"#;

        let request: ExecRequest = serde_json::from_str(line).unwrap();

        assert_eq!(
            request.bridge,
            Some(BridgeGrant { url: "http://agent:8080/api/vfs-bridge".into(), token: "t".into(), served: None })
        );
    }

    #[test]
    fn a_bridge_may_name_the_mounts_it_serves() {
        let line = r#"{"conversation":"jonas.7_003a42","workspace":"jonas.7_003a42","command":"ls","cwd":"/","timeoutSeconds":5,"outputCapBytes":10,"env":{},"bridge":{"url":"u","token":"t","served":["timers","vault"]}}"#;

        let request: ExecRequest = serde_json::from_str(line).unwrap();

        assert_eq!(request.bridge.unwrap().served, Some(vec!["timers".to_string(), "vault".to_string()]));
    }

    #[test]
    fn a_response_writes_camel_case() {
        let response = ExecResponse {
            stdout: "hi\n".into(),
            stderr: String::new(),
            exit_code: 0,
            timed_out: false,
            truncated: false,
            duration_ms: 3,
        };

        let json = serde_json::to_string(&response).unwrap();

        assert!(json.contains(r#""exitCode":0"#));
        assert!(json.contains(r#""timedOut":false"#));
        assert!(json.contains(r#""durationMs":3"#));
    }
}
