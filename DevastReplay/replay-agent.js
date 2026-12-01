/*devast-agent*/
// Agente injetado na pagina ANTES do jogo (Page.addScriptToEvaluateOnNewDocument) pelo DevastReplay.
// Dois modos (CFG.mode):
//   "observe": liga um gravador de voo sobre a conexao real (so observa, nada e alterado nos dados).
//   "replay" : troca window.WebSocket por um servidor FALSO que reproduz frames gravados. Nada sai para a rede.
// O host (C#) substitui __CFG__ por um objeto JSON e recebe tudo pelo binding window.__devastTrace.
(() => {
  'use strict';
  if (window !== window.top) return;            // so a pagina principal
  if (window.__devastAgent) return;
  window.__devastAgent = true;

  const CFG = __CFG__;
  const REPLAY = CFG.mode === 'replay';

  // ---- originais (antes de qualquer hook) ----
  const nSetTimeout = window.setTimeout.bind(window);
  const nSetInterval = window.setInterval.bind(window);
  const nRAF = window.requestAnimationFrame.bind(window);
  const now = () => performance.timeOrigin + performance.now();   // epoch ms (relogio da mesma maquina do host)

  // ---- envio em lotes para o host ----
  let buf = [];
  const flush = () => {
    if (!buf.length) return;
    const ev = buf; buf = [];
    try { window.__devastTrace(JSON.stringify({ ev })); } catch (e) { /* sem host: ignora */ }
  };
  const emit = (o) => { buf.push(o); if (buf.length >= 2000) flush(); };
  nSetInterval(flush, 250);
  addEventListener('pagehide', flush);

  // ---- utilidades ----
  function stack(skip, max) {
    let s = '';
    try { throw new Error(); } catch (e) { s = String(e.stack || ''); }
    const from = 1 + (skip || 0);
    return s.split('\n').slice(from, from + (max || 8)).map((l) => l.trim().replace(/^at /, ''));
  }
  const b64 = (u8) => {
    let s = '';
    for (let i = 0; i < u8.length; i += 0x8000) s += String.fromCharCode.apply(null, u8.subarray(i, i + 0x8000));
    return btoa(s);
  };
  const fromB64 = (s) => {
    const r = atob(s); const u = new Uint8Array(r.length);
    for (let i = 0; i < r.length; i++) u[i] = r.charCodeAt(i);
    return u;
  };
  const hexHead = (u8, n) => Array.from(u8.subarray(0, n || 32), (x) => x.toString(16).padStart(2, '0')).join('');
  const toU8 = (d) => {
    if (d instanceof ArrayBuffer) return new Uint8Array(d);
    if (ArrayBuffer.isView(d)) return new Uint8Array(d.buffer, d.byteOffset, d.byteLength);
    return null;
  };

  // ---- contadores agregados (1 evento 'tick' por segundo) ----
  const C = { raf: 0, to: 0, iv: 0, wsIn: 0, wsOut: 0, canvas: {}, text: new Set(), long: 0 };
  nSetInterval(() => {
    const heap = (performance.memory && performance.memory.usedJSHeapSize) || 0;
    emit({ k: 'tick', t: now(), raf: C.raf, timeouts: C.to, intervals: C.iv, ws_in: C.wsIn, ws_out: C.wsOut,
      canvas: C.canvas, text: Array.from(C.text), longtasks: C.long, heap });
    C.raf = C.to = C.iv = C.wsIn = C.wsOut = C.long = 0; C.canvas = {}; C.text = new Set();
  }, 1000);

  // ---- WebSocket: descricao do que o cliente envia ----
  const logSend = (id, data, extra) => {
    const t = now(); const st = stack(3, 8);
    C.wsOut++;
    const u8 = toU8(data);
    if (typeof data === 'string') {
      emit(Object.assign({ k: 'ws.send', t, id, op: 1, len: data.length, text: data.slice(0, 2000), stack: st }, extra));
    } else if (u8) {
      emit(Object.assign({ k: 'ws.send', t, id, op: 2, len: u8.length, hex: hexHead(u8, 48), b64: u8.length <= 4096 ? b64(u8) : undefined, stack: st }, extra));
    } else if (typeof Blob !== 'undefined' && data instanceof Blob) {
      data.arrayBuffer().then((ab) => {
        const b = new Uint8Array(ab);
        emit(Object.assign({ k: 'ws.send', t, id, op: 2, len: b.length, hex: hexHead(b, 48), b64: b.length <= 4096 ? b64(b) : undefined, stack: st, blob: 1 }, extra));
      });
    } else {
      emit(Object.assign({ k: 'ws.send', t, id, op: 0, len: -1, stack: st }, extra));
    }
  };
  const logMsg = (id, data, extra) => {
    C.wsIn++;
    const t = now();
    if (typeof data === 'string') emit(Object.assign({ k: 'ws.msg', t, id, op: 1, len: data.length, text: data.slice(0, 300) }, extra));
    else { const u8 = toU8(data); emit(Object.assign({ k: 'ws.msg', t, id, op: 2, len: u8 ? u8.length : -1, hex: u8 ? hexHead(u8, 32) : '' }, extra)); }
  };

  let wsSeq = 0;
  const RealWS = window.WebSocket;

  if (!REPLAY) {
    // ===== modo observe: espia a conexao real (nao altera dados) =====
    class SpyWS extends RealWS {
      constructor(url, protocols) {
        super(url, protocols);
        const id = ++wsSeq;
        this.__id = id;
        emit({ k: 'ws.new', t: now(), id, url: String(url).slice(0, 300), stack: stack(2, 8) });
        this.addEventListener('open', () => emit({ k: 'ws.open', t: now(), id }));
        this.addEventListener('close', (e) => emit({ k: 'ws.close', t: now(), id, code: e.code, reason: e.reason }));
        this.addEventListener('error', () => emit({ k: 'ws.error', t: now(), id }));
        this.addEventListener('message', (e) => logMsg(id, e.data));
      }
      send(d) { logSend(this.__id, d); return super.send(d); }
    }
    window.WebSocket = SpyWS;
  }

  // ===== modo replay: servidor falso =====
  const R = {
    frames: [], inputs: [], fi: 0, ii: 0, vt: 0, speed: CFG.speed || 1,
    paused: !!CFG.paused, started: false, target: null, sockets: [], ended: false,
    recordedPath: CFG.wsPath || null,
  };

  let deliver = null, fireInput = null, drain = null;   // definidos no bloco replay; usados por __devastCtl

  if (REPLAY) {
    const pathOf = (u) => { try { return new URL(u, location.href).pathname; } catch (e) { return ''; } };

    class FakeWS extends EventTarget {
      constructor(url, protocols) {
        super();
        this.url = String(url); this.protocol = ''; this.extensions = ''; this.bufferedAmount = 0;
        this.readyState = 0; this.binaryType = 'blob';
        this.onopen = this.onmessage = this.onclose = this.onerror = null;
        this.__id = ++wsSeq;
        R.sockets.push(this);
        emit({ k: 'ws.new', t: now(), id: this.__id, url: this.url.slice(0, 300), fake: 1, stack: stack(2, 8) });
        // alvo dos frames: o 1o socket; se houver um cujo caminho bate com o gravado, ele tem preferencia
        const match = R.recordedPath && pathOf(this.url) === R.recordedPath;
        if (!R.target || (match && R.fi === 0 && pathOf(R.target.url) !== R.recordedPath)) R.target = this;
        nSetTimeout(() => {
          this.readyState = 1;
          this.__fire('open', new Event('open'));
          emit({ k: 'ws.open', t: now(), id: this.__id, fake: 1 });
        }, 0);
      }
      __fire(type, ev) {
        const h = this['on' + type];
        if (typeof h === 'function') { try { h.call(this, ev); } catch (e) { emit({ k: 'exception', t: now(), where: 'ws.on' + type, text: String(e && e.stack || e) }); } }
        this.dispatchEvent(ev);
      }
      send(d) {
        if (this.readyState === 0) throw new DOMException("Failed to execute 'send' on 'WebSocket': Still in CONNECTING state.", 'InvalidStateError');
        if (this.readyState !== 1) return;
        logSend(this.__id, d, { fake: 1 });
      }
      close(code, reason) {
        if (this.readyState >= 2) return;
        this.readyState = 2;
        nSetTimeout(() => {
          this.readyState = 3;
          const ev = new Event('close'); ev.code = code || 1000; ev.reason = reason || ''; ev.wasClean = true;
          this.__fire('close', ev);
          emit({ k: 'ws.close', t: now(), id: this.__id, code: ev.code, fake: 1 });
        }, 0);
      }
    }
    FakeWS.CONNECTING = 0; FakeWS.OPEN = 1; FakeWS.CLOSING = 2; FakeWS.CLOSED = 3;
    FakeWS.prototype.CONNECTING = 0; FakeWS.prototype.OPEN = 1; FakeWS.prototype.CLOSING = 2; FakeWS.prototype.CLOSED = 3;
    window.WebSocket = FakeWS;

    deliver = (f) => {       // f = [rel_ms, opcode, payload(b64 ou texto), n_original]
      const sock = R.target;
      if (!sock || sock.readyState !== 1) return;
      let data; let len; let hex = '';
      if (f[1] === 1) { data = f[2]; len = data.length; }
      else {
        const u8 = fromB64(f[2]); len = u8.length; hex = hexHead(u8, 32);
        data = sock.binaryType === 'arraybuffer' ? u8.buffer : new Blob([u8]);
      }
      C.wsIn++;
      emit({ k: 'ws.msg', t: now(), id: sock.__id, i: R.fi - 1, n: f[3], op: f[1], len, rel: f[0], hex, text: f[1] === 1 ? f[2].slice(0, 300) : undefined, fake: 1 });
      sock.__fire('message', new MessageEvent('message', { data, origin: new URL(sock.url, location.href).origin }));
    };

    // ---- entrada reproduzida (eventos DOM sinteticos; isTrusted=false) ----
    const VK = { Space: 32, ShiftLeft: 16, ShiftRight: 16, ControlLeft: 17, ControlRight: 17, AltLeft: 18, AltRight: 18, Enter: 13,
      Escape: 27, Tab: 9, Backspace: 8, ArrowLeft: 37, ArrowUp: 38, ArrowRight: 39, ArrowDown: 40 };
    const vkOf = (c) => {
      if (VK[c] !== undefined) return VK[c];
      let m;
      if ((m = /^Key([A-Z])$/.exec(c))) return m[1].charCodeAt(0);
      if ((m = /^Digit([0-9])$/.exec(c))) return 48 + Number(m[1]);
      if ((m = /^F([0-9]{1,2})$/.exec(c))) return 111 + Number(m[1]);
      return 0;
    };
    const keyOf = (c) => {
      let m;
      if ((m = /^Key([A-Z])$/.exec(c))) return m[1].toLowerCase();
      if ((m = /^Digit([0-9])$/.exec(c))) return m[1];
      return c === 'Space' ? ' ' : c;
    };
    fireInput = (e) => {
      try {
        const sx = e.w ? innerWidth / e.w : 1, sy = e.h ? innerHeight / e.h : 1;
        if (e.k === 'kd' || e.k === 'ku') {
          const vk = vkOf(e.c);
          const ev = new KeyboardEvent(e.k === 'kd' ? 'keydown' : 'keyup', { code: e.c, key: keyOf(e.c), keyCode: vk, which: vk, bubbles: true, cancelable: true,
            shiftKey: !!(e.m & 1), ctrlKey: !!(e.m & 2), altKey: !!(e.m & 4), metaKey: !!(e.m & 8) });
          (document.activeElement || document.body).dispatchEvent(ev);
        } else if (e.k === 'm' || e.k === 'md' || e.k === 'mu') {
          const x = Math.round(e.x * sx), y = Math.round(e.y * sy);
          const type = e.k === 'm' ? 'mousemove' : e.k === 'md' ? 'mousedown' : 'mouseup';
          const tgt = document.elementFromPoint(x, y) || document.body;
          tgt.dispatchEvent(new MouseEvent(type, { clientX: x, clientY: y, screenX: x, screenY: y, button: e.b || 0, buttons: e.k === 'md' ? (1 << (e.b || 0)) : 0,
            movementX: e.dx || 0, movementY: e.dy || 0, bubbles: true, cancelable: true, view: window }));
        } else if (e.k === 'wh') {
          document.body.dispatchEvent(new WheelEvent('wheel', { deltaY: e.dy || 0, bubbles: true, cancelable: true }));
        }
      } catch (err) { emit({ k: 'exception', t: now(), where: 'input', text: String(err && err.stack || err) }); }
    };

    drain = (budget) => {
      let n = 0;
      while (R.fi < R.frames.length && R.frames[R.fi][0] <= R.vt && n++ < budget) { R.fi++; deliver(R.frames[R.fi - 1]); }
      n = 0;
      while (R.ii < R.inputs.length && R.inputs[R.ii].r <= R.vt && n++ < budget) { fireInput(R.inputs[R.ii++]); }
      if (!R.ended && R.started && R.fi >= R.frames.length && R.ii >= R.inputs.length && R.frames.length) {
        R.ended = true; emit({ k: 'replay.end', t: now(), frames: R.frames.length });
      }
    };

    let lastP = performance.now();
    nSetInterval(() => {
      const p = performance.now(); const dt = p - lastP; lastP = p;
      if (!R.started || R.paused || !R.target || R.target.readyState !== 1) return;
      R.vt += dt * R.speed;
      drain(500);
    }, 4);

    // ---- chamadas do host ----
    window.__devastReplayPush = (arr) => { for (let i = 0; i < arr.length; i++) R.frames.push(arr[i]); };
    window.__devastReplayPushInput = (arr) => { for (let i = 0; i < arr.length; i++) R.inputs.push(arr[i]); R.inputs.sort((a, b) => a.r - b.r); };
    window.__devastReplayGo = () => { R.started = true; lastP = performance.now(); emit({ k: 'replay.go', t: now(), frames: R.frames.length, inputs: R.inputs.length }); };
  }

  // ---- controles (valem para o HUD e para o console do host) ----
  const pos = () => ({ i: R.fi, total: R.frames.length, vt: Math.round(R.vt), speed: R.speed, paused: R.paused, started: R.started, ended: R.ended });
  window.__devastCtl = {
    pause() { R.paused = true; emit({ k: 'replay.pause', t: now(), pos: pos() }); },
    resume() { R.paused = false; emit({ k: 'replay.resume', t: now(), pos: pos() }); },
    step(n) {
      if (!REPLAY) return;
      n = n || 1;
      for (let k = 0; k < n && R.fi < R.frames.length; k++) { const f = R.frames[R.fi++]; R.vt = Math.max(R.vt, f[0]); deliver(f); }
      while (R.ii < R.inputs.length && R.inputs[R.ii].r <= R.vt) fireInput(R.inputs[R.ii++]);
      emit({ k: 'replay.step', t: now(), pos: pos() });
    },
    speed(x) { R.speed = Number(x) > 0 ? Number(x) : 1; emit({ k: 'replay.speed', t: now(), pos: pos() }); },
    mark(label) { emit({ k: 'mark', t: now(), label: String(label).slice(0, 200) }); flush(); },
    status: pos,
  };
  // ---- hooks do gravador de voo (valem nos dois modos) ----
  let tcalls = 0;
  const _st = window.setTimeout, _si = window.setInterval;
  window.setTimeout = function (fn, d) {
    C.to++;
    if ((tcalls++ % 97) === 0 || typeof fn === 'string') emit({ k: 'timer.new', t: now(), kind: 'timeout', delay: d, str: typeof fn === 'string' ? fn.slice(0, 300) : undefined, stack: stack(2, 4) });
    return _st.apply(this, arguments);
  };
  window.setInterval = function (fn, d) {
    C.iv++;
    emit({ k: 'timer.new', t: now(), kind: 'interval', delay: d, str: typeof fn === 'string' ? fn.slice(0, 300) : undefined, stack: stack(2, 4) });
    return _si.apply(this, arguments);
  };
  window.requestAnimationFrame = function (cb) { return nRAF(function () { C.raf++; return cb.apply(this, arguments); }); };

  const seenL = new Set();
  const _ael = EventTarget.prototype.addEventListener;
  EventTarget.prototype.addEventListener = function (type, fn, opt) {
    try {
      const self = this === undefined || this === null ? window : this;   // chamada solta: o nativo usa window
      const tag = self.tagName || Object.prototype.toString.call(self).slice(8, -1);
      const st = stack(2, 2);
      const key = type + '|' + tag + '|' + (st[0] || '');
      if (!seenL.has(key) && seenL.size < 500) {
        seenL.add(key);
        emit({ k: 'listener', t: now(), type, target: String(tag), fn: typeof fn === 'function' ? (fn.name || 'anon') : 'obj', stack: st });
      }
    } catch (e) { /* nunca quebra o jogo */ }
    return _ael.apply(this, arguments);
  };

  const seenS = new Set();
  for (const m of ['setItem', 'getItem', 'removeItem']) {
    const orig = Storage.prototype[m];
    Storage.prototype[m] = function (key, val) {
      try {
        const sk = m + '|' + key;
        if (!seenS.has(sk) && seenS.size < 300) { seenS.add(sk); emit({ k: 'storage', t: now(), op: m, key: String(key).slice(0, 100), vlen: val === undefined ? undefined : String(val).length }); }
      } catch (e) { /* ignora */ }
      return orig.apply(this, arguments);
    };
  }

  const _fetch = window.fetch;
  if (_fetch) window.fetch = function (input, init) {
    try { emit({ k: 'net.fetch', t: now(), url: String(input && input.url || input).slice(0, 300), method: (init && init.method) || 'GET' }); } catch (e) { /* ignora */ }
    return _fetch.apply(this, arguments);
  };
  const _xo = XMLHttpRequest.prototype.open;
  XMLHttpRequest.prototype.open = function (method, url) {
    try { emit({ k: 'net.xhr', t: now(), url: String(url).slice(0, 300), method }); } catch (e) { /* ignora */ }
    return _xo.apply(this, arguments);
  };

  if (window.WebAssembly) {
    for (const m of ['instantiate', 'compile']) {
      const orig = WebAssembly[m];
      WebAssembly[m] = function (src) {
        try { emit({ k: 'wasm', t: now(), op: m, bytes: (src && (src.byteLength || src.length)) || -1, stack: stack(2, 4) }); } catch (e) { /* ignora */ }
        return orig.apply(this, arguments);
      };
    }
  }

  const seenC = new Set();
  const _gc = HTMLCanvasElement.prototype.getContext;
  HTMLCanvasElement.prototype.getContext = function (type) {
    try {
      const key = type + '|' + this.width + 'x' + this.height;
      if (!seenC.has(key) && seenC.size < 50) { seenC.add(key); emit({ k: 'canvas.ctx', t: now(), type, w: this.width, h: this.height }); }
    } catch (e) { /* ignora */ }
    return _gc.apply(this, arguments);
  };
  if (CFG.canvas && window.CanvasRenderingContext2D) {
    const P = CanvasRenderingContext2D.prototype;
    for (const name of Object.getOwnPropertyNames(P)) {
      const d = Object.getOwnPropertyDescriptor(P, name);
      if (!d || typeof d.value !== 'function' || name === 'constructor') continue;
      const orig = d.value;
      P[name] = function () {
        C.canvas[name] = (C.canvas[name] || 0) + 1;
        if ((name === 'fillText' || name === 'strokeText') && C.text.size < 40) C.text.add(String(arguments[0]).slice(0, 60));
        return orig.apply(this, arguments);
      };
    }
  }

  _ael.call(window, 'error', (e) => emit({ k: 'error', t: now(), msg: String(e.message).slice(0, 300), file: e.filename, line: e.lineno, col: e.colno, stack: e.error && e.error.stack ? String(e.error.stack).split('\n').slice(0, 8) : undefined }));
  _ael.call(window, 'unhandledrejection', (e) => emit({ k: 'rejection', t: now(), reason: String(e.reason && e.reason.stack || e.reason).slice(0, 500) }));
  _ael.call(document, 'visibilitychange', () => emit({ k: 'visibility', t: now(), state: document.visibilityState }));
  try {
    new PerformanceObserver((l) => { for (const en of l.getEntries()) { C.long++; emit({ k: 'longtask', t: now(), ms: Math.round(en.duration) }); } }).observe({ entryTypes: ['longtask'] });
  } catch (e) { /* sem suporte */ }

  if (CFG.seed !== undefined && CFG.seed !== null) {      // Math.random deterministico (reproducibilidade entre execucoes)
    let s = (Number(CFG.seed) >>> 0) || 1;
    Math.random = () => { s |= 0; s = (s + 0x6D2B79F5) | 0; let t = Math.imul(s ^ (s >>> 15), 1 | s); t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t; return ((t ^ (t >>> 14)) >>> 0) / 4294967296; };
  }

  // ---- HUD (modo replay) ----
  if (REPLAY && CFG.hud !== false) {
    const mount = () => {
      if (!document.body || document.getElementById('__devast_hud')) return;
      const d = document.createElement('div');
      d.id = '__devast_hud';
      d.style.cssText = 'position:fixed;right:8px;bottom:8px;z-index:2147483647;font:12px monospace;background:#000c;color:#0f0;padding:6px 8px;border-radius:6px;user-select:none;display:flex;gap:6px;align-items:center';
      const lab = document.createElement('span');
      const btn = (t, f) => { const b = document.createElement('button'); b.textContent = t; b.style.cssText = 'font:12px monospace;cursor:pointer'; _ael.call(b, 'click', (e) => { e.stopPropagation(); f(); }); d.appendChild(b); return b; };
      btn('play/pause', () => (R.paused ? window.__devastCtl.resume() : window.__devastCtl.pause()));
      btn('step', () => window.__devastCtl.step(1));
      btn('step 10', () => window.__devastCtl.step(10));
      const sel = document.createElement('select');
      for (const v of [0.25, 0.5, 1, 2, 4, 8]) { const o = document.createElement('option'); o.value = v; o.textContent = 'x' + v; if (v === R.speed) o.selected = true; sel.appendChild(o); }
      _ael.call(sel, 'change', () => window.__devastCtl.speed(sel.value));
      d.appendChild(sel); d.appendChild(lab);
      document.body.appendChild(d);
      _si(() => { const p = pos(); lab.textContent = (p.paused ? 'PAUSADO ' : p.ended ? 'FIM ' : 'REPLAY ') + p.i + '/' + p.total + '  t=' + (p.vt / 1000).toFixed(1) + 's'; }, 200);
    };
    if (document.readyState === 'loading') _ael.call(document, 'DOMContentLoaded', mount); else mount();
  }

  emit({ k: 'agent.ready', t: now(), mode: CFG.mode, url: location.href, ua: navigator.userAgent, w: innerWidth, h: innerHeight });
  flush();
})();
