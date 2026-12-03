import {
  writeFileSync,
  readFileSync,
  existsSync,
  mkdirSync,
  unlinkSync,
  appendFileSync,
} from 'fs';
import { spawn } from 'child_process';
import { dirname, join } from 'path';
import { fileURLToPath } from 'url';
import { load, configDir } from './core/config.js';
import { ps, psq } from './platform/windows/ps.js';
import { setTimeout as sleep } from 'timers/promises';
import { c, ok, info, warn, err, title, line } from './core/ui.js';

export function appRoot() {
  if (process.env.INTELBYTE_APP_ROOT) return process.env.INTELBYTE_APP_ROOT;
  if (process.pkg) return dirname(process.execPath);
  return dirname(dirname(fileURLToPath(import.meta.url)));
}

export function nodeExe() {
  return process.env.INTELBYTE_NODE || process.execPath;
}

export function binJs() {
  return join(appRoot(), 'bin', 'intelbyte.js');
}

export function trayScript() {
  return join(appRoot(), 'scripts', 'intelbyte-tray.ps1');
}

const REPO_ROOT = appRoot();
const BIN_JS = binJs();
const NODE_EXE = nodeExe();

const DIR = configDir();
const PID_FILE = join(DIR, 'shield.pid');
const STATUS_FILE = join(DIR, 'status.json');
const LOG_FILE = join(DIR, 'shield.log');
const PAUSE_FLAG = join(DIR, 'paused.flag');
const VBS_FILE = join(DIR, 'run-hidden.vbs');

const STARTUP_DIR = join(
  process.env.APPDATA || '',
  'Microsoft',
  'Windows',
  'Start Menu',
  'Programs',
  'Startup'
);
const STARTUP_LNK = join(STARTUP_DIR, 'intelbyte.lnk');

function ensureDir() {
  mkdirSync(DIR, { recursive: true });
}

function logLine(s) {
  try {
    appendFileSync(LOG_FILE, `[${new Date().toISOString()}] ${s}\n`);
  } catch {}
}

function readPid() {
  try {
    const pid = parseInt(readFileSync(PID_FILE, 'utf8').trim(), 10);
    return Number.isFinite(pid) ? pid : null;
  } catch {
    return null;
  }
}

function alive(pid) {
  if (!pid) return false;
  try {
    process.kill(pid, 0);
    return true;
  } catch (e) {
    return e && e.code === 'EPERM';
  }
}

export function isRunning() {
  return alive(readPid());
}

function writeStatus(obj) {
  try {
    writeFileSync(STATUS_FILE, JSON.stringify(obj, null, 2));
  } catch {}
}

function readStatus() {
  try {
    return JSON.parse(readFileSync(STATUS_FILE, 'utf8'));
  } catch {
    return null;
  }
}

export function isPaused() {
  return existsSync(PAUSE_FLAG);
}

export async function runBackgroundWorker() {
  ensureDir();
  const existing = readPid();
  if (existing && existing !== process.pid && alive(existing)) {
    logLine(`shield-bg: another worker (pid ${existing}) is already running — exiting`);
    process.exit(0);
  }
  writeFileSync(PID_FILE, String(process.pid));
  logLine(`shield-bg started (pid ${process.pid})`);

  const cfg = load();
  const { runShield } = await import('./shield.js');
  const platform = (await import('./platform/index.js')).default;
  try { platform.ensureLaunchWiring(); } catch {}
  let last = { type: 'starting' };
  let lastWrite = 0;
  const snapshot = (extra) => {
    const now = Date.now();
    writeStatus({
      pid: process.pid,
      running: true,
      paused: isPaused(),
      updated: new Date().toISOString(),
      apps: Object.keys(cfg.apps || {}).length,
      ...last,
      ...extra,
    });
    lastWrite = now;
  };

  const handle = await runShield(platform, cfg, {
    quiet: true,
    isPaused,
    onEvent: (ev) => {
      if (['connected', 'closed', 'relaunch', 'gaveup', 'stopped'].includes(ev.type)) {
        logLine(`${ev.type}${ev.label ? ' ' + ev.label : ''}`);
        last = ev;
        snapshot();
      } else if (ev.type === 'tick' || ev.type === 'active' || ev.type === 'paused') {

        const unprot = Array.isArray(ev.unprotected) ? ev.unprotected : null;
        const unprotChanged = unprot && JSON.stringify(unprot) !== JSON.stringify(last.unprotected || []);
        if (unprotChanged || Date.now() - lastWrite > 3000) {
          if (ev.connected) last = { ...last, connected: ev.connected };
          if (unprot) last = { ...last, unprotected: unprot };
          snapshot({ heartbeat: ev.type });
        }
      }
    },
  });

  if (!handle) {

    writeStatus({
      pid: process.pid,
      running: true,
      idle: true,
      reason: 'nothing to protect / no wired apps — run setup',
      updated: new Date().toISOString(),
    });
    logLine('idle: nothing to protect or no wired apps');
  } else {
    snapshot({ type: 'active' });
  }

  // A pending Promise alone does not keep Node's event loop alive. Keep the
  // worker running even before the user adds entries or wires an app, so the
  // GUI can turn protection on and remain ready for setup.
  const idleKeepAlive = handle ? null : setInterval(() => {}, 60_000);

  const shutdown = () => {
    logLine('shield-bg stopping');
    try {
      if (handle) handle.stop();
    } catch {}
    try {
      if (idleKeepAlive) clearInterval(idleKeepAlive);
    } catch {}
    try {
      unlinkSync(PID_FILE);
    } catch {}
    writeStatus({ running: false, updated: new Date().toISOString() });
    process.exit(0);
  };
  process.on('SIGINT', shutdown);
  process.on('SIGTERM', shutdown);

  await new Promise(() => {});
}

export function startDetached() {
  ensureDir();
  const child = spawn(NODE_EXE, [BIN_JS, 'shield-bg'], {
    detached: true,
    stdio: 'ignore',
    windowsHide: true,
    env: {
      ...process.env,
      INTELBYTE_APP_ROOT: process.env.INTELBYTE_APP_ROOT || REPO_ROOT,
      INTELBYTE_NODE: NODE_EXE,
    },
  });
  child.on('error', (e) => logLine('spawn error: ' + (e && e.message ? e.message : e)));
  child.unref();
  return child.pid;
}

export function stop() {
  const pid = readPid();
  if (!alive(pid)) {
    try {
      if (existsSync(PID_FILE)) unlinkSync(PID_FILE);
    } catch {}
    return false;
  }
  try {
    ps(`Start-Process taskkill -ArgumentList '/PID','${pid}','/F','/T' -WindowStyle Hidden -Wait`);
  } catch {
    try {
      process.kill(pid);
    } catch {}
  }
  try {
    if (existsSync(PID_FILE)) unlinkSync(PID_FILE);
  } catch {}
  return true;
}

function writeVbs() {
  const cmd = `"${NODE_EXE}" "${BIN_JS}" shield-bg`;
  const vbsCmd = cmd.replace(/"/g, '""');
  const vbs =
    'Set sh = CreateObject("WScript.Shell")\r\n' +
    `sh.Run "${vbsCmd}", 0, False\r\n`;
  writeFileSync(VBS_FILE, vbs);
  return VBS_FILE;
}

function createStartupShortcut(vbsPath) {
  mkdirSync(STARTUP_DIR, { recursive: true });
  const wscript = join(process.env.SystemRoot || 'C:\\Windows', 'System32', 'wscript.exe');
  ps(
    `$sh = New-Object -ComObject WScript.Shell; ` +
      `$s = $sh.CreateShortcut(${psq(STARTUP_LNK)}); ` +
      `$s.TargetPath = ${psq(wscript)}; ` +
      `$s.Arguments = ${psq('"' + vbsPath + '"')}; ` +
      `$s.WorkingDirectory = ${psq(REPO_ROOT)}; ` +
      `$s.Description = 'intelbyte screen-privacy shield'; ` +
      `$s.Save()`
  );
}

export function installAutostart() {
  ensureDir();
  const vbs = writeVbs();
  createStartupShortcut(vbs);
  return STARTUP_LNK;
}

export function uninstallAutostart() {
  let removed = false;
  try {
    if (existsSync(STARTUP_LNK)) {
      unlinkSync(STARTUP_LNK);
      removed = true;
    }
  } catch {}
  return removed;
}

export function isAutostartInstalled() {
  return existsSync(STARTUP_LNK);
}

export function cmdInstall() {
  title('intelbyte • install background shield');
  const lnk = installAutostart();
  ok('Auto-start at login installed: ' + c.gray(lnk));
  if (isRunning()) {
    info('Background shield already running.');
  } else {
    startDetached();
    ok('Background shield started (hidden). It masks wired apps as you open them.');
  }
  line('');
  info('Manage it: ' + c.cyan('intelbyte status') + c.gray(' / ') + c.cyan('intelbyte stop') + c.gray(' / ') + c.cyan('intelbyte restart'));
  info('Tray icon (optional): ' + c.cyan('intelbyte tray'));
}

export function cmdUninstall() {
  title('intelbyte • uninstall background shield');
  const wasRunning = stop();
  const removed = uninstallAutostart();
  if (removed) ok('Removed auto-start entry.');
  else info('No auto-start entry was present.');
  if (wasRunning) ok('Stopped the running background shield.');
  info('Your protected entries and app wiring are untouched. Remove wiring with ' + c.cyan('intelbyte unsetup') + '.');
}

export async function cmdStart() {
  if (isRunning()) {
    console.log('IB_STATE=running');
    info('Background shield is already running (pid ' + readPid() + ').');
    return;
  }
  ensureDir();
  const pid = startDetached();
  if (!pid) {
    console.log('IB_STATE=failed');
    err('Could not launch the shield process.');
    return;
  }
  const deadline = Date.now() + 20000;
  while (Date.now() < deadline) {
    if (isRunning()) {
      console.log('IB_STATE=running');
      ok('Background shield started (hidden), pid ' + readPid() + '.');
      return;
    }
    await sleep(200);
  }
  console.log('IB_STATE=failed');
  err('Shield did not come up. If Windows blocked node.exe, unblock IntelByte in Defender. Log: ' + LOG_FILE);
}

export function cmdStop() {
  if (stop()) ok('Background shield stopped.');
  else info('Background shield was not running.');
}

export async function cmdRestart() {
  stop();
  await cmdStart();
}

export function cmdPause() {
  ensureDir();
  writeFileSync(PAUSE_FLAG, new Date().toISOString());
  ok('Masking paused. The shield keeps running but stops touching apps.');
  info('Resume with ' + c.cyan('intelbyte resume') + '.');
}

export function cmdResume() {
  try {
    if (existsSync(PAUSE_FLAG)) unlinkSync(PAUSE_FLAG);
  } catch {}
  ok('Masking resumed.');
}

export function cmdStatus() {
  title('intelbyte • background shield status');
  const running = isRunning();
  const pid = readPid();
  const appCount = Object.keys(load().apps || {}).length;
  console.log(running ? 'IB_STATE=running' : 'IB_STATE=stopped');
  console.log(`IB_APPS=${appCount}`);
  if (running) ok(`Running (pid ${pid})` + (isPaused() ? c.yellow('  · PAUSED') : ''));
  else warn('Not running. Start it with ' + c.cyan('intelbyte start') + ' or ' + c.cyan('intelbyte install') + '.');

  ok('Auto-start at login: ' + (isAutostartInstalled() ? c.green('installed') : c.gray('not installed')));

  const st = readStatus();
  if (st) {
    if (st.idle) warn('Shield idle: ' + (st.reason || 'nothing to protect'));
    const conn = (st.connected || []).length;
    line(c.gray('  wired apps: ') + (st.apps ?? '?') + c.gray('   connected now: ') + conn);
    if (st.updated) line(c.gray('  last update: ' + st.updated));
  }
  line(c.gray('  Log: ' + LOG_FILE));
}
