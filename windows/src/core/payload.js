function agent(DATA) {
  if (window.__intelbyteAgent && window.__intelbyteAgent._v === 2) {
    window.__intelbyteAgent.update(DATA);
    return;
  }

  var lookup = {};
  var localMap = {};
  var emailRe = null;
  var phoneMap = {};
  var tailMap = {};
  var hasPhones = false;
  var customLookup = {};
  var customRe = null;
  var maskIps = false;
  var ipv4Re = /\b(?:(?:25[0-5]|2[0-4]\d|1?\d?\d)\.){3}(?:25[0-5]|2[0-4]\d|1?\d?\d)\b/g;
  var ipv6Re = /\b(?:[0-9a-fA-F]{1,4}:){2,7}[0-9a-fA-F]{1,4}\b/g;
  var phoneRe = /[+(]?\d(?:[\s().\-]{0,2}\d){6,}/g;
  var maskRe = /([*•·●∗]{3,})(\d{2,4})/g;
  var docs = [];

  var SPLIT_SEL = 'b,i,em,strong,span,mark,u,s,small,font,bdi,bdo,sub,sup,tt,ins,del,cite,abbr,q';
  var ATTRS = ['title', 'aria-label', 'data-tooltip-content', 'data-tip', 'data-title', 'data-original-title'];
  var ATTR_SEL = '[title],[aria-label],[data-tooltip-content],[data-tip],[data-title],[data-original-title]';

  function esc(s) {
    return s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  }

  function canon(digits) {
    return digits.length >= 10 ? digits.slice(-10) : digits;
  }

  function makeEmailRegex(parts) {
    if (!parts.length) return null;
    var body = parts.join('|');
    try {
      return new RegExp('(?<![a-zA-Z0-9._%+-])(?:' + body + ')', 'gi');
    } catch (e) {
      return new RegExp('(?:' + body + ')', 'gi');
    }
  }

  function rebuild(data) {
    lookup = {};
    localMap = {};
    var reals = [];
    var seenReals = {};
    var emails = (data && data.emails) || [];
    var sortedEmails = emails.slice().sort(function (a, b) {
      return String(b[0]).length - String(a[0]).length;
    });
    for (var i = 0; i < sortedEmails.length; i++) {
      var real = String(sortedEmails[i][0]);
      var fake = String(sortedEmails[i][1]);
      var realLow = real.toLowerCase();
      lookup[realLow] = fake;
      var at = real.indexOf('@');
      if (at > 0) {
        var local = real.slice(0, at);
        var localLow = local.toLowerCase();
        var domLow = real.slice(at + 1).toLowerCase();
        var fakeAt = fake.indexOf('@');
        var fakeLocal = fakeAt > 0 ? fake.slice(0, fakeAt) : fake;
        var fakeDom = fakeAt > 0 ? fake.slice(fakeAt + 1) : domLow;
        if (!localMap[localLow]) localMap[localLow] = [];
        localMap[localLow].push({
          dom: domLow,
          fake: fake,
          fakeLocal: fakeLocal,
          fakeDom: fakeDom,
        });
        if (!seenReals[localLow]) {
          seenReals[localLow] = 1;
          reals.push(
            esc(local) + '@(?:[a-zA-Z0-9_-]+(?:\\.[a-zA-Z0-9_-]+)*)?(?:\\.?\\u2026|\\.{2,})?'
          );
        }
      } else {
        reals.push(esc(real));
      }
    }
    emailRe = makeEmailRegex(reals);

    phoneMap = {};
    tailMap = {};
    var phones = (data && data.phones) || [];
    hasPhones = phones.length > 0;
    for (var j = 0; j < phones.length; j++) {
      var realCanon = phones[j][0];
      var pfake = phones[j][1];
      phoneMap[realCanon] = pfake;
      var fakeDigits = String(pfake).replace(/\D/g, '');
      for (var k = 2; k <= 4; k++) {
        if (realCanon.length >= k && fakeDigits.length >= k) {
          tailMap[realCanon.slice(-k)] = fakeDigits.slice(-k);
        }
      }
    }

    customLookup = {};
    customRe = null;
    var customs = (data && data.customs) || [];
    var creals = [];

    customs = customs.slice().sort(function (a, b) {
      return String(b[0]).length - String(a[0]).length;
    });
    for (var m = 0; m < customs.length; m++) {
      customLookup[String(customs[m][0]).toLowerCase()] = customs[m][1];
      creals.push(esc(String(customs[m][0])));
    }
    customRe = creals.length ? new RegExp(creals.join('|'), 'gi') : null;
    maskIps = !!(data && data.maskIps);
  }

  function fakeIp(ip) {
    if (ip === '127.0.0.1' || ip === '0.0.0.0' || ip === '255.255.255.255') return ip;
    var h = 2166136261;
    for (var i = 0; i < ip.length; i++) {
      h ^= ip.charCodeAt(i);
      h = Math.imul(h, 16777619);
    }
    var last = (Math.abs(h) % 253) + 1;
    return '198.51.100.' + last;
  }

  function fakeIpv6(ip) {
    if (ip === '::1' || ip === '::') return ip;
    var h = 2166136261;
    for (var i = 0; i < ip.length; i++) {
      h ^= ip.charCodeAt(i);
      h = Math.imul(h, 16777619);
    }
    var hex = (Math.abs(h) & 0xffff).toString(16);
    return '2001:db8:85a3::' + hex;
  }

  function replaceEmailMatch(m) {
    var exact = lookup[m.toLowerCase()];
    if (exact) return exact;
    var at = m.indexOf('@');
    if (at <= 0) return m;
    var entries = localMap[m.slice(0, at).toLowerCase()];
    if (!entries || !entries.length) return m;
    var rest = m.slice(at + 1);
    var ellMatch = rest.match(/(\.?\u2026|\.{2,})$/);
    var ell = ellMatch ? ellMatch[1] : '';
    var domPart = ell ? rest.slice(0, rest.length - ell.length) : rest;
    var domLow = domPart.toLowerCase();
    var entry = entries[0];
    for (var i = 0; i < entries.length; i++) {
      if (entries[i].dom.indexOf(domLow) === 0) {
        entry = entries[i];
        break;
      }
    }
    if (!domLow.length) return entry.fakeLocal + '@' + ell;
    if (entry.dom === domLow && !ell) return entry.fake;
    if (entry.dom.indexOf(domLow) === 0) {
      var sliceDom = entry.fakeDom.slice(0, domPart.length);
      return entry.fakeLocal + '@' + sliceDom + (ell || '');
    }
    return entry.fakeLocal + '@' + rest;
  }

  function rewrite(text) {
    if (!text) return text;
    var out = text;
    if (emailRe) {
      out = out.replace(emailRe, replaceEmailMatch);
    }
    if (hasPhones) {
      out = out.replace(phoneRe, function (m) {
        var d = m.replace(/\D/g, '');
        if (d.length < 7) return m;
        var f = phoneMap[canon(d)];
        return f ? f : m;
      });
      out = out.replace(maskRe, function (full, run, tail) {
        var ft = tailMap[tail];
        return ft ? run + ft : full;
      });
    }
    if (customRe) {
      out = out.replace(customRe, function (m) {
        var r = customLookup[m.toLowerCase()];
        return r != null ? r : m;
      });
    }
    if (maskIps) {
      out = out.replace(ipv4Re, fakeIp);
      out = out.replace(ipv6Re, fakeIpv6);
    }
    return out;
  }

  function overlaps(spans, s, e) {
    for (var i = 0; i < spans.length; i++) {
      if (s < spans[i].end && e > spans[i].start) return true;
    }
    return false;
  }

  function collectSpans(text) {
    var spans = [];
    var m;
    if (emailRe) {
      emailRe.lastIndex = 0;
      while ((m = emailRe.exec(text)) !== null) {
        var r = replaceEmailMatch(m[0]);
        if (r && r !== m[0]) {
          spans.push({ start: m.index, end: m.index + m[0].length, rep: r });
        }
        if (m.index === emailRe.lastIndex) emailRe.lastIndex++;
      }
    }
    if (hasPhones) {
      phoneRe.lastIndex = 0;
      while ((m = phoneRe.exec(text)) !== null) {
        var d = m[0].replace(/\D/g, '');
        if (d.length >= 7) {
          var f = phoneMap[canon(d)];
          var s = m.index;
          var e = s + m[0].length;
          if (f && f !== m[0] && !overlaps(spans, s, e)) {
            spans.push({ start: s, end: e, rep: f });
          }
        }
        if (m.index === phoneRe.lastIndex) phoneRe.lastIndex++;
      }
      maskRe.lastIndex = 0;
      while ((m = maskRe.exec(text)) !== null) {
        var ft = tailMap[m[2]];
        var ms = m.index;
        var me = ms + m[0].length;
        if (ft && ft !== m[2] && !overlaps(spans, ms, me)) {
          spans.push({ start: ms, end: me, rep: m[1] + ft });
        }
        if (m.index === maskRe.lastIndex) maskRe.lastIndex++;
      }
    }
    if (customRe) {
      customRe.lastIndex = 0;
      while ((m = customRe.exec(text)) !== null) {
        var cr = customLookup[m[0].toLowerCase()];
        var cs = m.index;
        var ce = cs + m[0].length;
        if (cr != null && cr !== m[0] && !overlaps(spans, cs, ce)) {
          spans.push({ start: cs, end: ce, rep: cr });
        }
        if (m.index === customRe.lastIndex) customRe.lastIndex++;
      }
    }
    if (maskIps) {
      ipv4Re.lastIndex = 0;
      while ((m = ipv4Re.exec(text)) !== null) {
        var repIp = fakeIp(m[0]);
        var is0 = m.index;
        var ie0 = is0 + m[0].length;
        if (repIp !== m[0] && !overlaps(spans, is0, ie0)) {
          spans.push({ start: is0, end: ie0, rep: repIp });
        }
        if (m.index === ipv4Re.lastIndex) ipv4Re.lastIndex++;
      }
      ipv6Re.lastIndex = 0;
      while ((m = ipv6Re.exec(text)) !== null) {
        var rep6 = fakeIpv6(m[0]);
        var i6s = m.index;
        var i6e = i6s + m[0].length;
        if (rep6 !== m[0] && !overlaps(spans, i6s, i6e)) {
          spans.push({ start: i6s, end: i6e, rep: rep6 });
        }
        if (m.index === ipv6Re.lastIndex) ipv6Re.lastIndex++;
      }
    }
    spans.sort(function (a, b) {
      return a.start - b.start;
    });
    return spans;
  }

  function inEditable(node) {
    var p = node.nodeType === 3 ? node.parentNode : node;
    while (p) {
      if (p.nodeType === 1) {
        var tag = p.tagName;
        if (tag === 'SCRIPT' || tag === 'STYLE' || tag === 'TEXTAREA' || tag === 'INPUT') return true;
        if (p.isContentEditable) return true;
      }
      p = p.parentNode;
    }
    return false;
  }

  function fix(node) {
    if (!emailRe && !hasPhones && !customRe && !maskIps) return;
    if (inEditable(node)) return;
    var v = node.nodeValue;
    if (!v) return;
    var nv = rewrite(v);
    if (nv !== v) node.nodeValue = nv;
  }

  function fixTitle(doc) {
    if (!doc || (!emailRe && !hasPhones && !customRe && !maskIps)) return;
    try {
      var t = doc.title;
      if (t) {
        var nt = rewrite(t);
        if (nt !== t) doc.title = nt;
      }
    } catch (e) {}
    try {
      if (doc.getElementsByTagName) {
        var titles = doc.getElementsByTagName('title');
        for (var i = 0; i < titles.length; i++) {
          var el = titles[i];
          var tc = el.textContent;
          if (tc) {
            var ntc = rewrite(tc);
            if (ntc !== tc) el.textContent = ntc;
          }
        }
      }
    } catch (e) {}
  }

  function hookTitle(win) {
    try {
      window.__ibRewrite = rewrite;
      if (!win || !win.Document || !win.Document.prototype) return;
      var proto = win.Document.prototype;
      if (proto.__ibTitleHooked !== 2) {
        var desc = Object.getOwnPropertyDescriptor(proto, 'title');
        if (desc && desc.configurable && typeof desc.get === 'function' && typeof desc.set === 'function') {
          proto.__ibTitleHooked = 2;
          var origGet = desc.get;
          var origSet = desc.set;
          Object.defineProperty(proto, 'title', {
            configurable: true,
            enumerable: desc.enumerable,
            get: function () {
              var v = origGet.call(this);
              var rw = window.__ibRewrite || rewrite;
              return typeof v === 'string' ? rw(v) : v;
            },
            set: function (val) {
              var s = val == null ? '' : String(val);
              var rw = window.__ibRewrite || rewrite;
              return origSet.call(this, rw(s));
            },
          });
        }
      }
    } catch (e) {}
    try {
      if (!win || !win.HTMLTitleElement || !win.HTMLTitleElement.prototype) return;
      var tproto = win.HTMLTitleElement.prototype;
      if (tproto.__ibTitleTextHooked !== 2) {
        var tdesc = Object.getOwnPropertyDescriptor(tproto, 'text');
        if (tdesc && tdesc.configurable && typeof tdesc.get === 'function' && typeof tdesc.set === 'function') {
          tproto.__ibTitleTextHooked = 2;
          var tOrigGet = tdesc.get;
          var tOrigSet = tdesc.set;
          Object.defineProperty(tproto, 'text', {
            configurable: true,
            enumerable: tdesc.enumerable,
            get: function () {
              var v = tOrigGet.call(this);
              var rw = window.__ibRewrite || rewrite;
              return typeof v === 'string' ? rw(v) : v;
            },
            set: function (val) {
              var s = val == null ? '' : String(val);
              var rw = window.__ibRewrite || rewrite;
              return tOrigSet.call(this, rw(s));
            },
          });
        }
      }
    } catch (e) {}
  }

  function fixAttrsOnEl(el) {
    if ((!emailRe && !hasPhones && !customRe && !maskIps) || !el || el.nodeType !== 1 || !el.getAttribute) return;
    if (inEditable(el)) return;
    for (var i = 0; i < ATTRS.length; i++) {
      var a = ATTRS[i];
      var v = el.getAttribute(a);
      if (v) {
        var nv = rewrite(v);
        if (nv !== v) el.setAttribute(a, nv);
      }
    }
  }

  function fixAttrs(root) {
    if ((!emailRe && !hasPhones && !customRe && !maskIps) || !root) return;
    if (root.nodeType === 1) fixAttrsOnEl(root);
    if (!root.querySelectorAll) return;
    var els;
    try {
      els = root.querySelectorAll(ATTR_SEL);
    } catch (e) {
      return;
    }
    for (var i = 0; i < els.length; i++) {
      fixAttrsOnEl(els[i]);
    }
  }

  function fixSplitNodes(el) {
    if (!el || el.nodeType !== 1) return;
    if (el.tagName === 'BODY' || el.tagName === 'HTML' || el.tagName === 'HEAD') return;
    if (inEditable(el)) return;
    var doc = el.ownerDocument || document;
    var tw;
    try {
      tw = doc.createTreeWalker(el, NodeFilter.SHOW_TEXT, null);
    } catch (e) {
      return;
    }
    var nodes = [];
    var parts = [];
    var total = 0;
    var n;
    while ((n = tw.nextNode())) {
      if (inEditable(n)) continue;
      var v = n.nodeValue;
      if (!v) continue;
      var start = total;
      total += v.length;
      if (total > 600) return;
      nodes.push({ node: n, start: start, end: total });
      parts.push(v);
    }
    if (nodes.length < 2) return;
    var full = parts.join('');
    var spans = collectSpans(full);
    if (!spans.length) return;

    for (var i = spans.length - 1; i >= 0; i--) {
      var sp = spans[i];
      var firstIdx = -1;
      var lastIdx = -1;
      for (var j = 0; j < nodes.length; j++) {
        if (nodes[j].end > sp.start && nodes[j].start < sp.end) {
          if (firstIdx < 0) firstIdx = j;
          lastIdx = j;
        }
      }
      if (firstIdx < 0) continue;
      if (firstIdx === lastIdx) {
        var single = nodes[firstIdx];
        var sv = single.node.nodeValue;
        var sls = sp.start - single.start;
        var sle = sp.end - single.start;
        var snv = sv.slice(0, sls) + sp.rep + sv.slice(sle);
        if (snv !== sv) single.node.nodeValue = snv;
      } else {
        for (var k = lastIdx; k > firstIdx; k--) {
          var tail = nodes[k];
          var tv = tail.node.nodeValue;
          var tls = Math.max(0, sp.start - tail.start);
          var tle = Math.min(tv.length, sp.end - tail.start);
          var tnv = tv.slice(0, tls) + tv.slice(tle);
          if (tnv !== tv) tail.node.nodeValue = tnv;
        }
        var head = nodes[firstIdx];
        var hv = head.node.nodeValue;
        var hls = sp.start - head.start;
        var hnv = hv.slice(0, hls) + sp.rep;
        if (hnv !== hv) head.node.nodeValue = hnv;
      }
    }
  }

  function fixSplit(root) {
    if ((!emailRe && !hasPhones && !customRe && !maskIps) || !root) return;
    if (root.nodeType === 1) fixSplitNodes(root);
    if (!root.querySelectorAll) return;
    var marks;
    try {
      marks = root.querySelectorAll(SPLIT_SEL);
    } catch (e) {
      return;
    }
    if (!marks || !marks.length) return;
    var seen = typeof Set === 'function' ? new Set() : null;
    for (var i = 0; i < marks.length; i++) {
      var p = marks[i].parentNode;
      for (var depth = 0; depth < 2 && p && p.nodeType === 1; depth++) {
        if (p.tagName === 'BODY' || p.tagName === 'HTML') break;
        if (!seen || !seen.has(p)) {
          if (seen) seen.add(p);
          fixSplitNodes(p);
        }
        p = p.parentNode;
      }
    }
  }

  function walk(root) {
    if ((!emailRe && !hasPhones && !customRe && !maskIps) || !root) return;
    if (root.nodeType === 3) {
      fix(root);
      return;
    }
    if (root.nodeType !== 1 && root.nodeType !== 9 && root.nodeType !== 11) return;
    var doc = root.ownerDocument || document;

    var tw = doc.createTreeWalker(root, NodeFilter.SHOW_TEXT | NodeFilter.SHOW_ELEMENT, null);
    var texts = [];
    var shadows = [];
    if (root.nodeType === 1 && root.shadowRoot) shadows.push(root.shadowRoot);
    var n;
    while ((n = tw.nextNode())) {
      if (n.nodeType === 3) texts.push(n);
      else if (n.shadowRoot) shadows.push(n.shadowRoot);
    }
    for (var i = 0; i < texts.length; i++) fix(texts[i]);
    fixSplit(root);
    fixAttrs(root);
    for (var s = 0; s < shadows.length; s++) processShadow(shadows[s]);
  }

  function hookFrame(frame) {
    try {
      if (frame.contentDocument) processDoc(frame.contentDocument);
    } catch (e) {}
    if (!frame.__ibLoad) {
      frame.__ibLoad = 1;
      try {
        frame.addEventListener('load', function () {
          try {
            processDoc(frame.contentDocument);
          } catch (e) {}
        });
      } catch (e) {}
    }
  }

  function scanFrames(root) {
    var list;
    try {
      list = root.querySelectorAll ? root.querySelectorAll('iframe, frame') : [];
    } catch (e) {
      return;
    }
    for (var i = 0; i < list.length; i++) hookFrame(list[i]);
  }

  function onMutations(muts) {
    for (var i = 0; i < muts.length; i++) {
      var m = muts[i];
      if (m.type === 'attributes') {
        fixAttrsOnEl(m.target);
        continue;
      }
      if (m.type === 'characterData') {
        fix(m.target);

        var pe = m.target.parentNode;
        if (pe && pe.nodeType === 1) {
          if (pe.tagName === 'TITLE' && pe.ownerDocument) fixTitle(pe.ownerDocument);
          fixSplit(pe);
          if (pe.parentNode && pe.parentNode.nodeType === 1) fixSplit(pe.parentNode);
        }
      } else {
        for (var j = 0; j < m.addedNodes.length; j++) {
          var an = m.addedNodes[j];
          if (an.nodeType === 3) {
            fix(an);
          } else if (an.nodeType === 1) {
            if (an.tagName === 'TITLE' && an.ownerDocument) fixTitle(an.ownerDocument);
            if (an.tagName === 'IFRAME' || an.tagName === 'FRAME') hookFrame(an);
            walk(an);
            scanFrames(an);
          }
        }
        if (m.target && m.target.nodeType === 1) {
          fixSplitNodes(m.target);
          if (m.target.parentNode && m.target.parentNode.nodeType === 1) {
            fixSplitNodes(m.target.parentNode);
          }
        }
      }
    }
  }

  function processDoc(doc) {
    if (!doc) return;
    if (doc.defaultView) {
      hookAttachShadow(doc.defaultView);
      hookTitle(doc.defaultView);
    }
    fixTitle(doc);

    var target = doc.documentElement || doc;
    for (var i = 0; i < docs.length; i++) {
      if (docs[i] === doc) {
        walk(doc.documentElement || doc.body || doc);
        scanFrames(doc);
        return;
      }
    }
    docs.push(doc);
    walk(doc.documentElement || doc.body || doc);
    try {
      if (doc.__ibObs) {
        try { doc.__ibObs.disconnect(); } catch (e) {}
      }
      var obs = new MutationObserver(onMutations);
      obs.observe(target, {
        childList: true,
        subtree: true,
        characterData: true,
        attributes: true,
        attributeFilter: ATTRS,
      });
      doc.__ibObs = obs;
    } catch (e) {}
    scanFrames(doc);
  }

  function hookAttachShadow(win) {
    try {
      window.__ibProcessShadow = processShadow;
      var proto = win && win.Element && win.Element.prototype;
      if (!proto || proto.__ibShadowHooked === 2) return;
      var orig = proto.__ibOrigAttachShadow || proto.attachShadow;
      if (typeof orig !== 'function') return;
      proto.__ibOrigAttachShadow = orig;
      proto.__ibShadowHooked = 2;
      proto.attachShadow = function () {
        var root = orig.apply(this, arguments);
        try {
          (window.__ibProcessShadow || processShadow)(root);
        } catch (e) {}
        return root;
      };
    } catch (e) {}
  }

  function processShadow(sr) {
    if (!sr) return;
    for (var i = 0; i < docs.length; i++) {
      if (docs[i] === sr) {
        walk(sr);
        return;
      }
    }
    docs.push(sr);
    walk(sr);
    try {
      if (sr.__ibObs) {
        try { sr.__ibObs.disconnect(); } catch (e) {}
      }
      var obs = new MutationObserver(onMutations);
      obs.observe(sr, {
        childList: true,
        subtree: true,
        characterData: true,
        attributes: true,
        attributeFilter: ATTRS,
      });
      sr.__ibObs = obs;
    } catch (e) {}
  }

  function boot() {
    hookAttachShadow(window);
    hookTitle(window);
    processDoc(document);
  }

  window.__intelbyteAgent = {
    _v: 2,
    data: null,
    frames: function () {
      return docs.length;
    },
    update: function (data) {
      var s = JSON.stringify(data);
      if (s !== this.data) {
        this.data = s;
        rebuild(data);
        window.__ibRewrite = rewrite;
      }
      var hasMain = false;
      for (var i = 0; i < docs.length; i++) {
        try {
          var d = docs[i];
          if (d === document) hasMain = true;
          if (d && d.nodeType === 9) {
            if (d.defaultView) hookTitle(d.defaultView);
            fixTitle(d);
            walk(d.documentElement || d.body || d);
            scanFrames(d);
          } else {
            walk(d);
          }
        } catch (e) {}
      }
      if (!hasMain && docs.length > 0) processDoc(document);
    },
  };

  window.__intelbyteAgent.update(DATA);
  boot();
}

export function buildPayload(data) {
  return '(' + agent.toString() + ')(' + JSON.stringify(data) + ');';
}
