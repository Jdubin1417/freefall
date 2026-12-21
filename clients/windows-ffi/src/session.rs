//! The session thread behind `ff_session_open`: connect, prove the owner
//! token, then serve the host (core `host::run`) until it closes the
//! session, the user presses Esc twice, or the connection fails.

use std::sync::Arc;
use std::sync::mpsc::{Receiver, Sender, channel};
use std::thread::JoinHandle;
use std::time::Duration;

use freefall_client_core::backend::Backends;
use freefall_client_core::fakes;
use freefall_client_core::host::{self, Exit, HostCommand, StateProbe};
use freefall_client_core::privacy::{CaptureScope, TargetBinding, private_display};
use freefall_client_core::protocol::{DEFAULT_BRAIN_URL, Mode};
use freefall_client_core::runner::FAKE_TARGET;
use freefall_client_core::safety::{ConfirmPolicy, EVENT_TAG, UserEventKind};
use freefall_client_core::session::{Client, ClientConfig, HostEvent, MAX_CONFIRM_WAIT_S, UserMonitor};
use freefall_client_core::transport::WsTransport;
use serde::Deserialize;
use serde_json::{Value, json};

fn default_brain() -> String {
    DEFAULT_BRAIN_URL.into()
}

fn default_wait() -> f64 {
    MAX_CONFIRM_WAIT_S
}

fn yes() -> bool {
    true
}

/// What the host asks for in `ff_session_open`.
#[derive(Deserialize, Debug, Clone, PartialEq)]
#[serde(deny_unknown_fields)]
pub struct OpenConfig {
    #[serde(default = "default_brain")]
    pub brain: String,
    #[serde(default)]
    pub mode: Mode,
    /// Private mode: the app's executable name (`notepad`). None: full screen.
    #[serde(default)]
    pub private: Option<String>,
    /// The user turned on Drive mode in Settings (its consent step).
    #[serde(default)]
    pub drive_consent: bool,
    /// The token the app started the brain with; the brain must prove it.
    #[serde(default)]
    pub owner_token: Option<String>,
    #[serde(default)]
    pub confirmations: Option<bool>,
    /// The longest a confirmation waits for the user (Settings), seconds.
    #[serde(default = "default_wait")]
    pub confirm_wait_s: f64,
    /// Host capabilities: live, voice.out, draw, draw.visible, routines.
    #[serde(default)]
    pub capabilities: Vec<String>,
    /// The overlay shows point and draw lines and acknowledges them.
    #[serde(default = "yes")]
    pub overlay: bool,
    /// Fake backends: the fixture frame and a scripted app; nothing on this
    /// computer is captured or touched (tests, demos).
    #[serde(default)]
    pub fake: bool,
}

impl OpenConfig {
    /// The same rules as the command line (`runner::parse_args`), with the
    /// GUI's consent for Drive.
    pub fn check(&self) -> Result<(), String> {
        if self.mode == Mode::Background && self.private.is_none() {
            return Err("background mode acts on one app: pick an app for Private mode first".into());
        }
        if self.mode == Mode::Drive && !self.drive_consent {
            return Err("drive mode needs your consent: turn on Allow Drive mode in Settings > Safety".into());
        }
        if self.private.as_deref().is_some_and(|p| p.trim().is_empty()) {
            return Err("Private mode needs an app name".into());
        }
        freefall_client_core::transport::loopback_addr(&self.brain)?;
        Ok(())
    }
}

/// One host command as JSON (`ff_session_send`).
#[derive(Deserialize, Debug, Clone, PartialEq)]
#[serde(tag = "cmd", rename_all = "snake_case", deny_unknown_fields)]
pub enum CommandJson {
    Text {
        text: String,
        #[serde(default)]
        spoken: bool,
        #[serde(default)]
        replay: bool,
        #[serde(default)]
        routine_only: bool,
    },
    Event {
        kind: String,
        #[serde(default = "empty")]
        data: Value,
    },
    Confirm {
        confirm_id: String,
        approved: bool,
    },
    MarkDone {
        cmd_id: String,
        ok: bool,
        #[serde(default)]
        error: Option<String>,
        #[serde(default)]
        observed: Option<Value>,
    },
    Capture,
    Stop,
    Close,
}

fn empty() -> Value {
    json!({})
}

pub fn parse_command(text: &str) -> Result<HostCommand, String> {
    let cmd: CommandJson = serde_json::from_str(text).map_err(|e| format!("bad command: {e}"))?;
    Ok(match cmd {
        CommandJson::Text {
            text,
            spoken,
            replay,
            routine_only,
        } => HostCommand::Text {
            text,
            spoken,
            replay,
            routine_only,
        },
        CommandJson::Event { kind, data } => HostCommand::Event { kind, data },
        CommandJson::Confirm { confirm_id, approved } => HostCommand::Confirm { confirm_id, approved },
        CommandJson::MarkDone {
            cmd_id,
            ok,
            error,
            observed,
        } => HostCommand::MarkDone {
            cmd_id,
            ok,
            error,
            observed,
        },
        CommandJson::Capture => HostCommand::Capture,
        CommandJson::Stop => HostCommand::Stop,
        CommandJson::Close => HostCommand::Close,
    })
}

/// What the host hears: one JSON event, or agent voice (PCM16 24 kHz mono).
pub enum Out<'a> {
    Json(&'a str),
    Voice(&'a [u8]),
}

pub type Emit = Arc<dyn Fn(Out) + Send + Sync>;

/// A running session: commands in, events out through `Emit`.
pub struct SessionThread {
    tx: Sender<HostCommand>,
    thread: Option<JoinHandle<()>>,
}

impl SessionThread {
    pub fn spawn(cfg: OpenConfig, emit: Emit) -> Result<SessionThread, String> {
        cfg.check()?;
        let (tx, rx) = channel();
        let thread = std::thread::Builder::new()
            .name("freefall-session".into())
            .spawn(move || {
                let result = serve(&cfg, &emit, &rx);
                let ended = match result {
                    Ok(Exit::Closed) => json!({"type": "host.ended", "exit": "closed"}),
                    Ok(Exit::Stopped) => json!({"type": "host.ended", "exit": "stopped"}),
                    Err(e) => json!({"type": "host.ended", "exit": "error", "error": e}),
                };
                emit(Out::Json(&ended.to_string()));
            })
            .map_err(|e| format!("cannot start the session thread: {e}"))?;
        Ok(SessionThread {
            tx,
            thread: Some(thread),
        })
    }

    /// False once the session has ended.
    pub fn send(&self, cmd: HostCommand) -> bool {
        self.tx.send(cmd).is_ok()
    }

    /// End the session and wait for its thread (it lets go of held input
    /// and the input hooks on the way out).
    pub fn close(mut self) {
        let _ = self.tx.send(HostCommand::Close);
        if let Some(t) = self.thread.take() {
            let _ = t.join();
        }
    }
}

impl Drop for SessionThread {
    fn drop(&mut self) {
        let _ = self.tx.send(HostCommand::Close);
        if let Some(t) = self.thread.take() {
            let _ = t.join();
        }
    }
}

struct Os {
    backends: Backends,
    target: Option<TargetBinding>,
    user: Option<UserMonitor>,
    state: StateProbe,
}

fn fake_os(cfg: &OpenConfig) -> Os {
    let target = cfg.private.as_ref().map(|_| FAKE_TARGET);
    Os {
        backends: fakes::backends(target).0,
        target,
        user: None,
        state: Box::new(|| None),
    }
}

#[cfg(windows)]
fn real_os(cfg: &OpenConfig) -> Result<Os, String> {
    use freefall_windows::win;
    win::init()?;
    let target = cfg.private.as_deref().map(win::find_target).transpose()?;
    let backends = win::backends(target, cfg.mode == Mode::Background)?;
    // Esc twice and takeover: low-level hooks for as long as the session runs.
    let monitor = win::monitor::Monitor::start()?;
    Ok(Os {
        backends,
        target,
        user: Some(Box::new(move || monitor.drain())),
        state: Box::new(win::host::pointer_and_frontmost),
    })
}

#[cfg(not(windows))]
fn real_os(_: &OpenConfig) -> Result<Os, String> {
    Err("the real Windows backends run on Windows only; use fake here".into())
}

fn serve(cfg: &OpenConfig, emit: &Emit, rx: &Receiver<HostCommand>) -> Result<Exit, String> {
    let os = if cfg.fake { fake_os(cfg) } else { real_os(cfg)? };
    let mut cc = ClientConfig::new(freefall_windows::CLIENT_NAME);
    cc.owner_token = cfg.owner_token.clone().filter(|t| t.len() >= 32);
    let verified = cc.owner_token.is_some();
    cc.mode = cfg.mode;
    cc.drive_consent = cfg.drive_consent;
    cc.confirm = ConfirmPolicy::Ask;
    cc.confirm_wait_s = cfg.confirm_wait_s;
    cc.confirmations = cfg.confirmations;
    cc.describe_capture = true;
    cc.host_marks = cfg.overlay;
    cc.host_capabilities = cfg.capabilities.clone();
    if let (Some(name), Some(binding)) = (&cfg.private, os.target) {
        // As the command line: the display showing most of the app, once.
        let display = match os.backends.capture.displays().as_slice() {
            [] => return Err("no display".into()),
            [only] => only.id,
            displays => private_display(binding, displays, &os.backends.capture.windows())
                .ok_or_else(|| format!("no visible window of {name:?} on any display"))?,
        };
        cc.scope = CaptureScope::Private {
            display,
            binding,
            name: name.clone(),
        };
    }
    let t = WsTransport::connect(&cfg.brain, Duration::from_secs(5))?;
    let mut c = Client::new(cc, t, os.backends);
    let sink = emit.clone();
    c.set_host(Box::new(move |e| match e {
        HostEvent::Brain(text) => sink(Out::Json(&text)),
        HostEvent::Voice(pcm) => sink(Out::Voice(&pcm)),
        HostEvent::Note(v) => sink(Out::Json(&v.to_string())),
    }));
    if let Some(mut drain) = os.user {
        let escape = emit.clone();
        c.set_user_monitor(Box::new(move || {
            let events = drain();
            // One Esc from the user clears the drawings (the host's job);
            // two stop everything (the session's).
            if events
                .iter()
                .any(|e| e.kind == UserEventKind::KeyDown { escape: true } && e.tag != EVENT_TAG)
            {
                escape(Out::Json(r#"{"type":"client.escape"}"#));
            }
            events
        }));
    }
    let created = c.start(Duration::from_secs(5))?;
    let opened = json!({
        "type": "host.opened",
        "session": created.session,
        "verified": verified,
        "brain": cfg.brain,
        "mode": cfg.mode,
        "private": cfg.private,
    });
    emit(Out::Json(&opened.to_string()));
    host::run(&mut c, rx, os.state)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn commands_parse_and_unknown_ones_are_refused() {
        assert_eq!(
            parse_command(r#"{"cmd":"text","text":"hi","spoken":true}"#),
            Ok(HostCommand::Text {
                text: "hi".into(),
                spoken: true,
                replay: false,
                routine_only: false
            })
        );
        assert_eq!(
            parse_command(r#"{"cmd":"event","kind":"live.stop"}"#),
            Ok(HostCommand::Event {
                kind: "live.stop".into(),
                data: json!({})
            })
        );
        assert_eq!(
            parse_command(r#"{"cmd":"confirm","confirm_id":"k","approved":false}"#),
            Ok(HostCommand::Confirm {
                confirm_id: "k".into(),
                approved: false
            })
        );
        assert!(parse_command(r#"{"cmd":"mark_done","cmd_id":"c","ok":true}"#).is_ok());
        assert_eq!(parse_command(r#"{"cmd":"close"}"#), Ok(HostCommand::Close));
        assert!(parse_command(r#"{"cmd":"click","x":1}"#).is_err());
        assert!(parse_command(r#"{"cmd":"text","text":"a","extra":1}"#).is_err());
        assert!(parse_command("not json").is_err());
    }

    #[test]
    fn open_config_keeps_the_command_lines_rules() {
        let cfg: OpenConfig = serde_json::from_str("{}").unwrap();
        assert_eq!(cfg.mode, Mode::DryRun);
        assert_eq!(cfg.brain, DEFAULT_BRAIN_URL);
        assert!(cfg.overlay);
        assert_eq!(cfg.check(), Ok(()));
        let bg: OpenConfig = serde_json::from_str(r#"{"mode":"background"}"#).unwrap();
        assert!(bg.check().unwrap_err().contains("Private mode"));
        let drive: OpenConfig = serde_json::from_str(r#"{"mode":"drive"}"#).unwrap();
        assert!(drive.check().unwrap_err().contains("Allow Drive mode"));
        let ok: OpenConfig = serde_json::from_str(r#"{"mode":"drive","drive_consent":true}"#).unwrap();
        assert_eq!(ok.check(), Ok(()));
        let remote: OpenConfig = serde_json::from_str(r#"{"brain":"ws://10.0.0.5:8765/v1/session"}"#).unwrap();
        assert!(remote.check().is_err(), "loopback only");
        assert!(serde_json::from_str::<OpenConfig>(r#"{"surprise":1}"#).is_err());
    }
}
