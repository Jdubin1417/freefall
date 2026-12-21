//! What the GUI host (the WinUI app, through `freefall-windows-ffi`) asks of
//! Windows beside the session's own backends: the pointer and the frontmost
//! app for `client.state`, the apps that can be picked for Private mode, and
//! where password fields are, so a drawing is never put over one.

use freefall_client_core::privacy::TargetBinding;
use freefall_client_core::protocol::Point;
use windows::Win32::Foundation::{POINT, RECT};
use windows::Win32::System::Com::{CLSCTX_INPROC_SERVER, COINIT_MULTITHREADED, CoCreateInstance, CoInitializeEx};
use windows::Win32::System::Variant::VARIANT;
use windows::Win32::UI::Accessibility::{
    CUIAutomation, IUIAutomation, TreeScope_Descendants, UIA_IsPasswordPropertyId,
};
use windows::Win32::UI::WindowsAndMessaging::{
    GA_ROOT, GetAncestor, GetCursorPos, GetForegroundWindow, WindowFromPoint,
};

use super::probe;

/// The pointer in global (physical) pixels and the app instance in front.
pub fn pointer_and_frontmost() -> Option<(Point, Option<TargetBinding>)> {
    let mut p = POINT::default();
    // SAFETY: a valid out pointer.
    unsafe { GetCursorPos(&mut p) }.ok()?;
    // SAFETY: no arguments; a null window when nothing is in front.
    let front = unsafe { GetForegroundWindow() };
    let binding = if front.0.is_null() {
        None
    } else {
        let (pid, _) = probe::owner_of(front);
        probe::start_time(pid).map(|start_time| TargetBinding { pid, start_time })
    };
    Some((
        Point {
            x: p.x as f64,
            y: p.y as f64,
        },
        binding,
    ))
}

/// One app that has a visible window, for the Private mode picker.
#[derive(Debug, Clone, PartialEq)]
pub struct App {
    /// The executable name without `.exe`: what Private mode binds to.
    pub name: String,
    pub pid: u32,
    /// The topmost window's title (shown only on this computer).
    pub title: String,
}

/// Apps with a visible window, topmost first, one per executable. Apps that
/// Private mode refuses (Windows Terminal, the Store frame host) are left out.
pub fn apps() -> Vec<App> {
    let mut out: Vec<App> = Vec::new();
    for (hwnd, info) in probe::windows() {
        let pid = info.owner.pid;
        let Some(path) = probe::image_path(pid) else {
            continue;
        };
        let file = path.rsplit(['\\', '/']).next().unwrap_or(&path).to_string();
        let name = file
            .strip_suffix(".exe")
            .or_else(|| file.strip_suffix(".EXE"))
            .unwrap_or(&file)
            .to_string();
        let low = name.to_ascii_lowercase();
        if [
            "windowsterminal",
            "applicationframehost",
            "explorer",
            "textinputhost",
            "shellexperiencehost",
        ]
        .contains(&low.as_str())
            || out.iter().any(|a| a.name.eq_ignore_ascii_case(&name))
        {
            continue;
        }
        out.push(App {
            name,
            pid,
            title: probe::title(hwnd),
        });
    }
    out
}

/// The password fields of the window at `(x, y)`, as global pixel
/// rectangles `[x, y, w, h]`. Only the fields' frames are read, never a
/// value, and nothing leaves this computer. Runs UI Automation on a thread
/// of its own (the caller may be a UI thread) and gives up after `wait`.
pub fn password_rects_at(x: i32, y: i32, wait: std::time::Duration) -> Result<Vec<[i32; 4]>, String> {
    let (tx, rx) = std::sync::mpsc::channel();
    std::thread::Builder::new()
        .name("password-fields".into())
        .spawn(move || {
            let _ = tx.send(password_rects(x, y));
        })
        .map_err(|e| format!("password fields: {e}"))?;
    rx.recv_timeout(wait)
        .map_err(|_| "password fields: UI Automation did not answer in time".to_string())?
}

fn password_rects(x: i32, y: i32) -> Result<Vec<[i32; 4]>, String> {
    let err = |what: &'static str| move |e: windows::core::Error| format!("password fields: {what}: {e}");
    // SAFETY: COM on this new thread, then read-only UI Automation queries.
    unsafe {
        let _ = CoInitializeEx(None, COINIT_MULTITHREADED);
        let hit = WindowFromPoint(POINT { x, y });
        if hit.0.is_null() {
            return Ok(Vec::new());
        }
        let root = GetAncestor(hit, GA_ROOT);
        let uia: IUIAutomation =
            CoCreateInstance(&CUIAutomation, None, CLSCTX_INPROC_SERVER).map_err(err("CUIAutomation"))?;
        let window = uia.ElementFromHandle(root).map_err(err("window"))?;
        let condition = uia
            .CreatePropertyCondition(UIA_IsPasswordPropertyId, &VARIANT::from(true))
            .map_err(err("condition"))?;
        let found = window.FindAll(TreeScope_Descendants, &condition).map_err(err("find"))?;
        let mut out = Vec::new();
        for i in 0..found.Length().map_err(err("count"))? {
            let e = found.GetElement(i).map_err(err("element"))?;
            let r: RECT = e.CurrentBoundingRectangle().map_err(err("bounds"))?;
            if r.right > r.left && r.bottom > r.top {
                out.push([r.left, r.top, r.right - r.left, r.bottom - r.top]);
            }
        }
        Ok(out)
    }
}
