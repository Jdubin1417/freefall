//! `open "name"`: an app, a plain folder or a web link, as the Mac app's
//! `OpenTarget`. Pure: the file system is injected, so tests need no real
//! apps. Paths resolve only to existing folders (never a file or a program);
//! names resolve to a well-known home folder ("downloads", "desktop") or to
//! a Start menu shortcut or a built-in Windows app of that name,
//! case-insensitively. Nothing here launches anything.

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum OpenTarget {
    Folder(String),
    /// A Start menu shortcut (`.lnk`) or a built-in app's executable name.
    App {
        name: String,
        path: String,
    },
    Link(String),
}

impl OpenTarget {
    /// `observed.open` in the command result.
    pub fn kind(&self) -> &'static str {
        match self {
            OpenTarget::Folder(_) => "folder",
            OpenTarget::App { .. } => "app",
            OpenTarget::Link(url) if url.to_ascii_lowercase().starts_with("mailto:") => "draft",
            OpenTarget::Link(_) => "url",
        }
    }
}

pub const SCHEME_REFUSED: &str = "open_scheme_refused";
pub const INVALID_URL: &str = "open_invalid_url";
pub const NOT_FOUND: &str = "open_not_found";

/// A web or mail link, checked; None when `name` is not a link at all. A
/// refused scheme never falls through to an app lookup.
pub fn link_url(name: &str) -> Result<Option<String>, &'static str> {
    let text = name.trim();
    let Some((scheme, rest)) = text.split_once(':') else {
        return Ok(None);
    };
    let scheme_ok = scheme.chars().next().is_some_and(|c| c.is_ascii_alphabetic())
        && scheme.chars().all(|c| c.is_ascii_alphanumeric() || "+.-".contains(c));
    // "C:\Users" is a drive, not a scheme.
    if !scheme_ok || scheme.len() == 1 {
        return Ok(None);
    }
    let scheme = scheme.to_ascii_lowercase();
    if !["http", "https", "mailto"].contains(&scheme.as_str()) {
        return Err(SCHEME_REFUSED);
    }
    if text.len() > 200
        || text.contains('\\')
        || text.chars().any(char::is_control)
        || text.contains(char::is_whitespace)
    {
        return Err(INVALID_URL);
    }
    if scheme == "mailto" {
        let (addr, query) = rest.split_once('?').unwrap_or((rest, ""));
        let addr_ok = addr.split_once('@').is_some_and(|(user, host)| {
            !user.is_empty()
                && !user.contains(['/', ':', ',', ';', '&', '%'])
                && !host.is_empty()
                && host.chars().all(|c| c.is_alphanumeric() || "._-".contains(c))
        });
        let query_ok = query.is_empty()
            || query.split('&').all(|kv| {
                kv.split_once('=')
                    .is_some_and(|(k, _)| ["subject", "body"].contains(&k.to_ascii_lowercase().as_str()))
            });
        if !addr_ok || !query_ok || rest.contains('#') {
            return Err(INVALID_URL);
        }
        return Ok(Some(text.to_string()));
    }
    let Some(after) = rest.strip_prefix("//") else {
        return Err(INVALID_URL);
    };
    let authority = after.split(['/', '?', '#']).next().unwrap_or_default();
    if authority.is_empty() || authority.contains('@') || authority.contains('%') {
        return Err(INVALID_URL);
    }
    let (host, port) = match authority.rsplit_once(':') {
        Some((h, p)) if !h.ends_with(']') || authority.starts_with('[') => (h, Some(p)),
        _ => (authority, None),
    };
    if host.is_empty() || port.is_some_and(|p| !p.parse::<u16>().is_ok_and(|n| n > 0)) {
        return Err(INVALID_URL);
    }
    Ok(Some(text.to_string()))
}

/// Spoken folder names -> folder under the user's profile ("" = the
/// profile itself).
pub const FOLDERS: [(&str, &str); 9] = [
    ("home", ""),
    ("home folder", ""),
    ("desktop", "Desktop"),
    ("documents", "Documents"),
    ("downloads", "Downloads"),
    ("pictures", "Pictures"),
    ("music", "Music"),
    ("videos", "Videos"),
    ("movies", "Videos"),
];

/// Windows apps that have no Start menu shortcut of their own name.
pub const BUILT_IN: [(&str, &str); 7] = [
    ("notepad", "notepad.exe"),
    ("calculator", "calc.exe"),
    ("calc", "calc.exe"),
    ("paint", "mspaint.exe"),
    ("file explorer", "explorer.exe"),
    ("explorer", "explorer.exe"),
    ("wordpad", "write.exe"),
];

/// Resolve `name`. `home`: the user's profile folder; `is_folder`: an
/// existing directory; `shortcuts`: Start menu entries as (name without
/// `.lnk`, full path).
pub fn resolve(
    name: &str,
    home: &str,
    is_folder: &dyn Fn(&str) -> bool,
    shortcuts: &dyn Fn() -> Vec<(String, String)>,
) -> Option<OpenTarget> {
    let n = name.trim();
    if n.is_empty() || n.contains('\0') {
        return None;
    }
    let absolute = n.len() > 2 && n.as_bytes()[1] == b':' && matches!(n.as_bytes()[2], b'\\' | b'/');
    if absolute || n == "~" || n.starts_with("~\\") || n.starts_with("~/") {
        let path = match n.strip_prefix('~') {
            Some(rest) => format!("{home}{rest}"),
            None => n.to_string(),
        };
        // `..` could walk anywhere; a plain path only.
        if path.split(['\\', '/']).any(|part| part == "..") {
            return None;
        }
        return is_folder(&path).then_some(OpenTarget::Folder(path));
    }
    let low = n.to_lowercase();
    if let Some((_, sub)) = FOLDERS.iter().find(|(k, _)| *k == low) {
        let path = if sub.is_empty() {
            home.to_string()
        } else {
            format!("{home}\\{sub}")
        };
        if is_folder(&path) {
            return Some(OpenTarget::Folder(path));
        }
    }
    if n.contains(['\\', '/', ':']) {
        return None;
    }
    let want = low.strip_suffix(".exe").unwrap_or(&low);
    if let Some((stem, path)) = shortcuts().into_iter().find(|(stem, _)| stem.to_lowercase() == want) {
        return Some(OpenTarget::App { name: stem, path });
    }
    BUILT_IN
        .iter()
        .find(|(k, _)| *k == want)
        .map(|(k, exe)| OpenTarget::App {
            name: (*k).to_string(),
            path: (*exe).to_string(),
        })
}

/// The executable name an app target opens, for Private mode's "only the
/// bound app" check: a built-in's exe or the shortcut's own name.
pub fn app_stem(target: &OpenTarget) -> Option<String> {
    match target {
        OpenTarget::App { name, path } => {
            let file = path.rsplit(['\\', '/']).next().unwrap_or(path).to_lowercase();
            Some(match file.strip_suffix(".exe") {
                Some(stem) => stem.to_string(),
                None => name.to_lowercase(),
            })
        }
        _ => None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn folders(p: &str) -> bool {
        [r"C:\Users\me", r"C:\Users\me\Downloads", r"D:\Work"].contains(&p)
    }

    fn menu() -> Vec<(String, String)> {
        vec![(
            "Microsoft Edge".into(),
            r"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Microsoft Edge.lnk".into(),
        )]
    }

    #[test]
    fn links_are_checked_and_other_schemes_refused() {
        assert_eq!(
            link_url("https://example.com/a?b=1"),
            Ok(Some("https://example.com/a?b=1".into()))
        );
        assert_eq!(
            link_url("mailto:a@b.org?subject=hi"),
            Ok(Some("mailto:a@b.org?subject=hi".into()))
        );
        assert_eq!(link_url("Notepad"), Ok(None));
        assert_eq!(link_url(r"C:\Users"), Ok(None), "a drive is not a scheme");
        assert_eq!(link_url("file:///C:/x"), Err(SCHEME_REFUSED));
        assert_eq!(link_url("ms-settings:display"), Err(SCHEME_REFUSED));
        assert_eq!(link_url("https://user:pw@example.com"), Err(INVALID_URL));
        assert_eq!(link_url("https://exa mple.com"), Err(INVALID_URL));
        assert_eq!(link_url("https://example.com:99999"), Err(INVALID_URL));
        assert_eq!(link_url("mailto:a@b.org?cc=x@y.z"), Err(INVALID_URL));
    }

    #[test]
    fn names_resolve_to_folders_shortcuts_and_built_in_apps() {
        let home = r"C:\Users\me";
        let r = |n: &str| resolve(n, home, &folders, &menu);
        assert_eq!(
            r("downloads"),
            Some(OpenTarget::Folder(r"C:\Users\me\Downloads".into()))
        );
        assert_eq!(r("Home"), Some(OpenTarget::Folder(home.into())));
        assert_eq!(r("documents"), None, "only an existing folder");
        assert_eq!(r(r"D:\Work"), Some(OpenTarget::Folder(r"D:\Work".into())));
        assert_eq!(r(r"C:\Windows\System32\cmd.exe"), None, "never a file or a program");
        assert_eq!(r(r"C:\Users\me\..\..\Windows"), None);
        assert_eq!(r("~"), Some(OpenTarget::Folder(home.into())));
        let edge = r("microsoft edge").unwrap();
        assert_eq!(edge.kind(), "app");
        assert_eq!(app_stem(&edge).as_deref(), Some("microsoft edge"));
        let notepad = r("Notepad.exe").unwrap();
        assert_eq!(
            notepad,
            OpenTarget::App {
                name: "notepad".into(),
                path: "notepad.exe".into()
            }
        );
        assert_eq!(app_stem(&r("calculator").unwrap()).as_deref(), Some("calc"));
        assert_eq!(r("nothing like this"), None);
        assert_eq!(r(r"tools\evil"), None, "no relative paths");
    }
}
