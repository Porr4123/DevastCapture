// Referência comentada do script embutido em Program.cs (recorderJs). Placeholder __HZ__ = taxa do mouse.
(() => {
  if (window.__devastRec) return;
  window.__devastRec = true;
  const HZ = __HZ__;                       // amostragem do mouse (Hz)
  const send = (o) => { try { window.__devastInput(JSON.stringify(o)); } catch (e) {} };
  const now = () => performance.timeOrigin + performance.now();   // epoch ms (relogio da mesma maquina do capturador)
  const editable = (t) => !!t && (t.isContentEditable || /^(INPUT|TEXTAREA|SELECT)$/.test(t.tagName || ''));
  const mods = (e) => (e.shiftKey ? 1 : 0) | (e.ctrlKey ? 2 : 0) | (e.altKey ? 4 : 0) | (e.metaKey ? 8 : 0);
  let buf = [];
  let mx = null, my = null, mdx = 0, mdy = 0;

  // Teclado: grava o CODIGO da tecla (KeyW, Space...), nunca o caractere. Em campos de texto (ex.: chat) grava so "TYPING".
  addEventListener('keydown', (e) => { if (e.repeat) return; buf.push({ k: 'kd', t: now(), c: editable(e.target) ? 'TYPING' : e.code, m: mods(e) }); }, true);
  addEventListener('keyup', (e) => { buf.push({ k: 'ku', t: now(), c: editable(e.target) ? 'TYPING' : e.code, m: mods(e) }); }, true);

  // Mouse: posicao mais recente + movimento acumulado, amostrados em taxa fixa
  addEventListener('mousemove', (e) => { mx = e.clientX; my = e.clientY; mdx += e.movementX || 0; mdy += e.movementY || 0; }, true);
  addEventListener('mousedown', (e) => { mx = e.clientX; my = e.clientY; buf.push({ k: 'md', t: now(), b: e.button, x: e.clientX, y: e.clientY }); }, true);
  addEventListener('mouseup', (e) => { buf.push({ k: 'mu', t: now(), b: e.button, x: e.clientX, y: e.clientY }); }, true);
  addEventListener('wheel', (e) => { buf.push({ k: 'wh', t: now(), dy: e.deltaY }); }, { capture: true, passive: true });
  addEventListener('blur', () => { buf.push({ k: 'blur', t: now() }); });
  addEventListener('focus', () => { buf.push({ k: 'focus', t: now() }); });

  setInterval(() => {
    if (mx === null) return;
    buf.push({ k: 'm', t: now(), x: mx, y: my, dx: mdx, dy: mdy });
    mdx = 0; mdy = 0;
  }, 1000 / HZ);

  // Envia em lotes (4x por segundo) com o tamanho da janela, para normalizar a posicao do mouse depois
  setInterval(() => {
    if (!buf.length) return;
    const ev = buf; buf = [];
    send({ w: innerWidth, h: innerHeight, dpr: devicePixelRatio, ev });
  }, 250);
})();
