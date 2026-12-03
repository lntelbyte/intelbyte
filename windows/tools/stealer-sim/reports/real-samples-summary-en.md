# IntelByte vs. real infostealers: test summary (Nov 2026)

## Setup
- Live samples from MalwareBazaar, 1–14 days old.
- Isolated lab: Windows Sandbox and a real Hyper-V Windows 10 VM.
- Internet only through a VPN; home network blocked.
- Fake but realistic victim data: Chrome/Edge/Brave/Firefox passwords and cookies, Discord token, Telegram session, Exodus and MetaMask wallets.
- Each sample ran twice: **without** IntelByte, then **with** IntelByte, from the same clean snapshot.

## Results: every sample that stole data was stopped

| Stealer | Without IntelByte | With IntelByte |
|---|---|---|
| **Lumma** | Read 21 password/wallet files, sent ~200 KB | Frozen 0.04 s after the first file, internet cut |
| **ACR Stealer / Amatera** | Read 20 files via a hidden Edge, sent ~200 KB | Frozen 22 s before it reached any password file |
| **PureLogs** | Read 23 files via hidden Chrome/Edge, sent ~99 KB | Frozen in 0.08 s, **0 bytes** sent |
| **MassLogger** (×2) | Sent stolen passwords over Telegram | Frozen in ~0.2 s, **0 bytes** sent |
| **AgentTesla** (×3) | Read browser passwords | Frozen before touching any file |
| **SalatStealer** | Read 21 files, sent ~85 KB | Caught installing persistence, 0 files read |
| **Vidar** (×4) | Contacted its server, loaded decryption libraries, probed 30+ browser folders | Frozen at that probe (6–8 s); only the first handshake left |

## Limits
- **Vidar:** its servers never gave our test victim a full stealing task, so a complete theft was never observed. IntelByte stopped its real behavior (the browser probe).
- **RedLine:** could not be tested. No RedLine server has been active worldwide since the 2024 law-enforcement takedown.
- **What IntelByte does not stop:** system info and screenshots that a stealer sends *before* it touches passwords. Lumma sent ~430 KB of this before being caught. IntelByte stops theft of passwords, cookies, wallets and sessions.
- **Sample size:** 13 stealer samples across 7 families, plus 4 Vidar runs. This shows IntelByte works against live malware; it is not a detection-rate percentage.
