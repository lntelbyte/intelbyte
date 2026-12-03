import { spawn } from 'child_process';
import { existsSync, readdirSync, mkdirSync } from 'fs';
import { basename, dirname, join } from 'path';
import { load, save } from '../../core/config.js';
import { ps, psAsync, psq } from './ps.js';

const FIRST_PORT = 9300;

function expand(p) {
  return p.replace(/%([^%]+)%/g, (_, v) => {
    if (process.env[v]) return process.env[v];
    const hit = Object.keys(process.env).find((k) => k.toLowerCase() === v.toLowerCase());
    return hit ? process.env[hit] : '';
  });
}
function firstExisting(paths) {
  for (const p of paths) {
    const full = expand(p);
    if (full && existsSync(full)) return full;
  }
  return null;
}

const KNOWN = [
  {
    key: 'chrome', label: 'Google Chrome', protocol: 'cdp', kind: 'browser',
    image: 'chrome.exe', chromium: 'chrome',
    paths: [
      '%ProgramFiles%\\Google\\Chrome\\Application\\chrome.exe',
      '%ProgramFiles(x86)%\\Google\\Chrome\\Application\\chrome.exe',
      '%LocalAppData%\\Google\\Chrome\\Application\\chrome.exe',
    ],
  },
  {
    key: 'brave', label: 'Brave', protocol: 'cdp', kind: 'browser',
    image: 'brave.exe', chromium: 'brave',
    paths: [
      '%ProgramFiles%\\BraveSoftware\\Brave-Browser\\Application\\brave.exe',
      '%ProgramFiles(x86)%\\BraveSoftware\\Brave-Browser\\Application\\brave.exe',
      '%LocalAppData%\\BraveSoftware\\Brave-Browser\\Application\\brave.exe',
    ],
  },
  {
    key: 'edge', label: 'Microsoft Edge', protocol: 'cdp', kind: 'browser',
    image: 'msedge.exe', chromium: 'edge',
    paths: [
      '%ProgramFiles(x86)%\\Microsoft\\Edge\\Application\\msedge.exe',
      '%ProgramFiles%\\Microsoft\\Edge\\Application\\msedge.exe',
    ],
  },
  {
    key: 'opera', label: 'Opera', protocol: 'cdp', kind: 'browser',
    image: 'opera.exe', chromium: 'opera',
    paths: [
      '%LocalAppData%\\Programs\\Opera GX\\opera.exe',
      '%LocalAppData%\\Programs\\Opera\\opera.exe',
      '%ProgramFiles%\\Opera\\opera.exe',
    ],
  },
  {
    key: 'vivaldi', label: 'Vivaldi', protocol: 'cdp', kind: 'browser',
    image: 'vivaldi.exe', chromium: 'vivaldi',
    paths: [
      '%LocalAppData%\\Vivaldi\\Application\\vivaldi.exe',
    ],
  },
  {
    key: 'chromium', label: 'Chromium', protocol: 'cdp', kind: 'browser',
    image: 'chromium.exe', chromium: 'chromium',
    paths: [
      '%LocalAppData%\\Chromium\\Application\\chromium.exe',
      '%ProgramFiles%\\Chromium\\Application\\chromium.exe',
    ],
  },
  {
    key: 'firefox', label: 'Firefox', protocol: 'bidi', kind: 'firefox',
    image: 'firefox.exe', chromium: null,
    paths: [
      '%ProgramFiles%\\Mozilla Firefox\\firefox.exe',
      '%ProgramFiles(x86)%\\Mozilla Firefox\\firefox.exe',
    ],
  },
  {
    key: 'discord', label: 'Discord', protocol: 'cdp', kind: 'discord',
    image: 'Discord.exe', processName: 'Discord.exe', chromium: null,
    paths: ['%LocalAppData%\\Discord\\Update.exe'],
  },
  {
    key: 'discordcanary', label: 'Discord Canary', protocol: 'cdp', kind: 'discord',
    image: 'DiscordCanary.exe', processName: 'DiscordCanary.exe', chromium: null,
    paths: ['%LocalAppData%\\DiscordCanary\\Update.exe'],
  },
];

const IGNORED_APPS = [
  'mullvad',
  'windhawk',
  'fxsound',
  'nvidia',
  'steam',
  'riot',
  'vanguard',
  'docker',
  'intelbyte',
  'utorrent',
];

// Tor Browser ships its own firefox.exe. It must NEVER get a debug port (that would
// let any local process drive it and de-anonymise the user), and it must not be
// mistaken for the real Firefox.
export function isTorBrowserPath(p) {
  const s = String(p || '');
  if (!s) return false;
  if (/[\\/]tor browser[\\/]/i.test(s) || /torbrowser/i.test(s)) return true;
  try {
    return /firefox\.exe$/i.test(s) && existsSync(join(dirname(s), 'TorBrowser'));
  } catch {
    return false;
  }
}

function isIgnoredApp(id, targetOrImage) {
  const s = (String(id || '') + ' ' + String(targetOrImage || '')).toLowerCase();
  return IGNORED_APPS.some((k) => s.includes(k));
}

const RUN_REG_KEY = 'HKCU:\\Software\\Microsoft\\Windows\\CurrentVersion\\Run';
const DISCORD_RUN_NAMES = {
  discord: 'Discord',
  discordcanary: 'DiscordCanary',
};

const BROWSER_IMAGES = {
  'chrome.exe': 'chrome',
  'chrome_proxy.exe': 'chrome',
  'brave.exe': 'brave',
  'msedge.exe': 'edge',
  'firefox.exe': 'firefox',
  'opera.exe': 'opera',
  'vivaldi.exe': 'vivaldi',
  'chromium.exe': 'chromium',
};

const PROG_IDS = {
  brave: ['BraveHTML', 'BraveFile'],
  chrome: ['ChromeHTML', 'ChromeBHTML', 'ChromeDHTML'],
  edge: ['MSEdgeHTM', 'MSEdgeBHTML', 'MSEdgePDF'],
  firefox: ['FirefoxHTML', 'FirefoxURL'],
  opera: ['OperaStable', 'OperaGXStable'],
  vivaldi: ['VivaldiHTM'],
  chromium: ['ChromiumHTM'],
};

const START_MENU_CLIENTS = {
  brave: 'Brave',
  chrome: 'Google Chrome',
  edge: 'Microsoft Edge',
  firefox: 'FIREFOX.EXE',
  opera: 'OperaStable',
  vivaldi: 'Vivaldi',
  chromium: 'Chromium',
};

const USER_SHORTCUT_NAME = {
  brave: 'Brave.lnk',
  chrome: 'Google Chrome.lnk',
  edge: 'Microsoft Edge.lnk',
  firefox: 'Firefox.lnk',
  opera: 'Opera.lnk',
  'opera-gx': 'Opera GX.lnk',
  vivaldi: 'Vivaldi.lnk',
  chromium: 'Chromium.lnk',
};

const EXTRA_SHORTCUTS = {
  brave: [
    '%ProgramData%\\Microsoft\\Windows\\Start Menu\\Programs\\Brave.lnk',
    '%AppData%\\Microsoft\\Windows\\Start Menu\\Programs\\Brave.lnk',
    '%UserProfile%\\Desktop\\Brave.lnk',
    '%AppData%\\Microsoft\\Internet Explorer\\Quick Launch\\User Pinned\\TaskBar\\Brave.lnk',
  ],
  chrome: [
    '%ProgramData%\\Microsoft\\Windows\\Start Menu\\Programs\\Google Chrome.lnk',
    '%AppData%\\Microsoft\\Windows\\Start Menu\\Programs\\Google Chrome.lnk',
    '%UserProfile%\\Desktop\\Google Chrome.lnk',
    '%AppData%\\Microsoft\\Internet Explorer\\Quick Launch\\User Pinned\\TaskBar\\Google Chrome.lnk',
  ],
  edge: [
    '%ProgramData%\\Microsoft\\Windows\\Start Menu\\Programs\\Microsoft Edge.lnk',
    '%AppData%\\Microsoft\\Windows\\Start Menu\\Programs\\Microsoft Edge.lnk',
    '%AppData%\\Microsoft\\Internet Explorer\\Quick Launch\\User Pinned\\TaskBar\\Microsoft Edge.lnk',
  ],
  firefox: [
    '%ProgramData%\\Microsoft\\Windows\\Start Menu\\Programs\\Firefox.lnk',
    '%AppData%\\Microsoft\\Windows\\Start Menu\\Programs\\Firefox.lnk',
    '%UserProfile%\\Desktop\\Firefox.lnk',
    '%AppData%\\Microsoft\\Internet Explorer\\Quick Launch\\User Pinned\\TaskBar\\Firefox.lnk',
  ],
  opera: [
    '%AppData%\\Microsoft\\Windows\\Start Menu\\Programs\\Opera.lnk',
    '%AppData%\\Microsoft\\Windows\\Start Menu\\Programs\\Opera GX.lnk',
    '%UserProfile%\\Desktop\\Opera.lnk',
    '%AppData%\\Microsoft\\Internet Explorer\\Quick Launch\\User Pinned\\TaskBar\\Opera.lnk',
  ],
  vivaldi: [
    '%AppData%\\Microsoft\\Windows\\Start Menu\\Programs\\Vivaldi.lnk',
    '%UserProfile%\\Desktop\\Vivaldi.lnk',
    '%AppData%\\Microsoft\\Internet Explorer\\Quick Launch\\User Pinned\\TaskBar\\Vivaldi.lnk',
  ],
  chromium: [
    '%AppData%\\Microsoft\\Windows\\Start Menu\\Programs\\Chromium.lnk',
    '%UserProfile%\\Desktop\\Chromium.lnk',
  ],
};

function shortcutRoots() {
  const appData = process.env.APPDATA || '';
  const pub = process.env.PUBLIC || 'C:\\Users\\Public';
  const home = process.env.USERPROFILE || '';
  return [
    join(appData, 'Microsoft', 'Windows', 'Start Menu', 'Programs'),
    'C:\\ProgramData\\Microsoft\\Windows\\Start Menu\\Programs',
    join(home, 'Desktop'),
    join(pub, 'Desktop'),
    join(appData, 'Microsoft', 'Internet Explorer', 'Quick Launch', 'User Pinned', 'TaskBar'),
    join(appData, 'Microsoft', 'Internet Explorer', 'Quick Launch', 'User Pinned', 'ImplicitAppShortcuts'),
  ];
}

function listLnkFiles() {
  const out = [];
  const walk = (dir, depth) => {
    if (depth > 8) return;
    let ents;
    try {
      ents = readdirSync(dir, { withFileTypes: true });
    } catch {
      return;
    }
    for (const e of ents) {
      const p = join(dir, e.name);
      if (e.isDirectory()) walk(p, depth + 1);
      else if (e.isFile() && e.name.toLowerCase().endsWith('.lnk')) out.push(p);
    }
  };
  for (const root of shortcutRoots()) {
    if (existsSync(root)) walk(root, 0);
  }
  return out;
}

function enumerateShortcuts() {
  const lnks = listLnkFiles();
  if (!lnks.length) return [];
  const list = lnks.map((p) => psq(p)).join(',');
  const script =
    `$sh = New-Object -ComObject WScript.Shell; ` +
    `$paths = @(${list}); ` +
    `foreach ($p in $paths) { ` +
      `try { ` +
        `$s = $sh.CreateShortcut($p); ` +
        `if (-not $s.TargetPath) { continue }; ` +
        `Write-Output ($p + [char]9 + $s.TargetPath + [char]9 + ([string]$s.Arguments)) ` +
      `} catch {} ` +
    `}`;
  let raw = '';
  try {
    raw = ps(script);
  } catch {
    return [];
  }
  if (!raw) return [];
  const rows = [];
  for (const line of raw.split(/\r?\n/)) {
    if (!line) continue;
    const i = line.indexOf('\t');
    if (i < 0) continue;
    const j = line.indexOf('\t', i + 1);
    if (j < 0) continue;
    rows.push({
      Lnk: line.slice(0, i),
      Target: line.slice(i + 1, j),
      Arguments: line.slice(j + 1),
    });
  }
  return rows;
}

function isElectron(exe) {
  const dir = dirname(exe);
  return (
    existsSync(join(dir, 'resources', 'app.asar')) ||
    existsSync(join(dir, '..', 'resources', 'app.asar'))
  );
}

function slugify(s) {
  return String(s).toLowerCase().replace(/\.exe$/, '').replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '');
}

export function discoverApps() {
  const shortcuts = enumerateShortcuts();
  const byId = new Map();

  const add = (rec) => {
    const prev = byId.get(rec.id);
    if (prev) {
      const seen = new Set(prev.shortcuts.map((s) => s.lnk.toLowerCase()));
      for (const s of rec.shortcuts) if (!seen.has(s.lnk.toLowerCase())) prev.shortcuts.push(s);
      return;
    }
    byId.set(rec.id, rec);
  };

  for (const k of KNOWN) {
    const exe = firstExisting(k.paths);
    if (!exe) continue;
    add({
      id: k.key,
      label: k.label,
      protocol: k.protocol,
      kind: k.kind,
      image: k.image,
      processName: k.processName || null,
      exe,
      launchArgs: k.kind === 'discord' ? ['--processStart', k.processName || 'Discord.exe'] : [],
      chromium: k.chromium || null,
      shortcuts: [],
    });
  }

  for (const sc of shortcuts) {
    const target = sc.Target;
    if (!target || !existsSync(target)) continue;
    const base = basename(target).toLowerCase();
    const args = sc.Arguments || '';

    let id = null;
    let rec = null;
    if (BROWSER_IMAGES[base]) {
      if (/https?:\/\//i.test(args)) continue;
      if (isTorBrowserPath(target)) continue;
      id = BROWSER_IMAGES[base];
      if (!byId.has(id)) {
        const k = KNOWN.find((x) => x.key === id);
        rec = k
          ? { id, label: k.label, protocol: k.protocol, kind: k.kind, image: k.image,
              processName: null, exe: target, launchArgs: [], chromium: k.chromium || null, shortcuts: [] }
          : { id, label: basename(target), protocol: id === 'firefox' ? 'bidi' : 'cdp',
              kind: id === 'firefox' ? 'firefox' : 'browser', image: basename(target),
              processName: null, exe: target, launchArgs: [], chromium: id === 'firefox' ? null : id, shortcuts: [] };
      }
    } else if ((base === 'update.exe' && /discordcanary\.exe/i.test(args)) || base === 'discordcanary.exe') {
      id = 'discordcanary';
      if (!byId.has(id)) {
        const k = KNOWN.find((x) => x.key === id);
        rec = {
          id,
          label: 'Discord Canary',
          protocol: 'cdp',
          kind: 'discord',
          image: 'DiscordCanary.exe',
          processName: 'DiscordCanary.exe',
          exe: (k && firstExisting(k.paths)) || target,
          launchArgs: ['--processStart', 'DiscordCanary.exe'],
          chromium: null,
          shortcuts: [],
        };
      }
    } else if ((base === 'update.exe' && /discord\.exe/i.test(args)) || base === 'discord.exe') {
      id = 'discord';
      if (!byId.has(id)) {
        const k = KNOWN.find((x) => x.key === id);
        rec = {
          id,
          label: 'Discord',
          protocol: 'cdp',
          kind: 'discord',
          image: 'Discord.exe',
          processName: 'Discord.exe',
          exe: (k && firstExisting(k.paths)) || target,
          launchArgs: ['--processStart', 'Discord.exe'],
          chromium: null,
          shortcuts: [],
        };
      }
    } else if (base.endsWith('.exe') && isElectron(target)) {
      id = slugify(basename(target));
      if (!id || isIgnoredApp(id, target)) continue;
      if (!byId.has(id)) {
        rec = { id, label: sc.Name || basename(target), protocol: 'cdp', kind: 'electron',
                image: basename(target), processName: null, exe: target, launchArgs: [], chromium: null, shortcuts: [] };
      }
    } else {
      continue;
    }

    if (isIgnoredApp(id, target)) continue;
    if (rec) add(rec);

    const app = byId.get(id);
    if (app) {
      const low = sc.Lnk.toLowerCase();
      if (!app.shortcuts.some((s) => s.lnk.toLowerCase() === low)) {
        app.shortcuts.push({ lnk: sc.Lnk, args });
      }
    }
  }

  return [...byId.values()];
}

export function stripDebug(args) {
  return String(args || '')
    .replace(/--process-start-args\s+"([^"]*)"/g, (_, inner) => {
      const cleaned = inner.replace(/--remote-debugging-port=\d+/g, '').replace(/\s{2,}/g, ' ').trim();
      return cleaned ? `--process-start-args "${cleaned}"` : '';
    })
    .replace(/--remote-debugging-port=\d+/g, '')
    .replace(/--remote-allow-origins=\*/g, '')
    .replace(/\s{2,}/g, ' ')
    .trim();
}

function debugArgs(app) {
  const flag = `--remote-debugging-port=${app.port}`;
  if (app.kind === 'discord') {
    return ['--process-start-args', `"${flag}"`];
  }
  if (app.kind === 'browser') {
    return [flag, '--remote-allow-origins=*'];
  }
  return [flag];
}

function injectDiscordProcessArgs(rawArgs, port) {
  const raw = String(rawArgs || '').trim();
  const flag = `--remote-debugging-port=${port}`;
  const cleaned = stripDebug(raw);
  if (/--process-start-args\s+"([^"]*)"/i.test(cleaned)) {
    return cleaned.replace(/--process-start-args\s+"([^"]*)"/i, (_, inner) => {
      const next = (inner.trim() + ' ' + flag).trim();
      return `--process-start-args "${next}"`;
    });
  }
  if (/--process-start-args\s+(\S+)/i.test(cleaned)) {
    return cleaned.replace(/--process-start-args\s+(\S+)/i, (_, inner) => {
      const next = (inner.trim() + ' ' + flag).trim();
      return `--process-start-args "${next}"`;
    });
  }
  return (cleaned + ' --process-start-args "' + flag + '"').trim();
}

export function mergeArgs(origArgs, app) {
  const flag = `--remote-debugging-port=${app.port}`;
  if (app.kind === 'discord') {
    if (String(origArgs || '').includes(flag)) return origArgs;
    return injectDiscordProcessArgs(origArgs, app.port);
  }
  if (String(origArgs || '').includes(flag)) return origArgs;
  const extra = debugArgs(app).join(' ');
  return (String(origArgs || '').trim() + ' ' + extra).trim();
}

function setShortcutArgs(lnk, args) {
  ps(
    `$sh = New-Object -ComObject WScript.Shell; ` +
      `$s = $sh.CreateShortcut(${psq(lnk)}); ` +
      `$s.Arguments = ${psq(args)}; ` +
      `$s.Save()`
  );
}

function addKnownShortcuts(app) {
  const extras = EXTRA_SHORTCUTS[app.id] || [];
  if (!app.shortcuts) app.shortcuts = [];
  for (const raw of extras) {
    const lnk = expand(raw);
    if (!lnk || !existsSync(lnk)) continue;
    const low = lnk.toLowerCase();
    if (!app.shortcuts.some((s) => s.lnk.toLowerCase() === low))
      app.shortcuts.push({ lnk, args: '' });
  }
}

function debugFlag(app) {
  const port = `--remote-debugging-port=${app.port}`;
  if (app.kind === 'browser') return port + ' --remote-allow-origins=*';
  return port;
}

function injectDebug(cmd, app) {
  const raw = String(cmd || '').trim();
  const flag = `--remote-debugging-port=${app.port}`;
  if (!raw) {
    const q = '"' + String(app.exe).replace(/"/g, '') + '"';
    return app.kind === 'browser' ? q + ' ' + debugFlag(app) + ' --single-argument %1' : q + ' ' + debugFlag(app) + ' -osint -url "%1"';
  }
  if (raw.includes(flag)) return raw;
  const m = raw.match(/^("[^"]+"|\S+)/);
  if (!m) return raw;
  return m[0] + ' ' + debugFlag(app) + raw.slice(m[0].length);
}

function readRegDefault(key) {
  try {
    const out = ps(
      `if (Test-Path -LiteralPath ${psq(key)}) { (Get-ItemProperty -LiteralPath ${psq(key)}).'(default)' }`
    );
    return (out || '').trim();
  } catch {
    return '';
  }
}

function writeRegDefault(key, value) {
  ps(
    `New-Item -Path ${psq(key)} -Force | Out-Null; ` +
      `Set-ItemProperty -Path ${psq(key)} -Name '(default)' -Value ${psq(value)}`
  );
}

function readRegNamed(key, name) {
  try {
    const out = ps(
      `if (Test-Path -LiteralPath ${psq(key)}) { ` +
        `$p = Get-ItemProperty -LiteralPath ${psq(key)} -Name ${psq(name)} -ErrorAction SilentlyContinue; ` +
        `if ($p) { $p.${name} } ` +
      `}`
    );
    return (out || '').trim();
  } catch {
    return '';
  }
}

function writeRegNamed(key, name, value) {
  ps(
    `New-Item -Path ${psq(key)} -Force | Out-Null; ` +
      `Set-ItemProperty -Path ${psq(key)} -Name ${psq(name)} -Value ${psq(value)}`
  );
}

function wireDiscordRunKey(app) {
  const valName = DISCORD_RUN_NAMES[app.id];
  if (!valName) return;
  const cur = readRegNamed(RUN_REG_KEY, valName);
  if (!cur) return;
  const next = injectDiscordProcessArgs(cur, app.port);
  if (next !== cur) {
    try { writeRegNamed(RUN_REG_KEY, valName, next); } catch {}
  }
}

function unwireDiscordRunKey(app) {
  const valName = DISCORD_RUN_NAMES[app.id];
  if (!valName) return;
  const cur = readRegNamed(RUN_REG_KEY, valName);
  if (!cur) return;
  const next = stripDebug(cur);
  if (next !== cur) {
    try { writeRegNamed(RUN_REG_KEY, valName, next); } catch {}
  }
}

function wireOpenCommand(app) {
  if (app.kind === 'discord') {
    wireDiscordRunKey(app);
    return;
  }
  if ((app.kind !== 'browser' && app.kind !== 'firefox') || !app.exe) return;
  for (const prog of PROG_IDS[app.id] || []) {
    const hkcu = 'HKCU:\\Software\\Classes\\' + prog + '\\shell\\open\\command';
    const hklm = 'HKLM:\\SOFTWARE\\Classes\\' + prog + '\\shell\\open\\command';
    const current = readRegDefault(hkcu) || readRegDefault(hklm);
    try { writeRegDefault(hkcu, injectDebug(current, app)); } catch {}
  }
  const smi = START_MENU_CLIENTS[app.id];
  if (smi) {
    const hkcu = 'HKCU:\\Software\\Clients\\StartMenuInternet\\' + smi + '\\shell\\open\\command';
    const hklm = 'HKLM:\\SOFTWARE\\Clients\\StartMenuInternet\\' + smi + '\\shell\\open\\command';
    const current = readRegDefault(hkcu) || readRegDefault(hklm);
    try { writeRegDefault(hkcu, injectDebug(current, app)); } catch {}
  }
  const exeName = basename(app.exe);
  if (exeName) {
    const hkcu = 'HKCU:\\Software\\Classes\\Applications\\' + exeName + '\\shell\\open\\command';
    const current = readRegDefault(hkcu) || ('"' + String(app.exe).replace(/"/g, '') + '" "%1"');
    try { writeRegDefault(hkcu, injectDebug(current, app)); } catch {}
  }
}

function unwireOpenCommand(app) {
  if (!app) return;
  if (app.kind === 'discord') {
    unwireDiscordRunKey(app);
    return;
  }
  if (app.kind !== 'browser' && app.kind !== 'firefox') return;
  for (const prog of PROG_IDS[app.id] || []) {
    try {
      ps(
        `Remove-Item -Path ${psq('HKCU:\\Software\\Classes\\' + prog)} -Recurse -Force -ErrorAction SilentlyContinue`
      );
    } catch {}
  }
  const smi = START_MENU_CLIENTS[app.id];
  if (smi) {
    try {
      ps(
        `Remove-Item -Path ${psq('HKCU:\\Software\\Clients\\StartMenuInternet\\' + smi)} -Recurse -Force -ErrorAction SilentlyContinue`
      );
    } catch {}
  }
}

function upsertUserShortcut(app) {
  const file = USER_SHORTCUT_NAME[app.id];
  if (!file || !app.exe) return;
  const dir = join(process.env.APPDATA || '', 'Microsoft', 'Windows', 'Start Menu', 'Programs');
  if (!dir) return;
  try { mkdirSync(dir, { recursive: true }); } catch {}
  const lnk = join(dir, file);
  const args = debugArgs(app).join(' ');
  try {
    ps(
      `$sh = New-Object -ComObject WScript.Shell; ` +
        `$s = $sh.CreateShortcut(${psq(lnk)}); ` +
        `$s.TargetPath = ${psq(app.exe)}; ` +
        `$s.WorkingDirectory = ${psq(dirname(app.exe))}; ` +
        `$s.Arguments = ${psq(args)}; ` +
        `$s.Save()`
    );
    const low = lnk.toLowerCase();
    if (!app.shortcuts) app.shortcuts = [];
    if (!app.shortcuts.some((s) => s.lnk.toLowerCase() === low))
      app.shortcuts.push({ lnk, origArgs: '' });
  } catch {}
}

// Undo any debug wiring that landed on Tor Browser and point the entry back at
// the real browser install (or drop the exe if there is none).
function repairTorBinding(app) {
  let changed = false;
  const keep = [];
  for (const s of app.shortcuts || []) {
    let target = '';
    try {
      target = ps(`$sh = New-Object -ComObject WScript.Shell; $sh.CreateShortcut(${psq(s.lnk)}).TargetPath`).trim();
    } catch {}
    if (/tor browser/i.test(s.lnk) || isTorBrowserPath(target)) {
      try { setShortcutArgs(s.lnk, s.origArgs || ''); } catch {}
      changed = true;
      continue;
    }
    keep.push(s);
  }
  if (changed) app.shortcuts = keep;
  if (isTorBrowserPath(app.exe)) {
    const k = KNOWN.find((x) => x.key === app.id);
    app.exe = (k && firstExisting(k.paths)) || '';
    changed = true;
  }
  return changed;
}

export function ensureLaunchWiring() {
  const cfg = load();
  const apps = cfg.apps || {};
  let dirty = false;

  for (const id of Object.keys(apps)) {
    const app = apps[id];
    if (isIgnoredApp(id, (app && (app.exe || app.image || app.label)) || '')) {
      delete apps[id];
      dirty = true;
      continue;
    }
    if (id === 'discordcanary' && app && app.kind !== 'discord') {
      const upd = firstExisting(['%LocalAppData%\\DiscordCanary\\Update.exe']);
      if (upd) {
        app.label = 'Discord Canary';
        app.kind = 'discord';
        app.image = 'DiscordCanary.exe';
        app.processName = 'DiscordCanary.exe';
        app.exe = upd;
        app.launchArgs = ['--processStart', 'DiscordCanary.exe'];
        dirty = true;
      }
    }
  }

  for (const [id, app] of Object.entries(apps)) {
    if (app.kind === 'discord') {
      app.id = id;
      wireDiscordRunKey(app);
      const prevArgsByLnk = new Map();
      for (const s of app.shortcuts || []) prevArgsByLnk.set(s.lnk.toLowerCase(), s.origArgs || '');
      const before = JSON.stringify(app.shortcuts || []);
      app.shortcuts = wireShortcuts(app, prevArgsByLnk);
      if (JSON.stringify(app.shortcuts || []) !== before) dirty = true;
      continue;
    }
    if (app.kind !== 'browser' && app.kind !== 'firefox') continue;
    app.id = id;
    if (repairTorBinding(app)) dirty = true;
    if (!app.exe) {
      delete apps[id];
      dirty = true;
      continue;
    }
    const before = JSON.stringify(app.shortcuts || []);
    addKnownShortcuts(app);
    upsertUserShortcut(app);
    wireOpenCommand(app);
    const prevArgsByLnk = new Map();
    for (const s of app.shortcuts || []) prevArgsByLnk.set(s.lnk.toLowerCase(), s.origArgs || '');
    app.shortcuts = wireShortcuts(app, prevArgsByLnk);
    if (JSON.stringify(app.shortcuts || []) !== before) dirty = true;
  }
  if (dirty) {
    cfg.apps = apps;
    save(cfg);
  }
}

export function wireShortcuts(app, prevArgsByLnk = new Map()) {
  const wired = [];
  for (const sc of app.shortcuts || []) {
    const key = sc.lnk.toLowerCase();
    const pristine = prevArgsByLnk.has(key) ? prevArgsByLnk.get(key) : stripDebug(sc.args);
    const newArgs = mergeArgs(pristine, app);
    try {
      setShortcutArgs(sc.lnk, newArgs);
      wired.push({ lnk: sc.lnk, origArgs: pristine });
    } catch {}
  }
  return wired;
}

export function unwireShortcuts(registry) {
  const restored = [];
  for (const [id, app] of Object.entries(registry || {})) {
    unwireOpenCommand({ ...app, id });
    for (const sc of app.shortcuts || []) {
      try {
        setShortcutArgs(sc.lnk, sc.origArgs || '');
        restored.push(sc.lnk);
      } catch {}
    }
  }
  return restored;
}

export function setupApps() {
  const cfg = load();
  const prev = cfg.apps || {};
  const found = discoverApps();

  const usedPorts = new Set(Object.values(prev).map((a) => a.port));
  let nextPort = FIRST_PORT;
  const takePort = () => {
    while (usedPorts.has(nextPort)) nextPort++;
    usedPorts.add(nextPort);
    return nextPort;
  };

  const prevArgsByLnk = new Map();
  for (const a of Object.values(prev)) {
    for (const s of a.shortcuts || []) prevArgsByLnk.set(s.lnk.toLowerCase(), s.origArgs || '');
  }

  const apps = {};
  for (const f of found) {
    const old = prev[f.id];
    const app = {
      label: f.label,
      protocol: f.protocol,
      kind: f.kind,
      image: f.image,
      processName: f.processName || null,
      exe: f.exe,
      launchArgs: f.launchArgs || [],
      chromium: f.chromium || null,
      port: old ? old.port : takePort(),
      shortcuts: [...(f.shortcuts || [])],
    };
    addKnownShortcuts({ ...app, id: f.id });
    upsertUserShortcut({ ...app, id: f.id });
    app.shortcuts = wireShortcuts({ ...app, id: f.id }, prevArgsByLnk);
    wireOpenCommand({ ...app, id: f.id });
    apps[f.id] = app;
  }
  const removedIds = Object.keys(prev).filter((id) => !apps[id]);
  cfg.apps = apps;
  save(cfg);
  return { apps, removedIds };
}

export function runAppArgv(id, extra = []) {
  const cfg = load();
  const app = (cfg.apps || {})[id];
  if (!app) return null;
  if (app.kind === 'discord') {
    const proc = app.processName || (id === 'discordcanary' ? 'DiscordCanary.exe' : 'Discord.exe');
    const inner = [...extra, `--remote-debugging-port=${app.port}`].filter(Boolean).join(' ');
    return [app.exe, '--processStart', proc, '--process-start-args', inner];
  }
  const flags = [`--remote-debugging-port=${app.port}`];
  if (app.kind === 'browser') flags.push('--remote-allow-origins=*');
  return [app.exe, ...flags, ...extra];
}

export async function runApp(id, extra = []) {
  const cfg = load();
  const app = (cfg.apps || {})[id];
  if (!app) return false;
  if (app.chromium && cfg.scrubAddressBar) {
    try {
      const { scrubChromium, isBrowserRunning } = await import('./chromium.js');
      if (!isBrowserRunning(app.chromium)) await scrubChromium(cfg, app.chromium);
    } catch {}
  }
  const argv = runAppArgv(id, extra);
  if (!argv) return false;
  try {
    const child = spawn(argv[0], argv.slice(1), {
      detached: true,
      stdio: 'ignore',
      windowsHide: true,
    });
    child.unref();
    return true;
  } catch {
    return false;
  }
}

// Browsers are matched by full exe path so a same-named binary elsewhere
// (e.g. Tor Browser's firefox.exe) is never treated as this app.
function pathFilter(app) {
  if ((app.kind !== 'browser' && app.kind !== 'firefox') || !app.exe) return '';
  const exe = String(app.exe).replace(/'/g, "''");
  return `$p = @($p | Where-Object { $_.ExecutablePath -and $_.ExecutablePath -ieq '${exe}' }); `;
}

export async function inspectAppState(app) {
  const image = String(app.image || '').replace(/'/g, '');
  const script =
    `$p = @(Get-CimInstance Win32_Process -Filter "Name='${image}'" -ErrorAction SilentlyContinue); ` +
    pathFilter(app) +
    `if ($p.Count -eq 0) { 'stopped' } ` +
    `elseif ($p | Where-Object { $_.CommandLine -like '*remote-debugging-port=${app.port}*' }) { 'protected' } ` +
    `else { 'unprotected' }`;
  try {
    const out = (await psAsync(script)).trim();
    if (out === 'protected' || out === 'unprotected' || out === 'stopped') return out;
    return 'stopped';
  } catch {
    return 'stopped';
  }
}

async function hasCommandLineFlag(app, flag) {
  const image = String(app.image || '').replace(/'/g, '');
  const script =
    `$p = @(Get-CimInstance Win32_Process -Filter "Name='${image}'" -ErrorAction SilentlyContinue); ` +
    `if ($p | Where-Object { $_.CommandLine -like '*${flag}*' }) { '1' } else { '0' }`;
  try {
    return (await psAsync(script)).trim() === '1';
  } catch {
    return false;
  }
}

export async function runningUnprotected(id, app) {
  return (await inspectAppState(app)) === 'unprotected';
}

export async function killApp(app) {
  const image = String(app.image || '').replace(/'/g, '');
  if (!image) return;
  const name = image.replace(/\.exe$/i, '');
  if ((app.kind === 'browser' || app.kind === 'firefox') && app.exe) {
    // Close only THIS browser install (never Tor Browser or another copy):
    // polite close first so the session is saved, then force by PID.
    const sel =
      `$p = @(Get-CimInstance Win32_Process -Filter "Name='${image}'" -ErrorAction SilentlyContinue); ` +
      pathFilter(app);
    await psAsync(sel + `$p | ForEach-Object { taskkill /PID $_.ProcessId | Out-Null }`).catch(() => {});
    if (await waitUntilStopped(app, 2500)) return;
    await psAsync(sel + `$p | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }`).catch(() => {});
    return;
  }
  await psAsync(
    `taskkill /F /IM ${image} /T | Out-Null; ` +
      `Get-Process -Name ${psq(name)} -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue`
  ).catch(() => {});
}

async function waitUntilStopped(app, maxMs = 12000) {
  const deadline = Date.now() + maxMs;
  while (Date.now() < deadline) {
    if ((await inspectAppState(app)) === 'stopped') return true;
    await new Promise((r) => setTimeout(r, 350));
  }
  return (await inspectAppState(app)) === 'stopped';
}

export async function relaunchApp(id, opts = {}) {
  const cfg = load();
  const app = (cfg.apps || {})[id];
  if (!app) return false;
  let extra = Array.isArray(opts.extra) ? [...opts.extra] : [];
  if (app.kind === 'discord' && !extra.includes('--start-inactive')) {
    const wasInactive = opts.inactive || (await hasCommandLineFlag(app, '--start-inactive'));
    if (wasInactive) extra.push('--start-inactive');
  } else if (app.kind === 'browser' && opts.restoreSession !== false && !extra.includes('--restore-last-session')) {
    extra.push('--restore-last-session');
  }
  await killApp(app);
  await waitUntilStopped(app);
  const settle = app.kind === 'browser' ? 2800 : 1200;
  await new Promise((r) => setTimeout(r, settle));
  return runApp(id, extra);
}

// The browser's main process (the one without --type=): how long ago it started, whether it carries our
// debug port, whether it shows any window, and its exact command line. Used to catch browsers the user
// opened through a path we could not wire (all-users desktop / Start menu shortcuts need admin, Windows
// "restart apps", other programs launching it, Brave/Chrome background mode).
export async function browserLaunchInfo(app) {
  const image = String(app.image || '').replace(/'/g, '');
  if (!image) return null;
  const script =
    `$p = @(Get-CimInstance Win32_Process -Filter "Name='${image}'" -ErrorAction SilentlyContinue); ` +
    pathFilter(app) +
    `$m = $p | Where-Object { $_.CommandLine -and $_.CommandLine -notmatch '--type=' } | Sort-Object CreationDate | Select-Object -First 1; ` +
    `if (-not $m) { '' } else { ` +
    `$win = [bool](Get-Process -Id @($p | ForEach-Object { $_.ProcessId }) -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 }); ` +
    `[pscustomobject]@{ pid = $m.ProcessId; age = [int]((Get-Date) - $m.CreationDate).TotalMilliseconds; ` +
    `flag = [bool]($m.CommandLine -like '*remote-debugging-port=${app.port}*'); win = $win; cmd = [string]$m.CommandLine } | ConvertTo-Json -Compress }`;
  try {
    const out = (await psAsync(script)).trim();
    return out ? JSON.parse(out) : null;
  } catch {
    return null;
  }
}

// Everything after the exe path, verbatim (keeps the URL / profile / --source-shortcut-location the user opened with).
function argsAfterExe(cmd) {
  const s = String(cmd || '').trim();
  if (!s) return '';
  if (s[0] === '"') {
    const end = s.indexOf('"', 1);
    return end < 0 ? '' : s.slice(end + 1).trim();
  }
  const sp = s.search(/\s/);
  return sp < 0 ? '' : s.slice(sp + 1).trim();
}

// Close a browser that is running without our port and start it again exactly as the user opened it, plus the
// port. Only called when nothing can be lost: it was opened seconds ago, or it has no window at all (background).
export async function reopenBrowserWithPort(id, info, opts = {}) {
  const cfg = load();
  const app = (cfg.apps || {})[id];
  if (!app || app.kind !== 'browser' || !app.exe || !info) return false;
  let args = argsAfterExe(info.cmd)
    .replace(/--remote-debugging-port=\d+/g, '')
    .replace(/--remote-allow-origins=\S+/g, '')
    .replace(/\s{2,}/g, ' ')
    .trim();
  const flags = [`--remote-debugging-port=${app.port}`, '--remote-allow-origins=*'];
  if (opts.background && !/--no-startup-window/.test(args)) flags.unshift('--no-startup-window');
  // Chromium wants switches before the --single-argument <url> tail, so put ours first.
  const raw = [flags.join(' '), args].filter(Boolean).join(' ');
  await killApp(app);
  await waitUntilStopped(app, 8000);
  await new Promise((r) => setTimeout(r, 700));
  try {
    const child = spawn(app.exe, [raw], {
      // verbatim args keep the user's original quoting; argv0 must then carry its own quotes (path has spaces)
      argv0: `"${app.exe}"`,
      detached: true,
      stdio: 'ignore',
      windowsHide: false,
      windowsVerbatimArguments: true,
    });
    child.unref();
    return true;
  } catch {
    return false;
  }
}

// Browsers are never force-restarted automatically (tabs would be lost), so the
// UI is told which ones are open without protection and offers a one-click reopen.
export async function listUnprotectedBrowsers() {
  const cfg = load();
  const out = [];
  for (const [id, app] of Object.entries(cfg.apps || {})) {
    if (app.kind !== 'browser' && app.kind !== 'firefox') continue;
    if ((await inspectAppState(app)) === 'unprotected') out.push(id);
  }
  return out;
}

export async function relaunchUnprotectedApps() {
  const cfg = load();
  const apps = cfg.apps || {};
  const relaunched = [];
  for (const [id, app] of Object.entries(apps)) {
    if (app.kind === 'browser' || app.kind === 'firefox') continue;
    const state = await inspectAppState(app);
    if (state !== 'unprotected') continue;
    if (await relaunchApp(id, { inactive: app.kind === 'discord' })) relaunched.push(app.label);
  }
  return relaunched;
}
