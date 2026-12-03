import { buildPairs, buildPayloadData, load, maskValue } from './core/config.js';
import { buildPayload } from './core/payload.js';
import { probePort, startInjector } from './core/cdp.js';
import { startBidiInjector } from './core/bidi.js';
import { banner, title, ok, warn, info, line, c, sleep } from './core/ui.js';

export async function runShield(platform, cfg, opts = {}) {
  const quiet = !!opts.quiet;
  const emit = opts.onEvent || (() => {});
  let currentCfg = cfg;
  let apps = currentCfg.apps || {};
  let ids = Object.keys(apps);
  let pairs = buildPairs(currentCfg);
  let source = buildPayload(buildPayloadData(currentCfg));
  let sourceSignature = JSON.stringify(buildPayloadData(currentCfg));
  let autoRelaunch = currentCfg.autoRelaunch !== false;

  if (!quiet) {
    await banner();
    title('intelbyte • shield');
  }

  if (!pairs.length) {
    if (!quiet)
      warn(
        'Nothing to protect yet. Add first: ' +
          c.cyan('intelbyte protect-mail <mail>') +
          c.gray(' / ') +
          c.cyan('intelbyte protect-phone <number>')
      );
    emit({ type: 'idle', reason: 'no-entries' });
  }
  if (!ids.length) {
    if (!quiet) warn('No apps wired yet. One-time: ' + c.cyan('intelbyte setup'));
    emit({ type: 'idle', reason: 'no-apps' });
  }

  if (!quiet) {
    ok('Masked entries:');
    for (const [real, fake] of pairs) {
      line(`  ${c.gray(maskValue(real))} ${c.gray('→')} ${c.green(fake)}`);
    }
    line('');
    ok('Watching:');
    if (ids.length) {
      const w = Math.max(...ids.map((id) => apps[id].label.length));
      for (const id of ids) {
        const a = apps[id];
        line(`  ${c.cyan(a.label.padEnd(w))}  ${c.gray(`port ${a.port} · ${a.protocol}`)}`);
      }
    } else {
      line(c.gray('  No wired apps yet — setup will be picked up automatically.'));
    }
    line('');
    if (autoRelaunch) {
      line(
        c.gray('  Discord / Electron launched without the debug port get reopened once.') +
          '\n' +
          c.gray('  Browsers launched without the debug port get reopened once automatically.')
      );
      line('');
    }
  }

  const active = new Map();
  const starting = new Set();
  const misses = new Map();
  const unprotHits = new Map();
  const relaunchTries = new Map();
  // Browsers are never auto-restarted (tabs would be lost); instead we report
  // the ones that are open without protection so the UI can warn + offer reopen.
  const unprotectedBrowsers = new Set();
  const browserCheckAt = new Map();
  const browserChecking = new Set();
  const checkBrowser = (id) => {
    const a = apps[id];
    const now = Date.now();
    if (!a || browserChecking.has(id) || now - (browserCheckAt.get(id) || 0) < 2500) return;
    browserCheckAt.set(id, now);
    browserChecking.add(id);
    platform
      .inspectAppState({ ...a, id })
      .then((st) => {
        if (st === 'unprotected') unprotectedBrowsers.add(id);
        else unprotectedBrowsers.delete(id);
      })
      .catch(() => {})
      .finally(() => browserChecking.delete(id));
  };
  const busy = new Set();
  const gaveUp = new Set();

  // A browser the user opened through a path we could not wire (all-users desktop / Start menu shortcuts need
  // admin, Windows "restart apps", a link from another program, Brave/Chrome background mode) runs without the
  // port, so it can't be masked. Reopen it with the port in the two cases where nothing can be lost:
  //   * it was opened a few seconds ago (no tabs touched yet) -> reopen exactly as opened (same URL / args)
  //   * it has no window at all (background mode)           -> restart it in the background, still windowless
  // A browser that already has windows the user is working in is never touched (the UI offers a reopen button).
  const launchCheckAt = new Map();
  const launchChecking = new Set();
  const reopenLog = new Map();
  const FRESH_MS = 10000;
  const catchUnwiredLaunch = (id) => {
    const a = apps[id];
    if (!a || a.kind !== 'browser' || !autoRelaunch || !platform.browserLaunchInfo || !platform.reopenBrowserWithPort) return;
    const now = Date.now();
    if (launchChecking.has(id) || busy.has(id) || now - (launchCheckAt.get(id) || 0) < 1200) return;
    launchCheckAt.set(id, now);
    launchChecking.add(id);
    platform
      .browserLaunchInfo(a)
      .then(async (info) => {
        if (!info || info.flag || stopped) return;
        const fresh = info.age >= 0 && info.age < FRESH_MS;
        const background = !info.win && info.age >= 5000;
        if (!fresh && !background) return;
        const recent = (reopenLog.get(id) || []).filter((t) => Date.now() - t < 120000);
        if (recent.length >= 3) return; // never loop
        recent.push(Date.now());
        reopenLog.set(id, recent);
        busy.add(id);
        if (!quiet) warn(`${a.label} was opened without protection — reopening it protected…`);
        emit({ type: 'relaunch', id, label: a.label });
        try {
          await platform.reopenBrowserWithPort(id, info, { background: !info.win && !fresh });
        } catch {} finally {
          busy.delete(id);
        }
      })
      .catch(() => {})
      .finally(() => launchChecking.delete(id));
  };
  const MAX_TRIES = 3;
  let stopped = false;
  let lastScrubProbeAt = 0;
  let scrubBusy = false;
  const autoScrubbedSig = new Set();
  const scrubTimers = new Map();

  function triggerScrub(cfgArg, only = null) {
    if (!platform.scrubChromium) return;
    if (!cfgArg || !cfgArg.scrubAddressBar || !buildPairs(cfgArg).length) return;
    platform.scrubChromium(cfgArg, only).catch(() => {});
  }

  function scheduleClosedScrub(id, app) {
    if (!app || !app.chromium) return;
    if (scrubTimers.has(id)) clearTimeout(scrubTimers.get(id));
    const t = setTimeout(() => {
      scrubTimers.delete(id);
      if (stopped) return;
      triggerScrub(currentCfg, app.chromium);
    }, 800);
    if (t.unref) t.unref();
    scrubTimers.set(id, t);
  }

  triggerScrub(currentCfg);

  function sameApp(a, b) {
    return !!a && !!b && a.port === b.port && a.protocol === b.protocol && a.image === b.image;
  }

  function refreshConfig() {
    let latest;
    try {
      latest = load();
    } catch {
      return;
    }

    const latestApps = latest.apps || {};
    const latestIds = Object.keys(latestApps);
    for (const id of [...active.keys()]) {
      if (!sameApp(apps[id], latestApps[id])) {
        try { active.get(id).stop(); } catch {}
        active.delete(id);
      }
    }
    apps = latestApps;
    ids = latestIds;
    autoRelaunch = latest.autoRelaunch !== false;

    const latestData = buildPayloadData(latest);
    const latestSignature = JSON.stringify(latestData);
    if (latestSignature !== sourceSignature) {
      sourceSignature = latestSignature;
      source = buildPayload(latestData);
      for (const inj of active.values()) {
        try { inj.update(source); } catch {}
      }
      triggerScrub(latest);
    }
    currentCfg = latest;
    pairs = buildPairs(latest);
  }

  async function ensureProtected(id) {
    const a = apps[id];
    if (busy.has(id) || gaveUp.has(id)) return;
    const state = await platform.inspectAppState(a);
    if (state === 'stopped') {
      unprotHits.delete(id);
      relaunchTries.delete(id);
      return;
    }
    if (state === 'protected') {
      unprotHits.delete(id);
      return;
    }
    const hits = (unprotHits.get(id) || 0) + 1;
    unprotHits.set(id, hits);
    if (hits < (a.kind === 'browser' ? 1 : 2)) return;
    unprotHits.delete(id);

    const tries = relaunchTries.get(id) || 0;
    if (tries >= MAX_TRIES) {
      gaveUp.add(id);
      if (!quiet)
        warn(
          `${a.label}: couldn't get it into debug mode after ${MAX_TRIES} tries — giving up. ` +
            'Try ' + c.cyan('intelbyte run-app ' + id) + ' manually.'
        );
      emit({ type: 'gaveup', id, label: a.label });
      return;
    }
    busy.add(id);
    relaunchTries.set(id, tries + 1);
    if (!quiet) warn(`${a.label} is open WITHOUT protection — closing & reopening it in debug mode…`);
    emit({ type: 'relaunch', id, label: a.label });
    try {
      await platform.relaunchApp(id);
    } catch {} finally {
      busy.delete(id);
    }
  }

  async function tick() {
    if (stopped) return;
    refreshConfig();
    if (opts.isPaused && opts.isPaused()) {
      emit({ type: 'paused', connected: [...active.keys()] });
      return;
    }
    const states = await Promise.all(
      ids.map((id) => probePort(apps[id].port).then((live) => [id, live]))
    );
    for (const [id, live] of states) {
      if (stopped) return;
      const a = apps[id];
      if (live) {
        unprotectedBrowsers.delete(id);
        misses.delete(id);
        unprotHits.delete(id);
        relaunchTries.delete(id);
        gaveUp.delete(id);
        if (active.has(id) || starting.has(id)) continue;
        starting.add(id);
        const start = a.protocol === 'bidi' ? startBidiInjector : startInjector;
        start(
          a.port,
          source,
          (t) => {
            if (!quiet)
              info(`${a.label}: masked ${c.gray((t.url || t.title || t.id || '').slice(0, 90))}`);
            emit({ type: 'masked', id, label: a.label, url: t.url || t.title || t.id || '' });
          },
          { allowReload: a.kind === 'browser' }
        )
          .then((inj) => {
            if (stopped) return inj.stop();
            active.set(id, inj);
            if (!quiet) ok(`${a.label} ${c.bold('connected')} — live masking on.`);
            emit({ type: 'connected', id, label: a.label });
          })
          .catch(() => {})
          .finally(() => starting.delete(id));
      } else if (active.has(id)) {
        const m = (misses.get(id) || 0) + 1;
        misses.set(id, m);
        if (m >= 2) {
          active.get(id).stop();
          active.delete(id);
          misses.delete(id);
          if (!quiet) info(`${a.label} closed — waiting for its next launch.`);
          emit({ type: 'closed', id, label: a.label });
          if (a.chromium && currentCfg.scrubAddressBar) scheduleClosedScrub(id, a);
        }
      } else if (a.kind === 'firefox' || a.kind === 'browser') {
        checkBrowser(id);
        if (a.kind === 'browser') catchUnwiredLaunch(id);
      } else if (autoRelaunch) {
        await ensureProtected(id);
      }
    }
    emit({ type: 'tick', connected: [...active.keys()], unprotected: [...unprotectedBrowsers] });

    if (
      autoRelaunch &&
      !scrubBusy &&
      currentCfg.scrubAddressBar &&
      pairs.length &&
      platform.browserNeedsScrub &&
      Date.now() - lastScrubProbeAt >= 15000
    ) {
      const sig = sourceSignature;
      const candidates = ids.filter((id) => {
        const a = apps[id];
        return (
          a &&
          a.chromium &&
          active.has(id) &&
          !busy.has(id) &&
          !autoScrubbedSig.has(id + ':' + sig)
        );
      });
      if (candidates.length) {
        lastScrubProbeAt = Date.now();
        scrubBusy = true;
        const probeCfg = currentCfg;
        (async () => {
          try {
            const dirty = await platform.browserNeedsScrub(probeCfg);
            if (!dirty || !dirty.length || stopped) return;
            for (const id of candidates) {
              if (stopped || busy.has(id)) continue;
              const a = apps[id];
              if (!a || !a.chromium || !dirty.includes(a.chromium)) continue;
              const key = id + ':' + sig;
              if (autoScrubbedSig.has(key)) continue;
              autoScrubbedSig.add(key);
              busy.add(id);
              if (active.has(id)) {
                try { active.get(id).stop(); } catch {}
                active.delete(id);
                misses.delete(id);
              }
              if (!quiet) warn(`${a.label}: scrubbing search/address-bar history cleanly…`);
              emit({ type: 'relaunch', id, label: a.label });
              try {
                await platform.relaunchApp(id, { restoreSession: true });
              } catch {} finally {
                busy.delete(id);
              }
            }
          } catch {} finally {
            scrubBusy = false;
          }
        })();
      }
    }
  }

  let ticking = false;
  const safeTick = async () => {
    if (ticking) return;
    ticking = true;
    try {
      await tick();
    } finally {
      ticking = false;
    }
  };
  await safeTick();
  const interval = setInterval(safeTick, 400);

  if (!quiet) {
    ok(c.bold('Shield active.') + ' Open any wired app, whenever — it attaches by itself.');
    line(c.gray('  Keep this window open. Stop with ') + c.bold('Ctrl+C') + c.gray('.'));
  }
  emit({ type: 'active', apps: ids.length });

  const stop = () => {
    if (stopped) return;
    stopped = true;
    clearInterval(interval);
    for (const t of scrubTimers.values()) clearTimeout(t);
    scrubTimers.clear();
    for (const inj of active.values()) inj.stop();
    emit({ type: 'stopped' });
  };

  return { stop, active: () => [...active.keys()] };
}

export async function runShieldForeground(platform, cfg) {
  const handle = await runShield(platform, cfg);
  if (!handle) return;

  const shutdown = () => {
    handle.stop();
    line('');
    info('Shield stopped. (Open windows stay masked until they reload.)');
    process.exit(0);
  };
  process.on('SIGINT', shutdown);
  process.on('SIGTERM', shutdown);

  await new Promise(() => {});
}
