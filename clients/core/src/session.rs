//! One client session with the brain: send frames and element tables, run the
//! brain's commands through the mode gate, answer confirmations and queries.
//!
//! Defaults are the safe ones: dry-run mode (plan, post nothing), full-screen
//! capture unless the user picks Private mode, confirmations denied by a
//! client without UI, Esc twice stops everything.

use std::collections::VecDeque;
use std::time::{Duration, Instant};

use serde::Serialize;
use serde_json::{Value, json};

use crate::backend::{AxAction, Backends};
use crate::lines::{self, Line};
use crate::media::{self, MediaKind};
use crate::owner;
use crate::plan::{self, Mapping};
use crate::privacy::{self, CaptureScope, FrameGuard, TargetBinding};
use crate::protocol::*;
use crate::safety::{self, ConfirmPolicy, Decision, InputArbiter, UserEvent};
use crate::transport::{Incoming, Transport};

#[derive(Debug, Clone)]
pub struct ClientConfig {
    /// `client` in session.create, e.g. "freefall-windows/0.2".
    pub client_name: String,
    pub mode: Mode,
    pub scope: CaptureScope,
    pub drive_consent: bool,
    pub confirm: ConfirmPolicy,
    /// `platform` in session.create (macos, windows, linux): the brain plans
    /// ctrl shortcuts on Windows and Linux. From the client name by default.
    pub platform: Option<String>,
    /// The token the launcher started the brain with. Set: `start` sends
    /// the owner proof and fails unless the brain proves the same token, so
    /// nothing is captured for a program that only holds the port.
    pub owner_token: Option<String>,
    /// Capabilities a GUI host implements on top of the session's own
    /// (`HOST_CAPABILITIES`; anything else is dropped).
    pub host_capabilities: Vec<String>,
    /// `confirmations` in session.create (GUI hosts: the user's setting).
    pub confirmations: Option<bool>,
    /// Send `capture` (`screen` or `app`) in session.create.
    pub describe_capture: bool,
    /// Draw and point lines go to the host's overlay ([`HostEvent`]) and the
    /// queue waits for its `host_done`, as it waits out a `wait`.
    pub host_marks: bool,
    /// [`ConfirmPolicy::Ask`]: the longest a confirmation waits for the
    /// host, in seconds (the shorter of this and the brain's countdown).
    pub confirm_wait_s: f64,
}

impl ClientConfig {
    pub fn new(client_name: &str) -> Self {
        ClientConfig {
            client_name: client_name.to_string(),
            mode: Mode::DryRun,
            scope: CaptureScope::FullScreen { display: 1 },
            drive_consent: false,
            confirm: ConfirmPolicy::Deny,
            platform: platform_of(client_name).map(str::to_string),
            owner_token: None,
            host_capabilities: Vec::new(),
            confirmations: None,
            describe_capture: false,
            host_marks: false,
            confirm_wait_s: MAX_CONFIRM_WAIT_S,
        }
    }
}

/// The longest any confirmation waits for an answer (the Mac app's cap).
pub const MAX_CONFIRM_WAIT_S: f64 = 10.0;
/// How long the host may take to show a draw or point line.
pub const HOST_MARK_WAIT: Duration = Duration::from_secs(5);
/// The draw and point verbs a host overlay shows (wire names and aliases).
const MARK_VERBS: [&str; 25] = [
    "point",
    "clear",
    "box",
    "highlight",
    "circle",
    "ellipse",
    "line",
    "arrow",
    "stroke",
    "step",
    "label",
    "card",
    "text",
    "pen",
    "marker",
    "erase",
    "answer",
    "rect",
    "rectangle",
    "oval",
    "polyline",
    "highlighter",
    "badge",
    "eraser",
    "callout",
];

/// A draw or point line, which a host overlay shows instead of the session
/// acknowledging it as no input.
pub fn is_mark_line(line: &str) -> bool {
    let verb = line.split_whitespace().next().unwrap_or_default().to_ascii_lowercase();
    MARK_VERBS.contains(&verb.as_str())
}

/// What the session tells a GUI host (the WinUI app through the FFI).
#[derive(Debug, Clone, PartialEq)]
pub enum HostEvent {
    /// A brain event exactly as the brain sent it. Only once the brain is
    /// verified (or no proof was asked), and before the session acts on it.
    Brain(String),
    /// Agent voice (media kind 3): PCM16 24 kHz mono, header removed.
    Voice(Vec<u8>),
    /// What the client did, as JSON with a `type`: `client.frame` (a frame
    /// went out, with its mapping), `client.acting` / `client.executed` (a
    /// command and where on screen it acts), `client.mark` (a draw or point
    /// line for the overlay to show and acknowledge), `client.confirm`
    /// (a confirmation was answered), `client.nack` (Esc twice or takeover).
    Note(Value),
}

/// Receives [`HostEvent`]s on the session's thread.
pub type HostSink = Box<dyn FnMut(HostEvent)>;

/// `start` with an owner token, when the brain did not prove it holds it.
pub const NOT_OURS: &str = "brain not verified: the program at the brain's address did not prove it is the brain \
     this launch started, so nothing was sent. Another program may hold the port; close Freefall and start it again";

/// The brain's close reason when it serves only the app that started it
/// (in the brain's server/__init__.py).
const OWNER_ONLY_REASON: &str = "serves only the app that started it";

/// Said instead of a bare close when another Freefall's brain holds the port.
pub const ANOTHER_FREEFALL: &str = "another Freefall is running, and its brain serves only the Freefall that started it, \
     so this run sent nothing. Close that Freefall first (on Windows, the \"Freefall brain\" window on the taskbar), \
     then start Freefall again";

fn closed(reason: Option<String>) -> String {
    match reason {
        Some(r) => format!("brain closed the session: {r}"),
        None => "brain closed the session".into(),
    }
}

/// A session refused because another Freefall started the brain gets the
/// plain words; any other error stays as it is.
fn another_freefall(error: String) -> String {
    if error.contains(OWNER_ONLY_REASON) {
        ANOTHER_FREEFALL.into()
    } else {
        error
    }
}

/// Drains the user's input since the last call (the OS monitor).
pub type UserMonitor = Box<dyn FnMut() -> Vec<UserEvent>>;

const KEEP_FRAMES: usize = 16;
const KEEP_TABLES: usize = 8;

const POINTER_REFUSAL_HINT: &str =
    "Background pointer input refused. Check that the requested point is inside the target window and unobstructed.";
const KEYBOARD_REFUSAL_HINT: &str = "Background keyboard/text input refused. Check that the target window is still open and the intended field is selected.";

struct InputRefusal {
    cmd_id: String,
    hint: &'static str,
}

/// Only attribute refusals when the plan identifies exactly one input family.
fn refusal_hint(events: &[plan::PlannedEvent]) -> Option<&'static str> {
    let (mut pointer, mut keys) = (false, false);
    for e in events {
        match e {
            plan::PlannedEvent::MouseMove { .. }
            | plan::PlannedEvent::MouseDown { .. }
            | plan::PlannedEvent::MouseUp { .. }
            | plan::PlannedEvent::Scroll { .. } => pointer = true,
            plan::PlannedEvent::KeyDown { .. }
            | plan::PlannedEvent::KeyUp { .. }
            | plan::PlannedEvent::Unicode { .. } => keys = true,
            plan::PlannedEvent::Sleep { .. } => {}
        }
    }
    match (pointer, keys) {
        (true, false) => Some(POINTER_REFUSAL_HINT),
        (false, true) => Some(KEYBOARD_REFUSAL_HINT),
        _ => None,
    }
}

pub struct Client<T: Transport> {
    pub cfg: ClientConfig,
    t: T,
    b: Backends,
    started: Instant,
    ids: u64,
    pub session: Option<String>,
    seq: u32,
    frames: VecDeque<(u32, Mapping)>,
    guard: FrameGuard,
    tables: VecDeque<(String, Vec<AxElement>)>,
    last_table: Option<(Vec<AxElement>, [u32; 2])>,
    table_serial: u32,
    arbiter: InputArbiter,
    /// Commands not finished yet, the running one first.
    queue: VecDeque<WireCommand>,
    /// When the `wait` at the front of the queue is over.
    wake: Option<Instant>,
    /// Results not sent yet.
    finished: Vec<CommandResult>,
    stopped: bool,
    /// The OS user-input monitor (low-level hooks on Windows), polled between
    /// brain messages and before every command, so takeover and Esc twice
    /// fire while a batch runs.
    monitor: Option<UserMonitor>,
    /// Local-only notes (never sent to the brain or a model).
    pub log: Vec<String>,
    pub said: Vec<String>,
    pub labels: Vec<String>,
    pub results: Vec<CommandResult>,
    /// Local Windows diagnostics, kept separate from the session log and wire results.
    refusals: Vec<InputRefusal>,
    /// The GUI host, when there is one.
    host: Option<HostSink>,
    /// Confirmations the host has been asked, with when no answer means no.
    confirms: Vec<(String, Instant)>,
    /// The front command went to the host's overlay; its answer is due by then.
    host_mark: Option<(String, Instant)>,
    /// Sequence of the audio chunks sent (media kind 2).
    audio_seq: u32,
    /// The last grab since the capture streams were last released (None: none open).
    last_grab: Option<Instant>,
}

impl<T: Transport> Client<T> {
    pub fn new(cfg: ClientConfig, t: T, b: Backends) -> Self {
        let guard = FrameGuard::new(&cfg.scope);
        Client {
            cfg,
            t,
            b,
            started: Instant::now(),
            ids: 0,
            session: None,
            seq: 0,
            frames: VecDeque::new(),
            guard,
            tables: VecDeque::new(),
            last_table: None,
            table_serial: 0,
            arbiter: InputArbiter::new(),
            queue: VecDeque::new(),
            wake: None,
            finished: Vec::new(),
            stopped: false,
            monitor: None,
            log: Vec::new(),
            said: Vec::new(),
            labels: Vec::new(),
            results: Vec::new(),
            refusals: Vec::new(),
            host: None,
            confirms: Vec::new(),
            host_mark: None,
            audio_seq: 0,
            last_grab: None,
        }
    }

    pub fn now(&self) -> f64 {
        self.started.elapsed().as_secs_f64()
    }

    pub fn stopped(&self) -> bool {
        self.stopped
    }

    fn send(&mut self, kind: &str, data: &impl Serialize) -> Result<(), String> {
        self.ids += 1;
        let text = encode(kind, self.session.as_deref(), self.now(), self.ids, data);
        self.t.send_text(text)
    }

    fn binding(&self) -> Option<TargetBinding> {
        self.cfg.scope.binding()
    }

    /// Send `session.create` and wait for `session.created`.
    pub fn start(&mut self, timeout: Duration) -> Result<SessionCreated, String> {
        let mut modes = vec![Mode::DryRun];
        if self.cfg.mode != Mode::DryRun {
            modes.push(self.cfg.mode);
        }
        let target_app = match &self.cfg.scope {
            CaptureScope::Private { name, .. } => Some(name.clone()),
            CaptureScope::FullScreen { .. } => None,
        };
        let mut capabilities = vec![CAPABILITIES[0].to_string()];
        if target_app.is_some() {
            capabilities.push(CAPABILITIES[1].to_string()); // element tables need a bound target
        }
        let draws = self.cfg.host_capabilities.iter().any(|c| c == "draw");
        for cap in &self.cfg.host_capabilities {
            let fits = match cap.as_str() {
                // The model sees its marks only in full-screen frames that
                // include the drawing layer; Private frames never do.
                "draw.visible" => draws && target_app.is_none(),
                other => HOST_CAPABILITIES.contains(&other),
            };
            if fits && !capabilities.contains(cap) {
                capabilities.push(cap.clone());
            }
        }
        // The brain uses the first display until the frame metadata arrives.
        let mut displays = self.b.capture.displays();
        if self.cfg.platform.as_deref() == Some("windows")
            && let CaptureScope::Private { display, .. } = self.cfg.scope
            && let Some(index) = displays.iter().position(|d| d.id == display)
        {
            displays[..=index].rotate_right(1);
        }
        let mut create = SessionCreate {
            client: self.cfg.client_name.clone(),
            displays,
            modes,
            mode: self.cfg.mode,
            input_backend: if self.cfg.mode.posts_nothing() {
                "dry-run".into()
            } else {
                self.b.input.name().into()
            },
            target_app,
            capabilities,
            drive_consent: (self.cfg.mode == Mode::Drive).then_some(self.cfg.drive_consent),
            capture: self.cfg.describe_capture.then(|| {
                match self.cfg.scope {
                    CaptureScope::Private { .. } => "app",
                    CaptureScope::FullScreen { .. } => "screen",
                }
                .to_string()
            }),
            confirmations: self.cfg.confirmations,
            platform: self.cfg.platform.clone(),
            owner_nonce: None,
            owner_proof: None,
        };
        let mut expected = None;
        if let Some(token) = &self.cfg.owner_token {
            let nonce = owner::random_hex()?;
            create.owner_proof = Some(owner::proof(token, owner::Role::App, &nonce));
            expected = Some(owner::proof(token, owner::Role::Brain, &nonce));
            create.owner_nonce = Some(nonce);
        }
        self.send(ev::SESSION_CREATE, &create)?;
        let deadline = Instant::now() + timeout;
        let Some(expected) = expected else {
            while Instant::now() < deadline {
                let event = self.pump(deadline - Instant::now()).map_err(another_freefall)?;
                if let Some(BrainEvent::SessionCreated(c)) = event {
                    return Ok(c);
                }
            }
            return Err("no session.created from the brain".into());
        };
        // Until the brain proves the token, nothing it sends is acted on:
        // only session.created is read and every other event is dropped (no
        // command runs, no element table or confirmation reply goes out), as
        // in the Mac app. A brain started with a token closes a session that
        // does not prove it; one that does not answer is no more ours.
        while Instant::now() < deadline {
            let text = match self.t.recv(deadline - Instant::now()) {
                Ok(None) | Ok(Some(Incoming::Binary(_))) => continue,
                Ok(Some(Incoming::Text(t))) => t,
                Ok(Some(Incoming::Closed)) => {
                    let why = closed(self.t.close_reason());
                    return Err(another_freefall(format!("{NOT_OURS} ({why})")));
                }
                Err(e) => return Err(format!("{NOT_OURS} ({e})")),
            };
            let Ok(BrainEvent::SessionCreated(c)) = BrainEvent::parse(&text) else {
                continue;
            };
            if !c.owner_proof.as_deref().is_some_and(|p| owner::matches(p, &expected)) {
                return Err(NOT_OURS.into());
            }
            self.emit(HostEvent::Brain(text));
            self.handle(&BrainEvent::SessionCreated(c.clone()))?;
            return Ok(c);
        }
        Err(format!("{NOT_OURS} (no session.created from the brain)"))
    }

    pub fn send_text(&mut self, text: &str) -> Result<(), String> {
        self.send(ev::INPUT_TEXT_APPEND, &json!({ "text": text }))
    }

    /// Capture and send one frame if the scope allows it, then the target's
    /// element table (Private mode). Returns whether a frame was sent.
    pub fn capture_once(&mut self) -> Result<bool, String> {
        if self.stopped || self.guard.tripped().is_some() {
            return Ok(false);
        }
        // Live layout first (#748): bounds, windows and input must agree
        // with the OS right now, not with startup coordinates.
        self.b.capture.refresh();
        let display = self.cfg.scope.display();
        let bounds = self.b.capture.display_bounds(display).ok_or("unknown display")?;
        let windows = self.b.capture.windows();
        let plan = match privacy::plan_capture(&self.cfg.scope, bounds, &windows) {
            Ok(p) => p,
            Err(why) => {
                self.log.push(format!("no frame: {why:?}"));
                return Ok(false);
            }
        };
        // Commands run in this same loop, so every input acknowledged so far
        // was posted before this instant and none during the grab.
        let captured = self.now();
        // A grab opens the capture streams, even one that fails.
        self.last_grab = Some(Instant::now());
        let frame = self.b.capture.grab(display, &plan)?;
        if !self.guard.allow(frame.owner, self.b.probe.as_ref()) {
            self.log
                .push(format!("capture stopped: {}", self.guard.tripped().unwrap_or("guard")));
            return Ok(false);
        }
        self.seq += 1;
        let seq = self.seq;
        let size = [frame.width, frame.height];
        self.t
            .send_binary(media::encode(MediaKind::ScreenFrame, self.now(), seq, &frame.jpeg))?;
        let private = plan.keep.is_some();
        let meta = FrameMeta {
            seq,
            width: frame.width,
            height: frame.height,
            display,
            scale: frame.width as f64 / plan.region[2],
            changed_rect: None,
            region: private.then_some(plan.region),
            windows: plan.windows,
            captured: Some(captured),
        };
        self.send(ev::FRAME_META, &meta)?;
        self.emit(HostEvent::Note(json!({
            "type": "client.frame",
            "seq": seq,
            "display": display,
            "region": plan.region,
            "frame": size,
            "private": private,
        })));
        self.frames.push_back((
            seq,
            Mapping {
                region: plan.region,
                frame: size,
            },
        ));
        while self.frames.len() > KEEP_FRAMES {
            self.frames.pop_front();
        }
        if let Some(target) = self.binding() {
            self.send_table(target, seq, plan.region, size)?;
        }
        Ok(true)
    }

    /// Close the capture streams while there is nothing to capture (on
    /// Windows, this also takes down the yellow capture border). The next
    /// [`Client::capture_once`] opens them again.
    pub fn release_capture(&mut self) {
        self.b.capture.release();
        self.last_grab = None;
    }

    /// When the capture streams were last used, if they may be open
    /// (any grab since the last [`Client::release_capture`]).
    pub fn last_grab(&self) -> Option<Instant> {
        self.last_grab
    }

    fn send_table(&mut self, target: TargetBinding, seq: u32, region: [f64; 4], size: [u32; 2]) -> Result<(), String> {
        let tree = self.b.ax.tree(target, region, size)?;
        let (elements, truncated) = privacy::element_table(&tree, target, size);
        if self.last_table.as_ref() == Some(&(elements.clone(), size))
            && let Some((table, _)) = self.tables.back()
        {
            let table = table.clone();
            return self.send(
                ev::AX_ELEMENTS,
                &AxElements {
                    table,
                    frame_seq: seq,
                    frame: size,
                    elements: None,
                    truncated: None,
                    unchanged: Some(true),
                },
            );
        }
        self.table_serial += 1;
        let table = format!("t{}", self.table_serial);
        self.tables.push_back((table.clone(), elements.clone()));
        while self.tables.len() > KEEP_TABLES {
            self.tables.pop_front();
        }
        self.last_table = Some((elements.clone(), size));
        self.send(
            ev::AX_ELEMENTS,
            &AxElements {
                table,
                frame_seq: seq,
                frame: size,
                elements: Some(elements),
                truncated: truncated.then_some(true),
                unchanged: None,
            },
        )
    }

    /// Receive and handle at most one message, and carry on after a `wait`
    /// that is over. Returns early when a `wait` ends before `timeout`.
    pub fn pump(&mut self, timeout: Duration) -> Result<Option<BrainEvent>, String> {
        self.expire_confirms()?;
        let left = |t: Instant| t.saturating_duration_since(Instant::now());
        let mut timeout = self.wake.map_or(timeout, |t| timeout.min(left(t)));
        if let Some((_, due)) = self.host_mark {
            timeout = timeout.min(left(due));
        }
        if let Some(due) = self.confirms.iter().map(|(_, due)| *due).min() {
            timeout = timeout.min(left(due));
        }
        let text = match self.t.recv(timeout)? {
            // Only when nothing has arrived: a stop already sent comes first.
            None => return self.run_queue().map(|_| None),
            Some(Incoming::Binary(bytes)) => {
                // Agent voice goes to the host to play; nothing else comes as media.
                if let Ok((media::MediaKind::VoiceOut, _, _, pcm)) = media::decode(&bytes) {
                    let pcm = pcm.to_vec();
                    self.emit(HostEvent::Voice(pcm));
                }
                return Ok(None);
            }
            Some(Incoming::Closed) => return Err(closed(self.t.close_reason())),
            Some(Incoming::Text(t)) => t,
        };
        let event = BrainEvent::parse(&text)?;
        // The host sees the event before the session acts on it, so the
        // commands of a batch show before their results.
        self.emit(HostEvent::Brain(text));
        self.handle(&event)?;
        Ok(Some(event))
    }

    fn handle(&mut self, event: &BrainEvent) -> Result<(), String> {
        match event {
            BrainEvent::SessionCreated(c) => self.session = Some(c.session.clone()),
            BrainEvent::Label(l) => {
                if matches!(l.label.as_str(), "Paused" | "Listening") {
                    // The task ended. As on macOS, what is left never runs and
                    // nothing stays held; the brain forgets its holds here too.
                    self.queue.clear();
                    self.wake = None;
                    self.host_mark = None;
                    self.release_input();
                }
                self.labels.push(l.label.clone());
            }
            BrainEvent::Say(s) => self.said.push(s.text.clone()),
            BrainEvent::Error(e) => self.log.push(format!("brain error {}: {}", e.code, e.message)),
            BrainEvent::Commands(c) => {
                self.queue.extend(c.cmds.iter().cloned());
                self.run_queue()?;
            }
            BrainEvent::ConfirmRequest(r) => {
                if self.cfg.confirm == ConfirmPolicy::Ask && self.host.is_some() && !self.stopped {
                    // The host shows it; no answer by the deadline is a no.
                    let asked = if r.countdown_s.is_finite() && r.countdown_s > 0.0 {
                        r.countdown_s
                    } else {
                        MAX_CONFIRM_WAIT_S
                    };
                    let cap = self.cfg.confirm_wait_s.clamp(1.0, MAX_CONFIRM_WAIT_S);
                    let wait = Duration::from_secs_f64(asked.min(cap));
                    self.log.push(format!("confirm asked: {}", r.summary));
                    self.confirms.retain(|(id, _)| *id != r.confirm_id);
                    self.confirms.push((r.confirm_id.clone(), Instant::now() + wait));
                    return Ok(());
                }
                let approved = self.cfg.confirm == ConfirmPolicy::Approve && !self.stopped;
                self.log.push(format!("confirm {:?}: {}", approved, r.summary));
                self.send(
                    ev::CONFIRM_REPLY,
                    &ConfirmReply {
                        confirm_id: r.confirm_id.clone(),
                        approved,
                    },
                )?;
            }
            BrainEvent::AxQuery(q) => {
                // Only the bound target's elements; without one, nothing (no other app is read).
                let (elements, frame) = match (self.binding(), self.frames.back().map(|(_, m)| *m)) {
                    (Some(target), Some(m)) => {
                        let tree = self.b.ax.tree(target, m.region, m.frame)?;
                        (privacy::element_table(&tree, target, m.frame).0, Some(m.frame))
                    }
                    _ => (Vec::new(), None),
                };
                let app = match &self.cfg.scope {
                    CaptureScope::Private { name, .. } => Some(name.clone()),
                    CaptureScope::FullScreen { .. } => None,
                };
                self.send(
                    ev::AX_RESULT,
                    &AxResult {
                        query_id: q.query_id.clone(),
                        app,
                        elements,
                        frame,
                    },
                )?;
            }
            BrainEvent::TaskUpdated(_) | BrainEvent::Other(_) => {}
        }
        Ok(())
    }

    /// Run queued commands up to a `wait` that is not over, and send their
    /// results. It never sleeps: frames, queries and stop go on meanwhile.
    fn run_queue(&mut self) -> Result<(), String> {
        while let Some(c) = self.queue.front().cloned() {
            // The user moves first: a takeover or Esc twice since the last
            // command NACKs the rest, which then never run.
            if self.poll_user()? != Decision::Ignore {
                break;
            }
            // A draw or point line the host overlay is showing: the rest
            // waits for its answer, or fails it once that is overdue.
            if let Some((id, due)) = &self.host_mark
                && *id == c.cmd_id
            {
                if Instant::now() < *due {
                    break;
                }
                self.host_mark = None;
                let result = CommandResult {
                    cmd_id: c.cmd_id.clone(),
                    ok: false,
                    at: self.now(),
                    error: Some("overlay_timeout: the drawing did not show in time".into()),
                    observed: None,
                };
                self.finish(&c, result);
                continue;
            }
            if let Ok(Line::Wait { ms }) = lines::parse(&c.line)
                && !self.stopped
            {
                let now = Instant::now();
                if now < *self.wake.get_or_insert(now + Duration::from_millis(ms)) {
                    break;
                }
                self.wake = None;
            }
            if self.cfg.host_marks && self.host.is_some() && !self.stopped && is_mark_line(&c.line) {
                match self.mark_for_host(&c) {
                    Ok(note) => {
                        self.host_mark = Some((c.cmd_id.clone(), Instant::now() + HOST_MARK_WAIT));
                        self.emit(HostEvent::Note(note));
                        break;
                    }
                    Err(error) => {
                        let result = CommandResult {
                            cmd_id: c.cmd_id.clone(),
                            ok: false,
                            at: self.now(),
                            error: Some(error),
                            observed: None,
                        };
                        self.finish(&c, result);
                        continue;
                    }
                }
            }
            self.emit_acting(&c);
            let result = self.execute(&c);
            self.finish(&c, result);
        }
        self.send_results()
    }

    /// The front command is done: tell the host, queue its result.
    fn finish(&mut self, c: &WireCommand, result: CommandResult) {
        self.emit(HostEvent::Note(json!({
            "type": "client.executed",
            "cmd_id": result.cmd_id,
            "line": c.line,
            "ok": result.ok,
            "error": result.error,
            "observed": result.observed,
        })));
        self.finished.push(result);
        if self.queue.front().is_some_and(|f| f.cmd_id == c.cmd_id) {
            self.queue.pop_front();
        }
    }

    /// Where a command acts, in global screen pixels, for the companion to
    /// fly there first (the real pointer never moves for it). Coordinate
    /// lines map through their frame; element lines use the element's centre.
    fn emit_acting(&mut self, c: &WireCommand) {
        if self.host.is_none() {
            return;
        }
        let Ok(line) = lines::parse(&c.line) else {
            return;
        };
        let point = if let Some((x, y)) = line.point() {
            c.frame_seq
                .or(c.seq)
                .and_then(|seq| self.frames.iter().find(|(s, _)| *s == seq).map(|(_, m)| *m))
                .and_then(|m| m.to_global(x, y).ok())
        } else if line.is_element() {
            self.element_global(c)
        } else {
            None
        };
        self.emit(HostEvent::Note(json!({
            "type": "client.acting",
            "cmd_id": c.cmd_id,
            "line": c.line,
            "point": point.map(|(x, y)| [x, y]),
        })));
    }

    /// The centre of an element line's element in global pixels, from the
    /// table it names and the latest frame.
    fn element_global(&self, c: &WireCommand) -> Option<(f64, f64)> {
        let r = c.element.as_ref()?;
        let (_, table) = self.tables.iter().find(|(t, _)| *t == r.table)?;
        let el = table.iter().find(|e| e.n == Some(r.n))?;
        let (_, m) = self.frames.back()?;
        m.to_global(el.x + el.w / 2, el.y + el.h / 2).ok()
    }

    /// A draw or point line for the host overlay: the line with the frame
    /// it was written for (its mapping to global pixels) and, for `#N`, the
    /// element's frame-pixel rectangle. Err when it cannot be placed.
    fn mark_for_host(&self, c: &WireCommand) -> Result<Value, String> {
        let verb = c
            .line
            .split_whitespace()
            .next()
            .unwrap_or_default()
            .to_ascii_lowercase();
        // clear and erase @id need no frame; everything else is in frame pixels.
        let seq = c.frame_seq.or(c.seq).or_else(|| self.frames.back().map(|(s, _)| *s));
        let mapping = seq.and_then(|seq| self.frames.iter().find(|(s, _)| *s == seq).map(|(_, m)| *m));
        let element = match &c.element {
            Some(r) => {
                let (_, table) = self.tables.iter().find(|(t, _)| *t == r.table).ok_or("stale_target")?;
                let el = table.iter().find(|e| e.n == Some(r.n)).ok_or("stale_target")?;
                Some(json!({"n": r.n, "role": el.role, "x": el.x, "y": el.y, "w": el.w, "h": el.h}))
            }
            None => None,
        };
        let frameless = verb == "clear" || verb == "erase" || verb == "eraser" || verb == "answer";
        if mapping.is_none() && !frameless {
            return Err("no_frame_mapping".into());
        }
        Ok(json!({
            "type": "client.mark",
            "cmd_id": c.cmd_id,
            "line": c.line,
            "verb": verb,
            "frame_seq": seq,
            "region": mapping.map(|m| m.region),
            "frame": mapping.map(|m| m.frame),
            "element": element,
            "mode": self.cfg.mode,
        }))
    }

    /// The host showed (or refused) the draw or point line it was handed:
    /// acknowledge it and run the rest of the batch. `observed.via` is
    /// `overlay` when shown; a refusal is an ordinary error (draw_paused,
    /// draw_secure_field, draw_limit). Unknown or stale ids are ignored.
    pub fn host_done(
        &mut self,
        cmd_id: &str,
        ok: bool,
        error: Option<String>,
        observed: Option<Value>,
    ) -> Result<(), String> {
        if !self.host_mark.as_ref().is_some_and(|(id, _)| id == cmd_id) {
            return Ok(());
        }
        self.host_mark = None;
        let Some(c) = self.queue.front().cloned().filter(|c| c.cmd_id == cmd_id) else {
            return Ok(());
        };
        let result = CommandResult {
            cmd_id: c.cmd_id.clone(),
            ok,
            at: self.now(),
            error: if ok {
                None
            } else {
                Some(error.unwrap_or_else(|| "draw_refused".into()))
            },
            observed: if ok {
                Some(observed.unwrap_or_else(|| json!({ "via": "overlay" })))
            } else {
                None
            },
        };
        self.finish(&c, result);
        self.run_queue()
    }

    fn send_results(&mut self) -> Result<(), String> {
        if self.finished.is_empty() {
            return Ok(());
        }
        let results = std::mem::take(&mut self.finished);
        self.results.extend(results.iter().cloned());
        self.send(ev::COMMAND_RESULTS, &CommandResults { results })
    }

    fn execute(&mut self, c: &WireCommand) -> CommandResult {
        let outcome = self.run(c);
        let at = self.now();
        match outcome {
            Ok(observed) => CommandResult {
                cmd_id: c.cmd_id.clone(),
                ok: true,
                at,
                error: None,
                observed: Some(observed),
            },
            Err(error) => CommandResult {
                cmd_id: c.cmd_id.clone(),
                ok: false,
                at,
                error: Some(error),
                observed: None,
            },
        }
    }

    fn run(&mut self, c: &WireCommand) -> Result<Value, String> {
        if self.stopped {
            return Err("bad_command: stopped by the user".into());
        }
        let line = lines::parse(&c.line).map_err(|e| format!("bad_command: {e}"))?;
        if !line.posts_input() {
            return Ok(json!({ "via": "noop" }));
        }
        let target = self.binding();
        safety::check_mode(self.cfg.mode, c.mode, self.cfg.drive_consent, target.is_some())?;
        if line.is_element() {
            return self.run_element(c, &line);
        }
        if matches!(&line, Line::Release { key } if key == "all") {
            if self.cfg.mode == Mode::DryRun {
                return Ok(json!({ "via": "dry-run", "planned": ["release all"] }));
            }
            // The brain's own `release all` ends a drag where the pointer is.
            let released = self.release(false);
            return Ok(json!({ "via": "hid-events", "released": released }));
        }
        if let Line::Open { target } = &line {
            return self.open(target);
        }
        let seq = c.frame_seq.or(c.seq).ok_or("no_frame_mapping")?;
        let mapping = self
            .frames
            .iter()
            .find(|(s, _)| *s == seq)
            .map(|(_, m)| *m)
            .ok_or("no_frame_mapping")?;
        let events = plan::plan(&line, &mapping)?;
        if self.cfg.mode == Mode::DryRun {
            let planned: Vec<String> = events.iter().map(ToString::to_string).collect();
            return Ok(json!({ "via": "dry-run", "planned": planned }));
        }
        match self.b.input.post(&events, self.cfg.mode, target) {
            Ok(via) => Ok(json!({ "via": via })),
            Err(e) => {
                // Part of the events may have gone out: let go of anything
                // the agent still holds before reporting the failure.
                let released = self.release_input();
                if !released.is_empty() {
                    self.log.push(format!("released after a failed post: {released:?}"));
                }
                if self.cfg.platform.as_deref() == Some("windows")
                    && self.cfg.mode == Mode::Background
                    && e == "off_target_window"
                    && let Some(hint) = refusal_hint(&events)
                {
                    self.refusals.push(InputRefusal {
                        cmd_id: c.cmd_id.clone(),
                        hint,
                    });
                }
                Err(e)
            }
        }
    }

    /// Let go of every key and button the agent holds (drive mode), as a stop
    /// does: a held mouse button goes back to where it went down first.
    /// Returns the names released; a failure is logged, never fatal.
    pub fn release_input(&mut self) -> Vec<String> {
        self.release(true)
    }

    fn release(&mut self, back: bool) -> Vec<String> {
        if self.cfg.mode.posts_nothing() {
            return Vec::new();
        }
        let res = if back {
            self.b.input.let_go()
        } else {
            self.b.input.release_all()
        };
        match res {
            Ok(names) => names,
            Err(e) => {
                self.log.push(format!("release failed: {e}"));
                Vec::new()
            }
        }
    }

    /// The OS user-input monitor, polled between brain messages and before
    /// every command.
    pub fn set_user_monitor(&mut self, monitor: UserMonitor) {
        self.monitor = Some(monitor);
    }

    /// Feed everything the user did since the last poll to the session.
    /// Returns the strongest decision (KillAll over Interrupt over Ignore).
    pub fn poll_user(&mut self) -> Result<Decision, String> {
        let events = match self.monitor.as_mut() {
            Some(m) => m(),
            None => return Ok(Decision::Ignore),
        };
        let mut strongest = Decision::Ignore;
        for e in events {
            match self.on_user_event(e)? {
                Decision::KillAll => strongest = Decision::KillAll,
                Decision::Interrupt if strongest == Decision::Ignore => strongest = Decision::Interrupt,
                _ => {}
            }
        }
        Ok(strongest)
    }

    /// `open "name"`: no input events. A session with a target app opens only
    /// that app (`Notepad` is `notepad.exe`), never a folder or a link. Dry-run
    /// resolves and reports what it would open; a backend that cannot open
    /// says so instead of acknowledging it.
    fn open(&mut self, name: &str) -> Result<Value, String> {
        let app = |s: &str| s.trim().to_lowercase().trim_end_matches(".exe").to_string();
        let private = match &self.cfg.scope {
            CaptureScope::Private { name: target, .. } => Some(app(target)),
            CaptureScope::FullScreen { .. } => None,
        };
        if let Some(target) = &private
            && app(name) != *target
        {
            return Err("off_target_app".into());
        }
        let resolved = match crate::open::link_url(name).map_err(str::to_string)? {
            Some(url) => Some(crate::open::OpenTarget::Link(url)),
            None => self.b.input.resolve_open(name)?,
        };
        if let (Some(target), Some(r)) = (&private, &resolved)
            && crate::open::app_stem(r).as_deref() != Some(target.as_str())
        {
            return Err("off_target_app".into());
        }
        if self.cfg.mode == Mode::DryRun {
            return Ok(match resolved {
                Some(r) => json!({ "via": "dry-run", "planned": ["open"], "open": r.kind() }),
                None => json!({ "via": "dry-run", "planned": ["open"] }),
            });
        }
        if !self.b.input.opens() {
            return Err("bad_command: this client cannot open apps or folders yet".into());
        }
        let target = resolved.ok_or(crate::open::NOT_FOUND)?;
        let via = self.b.input.open(&target, self.cfg.mode == Mode::Drive)?;
        Ok(json!({ "via": via, "open": target.kind() }))
    }

    fn run_element(&mut self, c: &WireCommand, line: &Line) -> Result<Value, String> {
        let target = self.binding().ok_or("no_target_app")?;
        let r = c.element.as_ref().ok_or("bad_command: element line without a table")?;
        let n = match line {
            Line::PressElement { n } | Line::TypeElement { n, .. } | Line::FocusElement { n } => *n,
            _ => unreachable!(),
        };
        if n != r.n {
            return Err("bad_command: element id differs from the table reference".into());
        }
        let (_, table) = self.tables.iter().find(|(t, _)| *t == r.table).ok_or("stale_target")?;
        let el = table.iter().find(|e| e.n == Some(n)).cloned().ok_or("stale_target")?;
        // Re-read: the element must still be there with the same role, name and frame.
        let m = self.frames.back().map(|(_, m)| *m).ok_or("no_frame_mapping")?;
        let tree = self.b.ax.tree(target, m.region, m.frame)?;
        let (now, _) = privacy::element_table(&tree, target, m.frame);
        let same = |e: &AxElement| {
            e.role == el.role
                && (
                    e.title.as_ref(),
                    e.label.as_ref(),
                    e.placeholder.as_ref(),
                    e.id.as_ref(),
                ) == (
                    el.title.as_ref(),
                    el.label.as_ref(),
                    el.placeholder.as_ref(),
                    el.id.as_ref(),
                )
                && (e.x - el.x).abs() <= 1
                && (e.y - el.y).abs() <= 1
                && (e.w - el.w).abs() <= 1
                && (e.h - el.h).abs() <= 1
        };
        let current = now.into_iter().find(same).ok_or("stale_target")?;
        let action = match line {
            Line::PressElement { .. } => AxAction::Press,
            Line::FocusElement { .. } => AxAction::Focus,
            Line::TypeElement { text, .. } => AxAction::Insert(text.clone()),
            _ => unreachable!(),
        };
        if current.enabled == Some(false) && action != AxAction::Focus {
            return Err("element_disabled".into());
        }
        // Background mode must not steal foreground focus (#747): a Focus
        // action (or Press on a text field, which focuses) is refused
        // recoverably so the planner can use coordinates or ask for Drive.
        // Dry-run above already planned it without posting anything.
        if self.cfg.mode == Mode::Background
            && (matches!(action, AxAction::Focus)
                || (matches!(action, AxAction::Press)
                    && matches!(current.role.as_str(), "field" | "combobox" | "document")))
        {
            return Err(
                "background_focus: focusing would steal the foreground in Background mode; use coordinates or Drive mode"
                    .into(),
            );
        }
        let read_back = json!({ "role": current.role, "title": current.title, "label": current.label });
        if self.cfg.mode == Mode::DryRun {
            let verb = match action {
                AxAction::Press => "press",
                AxAction::Focus => "focus",
                AxAction::Insert(_) => "insert",
            };
            return Ok(json!({ "via": "dry-run", "planned": [format!("ax {verb} #{n}")], "element": read_back }));
        }
        let via = self.b.ax.act(target, &current, &action)?;
        Ok(json!({ "via": via, "element": read_back }))
    }

    /// Feed one user input event from the OS monitor. Esc twice stops the
    /// session for good; other user input NACKs what is in flight.
    ///
    /// Takeover follows the macOS client: it applies while commands are in
    /// flight or the agent holds a key or button, and not in background or
    /// guide mode (the user keeps working elsewhere there). Esc twice applies
    /// in every mode. Both let go of whatever the agent holds.
    pub fn on_user_event(&mut self, e: UserEvent) -> Result<Decision, String> {
        let interrupts = !matches!(self.cfg.mode, Mode::Background | Mode::Guide);
        let busy = interrupts && (!self.queue.is_empty() || !self.b.input.held().is_empty());
        let d = self.arbiter.observe(e, busy);
        let scope = match d {
            Decision::Ignore => return Ok(d),
            Decision::Interrupt => NackScope::UserInput,
            Decision::KillAll => {
                self.stopped = true;
                NackScope::Escape
            }
        };
        self.halt(scope)?;
        Ok(d)
    }

    /// The Stop button: everything stops as with Esc twice, for good.
    pub fn user_stop(&mut self) -> Result<(), String> {
        if self.stopped {
            return Ok(());
        }
        self.stopped = true;
        self.halt(NackScope::Escape)
    }

    /// Let go of held input, drop the rest of the batch and tell the brain.
    fn halt(&mut self, scope: NackScope) -> Result<(), String> {
        let released = self.release_input();
        self.wake = None;
        self.host_mark = None;
        if self.stopped {
            // Esc twice: whatever the host is still asking is a no.
            for (id, _) in std::mem::take(&mut self.confirms) {
                self.answer_confirm(&id, false, "Esc pressed twice")?;
            }
        }
        let cmd_ids: Vec<String> = self.queue.drain(..).map(|c| c.cmd_id).collect();
        let at = self.now();
        self.finished.extend(cmd_ids.iter().map(|id| CommandResult {
            cmd_id: id.clone(),
            ok: false,
            at,
            error: Some("bad_command: interrupted by the user".into()),
            observed: None,
        }));
        let nack = InputNack {
            scope,
            cmd_ids,
            released,
        };
        self.send(ev::INPUT_NACK, &nack)?;
        self.emit(HostEvent::Note(json!({
            "type": "client.nack",
            "scope": nack.scope,
            "cmd_ids": nack.cmd_ids,
            "released": nack.released,
        })));
        self.send_results()
    }

    /// Connect a GUI host: it receives every brain event, agent voice and
    /// what the client does ([`HostEvent`]).
    pub fn set_host(&mut self, sink: HostSink) {
        self.host = Some(sink);
    }

    fn emit(&mut self, event: HostEvent) {
        if let Some(host) = self.host.as_mut() {
            host(event);
        }
    }

    /// Confirmations the host was asked and has not answered yet.
    pub fn open_confirms(&self) -> Vec<String> {
        self.confirms.iter().map(|(id, _)| id.clone()).collect()
    }

    /// The user's answer to a confirmation the host showed. Only an open
    /// request is answered, once; after Esc twice the answer is always no.
    pub fn confirm_reply(&mut self, confirm_id: &str, approved: bool) -> Result<(), String> {
        let Some(at) = self.confirms.iter().position(|(id, _)| id == confirm_id) else {
            return Err(format!("no open confirmation {confirm_id}"));
        };
        let (id, due) = self.confirms.remove(at);
        // Late: the deadline already said no (expire_confirms runs first).
        let approved = approved && !self.stopped && Instant::now() < due;
        self.answer_confirm(&id, approved, "the user")
    }

    fn answer_confirm(&mut self, confirm_id: &str, approved: bool, by: &str) -> Result<(), String> {
        self.log.push(format!("confirm {approved:?} by {by}"));
        self.send(
            ev::CONFIRM_REPLY,
            &ConfirmReply {
                confirm_id: confirm_id.to_string(),
                approved,
            },
        )?;
        self.emit(HostEvent::Note(json!({
            "type": "client.confirm",
            "confirm_id": confirm_id,
            "approved": approved,
            "by": by,
        })));
        Ok(())
    }

    /// Unanswered confirmations past their deadline are a no.
    fn expire_confirms(&mut self) -> Result<(), String> {
        let now = Instant::now();
        let (late, open): (Vec<_>, Vec<_>) = std::mem::take(&mut self.confirms)
            .into_iter()
            .partition(|(_, due)| *due <= now);
        self.confirms = open;
        for (id, _) in late {
            self.answer_confirm(&id, false, "timeout")?;
        }
        Ok(())
    }

    /// A request typed or spoken by the user (`input.text.append`).
    /// `spoken`: on-device speech of a recording; `replay`: a History
    /// replay; `routine_only`: run a saved routine by name or nothing.
    pub fn send_input(&mut self, text: &str, spoken: bool, replay: bool, routine_only: bool) -> Result<(), String> {
        if text.trim().is_empty() {
            return Err("empty request".into());
        }
        let mut data = json!({ "text": text });
        for (key, on) in [("spoken", spoken), ("replay", replay), ("routine_only", routine_only)] {
            if on {
                data[key] = json!(true);
            }
        }
        self.send(ev::INPUT_TEXT_APPEND, &data)
    }

    /// A client event the host owns (`HOST_EVENTS`: task actions, Live,
    /// the end of a push-to-talk recording, memory, routines, inserting an
    /// answer, drawing feedback), sent as given. The brain checks the payload
    /// against the schema; frames, results, confirmations and state are the
    /// session's own and refused here.
    pub fn send_host_event(&mut self, kind: &str, data: &Value) -> Result<(), String> {
        if !HOST_EVENTS.contains(&kind) {
            return Err(format!("{kind} is not a host event"));
        }
        if !data.is_object() {
            return Err(format!("{kind} needs an object"));
        }
        self.send(kind, data)
    }

    /// Microphone audio for push to talk or Live: PCM16 24 kHz mono, little
    /// endian, as media kind 2.
    pub fn send_audio(&mut self, pcm: &[u8]) -> Result<(), String> {
        if pcm.is_empty() || pcm.len() % 2 != 0 {
            return Err("audio must be whole PCM16 samples".into());
        }
        self.audio_seq = self.audio_seq.wrapping_add(1);
        let frame = media::encode(media::MediaKind::AudioIn, self.now(), self.audio_seq, pcm);
        self.t.send_binary(frame)
    }

    /// The session log (capture refusals, brain errors, confirmations) as
    /// `client.log` notes for the host, emptied as it goes.
    pub fn flush_log(&mut self) {
        if self.host.is_none() || self.log.is_empty() {
            return;
        }
        for line in std::mem::take(&mut self.log) {
            self.emit(HostEvent::Note(json!({ "type": "client.log", "line": line })));
        }
    }

    /// Commands still queued or running (a batch in flight).
    pub fn busy(&self) -> bool {
        !self.queue.is_empty()
    }

    /// [`Client::send_state`] with the keys and buttons the agent holds now.
    pub fn publish_state(&mut self, pointer: Point, frontmost: Option<TargetBinding>) -> Result<(), String> {
        let held = self.b.input.held();
        self.send_state(held, pointer, frontmost)
    }

    /// `client.state` with the pointer and held keys. `frontmost` is the
    /// frontmost app instance; only the target's name is ever sent.
    pub fn send_state(
        &mut self,
        held: Vec<String>,
        pointer: Point,
        frontmost: Option<TargetBinding>,
    ) -> Result<(), String> {
        let state = ClientState {
            held,
            frontmost_app: privacy::frontmost_for_wire(frontmost, &self.cfg.scope),
            pointer,
            drive_consent: (self.cfg.mode == Mode::Drive).then_some(self.cfg.drive_consent),
        };
        self.send(ev::CLIENT_STATE, &state)
    }

    /// The CLI prints these once at exit, after releasing input.
    pub fn refusal_hints(&self) -> impl Iterator<Item = String> + '_ {
        self.refusals.iter().map(|r| format!("{}: {}", r.cmd_id, r.hint))
    }
}

/// Exit, an error or a panic: never leave a key or button down.
impl<T: Transport> Drop for Client<T> {
    fn drop(&mut self) {
        let _ = self.release_input();
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_refusal_hint_needs_one_unambiguous_input_family() {
        use crate::lines::parse;
        use crate::plan::plan;
        let m = Mapping {
            region: [0.0, 0.0, 10.0, 10.0],
            frame: [10, 10],
        };
        let planned = |l: &str| plan(&parse(l).unwrap(), &m).unwrap();
        assert_eq!(refusal_hint(&planned("click 1 1")), Some(POINTER_REFUSAL_HINT));
        assert_eq!(refusal_hint(&planned(r#"type "x""#)), Some(KEYBOARD_REFUSAL_HINT));
        assert_eq!(refusal_hint(&planned("press a")), Some(KEYBOARD_REFUSAL_HINT));
        assert_eq!(refusal_hint(&planned("wait 10")), None, "sleeps only");
        assert_eq!(refusal_hint(&[]), None, "nothing to post");
        let mixed = [planned("click 1 1"), planned("press a")].concat();
        assert_eq!(refusal_hint(&mixed), None, "both families: no guess");
    }
}
