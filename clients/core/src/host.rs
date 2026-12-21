//! A long-lived session for a GUI host (the WinUI app through the FFI):
//! many requests on one connection, the host's answers to confirmations and
//! drawings, microphone audio, and frames only while there is work.
//!
//! The session thread runs [`run`]; the host talks to it through a channel
//! of [`HostCommand`]s and hears from it through the client's
//! [`HostSink`](crate::session::HostSink). Every safety rule stays in the
//! [`Client`]: the mode gate, the frame guard, Esc twice and takeover, and
//! confirmations that are a no unless the user says yes in time.
//!
//! Frames: none until the first request (so nothing is shared before the
//! host's consent step, which runs on `session.created`), one right before
//! each request, then one a second while a task runs or Live is on. Once the
//! work ends and nothing has been captured for [`RELEASE_AFTER`], the capture
//! streams close (on Windows, the yellow border around the screen goes away);
//! the next frame opens them again.

use std::sync::mpsc::{Receiver, TryRecvError};
use std::time::{Duration, Instant};

use serde_json::Value;

use crate::privacy::TargetBinding;
use crate::protocol::{BrainEvent, Point, ev};
use crate::session::Client;
use crate::transport::Transport;

/// What the host asks of the session.
#[derive(Debug, Clone, PartialEq)]
pub enum HostCommand {
    /// A typed or spoken request (`input.text.append`).
    Text {
        text: String,
        spoken: bool,
        replay: bool,
        routine_only: bool,
    },
    /// One of `protocol::HOST_EVENTS`, sent as given.
    Event { kind: String, data: Value },
    /// Microphone PCM16 24 kHz mono.
    Audio(Vec<u8>),
    /// The user's answer to a confirmation.
    Confirm { confirm_id: String, approved: bool },
    /// The overlay showed (or refused) a draw or point line.
    MarkDone {
        cmd_id: String,
        ok: bool,
        error: Option<String>,
        observed: Option<Value>,
    },
    /// Send a frame now.
    Capture,
    /// The Stop button: everything stops as with Esc twice.
    Stop,
    /// End the session.
    Close,
}

/// How [`run`] ended without an error.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Exit {
    /// The host closed it (or dropped its sender).
    Closed,
    /// Esc twice: the session stops for good; the host starts a new one.
    Stopped,
}

/// The pointer (global pixels) and the frontmost app instance, for
/// `client.state`. None when the OS cannot say.
pub type StateProbe = Box<dyn FnMut() -> Option<(Point, Option<TargetBinding>)>>;

pub const FRAME_EVERY: Duration = Duration::from_secs(1);
pub const STATE_EVERY: Duration = Duration::from_millis(1000);
/// How long the session waits, with no task, no Live and nothing queued,
/// after its last work or frame before it releases the capture streams.
/// Short, so the OS's capture indicator goes away soon after a task ends or
/// fails; long enough that a follow-up request right away reuses the streams.
pub const RELEASE_AFTER: Duration = Duration::from_secs(3);
/// How long one turn of the loop waits for the brain.
const TICK: Duration = Duration::from_millis(25);
/// Brain errors that refuse a request before any task exists.
const REFUSED_REQUEST: [&str; 2] = ["missing_key", "dry_run_only"];

/// Serve the host until it closes the session, the user presses Esc twice,
/// or the connection fails (the error).
pub fn run<T: Transport>(c: &mut Client<T>, rx: &Receiver<HostCommand>, state: StateProbe) -> Result<Exit, String> {
    run_with(c, rx, state, RELEASE_AFTER)
}

/// [`run`] with the idle time before the capture streams are released.
fn run_with<T: Transport>(
    c: &mut Client<T>,
    rx: &Receiver<HostCommand>,
    mut state: StateProbe,
    release_after: Duration,
) -> Result<Exit, String> {
    let mut work = Work::default();
    let mut last_frame: Option<Instant> = None;
    let mut last_state: Option<Instant> = None;
    // The last loop turn with work (a task, Live or queued commands).
    let mut last_work: Option<Instant> = None;
    loop {
        loop {
            let cmd = match rx.try_recv() {
                Ok(cmd) => cmd,
                Err(TryRecvError::Empty) => break,
                Err(TryRecvError::Disconnected) => return Ok(Exit::Closed),
            };
            if cmd == HostCommand::Close {
                return Ok(Exit::Closed);
            }
            if work.before(&cmd) && !c.stopped() {
                // The brain plans on a frame from right before the request.
                c.capture_once()?;
                last_frame = Some(Instant::now());
            }
            apply(c, cmd)?;
        }
        c.poll_user()?;
        if c.stopped() {
            return Ok(Exit::Stopped);
        }
        let event = c.pump(TICK)?;
        c.flush_log();
        if c.stopped() {
            return Ok(Exit::Stopped);
        }
        if let Some(event) = &event {
            work.after(event);
        }
        if work.active() || c.busy() {
            let now = Instant::now();
            last_work = Some(now);
            if last_frame.is_none_or(|t| now.duration_since(t) >= FRAME_EVERY) {
                c.capture_once()?;
                last_frame = Some(Instant::now());
            }
            if last_state.is_none_or(|t| now.duration_since(t) >= STATE_EVERY) {
                if let Some((pointer, frontmost)) = state() {
                    c.publish_state(pointer, frontmost)?;
                }
                last_state = Some(now);
            }
        } else if let Some(grabbed) = c.last_grab() {
            // Idle: once neither work nor any capture (however it came) happened
            // for a while, stop capturing, so the OS stops showing that it is.
            let quiet = last_work.map_or(grabbed, |w| w.max(grabbed));
            if quiet.elapsed() >= release_after {
                c.release_capture();
            }
        }
    }
}

fn apply<T: Transport>(c: &mut Client<T>, cmd: HostCommand) -> Result<(), String> {
    match cmd {
        HostCommand::Text {
            text,
            spoken,
            replay,
            routine_only,
        } => c.send_input(&text, spoken, replay, routine_only),
        HostCommand::Event { kind, data } => c.send_host_event(&kind, &data),
        HostCommand::Audio(pcm) => c.send_audio(&pcm),
        // An answer that comes too late is the user's problem, not the session's.
        HostCommand::Confirm { confirm_id, approved } => {
            if let Err(e) = c.confirm_reply(&confirm_id, approved) {
                c.log.push(e);
            }
            Ok(())
        }
        HostCommand::MarkDone {
            cmd_id,
            ok,
            error,
            observed,
        } => c.host_done(&cmd_id, ok, error, observed),
        HostCommand::Capture => c.capture_once().map(|_| ()),
        HostCommand::Stop => c.user_stop(),
        HostCommand::Close => Ok(()),
    }
}

/// Whether there is work that needs frames: a task the user started that
/// has not ended, or Live.
#[derive(Debug, Default)]
struct Work {
    task: bool,
    live: bool,
}

impl Work {
    fn active(&self) -> bool {
        self.task || self.live
    }

    /// Note a host command; true when a fresh frame should go out first.
    fn before(&mut self, cmd: &HostCommand) -> bool {
        let starts = match cmd {
            HostCommand::Text { .. } => true,
            HostCommand::Event { kind, .. } => match kind.as_str() {
                ev::INPUT_AUDIO_END | ev::ANSWER_INSERT | ev::TASK_ACTIVATE => true,
                ev::LIVE_START => {
                    self.live = true;
                    return true;
                }
                ev::LIVE_STOP => {
                    self.live = false;
                    false
                }
                _ => false,
            },
            _ => false,
        };
        if starts {
            self.task = true;
        }
        starts
    }

    fn after(&mut self, event: &BrainEvent) {
        match event {
            BrainEvent::TaskUpdated(t) if matches!(t.state.as_str(), "done" | "stopped") => self.task = false,
            BrainEvent::Label(l) if l.label == "Paused" => self.task = false,
            BrainEvent::Error(e) if REFUSED_REQUEST.contains(&e.code.as_str()) => self.task = false,
            _ => {}
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fakes;
    use crate::protocol::{Mode, encode};
    use crate::safety::ConfirmPolicy;
    use crate::session::{ClientConfig, HostEvent};
    use crate::transport::{Incoming, MemTransport, mem_pair};
    use serde_json::json;
    use std::cell::RefCell;
    use std::rc::Rc;
    use std::sync::mpsc::channel;

    struct Brain(MemTransport);

    impl Brain {
        fn say(&mut self, kind: &str, data: Value) {
            self.0.send_text(encode(kind, Some("s_1"), 0.0, 1, &data)).unwrap();
        }
        /// The client's next text event of `kind`, skipping others.
        fn expect(&mut self, kind: &str) -> Value {
            let deadline = Instant::now() + Duration::from_secs(5);
            while Instant::now() < deadline {
                if let Ok(Some(Incoming::Text(t))) = self.0.recv(Duration::from_millis(50)) {
                    let v: Value = serde_json::from_str(&t).unwrap();
                    if v["type"] == kind {
                        return v["data"].clone();
                    }
                }
            }
            panic!("no {kind}");
        }
    }

    fn started(cfg: ClientConfig) -> (Client<MemTransport>, Brain, Rc<RefCell<Vec<HostEvent>>>) {
        let (c, brain, seen, _) = started_with_fakes(cfg);
        (c, brain, seen)
    }

    fn started_with_fakes(
        cfg: ClientConfig,
    ) -> (
        Client<MemTransport>,
        Brain,
        Rc<RefCell<Vec<HostEvent>>>,
        fakes::FakeHandles,
    ) {
        let (t, brain) = mem_pair();
        let mut brain = Brain(brain);
        let (backends, handles) = fakes::backends(None);
        let mut c = Client::new(cfg, t, backends);
        let seen = Rc::new(RefCell::new(Vec::new()));
        let sink = seen.clone();
        c.set_host(Box::new(move |e| sink.borrow_mut().push(e)));
        brain.say("session.created", json!({"session": "s_1", "brain": "test"}));
        c.start(Duration::from_secs(5)).unwrap();
        brain.expect("session.create");
        (c, brain, seen, handles)
    }

    fn host_cfg() -> ClientConfig {
        let mut cfg = ClientConfig::new("freefall-windows/0.3");
        cfg.confirm = ConfirmPolicy::Ask;
        cfg.host_marks = true;
        cfg.host_capabilities = vec!["draw".into(), "live".into(), "bogus".into()];
        cfg.mode = Mode::DryRun;
        cfg
    }

    #[test]
    fn a_session_create_names_only_known_host_capabilities() {
        let (t, mut brain) = mem_pair();
        let mut cfg = host_cfg();
        cfg.host_capabilities.push("draw.visible".into());
        cfg.describe_capture = true;
        cfg.confirmations = Some(false);
        let mut c = Client::new(cfg, t, fakes::backends(None).0);
        let side = std::thread::spawn(move || {
            let Ok(Some(Incoming::Text(create))) = brain.recv(Duration::from_secs(5)) else {
                panic!("no session.create");
            };
            brain
                .send_text(encode(
                    "session.created",
                    Some("s"),
                    0.0,
                    1,
                    &json!({"session": "s", "brain": "b"}),
                ))
                .unwrap();
            serde_json::from_str::<Value>(&create).unwrap()["data"].clone()
        });
        c.start(Duration::from_secs(5)).unwrap();
        let create = side.join().unwrap();
        assert_eq!(
            create["capabilities"],
            json!(["ax.query", "draw", "live", "draw.visible"])
        );
        assert_eq!(create["capture"], json!("screen"));
        assert_eq!(create["confirmations"], json!(false));
    }

    #[test]
    fn nothing_is_captured_before_the_first_request_and_one_frame_precedes_it() {
        let (mut c, mut brain, seen) = started(host_cfg());
        let (tx, rx) = channel();
        tx.send(HostCommand::Text {
            text: "hello".into(),
            spoken: true,
            replay: false,
            routine_only: false,
        })
        .unwrap();
        tx.send(HostCommand::Close).unwrap();
        assert_eq!(run(&mut c, &rx, Box::new(|| None)), Ok(Exit::Closed));
        let meta = brain.expect("media.frame.meta");
        assert_eq!(meta["seq"], json!(1));
        let text = brain.expect("input.text.append");
        assert_eq!(text, json!({"text": "hello", "spoken": true}));
        let notes: Vec<Value> = seen
            .borrow()
            .iter()
            .filter_map(|e| match e {
                HostEvent::Note(n) => Some(n.clone()),
                _ => None,
            })
            .collect();
        assert_eq!(notes[0]["type"], json!("client.frame"));
        assert_eq!(notes[0]["seq"], json!(1));
    }

    #[test]
    fn capture_is_released_once_the_task_ends_and_never_while_it_runs() {
        let (mut c, brain, _, h) = started_with_fakes(host_cfg());
        let release_after = Duration::from_millis(100);
        let (tx, rx) = channel();
        tx.send(HostCommand::Text {
            text: "hello".into(),
            spoken: false,
            replay: false,
            routine_only: false,
        })
        .unwrap();
        let side = std::thread::spawn(move || {
            let mut brain = brain;
            brain.expect("input.text.append");
            // The task runs well past `release_after`, its frames a second apart.
            std::thread::sleep(Duration::from_millis(1300));
            brain.say(
                "task.updated",
                json!({"task_id": 1, "title": "hello", "state": "done", "notes": [], "origin": "user"}),
            );
            std::thread::sleep(release_after * 5);
            tx.send(HostCommand::Close).unwrap();
            brain
        });
        // The state probe runs only while there is work: what it sees then.
        let during = Rc::new(RefCell::new(Vec::new()));
        let (seen, releases) = (during.clone(), h.capture_releases.clone());
        let state: StateProbe = Box::new(move || {
            seen.borrow_mut().push(*releases.borrow());
            None
        });
        assert_eq!(run_with(&mut c, &rx, state, release_after), Ok(Exit::Closed));
        let _brain = side.join().unwrap();
        assert!(*h.grabs.borrow() >= 2, "frames while the task ran");
        assert!(during.borrow().len() >= 2, "the task ran past release_after");
        assert!(
            during.borrow().iter().all(|&n| n == 0),
            "nothing released while the task ran"
        );
        assert_eq!(*h.capture_releases.borrow(), 1);
    }

    #[test]
    fn an_idle_capture_is_released_too_and_nothing_before_any_capture() {
        let (mut c, _brain, _, h) = started_with_fakes(host_cfg());
        let release_after = Duration::from_millis(50);
        let (tx, rx) = channel();
        let side = std::thread::spawn(move || {
            std::thread::sleep(release_after * 4);
            tx.send(HostCommand::Capture).unwrap();
            std::thread::sleep(release_after * 4);
            tx.send(HostCommand::Close).unwrap();
        });
        assert_eq!(
            run_with(&mut c, &rx, Box::new(|| None), release_after),
            Ok(Exit::Closed)
        );
        side.join().unwrap();
        assert_eq!(*h.grabs.borrow(), 1);
        assert_eq!(*h.capture_releases.borrow(), 1);
        assert!(c.last_grab().is_none());
    }

    #[test]
    fn a_confirmation_waits_for_the_user_and_late_or_unknown_answers_are_no() {
        let mut cfg = host_cfg();
        cfg.confirm_wait_s = 1.0;
        let (mut c, mut brain, seen) = started(cfg);
        brain.say(
            "confirm.request",
            json!({"confirm_id": "k1", "summary": "send it", "countdown_s": 5.0}),
        );
        c.pump(Duration::from_secs(1)).unwrap();
        assert_eq!(c.open_confirms(), vec!["k1".to_string()]);
        assert!(
            seen.borrow()
                .iter()
                .any(|e| matches!(e, HostEvent::Brain(t) if t.contains("confirm.request")))
        );
        assert!(c.confirm_reply("nope", true).is_err());
        c.confirm_reply("k1", true).unwrap();
        assert_eq!(
            brain.expect("confirm.reply"),
            json!({"confirm_id": "k1", "approved": true})
        );
        assert!(c.confirm_reply("k1", true).is_err(), "answered once");
        // No answer within the 1 s cap: the session says no by itself.
        brain.say(
            "confirm.request",
            json!({"confirm_id": "k2", "summary": "pay", "countdown_s": 30.0}),
        );
        let start = Instant::now();
        c.pump(Duration::from_millis(500)).unwrap();
        assert_eq!(c.open_confirms(), vec!["k2".to_string()]);
        while !c.open_confirms().is_empty() && start.elapsed() < Duration::from_secs(3) {
            c.pump(Duration::from_millis(50)).unwrap();
        }
        assert_eq!(
            brain.expect("confirm.reply"),
            json!({"confirm_id": "k2", "approved": false})
        );
        assert!(start.elapsed() < Duration::from_secs(2));
    }

    #[test]
    fn a_draw_line_waits_for_the_overlay_and_holds_back_the_rest() {
        let (mut c, mut brain, seen) = started(host_cfg());
        c.capture_once().unwrap();
        brain.say(
            "computer.commands",
            json!({"cmds": [
                {"cmd_id": "c1", "line": "box 10 10 40 20 \"Save\"", "frame_seq": 1},
                {"cmd_id": "c2", "line": "say \"after\"", "frame_seq": 1}
            ]}),
        );
        c.pump(Duration::from_secs(1)).unwrap();
        let mark = seen
            .borrow()
            .iter()
            .find_map(|e| match e {
                HostEvent::Note(n) if n["type"] == "client.mark" => Some(n.clone()),
                _ => None,
            })
            .expect("a mark for the overlay");
        assert_eq!(mark["cmd_id"], json!("c1"));
        assert_eq!(mark["verb"], json!("box"));
        assert_eq!(mark["frame_seq"], json!(1));
        assert!(mark["region"].is_array() && mark["frame"].is_array());
        assert!(c.busy(), "c2 waits behind the drawing");
        c.host_done("other", true, None, None).unwrap();
        assert!(c.busy(), "an unknown id changes nothing");
        c.host_done("c1", true, None, None).unwrap();
        let results = brain.expect("computer.command.results");
        assert_eq!(results["results"][0]["observed"], json!({"via": "overlay"}));
        assert_eq!(results["results"][1]["cmd_id"], json!("c2"));
        assert!(!c.busy());
        // A refusal is an ordinary error.
        brain.say(
            "computer.commands",
            json!({"cmds": [{"cmd_id": "c3", "line": "circle 5 5 3", "frame_seq": 1}]}),
        );
        c.pump(Duration::from_secs(1)).unwrap();
        c.host_done(
            "c3",
            false,
            Some("draw_paused: the user turned drawing off".into()),
            None,
        )
        .unwrap();
        let r = brain.expect("computer.command.results");
        assert_eq!(
            r["results"][0]["error"],
            json!("draw_paused: the user turned drawing off")
        );
    }

    #[test]
    fn host_events_are_limited_to_the_hosts_own() {
        let (mut c, mut brain, _) = started(host_cfg());
        c.send_host_event("live.start", &json!({"speak": true})).unwrap();
        assert_eq!(brain.expect("live.start"), json!({"speak": true}));
        for refused in [
            "confirm.reply",
            "computer.command.results",
            "session.create",
            "media.frame.meta",
        ] {
            assert!(c.send_host_event(refused, &json!({})).is_err(), "{refused}");
        }
        assert!(c.send_host_event("memory.set", &json!("text")).is_err());
        c.send_audio(&[1, 0, 2, 0]).unwrap();
        assert!(c.send_audio(&[1]).is_err());
        assert!(c.send_input("  ", false, false, false).is_err());
    }

    #[test]
    fn the_stop_button_stops_like_esc_twice_and_ends_the_session() {
        let (mut c, mut brain, seen) = started(host_cfg());
        c.capture_once().unwrap();
        brain.say(
            "confirm.request",
            json!({"confirm_id": "k1", "summary": "send it", "countdown_s": 5.0}),
        );
        brain.say(
            "computer.commands",
            json!({"cmds": [
                {"cmd_id": "c1", "line": "box 1 1 4 4", "frame_seq": 1},
                {"cmd_id": "c2", "line": "say \"x\"", "frame_seq": 1}
            ]}),
        );
        c.pump(Duration::from_secs(1)).unwrap();
        c.pump(Duration::from_secs(1)).unwrap();
        assert!(c.busy());
        let (tx, rx) = channel();
        tx.send(HostCommand::Stop).unwrap();
        assert_eq!(run(&mut c, &rx, Box::new(|| None)), Ok(Exit::Stopped));
        assert!(c.stopped());
        assert_eq!(
            brain.expect("confirm.reply"),
            json!({"confirm_id": "k1", "approved": false})
        );
        let nack = brain.expect("computer.input.nack");
        assert_eq!(nack["scope"], json!("escape"));
        assert_eq!(nack["cmd_ids"], json!(["c1", "c2"]));
        assert!(
            seen.borrow()
                .iter()
                .any(|e| matches!(e, HostEvent::Note(n) if n["type"] == "client.nack"))
        );
    }

    #[test]
    fn agent_voice_goes_to_the_host() {
        let (mut c, mut brain, seen) = started(host_cfg());
        brain
            .0
            .send_binary(crate::media::encode(
                crate::media::MediaKind::VoiceOut,
                0.1,
                1,
                &[9, 0, 8, 0],
            ))
            .unwrap();
        c.pump(Duration::from_secs(1)).unwrap();
        assert!(seen.borrow().contains(&HostEvent::Voice(vec![9, 0, 8, 0])));
    }
}
