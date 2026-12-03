<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset=".github/assets/banner-dark.png">
    <img alt="IntelByte" src=".github/assets/banner-light.png" width="100%">
  </picture>
</p>

<p align="center">
  <a href="https://github.com/lntelbyte/intelbyte/releases/latest/download/IntelByte-Setup.exe"><b>Download for Windows</b></a>
  &nbsp;·&nbsp;
  <a href="https://github.com/lntelbyte/intelbyte/releases">Release notes</a>
  &nbsp;·&nbsp;
  <a href="https://intelbyte.cc">intelbyte.cc</a>
  &nbsp;·&nbsp;
  <a href="https://discord.gg/intelbyte">Discord</a>
</p>

<!-- Tutorial video goes here. -->

> [!IMPORTANT]
> **Your antivirus will probably flag IntelByte and delete it.** That is a false
> positive. IntelByte watches every program's file access, freezes processes and
> cuts the internet, which is exactly what antivirus engines look for. The
> installer isn't code-signed yet either. Do this before you install:
>
> 1. **Windows Security → Virus & threat protection → Manage settings →** turn
>    **Real-time protection** off. Other antivirus apps have the same switch.
> 2. Download and run **IntelByte-Setup.exe**.
> 3. On the same page, under **Exclusions → Add an exclusion → Folder**, add
>    `%LOCALAPPDATA%\Programs\IntelByte` and `C:\Program Files\IntelByte`.
> 4. Turn **Real-time protection** back on.
>
> With the exclusions in place, your antivirus and IntelByte run side by side
> without fighting.

## What it is

Infostealers are the malware behind most stolen Discord accounts, hijacked
sessions and emptied wallets. They run for a few seconds, copy your browser
passwords, cookies and tokens, send them out and disappear.

IntelByte watches the files those programs go for. The moment an unknown program
opens one, IntelByte freezes it and cuts its internet. Then it asks you what to do.

It also hides your email and phone number on screen while you stream.

**Why it catches what antivirus misses.** An antivirus mostly looks for malware
it already knows. A stealer released this morning isn't on any list yet. IntelByte
doesn't need a list: it watches what a program *does* to your secrets, so a
brand-new stealer is stopped just like an old one. The samples in our tests were
1 to 14 days old.

**Light.** The guard runs in the background on about 35 MB of RAM
and next to no CPU. It has no scans and no signature downloads to slow your PC down.

## How the guard works

1. **It knows what matters.** IntelByte maps where your real secrets live: browser
   logins and cookies, Discord, Telegram, Steam, password managers, crypto wallets
   and developer keys.
2. **It knows who belongs there.** Your browser reading its own cookies is normal.
   Windows, your antivirus and signed apps you installed are left alone.
3. **Anything else is stopped on the spot.** An unknown program that touches those
   files is frozen within milliseconds, before it can send anything. The internet
   is cut until you decide.
4. **You decide.** A full-screen alert shows the program, its folder and what it
   tried to read. Choose **Kill Process**, **Open Folder** or **Restore Internet**.

Nothing is deleted behind your back, and nothing runs in the cloud. The only thing
IntelByte asks the internet is whether a new version is out on this page.

## What it protects

| | |
|---|---|
| **Browsers** | Chrome, Edge, Brave, Opera / Opera GX, Vivaldi, Yandex, Firefox: passwords, cookies, autofill |
| **Accounts** | Discord tokens, Telegram sessions, Steam, Thunderbird, FileZilla, NordVPN, Bitwarden, Windows Credential Manager |
| **Crypto** | Exodus, Electrum, Atomic, Coinomi, Guarda, Ledger Live, Wasabi, Bitcoin Core; MetaMask, Coinbase, Rabby, Ronin and Trust Wallet extensions |
| **Developer keys** | SSH private keys, AWS / Azure / Kubernetes / Docker credentials, Git and GitHub CLI tokens |
| **Clipboard** | A copied wallet address swapped for someone else's is caught and flagged |
| **Startup** | New autostart entries, scheduled tasks and silent admin tricks (UAC bypass) are removed |
| **Sessions** | A program taking over your logged-in browser through its debug port is stopped |
| **Files** | Canary files in Desktop, Documents and Pictures warn you if something starts encrypting |

## Tested against real stealers

In November 2026 we ran live infostealer samples (1 to 14 days old) in an isolated
Windows VM with realistic fake data in it. Every sample ran twice: once without
IntelByte, once with it, from the same clean snapshot.

| Stealer | Without IntelByte | With IntelByte |
|---|---|---|
| Lumma | Read 21 password and wallet files, sent ~200 KB | Frozen 0.04 s after the first file |
| PureLogs | Read 23 files through a hidden browser | Frozen in 0.08 s, 0 bytes sent |
| ACR / Amatera | Read 20 files through a hidden Edge | Frozen before it reached any password file |
| MassLogger ×2 | Sent passwords over Telegram | Frozen in ~0.2 s, 0 bytes sent |
| AgentTesla ×3 | Read browser passwords | Frozen before touching any file |
| SalatStealer | Read 21 files, sent ~85 KB | Caught installing itself at startup, 0 files read |
| Vidar ×4 | Probed 30+ browser folders | Frozen at that probe, 6 to 8 s in |

**What this does not cover:** system info and screenshots a stealer grabs *before*
it goes for your files can still leave. RedLine could not be tested because none
of its servers have been live since the 2024 takedown. This is 13 samples across
7 families plus 4 Vidar runs, not a detection-rate percentage.

**Keep your antivirus on**, with the exclusions from the note at the top.
IntelByte is built to sit next to it and catch what gets past it.

## Stream privacy

Add an email, phone number or name once. While you stream or share your screen,
everyone else sees a fake in its place: in Discord, Chrome, Brave, Edge, Firefox
and any Electron app. No extensions, nothing changed inside the apps.

| You add | You still type and use | Your stream shows |
|---|---|---|
| `you@example.com` | `you@example.com` | `k7f3qz@example.com` |
| `+90 555 111 22 33` | `+90 555 111 22 33` | `+90 312 908 44 61` |
| `Jane Doe` | `Jane Doe` | `Mkxw Rce` |

A phone number is caught in every format (`5551112233`, `(555) 111 2233`,
`***********2233` …). It only changes what is drawn on screen, so treat it as
stream hygiene, not encryption.

## Install

1. Follow the antivirus note at the top of this page first.
2. Download [**IntelByte-Setup.exe**](https://github.com/lntelbyte/intelbyte/releases/latest/download/IntelByte-Setup.exe).
3. Run it. Nothing else to install. Windows asks once for admin rights so the
   guard can see which program opens which file.
4. Open IntelByte and press **ON**. It starts with Windows and lives in the tray.

Updates install themselves when a new release is published here.

If SmartScreen says *"Windows protected your PC"*, click **More info → Run
anyway**. The installer isn't code-signed yet, which is the only reason
for that warning.

## Repository

| Folder | What's in it |
|---|---|
| [`windows/launcher`](./windows/launcher) | The app and the Stealer Guard (C#, .NET Framework, no extra dependencies) |
| [`windows/src`](./windows/src) | The screen-privacy engine (Node.js) |
| [`windows/installer`](./windows/installer) | `IntelByte-Setup.exe` |
| [`windows/tools/stealer-sim`](./windows/tools/stealer-sim) | A harmless stealer simulator we use to test every build |
| [`linux`](./linux) | Screen privacy for Linux (terminal) |

Build the Windows installer yourself:

```powershell
cd windows
npm ci
powershell -ExecutionPolicy Bypass -File scripts/build-installer.ps1
```

The result is `windows/dist/IntelByte-Setup.exe`.

MIT licensed.
