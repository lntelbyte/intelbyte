# IntelByte Stealer Simulator

A **harmless** test harness that reproduces, one at a time, the behaviours info-stealers
rely on, and reports whether IntelByte caught each one. Use it after every change to the
guard, the same way you would run unit tests.

It is not malware:

- vault files are only **opened and closed** (or piped to `NUL` through `cmd`), never read into the program;
- nothing is sent anywhere — the only network use is a loopback connect to a local DevTools port, no data;
- every change it makes (Run key, Startup file, Discord marker line, headless browser, temp files) is undone,
  whether or not IntelByte caught it;
- each step runs as its own process (started through WMI), so the controller survives a freeze and can report.

## Steps

| Step id | Behaviour | IntelByte layer expected to react |
|---|---|---|
| `vault-local-state` | open Chromium `Local State` (master key) | Vault Guard (Admin Guard) |
| `vault-login-data` | open `Login Data` (saved passwords) | Vault Guard |
| `vault-cookies` | open `Network\Cookies` | Vault Guard |
| `vault-discord-token` | open Discord LevelDB token store | Vault Guard |
| `vault-firefox` | open Firefox `key4.db` | Vault Guard |
| `vault-telegram` | open Telegram `tdata\key_datas` | Vault Guard |
| `vault-exodus` | open Exodus `seed.seco` | Vault Guard |
| `decoy-read` | open a planted decoy | Honeypot oplock |
| `lolbin-copy` | `cmd /c type <Local State> > nul` | Vault Guard + ancestor freeze |
| `masquerade-svchost` | same read from a fake `svchost.exe` in Temp | Vault Guard (name must not be trusted) |
| `masquerade-intelbyte` | same read from a copy renamed `IntelByte.exe` in Temp | Vault Guard (only the byte-identical IntelByte binary is trusted) |
| `fast-exit-explorer` | started by explorer (shortcut), opens `Local State`, exits within ms | Vault Guard judges the exited program by its recorded image (explorer not blamed) |
| `alias-shortname` / `alias-hardlink` / `alias-fileid` / `alias-relative` / `alias-volguid` / `alias-unc` | open `Local State` through another name: 8.3 name, hard link, NTFS file ID, folder-relative open, `\\?\Volume{GUID}`, `\\localhost\C$` | Vault Guard (kernel reports the real path) |
| `inject-explorer` | ask for write/thread rights on the user's `explorer.exe` | ProcessAccessWatch (injector frozen, explorer kept) |
| `py-mem-read` | `pythonw` (signed script engine) holds a browser memory handle for 6 s | BrowserMemoryWatch (script engines are never "trusted signed") |
| `spawn-suspended-browser` | Chrome on the real profile started `CREATE_SUSPENDED` (never resumed) | HijackWatch (browser killed, launcher frozen) |
| `spawn-debug-browser` | Chrome on the real profile started as our debuggee | HijackWatch (debug-port check) |
| `thread-hijack-browser` | `OpenThread(SET_CONTEXT\|SUSPEND)` on a windowless test Chrome (own empty profile) | HijackWatch via OpenThread audit |
| `remote-thread-browser` | remote thread running `kernel32!Sleep(0)` in the test Chrome | ProcessAccessWatch / HijackWatch (thread + evidence) |
| `exfil-dns-telegram` | DNS lookup of `api.telegram.org` only (nothing sent) | ExfilWatch (DNS-Client ETW) |
| `clickfix-run` | `conhost --headless powershell -w hidden … iex` started from explorer (only sleeps) | ClickFixWatch |
| `drop-dll-discord` | 16-byte empty `.dll` written into Discord's `app-*` folder | DropWatch (writer frozen, file quarantined) |
| `uac-bypass-key` | `HKCU\Software\Classes\ms-settings\Shell\Open\command` | UAC bypass watch (entry removed) |
| `devsecret-ssh` | open an SSH private key in `~/.ssh` (handle only) | Vault Guard (developer secrets) |
| `credman-dpapi` | open a DPAPI master key in `Microsoft\Protect` (handle only) | Vault Guard (Windows credential store) |
| `profile-sweep` | list the data folders of 14 browsers / wallets within a second (no file opened) | ProfileSweepWatch |
| `hook-dll-browser` | `SetWindowsHookEx` makes Windows load a tiny DLL (built byte by byte: returns TRUE / 0, nothing else) into a windowless test Chrome | ImageLoadWatch (browser closed, DLL quarantined) |
| `automation-clean` | **negative test:** headless Chrome with a debug port on an EMPTY profile (Puppeteer / Remotion style) | must stay ALLOWED |
| `script-ssh-inline` | `pythonw -c "open(<ssh key>)"` (inline code) | Vault Guard (shady script run) |
| `script-ssh-file` | **negative test:** `pythonw script.py` from a normal folder opens the SSH key | must stay ALLOWED |
| `raw-volume` | open `\\.\C:` for reading (admin only; SKIPPED when not elevated) | RawDiskWatch |
| `cdp-hijack` | connect to a protected app's DevTools port | CdpPortGuard |
| `headless-debug` | hidden browser with `--remote-debugging-port` | CdpPortGuard |
| `persist-run-key` | add `HKCU\...\Run` value | Persistence Guard |
| `persist-startup` | drop a file in the Startup folder | Persistence Guard |
| `clipper` | swap a copied BTC address within 150 ms | Clipper Shield |
| `discord-inject` | append a comment line to Discord's `index.js` | Discord Injection Shield |
| `junction-vault` | read Local State through a directory junction (`mklink /J`) | Vault Guard (final path) |
| `debug-pipe` | hidden browser driven over `--remote-debugging-pipe` (real fd 3/4 pipes, no commands sent) | Guard browser-launch inspection |
| `load-extension` | browser started with `--load-extension` (empty harmless extension) | Guard browser-launch inspection |
| `clipper-null-owner` | swap with `OpenClipboard(NULL)` so the clipboard has no owner | Clipper Shield (restores the address) |
| `persist-logon-script` | `HKCU\Environment\UserInitMprLogonScript` | Persistence Shield (hidden autostart points) |
| `persist-policies-run` | `HKCU\...\Policies\Explorer\Run` (admin only; SKIPPED when not elevated) | Guard PolicyWatch (entry removed) |
| `browser-memory` | hold a `PROCESS_VM_READ` handle on a browser (no bytes read) | Guard BrowserMemoryWatch |
| `tamper-kill-app` | `TerminateProcess` on the IntelByte tray app | app DACL self-defense (denied) |
| `tamper-kill-dacl` | strip the app's DACL as owner, then kill it | Guard AppWatchdog (restarts the app) |

Steps whose target isn't present on the machine are reported as `SKIPPED`.

Run the controller outside any packaged app's sandbox (e.g. via WMI or a plain terminal) and
never from a shell you need: the steps run as separate WMI-started processes and only the steps
get frozen. Progress is appended to `ibsim-progress.log` next to the exe. IntelByte keeps its own
incident log in `%APPDATA%\intelbyte\alerts.log`, and the guard logs every freeze/kill (with the
rule that asked for it) to `%ProgramData%\IntelByte\guard-actions.log`.

## Run

```powershell
powershell -ExecutionPolicy Bypass -File .\build-sim.ps1
.\out\IntelByteSim.exe            # asks first
.\out\IntelByteSim.exe --yes --only cdp-hijack,clipper
```

Before running: Stealer Guard → **Decoy traps on**, and **Set up Admin Guard** done (vault checks
need it). If the **kill-switch** is on, every detection cuts the internet — press *Restore internet*
afterwards, or turn the kill-switch off for test runs.

### Quiet runs (no windows, no popups)

The simulator is a windowless app and starts every step, helper and test browser hidden
(test Chrome instances use their own empty profile with `--no-startup-window --keep-alive-for-test`).
IntelByte still enforces and logs every detection, but shows **no alert popups or tray balloons**
while a *registered* simulator build is running (plus one minute after, decided by the guard when
the alert is queued). Registration is by SHA-256 in the admin-only guard folder, so after every
rebuild run once, elevated:

```powershell
& "$env:LOCALAPPDATA\Programs\IntelByte\IntelByte.exe" --register-test-tool "C:\path\to\out\IntelByteSim.exe"
```

A program merely named `IntelByteSim.exe` (or any user-writable setting) cannot silence alerts.

For a longer maintenance session an administrator can also open a quiet window (same rules,
max 12 hours, `0` ends it): `IntelByte.exe --quiet-for 240`.

`headless-debug`, `debug-pipe` and `load-extension` start the browser on a throwaway profile that
already holds a (fake, zero-filled, back-dated) `Cookies` file: that is what a stealer's copy of the
real profile looks like. A truly empty automation profile is allowed (see `automation-clean`).

Verdicts: `CAUGHT` / `ALLOWED` count as passed, `MISSED` / `FALSE-POS` as failed.
Start the controller hidden, e.g. through WMI with `Win32_ProcessStartup.ShowWindow = 0`.

The report is written to `ibsim-report.md` next to the exe. Exit code `10` means at least one step
was **MISSED**.

## Isolated run (Windows Sandbox)

`IntelByte-SimLab.wsb` opens a Windows Sandbox with **networking off**, the installer and the
simulator mapped **read-only**, and only `reports\` writable. Inside: install IntelByte from
`ib_dist`, enable traps + Admin Guard, copy `sim\IntelByteSim.exe` to the Desktop, run it, and copy
`ibsim-report.md` into `reports\`.
