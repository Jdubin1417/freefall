# Freefall for Windows (WinUI 3 app)

The native Windows app: what the Mac app is on macOS. It lives in the
notification area, opens a command box from the tray or a global shortcut,
starts and owns its brain, shows the companion and its drawings on screen,
asks before risky steps, listens with push to talk or Live, and keeps a
history.

It is a UI over the tested Rust client. Everything that decides what is
captured, read, sent or posted stays in Rust (`clients/core`,
`clients/windows`), reached through a C ABI DLL (`clients/windows-ffi`):

```mermaid
flowchart LR
    subgraph App["Freefall.exe (WinUI 3, C#)"]
        UI["Command box, Settings,<br/>History, Onboarding,<br/>disclosure"]
        SC["SessionController<br/>(Freefall.Core)"]
        OV["Overlay: companion,<br/>drawings, confirm pill<br/>(Freefall.Overlay)"]
        VO["Voice: push to talk, Live,<br/>playback (Freefall.Voice)"]
        BL["Brain launcher,<br/>Credential Manager keys"]
    end
    subgraph DLL["freefall_windows_ffi.dll (Rust)"]
        HL["host loop + Client:<br/>owner proof, mode gate,<br/>frame guard, Esc twice,<br/>confirmations"]
        WB["Windows backends:<br/>WGC capture, UI Automation,<br/>SendInput, LL hooks"]
    end
    Brain["Python brain<br/>(freefall.cli serve)"]
    UI --> SC
    SC <-->|JSON commands / events| HL
    VO -->|PCM16 24 kHz| HL
    HL -->|voice_out| VO
    SC --> OV
    HL --> WB
    HL <-->|ws://127.0.0.1:8765/v1/session| Brain
    BL -->|starts, owner token, keys| Brain
```

| Project | What it holds |
|---|---|
| `src/Freefall.Core` | No UI: the native client (P/Invoke), the event model, `SessionController` (connection, consent gate, tasks, confirmations, Live, push to talk), settings, Credential Manager keys, the brain launcher and its log, consent, history, memory, key check, updates, the diagnostic report, shortcuts |
| `src/Freefall.Overlay` | The companion, the confirmation pill and drawings: click-through layered Win32 windows drawn with GDI+, excluded from screen capture |
| `src/Freefall.Voice` | WASAPI microphone at 24 kHz PCM16 mono, agent voice playback, on-device speech fallback and spoken replies (SAPI) |
| `src/Freefall.App` | The WinUI 3 app: tray icon, global shortcuts, the command box, the disclosure window, and the Settings (General, Voice, Models, Safety, Shortcuts, Privacy, About), History, Onboarding (Agent, What is sent, Permissions, Voice, Practice) and update windows |
| `tests/*` | xUnit v3 tests for each library, including an interop test that drives the real DLL against a loopback WebSocket "brain" |

## Build and run

Windows 10 2004 or later (x64 or ARM64), the .NET 10 SDK, rustup with the
MSVC target for your architecture, and the Visual Studio C++ build tools.

```powershell
# The Rust client library for this machine (clients\winui\native\<rid>\)
powershell -ExecutionPolicy Bypass -File clients\winui\scripts\build-native.ps1
# The app and its tests
cd clients\winui
dotnet build Freefall.WinUI.slnx
dotnet test --solution Freefall.WinUI.slnx
# Run it (the brain: a checkout's .venv from `make venv`, or Settings > General)
dotnet run --project src\Freefall.App
# A first look that shares nothing: fake backends (the fixture frame)
dotnet run --project src\Freefall.App -- --fake
# Settings, history, logs and consent in another folder, and a window open at start
# (--show settings[:general|voice|models|safety|shortcuts|privacy|about], history,
# updates[:check] or onboarding)
dotnet run --project src\Freefall.App -- --fake --data C:\temp\ff --show settings:models
```

`make winui` and `make test-winui` do the same. Packages are exact pins
(`Directory.Packages.props`) with lock files; CI restores in locked mode.

The installer (`clients/windows/packaging/build-msi.ps1`) publishes the app
self-contained into `app\` beside the command-line client and the bundled
brain; the Start menu entry "Freefall" opens it, and "Freefall (terminal)"
keeps the console launcher.

## How it keeps the Mac app's rules

- **Nothing before consent.** A session opens without capturing anything.
  The brain names its recipients in `session.created`; the disclosure window
  lists them (`ff_recipients`, the same rule as the command line) and no
  request, frame or audio goes out until the user accepts. The yes is kept per
  set of recipients in `%USERPROFILE%\.freefall\client-consent.json`, shared
  with the command-line client; a new recipient asks again. Live asks for its
  own company first.
- **Frames only while it works.** One frame right before each request, then
  one a second while a task runs or Live is on (`core/src/host.rs`). Three
  seconds after the work ends the capture sessions close, and with them the
  yellow border Windows draws around what is captured.
- **The app's own brain proves itself.** The app starts the brain with a
  fresh owner token, passes only the keys that brain needs (from Credential
  Manager, child process only), strips model keys inherited from the
  environment, and the Rust session refuses a brain that cannot prove the
  token. `FREEFALL_EXIT_WITH_APP` makes the brain quit when the app does.
- **Self-hosted servers.** Settings > Models (and onboarding) lists the models
  an Ollama, LM Studio or OpenAI-compatible server serves (`GET {base}/models`)
  so the pick is one it really has. Plain `http://` goes only to this PC
  unless Settings > Models > Allow http:// to other computers is on (a LAN or
  Tailscale server); the app then sets `FREEFALL_ALLOW_CLEARTEXT_BASE_URL=1`
  for its brain, and never passes that variable on from its own environment.
- **Confirmations are a no unless the user says yes in time.** The pill and
  the command box show the brain's summary and a countdown (the shorter of
  the brain's and Settings'); Now is ignored in its first half second and
  never bound to Return; the Rust session answers no at the deadline and on
  Esc twice.
- **Esc twice stops everything**, through the Rust low-level hooks, as does
  Stop (the same halt: held input let go, the batch dropped, the session
  ended; the next request gets a new session). One Esc clears drawings.
- **Modes.** Dry-run by default. Background needs a Private app (Windows acts
  in the background on one bound app only). Drive needs Settings > Safety >
  Allow Drive mode, sent as `drive_consent`; the Rust client then lifts its
  headless refusal. Guide never acts.
- **The overlay never sees itself** (`WDA_EXCLUDEFROMCAPTURE`) unless the user
  turns on Show Freefall in captures; the drawing layer joins full-screen
  frames only with `draw.visible`. Drawings are never put over a password
  field (`ff_password_rects`: frames only, never values).
- **`open "name"`** opens a link (http, https, mailto), an existing folder, a
  Start menu app or a built-in Windows app, never a path to a program
  (`core/src/open.rs`); in Private mode only the bound app.

## Files

| Path | What |
|---|---|
| `%LOCALAPPDATA%\Freefall\settings.json` | Settings (no keys) |
| `%LOCALAPPDATA%\Freefall\history.json` | Finished tasks |
| `%LOCALAPPDATA%\Freefall\Logs\brain.log` | The brain's output, keys scrubbed, three earlier runs kept |
| `%LOCALAPPDATA%\Freefall\update-state.json` | When the opt-in daily update check last ran, and a version the user skipped |
| `%LOCALAPPDATA%\Freefall\Updates\` | A downloaded update, kept only after its SHA-256 matched |
| `%USERPROFILE%\.freefall\client-consent.json` | Accepted recipients (shared with the CLI; Settings > Privacy > Forget deletes it) |
| `%USERPROFILE%\.freefall\memory.json` | Opt-in memory (the Mac app's format) |
| Credential Manager `Freefall/<KEY_NAME>` | API keys |

## Known gaps

- The overlay draws with GDI+; the Mac draws with Core Animation, so
  shadows and blur are simpler here.
- Drive mode's Rust paths are tested with fakes and on the CI runner's
  desktop; report differences on real setups.
- Updates install only a signed MSI whose publisher the signed manifest
  names; releases without a Windows publisher point to the releases page.
- The shortcut recorder in Settings sees only key presses Windows delivers
  to it: a combination another app (or a running Freefall shortcut) holds
  globally, and most Win+key combinations the shell keeps, never reach it.
