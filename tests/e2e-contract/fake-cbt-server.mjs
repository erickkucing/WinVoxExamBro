import http from 'node:http';

const PORT = Number(process.env.FAKE_CBT_PORT || 18089);

let state = {
  violations: [],
  answers: []
};

function readBody(req) {
  return new Promise((resolve) => {
    const chunks = [];
    req.on('data', (chunk) => chunks.push(chunk));
    req.on('end', () => resolve(Buffer.concat(chunks).toString('utf8')));
  });
}

const server = http.createServer(async (req, res) => {
  const url = new URL(req.url || '/', `http://127.0.0.1:${PORT}`);

  if (req.method === 'GET' && url.pathname === '/health') {
    res.writeHead(200, { 'Content-Type': 'text/plain' });
    res.end('ok');
    return;
  }

  if (req.method === 'POST' && url.pathname === '/_test/reset') {
    state = { violations: [], answers: [] };
    res.writeHead(200, { 'Content-Type': 'application/json' });
    res.end(JSON.stringify({ ok: true }));
    return;
  }

  if (req.method === 'GET' && url.pathname === '/_test/state') {
    res.writeHead(200, { 'Content-Type': 'application/json' });
    res.end(JSON.stringify(state));
    return;
  }

  if (req.method === 'GET' && url.pathname === '/css/login.css') {
    const css = `
.relative { position: relative; }
.hidden { display: none; }
.login-card { max-width: 420px; margin: 40px auto; font-family: system-ui, sans-serif; }
.input-field {
  box-sizing: border-box;
  display: block;
  width: 100%;
  height: 48px;
  min-height: 44px;
  padding: 12px 48px 12px 40px;
  border: 1px solid #cbd5e1;
  border-radius: 12px;
  font-size: 14px;
}
[data-password-toggle] {
  position: absolute;
  top: 50%;
  transform: translateY(-50%);
  right: 0;
  width: 44px;
  height: 44px;
  min-width: 44px;
  min-height: 44px;
  padding: 0;
  display: flex;
  align-items: center;
  justify-content: center;
  border: 0;
  border-radius: 0 12px 12px 0;
  background: transparent;
  cursor: pointer;
}
.password-toggle-pill {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 32px;
  height: 32px;
  border-radius: 8px;
  pointer-events: none;
}
`;
    res.writeHead(200, { 'Content-Type': 'text/css; charset=utf-8' });
    res.end(css);
    return;
  }

  if (req.method === 'GET' && url.pathname === '/js/cbt-input-ux.js') {
    const js = `
(function (global) {
  'use strict';

  function syncPasswordToggleButton(btn, revealed) {
    if (!btn) return;
    btn.setAttribute('aria-pressed', revealed ? 'true' : 'false');
    var tooltip = btn.getAttribute(revealed ? 'data-tooltip-hide' : 'data-tooltip-show')
      || (revealed ? 'Sembunyikan kata sandi' : 'Tampilkan kata sandi');
    btn.setAttribute('title', tooltip);

    var showIcon = btn.querySelector('.eye-show-icon');
    var hideIcon = btn.querySelector('.eye-hide-icon');
    if (revealed) {
      if (showIcon) showIcon.classList.add('hidden');
      if (hideIcon) hideIcon.classList.remove('hidden');
    } else {
      if (showIcon) showIcon.classList.remove('hidden');
      if (hideIcon) hideIcon.classList.add('hidden');
    }
  }

  function setPasswordVisibility(targetIdOrEl, revealed, triggerBtn) {
    var el = typeof targetIdOrEl === 'string' ? document.getElementById(targetIdOrEl) : targetIdOrEl;
    if (!el || (el.disabled && revealed)) return;

    el.type = revealed ? 'text' : 'password';

    var escapedId = el.id
      ? (typeof CSS !== 'undefined' && typeof CSS.escape === 'function'
        ? CSS.escape(el.id)
        : el.id.replace(/([^\\w-])/g, '\\\\$1'))
      : '';

    if (triggerBtn) {
      syncPasswordToggleButton(triggerBtn, revealed);
    }
    if (escapedId) {
      document.querySelectorAll('[data-password-toggle="' + escapedId + '"]').forEach(function (btn) {
        if (btn !== triggerBtn || !triggerBtn) {
          syncPasswordToggleButton(btn, revealed);
        }
      });
    }
  }

  global.togglePasswordVisibility = function (targetId, btn) {
    var el = typeof targetId === 'string' ? document.getElementById(targetId) : targetId;
    if (!el) return;
    setPasswordVisibility(el, el.type === 'password', btn);
  };

  global.resetPasswordVisibility = function (targetId) {
    setPasswordVisibility(targetId, false);
  };

  document.addEventListener('click', function (e) {
    var btn = e.target && e.target.closest ? e.target.closest('[data-password-toggle]') : null;
    if (!btn) return;
    e.preventDefault();
    var targetId = btn.getAttribute('data-password-toggle');
    if (targetId) {
      global.togglePasswordVisibility(targetId, btn);
    }
  });

  document.addEventListener('reset', function (e) {
    var form = e.target;
    if (!form || !form.querySelectorAll) return;
    requestAnimationFrame(function () {
      form.querySelectorAll('[data-password-toggle]').forEach(function (btn) {
        var id = btn.getAttribute('data-password-toggle');
        if (id) setPasswordVisibility(id, false, btn);
      });
    });
  });
})(typeof window !== 'undefined' ? window : this);
`;
    res.writeHead(200, { 'Content-Type': 'application/javascript; charset=utf-8' });
    res.end(js);
    return;
  }

  if (req.method === 'GET' && url.pathname === '/login') {
    const headers = { 'Content-Type': 'text/html; charset=utf-8' };
    if (url.searchParams.get('csp') === 'strict') {
      headers['Content-Security-Policy'] = "default-src 'self'; script-src 'self'; style-src 'self'";
    }
    const html = `<!doctype html>
<html lang="id">
<head>
  <meta charset="utf-8" />
  <title>Masuk - CBT</title>
  <link rel="stylesheet" href="/css/login.css" />
</head>
<body>
  <main class="login-card">
    <form id="loginForm" method="post" action="/login">
      <div>
        <label for="username">Username *</label>
        <input type="text" id="username" name="username" required autocomplete="username" class="input-field" />
      </div>
      <div id="passwordFieldBlock">
        <label for="password">Kata Sandi *</label>
        <div class="relative">
          <input
            type="password"
            id="password"
            name="password"
            autocomplete="current-password"
            required
            placeholder="Kata sandi akun"
            class="input-field"
          >
          <button type="button"
                  data-password-toggle="password"
                  data-tooltip-show="Tampilkan kata sandi"
                  data-tooltip-hide="Sembunyikan kata sandi"
                  aria-controls="password"
                  aria-pressed="false"
                  aria-label="Tampilkan kata sandi"
                  title="Tampilkan kata sandi">
            <span aria-hidden="true" class="password-toggle-pill">
              <svg class="eye-show-icon" width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.75" aria-hidden="true">
                <path d="M2.062 12.348a1 1 0 0 1 0-.696 10.75 10.75 0 0 1 19.876 0 1 1 0 0 1 0 .696 10.75 10.75 0 0 1-19.876 0"/>
                <circle cx="12" cy="12" r="3"/>
              </svg>
              <svg class="hidden eye-hide-icon" width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.75" aria-hidden="true">
                <path d="m2 2 20 20"/>
              </svg>
            </span>
          </button>
        </div>
      </div>
      <button type="submit" id="loginSubmit">Masuk</button>
    </form>
  </main>
  <script defer src="/js/cbt-input-ux.js"></script>
</body>
</html>`;
    res.writeHead(200, headers);
    res.end(html);
    return;
  }

  if (req.method === 'GET' && url.pathname.startsWith('/exam/workspace/')) {
    const sessionUuid = url.pathname.split('/').pop();
    const html = `<!doctype html>
<html lang="id">
<head>
  <meta charset="utf-8" />
  <title>CBT Workspace Contract Mock</title>
</head>
<body>
  <div id="cbt-anti-cheat-root"
       data-session-uuid="${sessionUuid}"
       data-max-strikes="3"
       data-is-exambrowser="0">
    <div id="anti-cheat-fullscreen-gate" class="flex" style="display:flex">Fullscreen Required</div>
    <textarea id="essay-input"></textarea>
  </div>
</body>
</html>`;
    res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
    res.end(html);
    return;
  }

  if (req.method === 'POST' && url.pathname.includes('/violation')) {
    const raw = await readBody(req);
    let parsed = raw;
    try {
      parsed = JSON.parse(raw);
    } catch {}
    state.violations.push({ path: url.pathname, body: parsed });
    res.writeHead(200, { 'Content-Type': 'application/json' });
    res.end(JSON.stringify({ action: 'recorded', strikes: state.violations.length, is_locked: false }));
    return;
  }

  if (req.method === 'POST' && url.pathname.includes('/answer')) {
    const raw = await readBody(req);
    let parsed = raw;
    try {
      parsed = JSON.parse(raw);
    } catch {}
    state.answers.push({ path: url.pathname, body: parsed });
    res.writeHead(200, { 'Content-Type': 'application/json' });
    res.end(JSON.stringify({ ok: true, saved: true }));
    return;
  }

  res.writeHead(404, { 'Content-Type': 'application/json' });
  res.end(JSON.stringify({ error: 'not_found' }));
});

server.listen(PORT, '127.0.0.1', () => {
  console.log(`Fake CBT contract server listening on http://127.0.0.1:${PORT}`);
});
