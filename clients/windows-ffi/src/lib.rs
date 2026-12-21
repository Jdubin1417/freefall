//! C ABI over the Freefall Windows client, for the WinUI app
//! (`clients/winui`). The app is the UI; everything that decides what is
//! captured, read, sent or posted stays here, in the tested Rust core: the
//! owner proof, the mode gate, the frame guard, password fields, Esc twice
//! and takeover, and confirmations that are a no unless the user says yes.
//!
//! Strings are UTF-8 and NUL-terminated. A string this library returns is
//! freed with [`ff_string_free`]. Events reach the app through one callback,
//! on the session's own thread:
//!
//! ```c
//! typedef void (*ff_event_fn)(void *user, int32_t kind, const uint8_t *data, size_t len);
//! // kind 1: one JSON event (a brain envelope as sent, or a client note:
//! //         client.frame, client.acting, client.executed, client.mark,
//! //         client.confirm, client.nack, client.log, client.escape,
//! //         host.opened, host.ended)
//! // kind 2: agent voice, PCM16 24 kHz mono little endian
//! ```
//!
//! `data` is valid only during the call. A session ends with exactly one
//! `host.ended` event; after it, `ff_session_send` returns -2.

pub mod session;

use std::ffi::{CStr, CString, c_char, c_void};
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::sync::Arc;

use freefall_client_core::disclosure;
use freefall_client_core::host::HostCommand;
use freefall_client_core::owner::{self, Place};
use freefall_client_core::protocol::SessionCreated;
use serde_json::{Value, json};

use session::{Emit, OpenConfig, Out, SessionThread, parse_command};

/// Bumped whenever a function or an event changes shape.
pub const ABI_VERSION: u32 = 1;

pub const EVENT_JSON: i32 = 1;
pub const EVENT_VOICE: i32 = 2;

pub type EventFn = unsafe extern "C" fn(user: *mut c_void, kind: i32, data: *const u8, len: usize);

fn to_c(text: String) -> *mut c_char {
    // An interior NUL cannot come from serde_json output; drop it if it ever does.
    CString::new(text.replace('\0', ""))
        .map(CString::into_raw)
        .unwrap_or(std::ptr::null_mut())
}

/// # Safety
/// `p` is null or a NUL-terminated string valid for the call.
unsafe fn from_c<'a>(p: *const c_char) -> Option<&'a str> {
    if p.is_null() {
        return None;
    }
    // SAFETY: the caller passes a NUL-terminated string.
    unsafe { CStr::from_ptr(p) }.to_str().ok()
}

fn guarded<T>(fallback: T, f: impl FnOnce() -> T) -> T {
    catch_unwind(AssertUnwindSafe(f)).unwrap_or(fallback)
}

#[unsafe(no_mangle)]
pub extern "C" fn ff_abi_version() -> u32 {
    ABI_VERSION
}

/// Free a string this library returned. Null is fine.
///
/// # Safety
/// `s` is null or came from this library and is freed once.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ff_string_free(s: *mut c_char) {
    if !s.is_null() {
        // SAFETY: made by CString::into_raw in this library.
        drop(unsafe { CString::from_raw(s) });
    }
}

/// `client` in session.create (`freefall-windows/0.3`).
#[unsafe(no_mangle)]
pub extern "C" fn ff_client_name() -> *mut c_char {
    to_c(freefall_windows::CLIENT_NAME.to_string())
}

/// The callback and its context, carried to the session thread.
#[derive(Clone, Copy)]
struct Callback {
    f: EventFn,
    user: usize,
}

impl Callback {
    fn call(&self, out: Out) {
        let (kind, data, len) = match out {
            Out::Json(text) => (EVENT_JSON, text.as_ptr(), text.len()),
            Out::Voice(pcm) => (EVENT_VOICE, pcm.as_ptr(), pcm.len()),
        };
        // A panic must not cross into the host; the host's own failure is its own.
        // SAFETY: the host gave this function and context for the session's life.
        let _ = catch_unwind(AssertUnwindSafe(|| unsafe {
            (self.f)(self.user as *mut c_void, kind, data, len)
        }));
    }
}

/// Start a session (`config`: JSON, see `session::OpenConfig`). Returns a
/// handle, or null with `*error` set (free it) when the configuration is
/// refused. Connecting happens on the session's thread: `host.opened` says it
/// is ready, `host.ended` that it is over.
///
/// # Safety
/// `config` is a NUL-terminated string; `callback` and `user` stay valid
/// until `ff_session_close` returns; `error` is null or writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ff_session_open(
    config: *const c_char,
    callback: Option<EventFn>,
    user: *mut c_void,
    error: *mut *mut c_char,
) -> *mut SessionThread {
    let fail = |e: String| {
        if !error.is_null() {
            // SAFETY: the caller passes a writable pointer or null.
            unsafe { *error = to_c(e) };
        }
        std::ptr::null_mut()
    };
    guarded(std::ptr::null_mut(), || {
        let Some(f) = callback else {
            return fail("no callback".into());
        };
        // SAFETY: the caller passes a NUL-terminated string.
        let Some(text) = (unsafe { from_c(config) }) else {
            return fail("no configuration".into());
        };
        let cfg: OpenConfig = match serde_json::from_str(text) {
            Ok(c) => c,
            Err(e) => return fail(format!("bad configuration: {e}")),
        };
        let cb = Callback { f, user: user as usize };
        let emit: Emit = Arc::new(move |out| cb.call(out));
        match SessionThread::spawn(cfg, emit) {
            Ok(s) => Box::into_raw(Box::new(s)),
            Err(e) => fail(e),
        }
    })
}

/// Send one command (JSON with `cmd`: text, event, confirm, mark_done,
/// capture, close). 0: queued; -1: bad command; -2: the session has ended.
///
/// # Safety
/// `s` came from `ff_session_open` and is not closed; `command` is a
/// NUL-terminated string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ff_session_send(s: *mut SessionThread, command: *const c_char) -> i32 {
    guarded(-1, || {
        // SAFETY: a live handle from ff_session_open.
        let Some(s) = (unsafe { s.as_ref() }) else { return -1 };
        // SAFETY: the caller passes a NUL-terminated string.
        let Some(text) = (unsafe { from_c(command) }) else {
            return -1;
        };
        match parse_command(text) {
            Ok(cmd) => {
                if s.send(cmd) {
                    0
                } else {
                    -2
                }
            }
            Err(_) => -1,
        }
    })
}

/// Microphone audio for push to talk or Live: PCM16 24 kHz mono, little
/// endian. 0: queued; -1: not whole samples; -2: the session has ended.
///
/// # Safety
/// `s` came from `ff_session_open` and is not closed; `pcm` holds `len` bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ff_session_audio(s: *mut SessionThread, pcm: *const u8, len: usize) -> i32 {
    guarded(-1, || {
        // SAFETY: a live handle from ff_session_open.
        let Some(s) = (unsafe { s.as_ref() }) else { return -1 };
        if pcm.is_null() || len == 0 || len % 2 != 0 {
            return -1;
        }
        // SAFETY: the caller passes len readable bytes.
        let bytes = unsafe { std::slice::from_raw_parts(pcm, len) }.to_vec();
        if s.send(HostCommand::Audio(bytes)) { 0 } else { -2 }
    })
}

/// End the session, wait for its thread and free the handle. Blocks while
/// the session finishes connecting (at most a few seconds): call it off the
/// UI thread.
///
/// # Safety
/// `s` came from `ff_session_open` and is closed once.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ff_session_close(s: *mut SessionThread) {
    if s.is_null() {
        return;
    }
    guarded((), || {
        // SAFETY: made by Box::into_raw in ff_session_open, closed once.
        let s = unsafe { Box::from_raw(s) };
        s.close();
    });
}

/// Where the app's brain goes for `url`: `{"start": true, "url", "moved"}`
/// (nothing listens there, or another program holds the port and the next
/// free one is used), `{"start": false, "url"}` (a Freefall brain already
/// answers: use it, unverified) or `{"error"}`.
///
/// # Safety
/// `url` is a NUL-terminated string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ff_brain_place(url: *const c_char) -> *mut c_char {
    guarded(std::ptr::null_mut(), || {
        // SAFETY: the caller passes a NUL-terminated string.
        let url = unsafe { from_c(url) }.unwrap_or_default();
        to_c(brain_place(url).to_string())
    })
}

pub fn brain_place(url: &str) -> Value {
    let addr = match freefall_client_core::transport::loopback_addr(url) {
        Ok(a) => a,
        Err(e) => return json!({ "error": e }),
    };
    let probe = |a| owner::listener(a, std::time::Duration::from_secs(1));
    match owner::place(addr, &probe) {
        Ok(Place::Start { addr, moved }) => json!({ "start": true, "url": owner::url(addr), "moved": moved }),
        Ok(Place::Use(addr)) => json!({ "start": false, "url": owner::url(addr) }),
        Err(e) => json!({ "error": e }),
    }
}

/// Who the brain sends the screen, text and audio to, from its
/// `session.created` data: `{"recipients": [...], "line": "..."}`.
/// `base_urls`: JSON object of the self-hosted base URLs the app gave the
/// brain (`{"ollama": "http://..."}`), or null.
///
/// # Safety
/// Each argument is null or a NUL-terminated string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn ff_recipients(
    created: *const c_char,
    brain: *const c_char,
    base_urls: *const c_char,
) -> *mut c_char {
    guarded(std::ptr::null_mut(), || {
        // SAFETY: the caller passes NUL-terminated strings or null.
        let (created, brain, base_urls) = unsafe { (from_c(created), from_c(brain), from_c(base_urls)) };
        to_c(recipients(created.unwrap_or("{}"), brain.unwrap_or_default(), base_urls).to_string())
    })
}

pub fn recipients(created: &str, brain: &str, base_urls: Option<&str>) -> Value {
    let created: SessionCreated = match serde_json::from_str(created) {
        Ok(c) => c,
        Err(e) => return json!({ "error": format!("bad session.created: {e}") }),
    };
    let urls: serde_json::Map<String, Value> = base_urls.and_then(|u| serde_json::from_str(u).ok()).unwrap_or_default();
    let base_url = |vendor: &str| {
        urls.get(vendor)
            .and_then(Value::as_str)
            .map(str::to_string)
            .or_else(|| disclosure::env_base_url(vendor))
    };
    let mut names = disclosure::recipients(&created, &base_url);
    names.extend(disclosure::brain_recipient(brain));
    json!({ "recipients": names, "line": disclosure::line(&created, &base_url) })
}

/// Apps with a visible window, for the Private mode picker:
/// `[{"name", "pid", "title"}]`, topmost first.
#[unsafe(no_mangle)]
pub extern "C" fn ff_list_apps() -> *mut c_char {
    guarded(std::ptr::null_mut(), || to_c(list_apps().to_string()))
}

#[cfg(windows)]
fn list_apps() -> Value {
    freefall_windows::win::host::apps()
        .into_iter()
        .map(|a| json!({ "name": a.name, "pid": a.pid, "title": a.title }))
        .collect()
}

#[cfg(not(windows))]
fn list_apps() -> Value {
    json!([])
}

/// The password fields of the window at a global pixel point, so the
/// overlay never draws over one: `{"rects": [[x, y, w, h]]}` or `{"error"}`
/// (the overlay then refuses the drawing). Frames only, never a value.
#[unsafe(no_mangle)]
pub extern "C" fn ff_password_rects(x: i32, y: i32, wait_ms: u32) -> *mut c_char {
    guarded(std::ptr::null_mut(), || to_c(password_rects(x, y, wait_ms).to_string()))
}

#[cfg(windows)]
fn password_rects(x: i32, y: i32, wait_ms: u32) -> Value {
    let wait = std::time::Duration::from_millis(u64::from(wait_ms.clamp(50, 5000)));
    match freefall_windows::win::host::password_rects_at(x, y, wait) {
        Ok(rects) => json!({ "rects": rects }),
        Err(e) => json!({ "error": e }),
    }
}

#[cfg(not(windows))]
fn password_rects(_: i32, _: i32, _: u32) -> Value {
    json!({ "rects": [] })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn recipients_name_hosted_services_and_a_remote_self_hosted_server() {
        let created = r#"{"session":"s","brain":"b","provider":"anthropic:claude-haiku-5-5","decider":"local","stt":"openai:gpt-4o-mini-transcribe"}"#;
        let r = recipients(created, "ws://127.0.0.1:8765/v1/session", None);
        assert_eq!(r["recipients"], json!(["Anthropic", "OpenAI"]));
        assert!(r["line"].as_str().unwrap().contains("Anthropic (planner)"));
        let local =
            r#"{"session":"s","brain":"b","provider":"ollama:qwen3-vl:4b-instruct","decider":"local","stt":"off"}"#;
        let r = recipients(
            local,
            "ws://127.0.0.1:8765/v1/session",
            Some(r#"{"ollama":"http://127.0.0.1:11434"}"#),
        );
        assert_eq!(r["recipients"], json!([]));
        let r = recipients(
            local,
            "ws://127.0.0.1:8765/v1/session",
            Some(r#"{"ollama":"http://gpu-box:11434"}"#),
        );
        assert_eq!(r["recipients"], json!(["the Ollama server at gpu-box"]));
        assert!(recipients("nope", "", None)["error"].is_string());
    }

    #[test]
    fn a_free_port_is_a_place_to_start_a_brain() {
        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let port = listener.local_addr().unwrap().port();
        drop(listener);
        let r = brain_place(&format!("ws://127.0.0.1:{port}/v1/session"));
        assert_eq!(r["start"], json!(true));
        assert!(r["moved"].is_null());
        assert!(brain_place("ws://10.1.2.3:8765/v1/session")["error"].is_string());
    }

    #[test]
    fn strings_round_trip_through_the_abi() {
        assert_eq!(ff_abi_version(), ABI_VERSION);
        let name = ff_client_name();
        // SAFETY: a string this library made, freed once.
        let text = unsafe { CStr::from_ptr(name) }.to_str().unwrap().to_string();
        unsafe { ff_string_free(name) };
        assert!(text.starts_with("freefall-windows/"));
        unsafe { ff_string_free(std::ptr::null_mut()) };
    }
}
