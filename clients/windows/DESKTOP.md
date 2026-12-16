# Windows desktop preview

This fork puts a WPF interface over Freefall’s own Rust and Python components.
The macOS source in this repository is the visual and behavioral reference.
The port is **not a claim of feature or pixel parity**.

## First run

1. On Windows x64, install an MSI built from this branch or extract the entire
   preview ZIP into a fresh folder. Keep `desktop`, `brain` and `bin` together.
   Open **Freefall** from Start, or open `desktop\Freefall.Desktop.exe`.
   The app is not signed. If Windows blocks it, keep protective controls on.
2. Choose **Demo** for a synthetic practice session. No screenshots, network API
   calls or actual clicks are needed. The practice window is a fixture, not
   evidence that a real app has been controlled.
3. To try a model, choose the provider and model in Settings. Local servers
   must already be running. Remote services require your own key and may
   charge per request. Review what is shared before each task.
4. Start with **Dry-run** in a non-sensitive test app. This mode sends the
   selected view and request to the chosen model but does not post input.
   **Guide** leaves all actions to you. **Background** requires a specific
   visible app; it can send real input. Choose a throwaway document.
5. Click **Stop** or press **Esc twice**. If an elevated window has focus, the
   shortcut may not reach the app; focus a normal window or use Stop.
   Closing the command window can leave Freefall available in the tray. Use
   **Quit** to exit. Open again with **Ctrl+Alt+Space**. The optional
   shortcut in Settings > Shortcuts uses an installed Windows desktop speech
   recognizer. Hold **Ctrl+Space** to dictate and release either key to finish.
   Review the draft and send it yourself. Press **Esc** in Freefall or choose
   **Cancel dictation** from its tray to discard it. If the shortcut is taken,
   click the microphone to dictate one phrase instead.

## What is shared

Private capture uses the selected process identity and its visible windows.
A covered target, changed process or unsupported field can stop a request.
Full display capture can include other applications, notifications and visible
secrets. Password values are excluded from accessibility reads; this does
not hide text displayed in a screenshot. Do not share sensitive windows.

The desktop launcher gives one task its own loopback brain, an ephemeral
port and fresh owner credentials. The launcher sends the request and two
role-separated proofs to the native client through anonymous pipes, not
command-line arguments. Before sending a frame, the client verifies that
the expected brain has the owner secret and reports the selected model and
local gate. Only the selected provider’s key is passed to the brain. Neither
the API key nor the owner secret is passed to the Rust process. This is
not isolation against malware running as the same user.

A popup approval is scoped to one request. Closing or ignoring it declines
the action. Desktop Stop closes the pipes; headless clients still deny
confirmation. Session history is kept in memory for this launch only.
Settings are in `%LOCALAPPDATA%\Freefall`; saved provider keys use DPAPI
for the current Windows account. The app does not set itself to start at login.

## macOS parity checklist

Paths below are relative to `app/Sources` (reference) and `clients/windows`
(port). “Implemented” means source exists, not that a Windows desktop has
passed acceptance testing.

| Reference | Windows implementation | Remaining work |
| --- | --- | --- |
| `FreefallApp/OnboardingView.swift`, `OnboardingStyle.swift`, `FreefallCore/Onboarding.swift` | `app/OnboardingWindow.xaml`, `Theme.xaml`, `ShellModel.cs`: five setup pages, resumption, share review and scripted practice | Compare per-page layout, text clipping and keyboard traversal on Windows |
| `FreefallApp/PopoverView.swift`, `main.swift` | `app/MainWindow.xaml`, `Tray.cs`: command entry, tray, shortcuts, elapsed time, status and Stop | Native tray/focus, restart and shortcut conflicts |
| `FreefallApp/SettingsView.swift`, `HistoryView.swift` | `app/SettingsWindow.xaml`, `HistoryWindow.xaml`: seven sections, search, session history, replay as a dry run | Persisted history, full shortcut editing, auto-update and speech model management are not ported |
| `FreefallCore/BrainLaunch.swift`, `FreefallClient/BrainProcess.swift`, `KeychainWrite.swift` | `app/DesktopSession.cs`, `app/LocalStore.cs`, `src/desktop.rs`, `src/freefall/desktop.py` (repository root): typed provider selection, DPAPI keys, owner-only startup | Windows DPAPI and actual provider/account acceptance, including ChatGPT account sign-in |
| `FreefallClient/Capture.swift`, `Elements.swift`, `Executor.swift`, `InputTap.swift` | `src/win` and shared Rust core: WGC, UI Automation, Private mode, Guide, dry run, app-bound Background, user stop | Real app/monitor combinations. Drive stays off pending explicit foreground consent and Windows input-release tests |
| `FreefallClient/UI/BuddyViews.swift`, `Theme.swift`, `Flight.swift` | `app/BuddyWindow.cs`: floating marker, state colors, click-through, capture exclusion, lifted cubic-eased flight | Compare motion, high contrast and mixed-DPI, add drawing tools from `DrawOverlay.swift` |
| `FreefallClient/Audio.swift`, `Speech.swift`, `LiveSupport.swift` | `app/DesktopVoice*.cs`: hold-to-talk and one-phrase button through Windows SAPI, optional spoken answers | Verify physical hotkey and audio. Real-time model audio and voice device selection are not implemented |
| `FreefallCore/Safety.swift`, `FreefallClient/ClientSession.swift` | `app/DesktopServices.cs` and `../core/src/session.rs`: one-time prompts and local safety checks | Test actual popup expiration, refusal and Esc during active sessions |

## Build

Use an x64 Windows development machine with PowerShell 7, Python 3.13 with
pip, Rust MSVC and Visual Studio C++ build tools, and the .NET 8 SDK selected
by `clients/windows/global.json`. From the repository root:

```powershell
pwsh -NoProfile -File clients/windows/packaging/build-msi.ps1 -HostPython python
```

The installer is written under `clients/windows/packaging/out`. The
`-ClientOnly` switch stages a Windows GUI and native client **without** a
Python runtime: it is a build check, not a complete distributable.

## Verify on Windows

- Run `dotnet run --project clients/windows/app.tests -c Release` and
  `dotnet run --project clients/windows/voice.tests -c Release`.
- Run `dotnet run --project clients/windows/session.tests -c Release -- "C:\Program Files\Freefall"`
  against a test installation. This starts the shipped components with
  a fake model, verifies the response and tests cancellation. The MSI CI
  workflow also checks wrong-proof rejection and uninstall on a clean runner.
- Run `Freefall.Desktop.exe --smoke-test` to construct the WPF views without
  starting a task, or `--render-ui C:\Temp\FreefallViews` to save synthetic
  previews. Compare light, dark and high-contrast at 100%, 150% and 200%.
- In a Windows test VM, use `tests/e2e_windows.rs` against its own fixture.
  Verify no password values, no capture outside the target, reference
  resolution, target-window closure, Esc twice and release of held input.
  Test microphone denied, missing speech language, a canceled phrase and
  speech Stop. Verify Ctrl+Space does nothing when disabled or in a dialog,
  leaves editable text on release when enabled, and leaves the draft alone
  on cancellation. Confirm Windows' microphone indicator goes away after
  release and test when Ctrl+Space is already used by another app.
- Test that exiting the UI ends both children; check that a new task does not
  reuse a model key, screen scope or provider consent from a different account.

For the handling of Windows elevation and distributing a ZIP as a complete
folder, [OpenSky’s public Windows guidance](https://github.com/saadkamal/opensky)
was a secondary behavioral reference. No OpenSky source or assets are bundled.
