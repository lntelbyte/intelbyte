import initSqlJs from 'sql.js';
import { existsSync, readFileSync, writeFileSync, readdirSync, unlinkSync } from 'fs';
import { execFileSync } from 'child_process';
import { join, dirname } from 'path';
import { createRequire } from 'module';
import { phoneDigits, phoneCanon } from '../../core/config.js';

const require = createRequire(import.meta.url);
const SQL_DIST = dirname(require.resolve('sql.js'));

function expand(p) {
  return p.replace(/%([^%]+)%/g, (_, v) => {
    if (process.env[v]) return process.env[v];
    const hit = Object.keys(process.env).find((k) => k.toLowerCase() === v.toLowerCase());
    return hit ? process.env[hit] : '';
  });
}

const ROOTS = {
  chrome: { roots: ['%LocalAppData%\\Google\\Chrome\\User Data'], image: 'chrome.exe' },
  brave: { roots: ['%LocalAppData%\\BraveSoftware\\Brave-Browser\\User Data'], image: 'brave.exe' },
  edge: { roots: ['%LocalAppData%\\Microsoft\\Edge\\User Data'], image: 'msedge.exe' },
  chromium: { roots: ['%LocalAppData%\\Chromium\\User Data'], image: 'chromium.exe' },
  opera: {
    roots: [
      '%AppData%\\Opera Software\\Opera Stable',
      '%AppData%\\Opera Software\\Opera GX Stable',
    ],
    image: 'opera.exe',
  },
  vivaldi: { roots: ['%LocalAppData%\\Vivaldi\\User Data'], image: 'vivaldi.exe' },
};

const DB_FILES = ['History', 'Web Data', 'Account Web Data', 'Login Data', 'Shortcuts', 'Top Sites'];
const CACHE_FILES = ['History Provider Cache', 'Network Action Predictor', 'Network Action Predictor-journal'];

let SQL = null;
async function sql() {
  if (!SQL) SQL = await initSqlJs({ locateFile: (f) => join(SQL_DIST, f) });
  return SQL;
}

function rootDirs(name) {
  const r = ROOTS[name];
  if (!r) return [];
  const list = r.roots || (r.root ? [r.root] : []);
  return list.map(expand).filter((d) => d && existsSync(d));
}

export function installedChromiumBrowsers() {
  const out = [];
  for (const name of Object.keys(ROOTS)) {
    if (rootDirs(name).length > 0) out.push(name);
  }
  return out;
}

export function isBrowserRunning(name) {
  const image = ROOTS[name] && ROOTS[name].image;
  if (!image) return false;
  try {
    const out = execFileSync('tasklist', ['/FI', `IMAGENAME eq ${image}`, '/NH'], {
      encoding: 'utf8',
      windowsHide: true,
    });
    return out.toLowerCase().includes(image.toLowerCase());
  } catch {
    return false;
  }
}

// Folders that hold IntelByte's own Stealer-Trap decoys (listed in traps.manifest).
// The scrubber must never open them: any read of a decoy fires the trap.
function decoyDirs() {
  const set = new Set();
  try {
    const mf = join(process.env.APPDATA || '', 'intelbyte', 'traps.manifest');
    if (!existsSync(mf)) return set;
    for (const line of readFileSync(mf, 'utf8').split(/\r?\n/)) {
      const m = /^(FILE|DIR)=(.+)$/.exec(line.trim());
      if (!m) continue;
      const p = m[2].trim();
      set.add((m[1] === 'FILE' ? dirname(p) : p).toLowerCase());
    }
  } catch {}
  return set;
}

function profileDirs(name) {
  const seen = new Set();
  const dirs = [];
  const decoys = decoyDirs();
  const pushIfDb = (p) => {
    const key = p.toLowerCase();
    if (seen.has(key)) return;
    if (decoys.has(key) || /[\\/]profile 99$/i.test(p)) return;
    if (DB_FILES.some((f) => existsSync(join(p, f)))) {
      seen.add(key);
      dirs.push(p);
    }
  };
  for (const root of rootDirs(name)) {
    pushIfDb(root);
    let kids;
    try {
      kids = readdirSync(root, { withFileTypes: true });
    } catch {
      continue;
    }
    for (const k of kids) {
      if (!k.isDirectory()) continue;
      pushIfDb(join(root, k.name));
    }
  }
  return dirs;
}

export function scrubTerms(cfg) {
  const terms = new Set();
  for (const e of cfg.emails || []) {
    if (!e.real || String(e.real).toLowerCase() === String(e.fake || '').toLowerCase()) continue;
    terms.add(e.real);
    const at = String(e.real).indexOf('@');
    if (at >= 3) terms.add(String(e.real).slice(0, at + 1));
  }
  for (const p of cfg.phones || []) {
    if (!p.real || String(p.real) === String(p.fake || '')) continue;
    terms.add(p.real);
    const d = phoneDigits(p.real);
    if (d.length >= 7) {
      terms.add(d);
      if (d.length >= 10) terms.add(d.slice(-10));
    }
  }
  for (const t of cfg.customs || []) {
    if (!t.real || String(t.real).toLowerCase() === String(t.fake || '').toLowerCase()) continue;
    if (String(t.real).trim().length >= 4) terms.add(String(t.real).trim());
  }
  return [...terms].filter((t) => t.length >= 4);
}

function scrubUrlTerms(cfg) {
  const terms = new Set(scrubTerms(cfg));
  for (const e of cfg.emails || []) {
    if (!e.real || String(e.real).toLowerCase() === String(e.fake || '').toLowerCase()) continue;
    const enc = encodeURIComponent(e.real);
    if (enc !== e.real) terms.add(enc);
  }
  for (const t of cfg.customs || []) {
    if (!t.real || String(t.real).toLowerCase() === String(t.fake || '').toLowerCase()) continue;
    const raw = String(t.real).trim();
    if (raw.length >= 4) {
      const enc = encodeURIComponent(raw);
      if (enc !== raw) terms.add(enc);
    }
  }
  return [...terms];
}

function esc(s) {
  return String(s).replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}

function buildRewriter(cfg) {
  const emailMap = new Map();
  const localMap = new Map();
  const seenLocals = new Set();
  const emailParts = [];
  const sortedEmails = [...(cfg.emails || [])]
    .filter((e) => e.real && e.fake)
    .sort((a, b) => String(b.real).length - String(a.real).length);

  for (const e of sortedEmails) {
    const real = String(e.real);
    const fake = String(e.fake);
    emailMap.set(real.toLowerCase(), fake);
    const at = real.indexOf('@');
    if (at > 0) {
      const local = real.slice(0, at);
      const localLow = local.toLowerCase();
      const domLow = real.slice(at + 1).toLowerCase();
      const fakeAt = fake.indexOf('@');
      const fakeLocal = fakeAt > 0 ? fake.slice(0, fakeAt) : fake;
      const fakeDom = fakeAt > 0 ? fake.slice(fakeAt + 1) : domLow;
      if (!localMap.has(localLow)) localMap.set(localLow, []);
      localMap.get(localLow).push({ dom: domLow, fake, fakeLocal, fakeDom });
      if (!seenLocals.has(localLow)) {
        seenLocals.add(localLow);
        emailParts.push(
          esc(local) + '@(?:[a-zA-Z0-9_-]+(?:\\.[a-zA-Z0-9_-]+)*)?(?:\\.?\\u2026|\\.{2,})?'
        );
      }
    } else {
      emailParts.push(esc(real));
    }
  }
  const emailRe = emailParts.length
    ? new RegExp('(?<![a-zA-Z0-9._%+-])(?:' + emailParts.join('|') + ')', 'gi')
    : null;

  const replaceEmail = (m) => {
    const exact = emailMap.get(m.toLowerCase());
    if (exact) return exact;
    const at = m.indexOf('@');
    if (at <= 0) return m;
    const entries = localMap.get(m.slice(0, at).toLowerCase());
    if (!entries || !entries.length) return m;
    const rest = m.slice(at + 1);
    const ellMatch = rest.match(/(\.?\u2026|\.{2,})$/);
    const ell = ellMatch ? ellMatch[1] : '';
    const domPart = ell ? rest.slice(0, rest.length - ell.length) : rest;
    const domLow = domPart.toLowerCase();
    const entry = entries.find((x) => x.dom.startsWith(domLow)) || entries[0];
    if (!domLow.length) return entry.fakeLocal + '@' + ell;
    if (entry.dom === domLow && !ell) return entry.fake;
    if (entry.dom.startsWith(domLow)) {
      return entry.fakeLocal + '@' + entry.fakeDom.slice(0, domPart.length) + (ell || '');
    }
    return entry.fakeLocal + '@' + rest;
  };

  const phoneMap = new Map();
  for (const p of cfg.phones || []) {
    if (!p.real || !p.fake) continue;
    phoneMap.set(phoneCanon(p.real), p.fake);
  }
  const phoneRe = phoneMap.size ? /[+(]?\d(?:[\s().\-]{0,2}\d){6,}/g : null;

  const customMap = new Map();
  const customParts = [];
  const sortedCustoms = [...(cfg.customs || [])].sort((a, b) => String(b.real).length - String(a.real).length);
  for (const c of sortedCustoms) {
    if (!c.real || c.fake == null) continue;
    customMap.set(String(c.real).toLowerCase(), c.fake);
    customParts.push(esc(c.real));
  }
  const customRe = customParts.length ? new RegExp(customParts.join('|'), 'gi') : null;

  return (text) => {
    if (typeof text !== 'string' || !text) return text;
    let out = text;
    if (emailRe) {
      out = out.replace(emailRe, replaceEmail);
    }
    if (phoneRe) {
      out = out.replace(phoneRe, (m) => {
        const d = phoneDigits(m);
        if (d.length < 7) return m;
        return phoneMap.get(phoneCanon(d)) || m;
      });
    }
    if (customRe) {
      out = out.replace(customRe, (m) => {
        const f = customMap.get(m.toLowerCase());
        return f != null ? f : m;
      });
    }
    return out;
  };
}

const q = (id) => '"' + String(id).replace(/"/g, '""') + '"';

function tableColumns(db, table) {
  try {
    const cols = db.exec(`PRAGMA table_info(${q(table)})`);
    if (!cols[0]) return [];
    return cols[0].values.map((r) => ({ name: r[1], type: r[2] || '' }));
  } catch {
    return [];
  }
}

function rewriteColumn(db, table, idCol, textCol, terms, rewrite, extraSet = '') {
  let changed = 0;
  const seenIds = new Set();
  for (const term of terms) {
    let rows;
    try {
      const stmt = db.prepare(
        `SELECT ${q(idCol)}, ${q(textCol)} FROM ${q(table)} WHERE CAST(${q(textCol)} AS TEXT) LIKE :t`
      );
      stmt.bind({ ':t': `%${term}%` });
      rows = [];
      while (stmt.step()) rows.push(stmt.get());
      stmt.free();
    } catch {
      continue;
    }
    for (const [idVal, textVal] of rows) {
      const key = String(idVal);
      if (seenIds.has(key)) continue;
      seenIds.add(key);
      if (typeof textVal !== 'string') continue;
      const next = rewrite(textVal);
      if (next === textVal) continue;
      try {
        const sqlText = `UPDATE ${q(table)} SET ${q(textCol)} = :v${extraSet} WHERE ${q(idCol)} = :id`;
        const up = db.prepare(sqlText);
        up.run({ ':v': next, ':id': idVal });
        up.free();
        changed += db.getRowsModified();
      } catch {}
    }
  }
  return changed;
}

function deleteMatching(db, table, col, terms) {
  let removed = 0;
  for (const term of terms) {
    try {
      const stmt = db.prepare(`DELETE FROM ${q(table)} WHERE CAST(${q(col)} AS TEXT) LIKE :t`);
      stmt.run({ ':t': `%${term}%` });
      stmt.free();
      removed += db.getRowsModified();
    } catch {}
  }
  return removed;
}

function scrubDb(db, cfg) {
  const terms = scrubTerms(cfg);
  const urlTerms = scrubUrlTerms(cfg);
  const rewrite = buildRewriter(cfg);
  if (!terms.length) return 0;

  let changed = 0;
  const tables = new Set();
  const res = db.exec("SELECT name FROM sqlite_master WHERE type='table'");
  if (res[0]) for (const [t] of res[0].values) tables.add(t);

  if (tables.has('urls')) {
    const cols = new Set(tableColumns(db, 'urls').map((c) => c.name));
    if (cols.has('url')) changed += deleteMatching(db, 'urls', 'url', urlTerms);
    if (cols.has('id') && cols.has('title')) {
      changed += rewriteColumn(db, 'urls', 'id', 'title', terms, rewrite);
    }
  }

  if (tables.has('omni_box_shortcuts')) {
    const cols = new Set(tableColumns(db, 'omni_box_shortcuts').map((c) => c.name));
    for (const col of ['url', 'contents', 'fill_into_edit', 'text']) {
      if (cols.has(col)) changed += deleteMatching(db, 'omni_box_shortcuts', col, urlTerms);
    }
    if (cols.has('id') && cols.has('description')) {
      const extra = cols.has('description_class') ? `, "description_class" = '0,0'` : '';
      changed += rewriteColumn(db, 'omni_box_shortcuts', 'id', 'description', terms, rewrite, extra);
    }
  }

  if (tables.has('top_sites')) {
    const cols = new Set(tableColumns(db, 'top_sites').map((c) => c.name));
    if (cols.has('url')) changed += deleteMatching(db, 'top_sites', 'url', urlTerms);
    if (cols.has('url') && cols.has('title')) {
      changed += rewriteColumn(db, 'top_sites', 'url', 'title', terms, rewrite);
    }
  }

  for (const table of tables) {
    if (table.startsWith('sqlite_')) continue;
    const cols = tableColumns(db, table);
    const textCols = cols
      .filter((c) => !c.type || /CHAR|CLOB|TEXT|BLOB/i.test(c.type))
      .map((c) => c.name);
    for (const col of textCols) {
      const checkTerms = /url|uri|href|term|contents|fill_into_edit/i.test(col) ? urlTerms : terms;
      changed += deleteMatching(db, table, col, checkTerms);
    }
  }
  return changed;
}

function dbHasTerms(db, terms, urlTerms) {
  const res = db.exec("SELECT name FROM sqlite_master WHERE type='table'");
  if (!res[0]) return false;
  for (const [table] of res[0].values) {
    if (table.startsWith('sqlite_')) continue;
    const cols = tableColumns(db, table);
    const textCols = cols
      .filter((c) => !c.type || /CHAR|CLOB|TEXT|BLOB/i.test(c.type))
      .map((c) => c.name);
    for (const col of textCols) {
      const checkTerms = /url|uri|href|term|contents|fill_into_edit/i.test(col) ? urlTerms : terms;
      for (const term of checkTerms) {
        try {
          const stmt = db.prepare(
            `SELECT 1 FROM ${q(table)} WHERE CAST(${q(col)} AS TEXT) LIKE :t LIMIT 1`
          );
          stmt.bind({ ':t': `%${term}%` });
          const hit = stmt.step();
          stmt.free();
          if (hit) return true;
        } catch {}
      }
    }
  }
  return false;
}

// When the Admin Guard is installed but this shield isn't the guard-protected copy
// (e.g. right after an update, before the guard is refreshed), the guard won't trust
// us to open browser databases — so don't: skip address-bar scrubbing until then.
const NO_VAULT_READS = process.env.INTELBYTE_NO_VAULT_READS === '1';

export async function browserNeedsScrub(cfg, only = null) {
  if (NO_VAULT_READS) return [];
  const terms = scrubTerms(cfg);
  const urlTerms = scrubUrlTerms(cfg);
  if (!terms.length) return [];
  const SQLmod = await sql();
  const names = only ? [only] : installedChromiumBrowsers();
  const dirty = [];
  for (const name of names) {
    let hit = false;
    for (const profile of profileDirs(name)) {
      if (hit) break;
      for (const file of DB_FILES) {
        const path = join(profile, file);
        if (!existsSync(path)) continue;
        let bytes;
        try {
          bytes = readFileSync(path);
        } catch {
          continue;
        }
        let db;
        try {
          db = new SQLmod.Database(bytes);
          if (dbHasTerms(db, terms, urlTerms)) {
            hit = true;
            break;
          }
        } catch {} finally {
          if (db) {
            try { db.close(); } catch {}
          }
        }
      }
    }
    if (hit) dirty.push(name);
  }
  return dirty;
}

export async function scrubChromium(cfg, only = null) {
  if (NO_VAULT_READS) return { scrubbed: [], locked: [] };
  const SQLmod = await sql();
  const terms = scrubTerms(cfg);
  const scrubbed = [];
  const locked = new Set();
  if (!terms.length) return { scrubbed, locked: [] };

  const names = only ? [only] : installedChromiumBrowsers();
  for (const name of names) {
    if (isBrowserRunning(name)) {
      locked.add(name);
      continue;
    }
    for (const profile of profileDirs(name)) {
      let profileModified = false;
      for (const file of DB_FILES) {
        const path = join(profile, file);
        if (!existsSync(path)) continue;
        let bytes;
        try {
          bytes = readFileSync(path);
        } catch {
          continue;
        }
        let db;
        try {
          db = new SQLmod.Database(bytes);
        } catch {
          continue;
        }
        let removed = 0;
        try {
          removed = scrubDb(db, cfg);
          if (removed > 0) {
            db.run('VACUUM');
            writeFileSync(path, Buffer.from(db.export()));
            for (const suffix of ['-journal', '-wal', '-shm']) {
              try {
                if (existsSync(path + suffix)) unlinkSync(path + suffix);
              } catch {}
            }
            profileModified = true;
          }
        } catch {} finally {
          db.close();
        }
        if (removed > 0) {
          scrubbed.push({ browser: name, profile: basenameOf(profile), db: file, removed });
        }
      }
      if (profileModified) {
        for (const cache of CACHE_FILES) {
          try {
            const cp = join(profile, cache);
            if (existsSync(cp)) unlinkSync(cp);
          } catch {}
        }
      }
    }
  }
  return { scrubbed, locked: [...locked] };
}

function basenameOf(dir) {
  const parts = dir.split(/[\\/]/);
  return parts[parts.length - 1];
}
