//! The C ABI end to end with fake backends: a loopback WebSocket stands in
//! for the brain; the test is the host. Nothing on this computer is
//! captured or touched.

use std::ffi::{CString, c_void};
use std::net::TcpListener;
use std::sync::mpsc::{Receiver, Sender, channel};
use std::time::{Duration, Instant};

use freefall_windows_ffi::{
    EVENT_JSON, EVENT_VOICE, ff_session_audio, ff_session_close, ff_session_open, ff_session_send, ff_string_free,
};
use serde_json::{Value, json};
use tungstenite::{Message, WebSocket};

type Ws = WebSocket<std::net::TcpStream>;

enum Heard {
    Json(Value),
    Voice(Vec<u8>),
}

unsafe extern "C" fn on_event(user: *mut c_void, kind: i32, data: *const u8, len: usize) {
    // SAFETY: `user` is the Sender the test passed; `data` holds `len` bytes.
    let tx = unsafe { &*(user as *const Sender<Heard>) };
    let bytes = unsafe { std::slice::from_raw_parts(data, len) }.to_vec();
    let _ = tx.send(match kind {
        EVENT_JSON => Heard::Json(serde_json::from_slice(&bytes).unwrap()),
        EVENT_VOICE => Heard::Voice(bytes),
        _ => panic!("unknown kind {kind}"),
    });
}

fn heard(rx: &Receiver<Heard>, kind: &str) -> Value {
    let deadline = Instant::now() + Duration::from_secs(10);
    while let Some(left) = deadline.checked_duration_since(Instant::now()) {
        if let Ok(Heard::Json(v)) = rx.recv_timeout(left)
            && v["type"] == kind
        {
            return v;
        }
    }
    panic!("the host never heard {kind}");
}

fn brain_hears(ws: &mut Ws, kind: &str) -> Value {
    loop {
        match ws.read().expect("brain read") {
            Message::Text(t) => {
                let v: Value = serde_json::from_str(&t).unwrap();
                if v["type"] == kind {
                    return v["data"].clone();
                }
            }
            Message::Binary(_) | Message::Ping(_) | Message::Pong(_) | Message::Frame(_) => {}
            Message::Close(_) => panic!("closed before {kind}"),
        }
    }
}

fn brain_says(ws: &mut Ws, kind: &str, data: Value) {
    let env = json!({"type": kind, "id": "e", "session": "s_1", "ts": 0.0, "data": data});
    ws.send(Message::text(env.to_string())).unwrap();
}

fn send(s: *mut freefall_windows_ffi::session::SessionThread, cmd: Value) -> i32 {
    let c = CString::new(cmd.to_string()).unwrap();
    // SAFETY: a live handle and a NUL-terminated command.
    unsafe { ff_session_send(s, c.as_ptr()) }
}

#[test]
fn a_session_through_the_abi() {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let port = listener.local_addr().unwrap().port();
    let brain = std::thread::spawn(move || {
        let (stream, _) = listener.accept().unwrap();
        let mut ws = tungstenite::accept(stream).unwrap();
        let create = brain_hears(&mut ws, "session.create");
        brain_says(&mut ws, "session.created", json!({"session": "s_1", "brain": "fake"}));
        ws.get_mut().set_read_timeout(Some(Duration::from_secs(10))).unwrap();
        // A request comes after a fresh frame.
        let meta = brain_hears(&mut ws, "media.frame.meta");
        let text = brain_hears(&mut ws, "input.text.append");
        // A confirmation the user approves, then a drawing and a later line.
        brain_says(
            &mut ws,
            "confirm.request",
            json!({"confirm_id": "k1", "summary": "send the mail", "countdown_s": 5.0}),
        );
        let reply = brain_hears(&mut ws, "confirm.reply");
        brain_says(
            &mut ws,
            "computer.commands",
            json!({"frame_seq": meta["seq"], "cmds": [
                {"cmd_id": "c1", "line": "arrow 10 10 60 40 \"here\""},
                {"cmd_id": "c2", "line": "say \"done\""}
            ]}),
        );
        let results = brain_hears(&mut ws, "computer.command.results");
        ws.send(Message::Binary(
            freefall_client_core::media::encode(freefall_client_core::media::MediaKind::VoiceOut, 0.1, 1, &[1, 0])
                .into(),
        ))
        .unwrap();
        // Microphone audio arrives as media kind 2 (frames are kind 1).
        let audio = loop {
            if let Message::Binary(b) = ws.read().unwrap()
                && b.first() == Some(&2)
            {
                break b.to_vec();
            }
        };
        (create, text, reply, results, audio)
    });

    let (tx, rx) = channel::<Heard>();
    let tx = Box::new(tx);
    let config = CString::new(
        json!({
            "brain": format!("ws://127.0.0.1:{port}/v1/session"),
            "fake": true,
            "capabilities": ["draw", "voice.out"],
            "confirm_wait_s": 5
        })
        .to_string(),
    )
    .unwrap();
    let mut error = std::ptr::null_mut();
    // SAFETY: the callback and the boxed Sender outlive the session.
    let s = unsafe {
        ff_session_open(
            config.as_ptr(),
            Some(on_event),
            &*tx as *const Sender<Heard> as *mut c_void,
            &mut error,
        )
    };
    assert!(!s.is_null());
    let created = heard(&rx, "session.created");
    assert_eq!(created["data"]["session"], json!("s_1"));
    let opened = heard(&rx, "host.opened");
    assert_eq!(opened["verified"], json!(false));
    assert_eq!(send(s, json!({"cmd": "text", "text": "show me"})), 0);
    let frame = heard(&rx, "client.frame");
    assert_eq!(frame["seq"], json!(1));
    let ask = heard(&rx, "confirm.request");
    assert_eq!(ask["data"]["confirm_id"], json!("k1"));
    assert_eq!(
        send(s, json!({"cmd": "confirm", "confirm_id": "k1", "approved": true})),
        0
    );
    let mark = heard(&rx, "client.mark");
    assert_eq!(mark["verb"], json!("arrow"));
    assert_eq!(mark["frame"], frame["frame"]);
    assert_eq!(send(s, json!({"cmd": "mark_done", "cmd_id": "c1", "ok": true})), 0);
    let voice = loop {
        if let Ok(Heard::Voice(v)) = rx.recv_timeout(Duration::from_secs(10)) {
            break v;
        }
    };
    assert_eq!(voice, vec![1, 0]);
    // SAFETY: a live handle and readable bytes.
    assert_eq!(unsafe { ff_session_audio(s, [3u8, 0].as_ptr(), 2) }, 0);
    assert_eq!(unsafe { ff_session_audio(s, [3u8].as_ptr(), 1) }, -1, "half a sample");
    assert_eq!(send(s, json!({"cmd": "fly"})), -1);

    let (create, text, reply, results, audio) = brain.join().unwrap();
    assert_eq!(create["platform"], json!("windows"));
    assert_eq!(create["capture"], json!("screen"));
    assert_eq!(create["capabilities"], json!(["ax.query", "draw", "voice.out"]));
    assert_eq!(text, json!({"text": "show me"}));
    assert_eq!(reply, json!({"confirm_id": "k1", "approved": true}));
    assert_eq!(results["results"][0]["observed"], json!({"via": "overlay"}));
    assert_eq!(results["results"][1]["cmd_id"], json!("c2"));
    assert_eq!(&audio[13..], &[3, 0]);

    // SAFETY: closed once; the Sender outlives it.
    unsafe { ff_session_close(s) };
    let ended = heard(&rx, "host.ended");
    assert!(
        ended["exit"] == json!("closed") || ended["exit"] == json!("error"),
        "{ended}"
    );
    drop(tx);
}

#[test]
fn a_refused_configuration_says_why_and_returns_no_handle() {
    let config = CString::new(r#"{"mode":"background"}"#).unwrap();
    let mut error = std::ptr::null_mut();
    // SAFETY: a valid string and out pointer; no callback is ever called.
    let s = unsafe { ff_session_open(config.as_ptr(), Some(on_event), std::ptr::null_mut(), &mut error) };
    assert!(s.is_null());
    assert!(!error.is_null());
    // SAFETY: a string this library made.
    let why = unsafe { std::ffi::CStr::from_ptr(error) }
        .to_string_lossy()
        .into_owned();
    unsafe { ff_string_free(error) };
    assert!(why.contains("Private mode"), "{why}");
}
