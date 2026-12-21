//! `open "name"`: resolve with `freefall_client_core::open` against this
//! computer (the user's folders, the Start menu) and open with the shell.
//! Only a link, an existing folder, a Start menu shortcut or a built-in
//! Windows app is ever opened; never a path to a program.

use std::path::{Path, PathBuf};

use freefall_client_core::open::{self, OpenTarget};
use windows::Win32::UI::Shell::ShellExecuteW;
use windows::Win32::UI::WindowsAndMessaging::{SW_SHOWNOACTIVATE, SW_SHOWNORMAL};
use windows::core::{HSTRING, w};

/// The Start menu folders, for this user and for all users.
fn start_menus() -> Vec<PathBuf> {
    let programs = |base: &str| {
        std::env::var_os(base).map(|b| {
            PathBuf::from(b)
                .join("Microsoft")
                .join("Windows")
                .join("Start Menu")
                .join("Programs")
        })
    };
    [programs("APPDATA"), programs("ProgramData")]
        .into_iter()
        .flatten()
        .collect()
}

fn shortcuts_in(dir: &Path, depth: u32, out: &mut Vec<(String, String)>) {
    let Ok(entries) = std::fs::read_dir(dir) else {
        return;
    };
    for entry in entries.flatten() {
        let path = entry.path();
        if path.is_dir() {
            if depth > 0 {
                shortcuts_in(&path, depth - 1, out);
            }
        } else if path.extension().is_some_and(|e| e.eq_ignore_ascii_case("lnk"))
            && let Some(stem) = path.file_stem()
        {
            out.push((stem.to_string_lossy().into_owned(), path.to_string_lossy().into_owned()));
        }
    }
}

fn shortcuts() -> Vec<(String, String)> {
    let mut out = Vec::new();
    for dir in start_menus() {
        shortcuts_in(&dir, 3, &mut out);
    }
    out
}

pub fn resolve(name: &str) -> Option<OpenTarget> {
    let home = std::env::var("USERPROFILE").unwrap_or_default();
    open::resolve(name, &home, &|p| Path::new(p).is_dir(), &shortcuts)
}

/// Open with the shell. Background asks for no activation (an app may
/// still come forward by itself); drive shows it normally.
pub fn shell_open(target: &OpenTarget, foreground: bool) -> Result<&'static str, String> {
    let file = match target {
        OpenTarget::Folder(path) => path.clone(),
        OpenTarget::App { path, .. } => path.clone(),
        OpenTarget::Link(url) => url.clone(),
    };
    let show = if foreground { SW_SHOWNORMAL } else { SW_SHOWNOACTIVATE };
    // SAFETY: valid wide strings for the duration of the call; no window owner.
    let code = unsafe { ShellExecuteW(None, w!("open"), &HSTRING::from(file.as_str()), None, None, show) };
    // ShellExecute returns a value above 32 on success.
    if code.0 as isize > 32 {
        Ok("shell")
    } else {
        Err(format!(
            "open_failed: Windows could not open it (code {})",
            code.0 as isize
        ))
    }
}
