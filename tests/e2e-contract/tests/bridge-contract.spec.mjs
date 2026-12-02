import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { test, expect } from '@playwright/test';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const bridgePath = path.resolve(__dirname, '../../../src/ExamBro.Exam/Resources/cbt-bridge.js');
const hideNativeRevealPath = path.resolve(
  __dirname,
  '../../../src/ExamBro.Core/Resources/hide-native-password-reveal.js'
);
const bridgeSource = fs.readFileSync(bridgePath, 'utf8');
const hideNativeRevealSource = fs.existsSync(hideNativeRevealPath)
  ? fs.readFileSync(hideNativeRevealPath, 'utf8')
  : null;

function assertSeparatedMsRevealAndClearRules(cssText) {
  const withoutLineComments = cssText.replace(/^\s*\/\/.*$/gm, '');
  const ruleRegex = /((?:[^;{}\r\n]|,\s*\r?\n)*::-ms-(?:reveal|clear)[^;{}\r\n]*)\{([^{}]*)\}/gi;
  let hasSeparateReveal = false;
  let hasSeparateClear = false;
  let match;

  while ((match = ruleRegex.exec(withoutLineComments)) !== null) {
    const selector = match[1];
    const body = match[2];
    const hasReveal = /::-ms-reveal/i.test(selector);
    const hasClear = /::-ms-clear/i.test(selector);

    expect(hasReveal && hasClear, `Comma-joined selector hazard: ${selector.trim()}`).toBe(false);
    if (!/display\s*:\s*none\s*!important/i.test(body)) {
      continue;
    }

    if (hasReveal) hasSeparateReveal = true;
    if (hasClear) hasSeparateClear = true;
  }

  expect(hasSeparateReveal, 'Missing separate ::-ms-reveal { display: none !important } rule').toBe(true);
  expect(hasSeparateClear, 'Missing separate ::-ms-clear { display: none !important } rule').toBe(true);
}

test.describe('WinVoxExamBro cbt-bridge.js contract', () => {
  test.beforeEach(async ({ page, request }) => {
    await request.post('/_test/reset');

    await page.addInitScript(() => {
      window.__postedMessages = [];
      window.__capturedSheetCss = [];
      if (typeof CSSStyleSheet !== 'undefined') {
        const origReplaceSync = CSSStyleSheet.prototype.replaceSync;
        if (typeof origReplaceSync === 'function') {
          CSSStyleSheet.prototype.replaceSync = function (text) {
            const res = origReplaceSync.apply(this, arguments);
            window.__capturedSheetCss.push(String(text));
            return res;
          };
        }
        const origReplace = CSSStyleSheet.prototype.replace;
        if (typeof origReplace === 'function') {
          CSSStyleSheet.prototype.replace = function (text) {
            return origReplace.apply(this, arguments).then((sheet) => {
              window.__capturedSheetCss.push(String(text));
              return sheet;
            });
          };
        }
        const origInsertRule = CSSStyleSheet.prototype.insertRule;
        if (typeof origInsertRule === 'function') {
          CSSStyleSheet.prototype.insertRule = function (rule) {
            const res = origInsertRule.apply(this, arguments);
            window.__capturedSheetCss.push(String(rule));
            return res;
          };
        }
      }
      window.chrome = {
        webview: {
          postMessage: (raw) => {
            window.__postedMessages.push(typeof raw === 'string' ? JSON.parse(raw) : raw);
          }
        }
      };
    });
    if (hideNativeRevealSource) {
      await page.addInitScript({ content: hideNativeRevealSource });
    }
    await page.addInitScript({ content: bridgeSource });
  });

  test('LouisVoxExamApp methods post exact JSON schemas', async ({ page }) => {
    await page.goto('/exam/workspace/session-contract-1');

    const messages = await page.evaluate(() => {
      window.LouisVoxExamApp.onWebExamConfig(3, 1, false);
      window.LouisVoxExamApp.onWebViolationRecorded('window_blur', 2, 3, 'Pindah jendela', true);
      window.LouisVoxExamApp.onWebSessionUnlocked(2);
      window.LouisVoxExamApp.onExamFinished();
      return window.__postedMessages;
    });

    expect(messages).toEqual([
      { handler: 'CBT_CONFIG', maxStrikes: 3, strikes: 1, isLocked: false },
      {
        handler: 'CBT_VIOLATION',
        type: 'window_blur',
        strikes: 2,
        maxStrikes: 3,
        message: 'Pindah jendela',
        isLocked: true
      },
      { handler: 'CBT_UNLOCKED', strikes: 2 },
      { handler: 'CBT_FINISHED' }
    ]);
  });

  test('overrides data-is-exambrowser and dismisses fullscreen gate automatically', async ({ page }) => {
    await page.goto('/exam/workspace/session-contract-2');

    const state = await page.evaluate(() => {
      const root = document.getElementById('cbt-anti-cheat-root');
      const gate = document.getElementById('anti-cheat-fullscreen-gate');
      return {
        attr: root?.getAttribute('data-is-exambrowser'),
        gateHiddenClass: gate?.classList.contains('hidden'),
        gateDisplay: gate?.style.display
      };
    });

    expect(state.attr).toBe('1');
    expect(state.gateHiddenClass).toBe(true);
    expect(state.gateDisplay).toBe('none');
  });

  test('stubs fullscreen APIs and dispatches fullscreenchange', async ({ page }) => {
    await page.goto('/exam/workspace/session-contract-3');

    const result = await page.evaluate(async () => {
      let fired = false;
      document.addEventListener('fullscreenchange', () => {
        fired = true;
      });
      await document.documentElement.requestFullscreen();
      return {
        fsElemMatchesRoot: document.fullscreenElement === document.documentElement,
        webkitMatchesRoot: document.webkitFullscreenElement === document.documentElement,
        fired
      };
    });

    expect(result.fsElemMatchesRoot).toBe(true);
    expect(result.webkitMatchesRoot).toBe(true);
    expect(result.fired).toBe(true);
  });

  test('overrides window.close() to notify CBT_FINISHED', async ({ page }) => {
    await page.goto('/exam/workspace/session-contract-4');

    const messages = await page.evaluate(() => {
      window.close();
      return window.__postedMessages;
    });

    expect(messages).toContainEqual({ handler: 'CBT_FINISHED' });
  });

  test('suppresses copy/paste/cut violations locally without hitting server', async ({ page, request }) => {
    await page.goto('/exam/workspace/session-contract-5');

    const responses = await page.evaluate(async () => {
      const out = [];
      for (const vt of ['copy', 'paste', 'cut', 'clipboard']) {
        const res = await fetch('/api/exam/sessions/session-contract-5/violation', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ violation_type: vt })
        });
        out.push(await res.json());
      }
      return out;
    });

    for (const r of responses) {
      expect(r.action).toBe('ignored');
      expect(r.is_locked).toBe(false);
    }

    const serverState = await (await request.get('/_test/state')).json();
    expect(serverState.violations).toHaveLength(0);
  });

  test('suppresses non-severe violations during unstable network while forwarding severe_unpin', async ({
    page,
    request
  }) => {
    await page.goto('/exam/workspace/session-contract-6');

    const results = await page.evaluate(async () => {
      window.__louisvox_network_unstable = true;

      const normalRes = await fetch('/api/exam/sessions/session-contract-6/violation', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ violation_type: 'window_blur' })
      });
      const normalJson = await normalRes.json();

      const severeRes = await fetch('/api/exam/sessions/session-contract-6/violation', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ violation_type: 'severe_unpin', metadata: { is_unpin: true } })
      });
      const severeJson = await severeRes.json();

      return { normalJson, severeJson, alarmActive: window.LouisVoxExamApp.isAlarmOverlayActive() };
    });

    expect(results.alarmActive).toBe(true);
    expect(results.normalJson.action).toBe('ignored');
    expect(results.severeJson.action).toBe('recorded');

    const serverState = await (await request.get('/_test/state')).json();
    expect(serverState.violations).toHaveLength(1);
    expect(serverState.violations[0].body.violation_type).toBe('severe_unpin');
  });

  test('auto-retries failed /answer submissions after transient network error', async ({ page, request }) => {
    let attempts = 0;
    await page.route('**/api/exam/sessions/*/answer', async (route) => {
      attempts++;
      if (attempts === 1) {
        await route.abort('failed');
      } else {
        await route.continue();
      }
    });

    await page.goto('/exam/workspace/session-contract-7');

    const initialThrew = await page.evaluate(async () => {
      try {
        await fetch('/api/exam/sessions/session-contract-7/answer', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ question_id: 42, answer: 'B' })
        });
        return false;
      } catch {
        return window.__louisvox_network_unstable === true;
      }
    });

    expect(initialThrew).toBe(true);

    // Retry fires after 1000ms timer + 1000ms backoff (approx 2s)
    await expect
      .poll(
        async () => {
          const serverState = await (await request.get('/_test/state')).json();
          return serverState.answers.length;
        },
        { timeout: 10_000 }
      )
      .toBe(1);

    const serverState = await (await request.get('/_test/state')).json();
    expect(serverState.answers[0].body).toEqual({ question_id: 42, answer: 'B' });
  });

  test('cancels forbidden keyboard and clipboard events', async ({ page }) => {
    await page.goto('/exam/workspace/session-contract-8');

    const prevented = await page.evaluate(() => {
      const dispatchKey = (key, keyCode, opts = {}) => {
        const ev = new KeyboardEvent('keydown', { key, keyCode, bubbles: true, cancelable: true, ...opts });
        window.dispatchEvent(ev);
        return ev.defaultPrevented;
      };
      const dispatchClip = (type) => {
        const ev = new Event(type, { bubbles: true, cancelable: true });
        window.dispatchEvent(ev);
        return ev.defaultPrevented;
      };

      return {
        f10: dispatchKey('F10', 121),
        f12: dispatchKey('F12', 123),
        ctrlC: dispatchKey('c', 67, { ctrlKey: true }),
        ctrlV: dispatchKey('v', 86, { ctrlKey: true }),
        shiftIns: dispatchKey('Insert', 45, { shiftKey: true }),
        copy: dispatchClip('copy'),
        cut: dispatchClip('cut'),
        paste: dispatchClip('paste')
      };
    });

    expect(prevented).toEqual({
      f10: true,
      f12: true,
      ctrlC: true,
      ctrlV: true,
      shiftIns: true,
      copy: true,
      cut: true,
      paste: true
    });
  });

  test('preserves invariant physical viewport across 50%-150% DPI zoom overrides', async ({ page, context }) => {
    await page.goto('/exam/workspace/session-contract-9');
    const cdp = await context.newCDPSession(page);

    const baseWidth = 1280;
    const baseHeight = 720;
    const scales = [1.0, 0.5, 1.25, 1.5];

    for (const scale of scales) {
      const cssW = Math.round(baseWidth / scale);
      const cssH = Math.round(baseHeight / scale);
      await cdp.send('Emulation.setDeviceMetricsOverride', {
        width: cssW,
        height: cssH,
        deviceScaleFactor: scale,
        mobile: false
      });

      const phys = await page.evaluate(() => ({
        w: window.innerWidth * window.devicePixelRatio,
        h: window.innerHeight * window.devicePixelRatio
      }));

      expect(Math.abs(phys.w - baseWidth)).toBeLessThanOrEqual(2);
      expect(Math.abs(phys.h - baseHeight)).toBeLessThanOrEqual(2);
    }
  });

  test('/login injects separated ::-ms-reveal/::-ms-clear suppression idempotently across edge cases', async ({
    page,
    context
  }) => {
    expect(
      fs.existsSync(hideNativeRevealPath),
      `Missing shared suppression script at ${hideNativeRevealPath}`
    ).toBe(true);

    const scriptSource = fs.readFileSync(hideNativeRevealPath, 'utf8');
    const pageErrors = [];
    page.on('pageerror', (err) => pageErrors.push(err.message));

    await page.goto('/login');

    const readSuppressionState = () =>
      page.evaluate(() => {
        const styleEls = Array.from(document.querySelectorAll('#exambro-hide-native-password-reveal'));
        return {
          styleCount: styleEls.length,
          styleTexts: styleEls.map((el) => el.textContent || ''),
          adoptedSheetCount: document.adoptedStyleSheets ? document.adoptedStyleSheets.length : 0,
          capturedSheetCss: Array.isArray(window.__capturedSheetCss) ? [...window.__capturedSheetCss] : []
        };
      });

    const initial = await readSuppressionState();
    expect(pageErrors).toEqual([]);
    expect(
      initial.styleCount > 0 || (initial.adoptedSheetCount > 0 && initial.capturedSheetCss.length > 0),
      'Expected either <style id="exambro-hide-native-password-reveal"> or document.adoptedStyleSheets injection'
    ).toBe(true);

    if (initial.styleCount > 0) {
      expect(initial.styleCount).toBe(1);
      assertSeparatedMsRevealAndClearRules(initial.styleTexts.join('\n'));
    }
    if (initial.adoptedSheetCount > 0 && initial.capturedSheetCss.length > 0) {
      assertSeparatedMsRevealAndClearRules(initial.capturedSheetCss.join('\n'));
    }

    // Re-running script multiple times and reloading must remain idempotent
    await page.evaluate((src) => {
      (0, eval)(src);
      (0, eval)(src);
    }, scriptSource);
    const afterRerun = await readSuppressionState();
    expect(afterRerun.styleCount).toBe(initial.styleCount);
    expect(afterRerun.adoptedSheetCount).toBe(initial.adoptedSheetCount);

    await page.reload();
    const afterReload = await readSuppressionState();
    expect(afterReload.styleCount).toBeLessThanOrEqual(1);
    expect(afterReload.adoptedSheetCount).toBeLessThanOrEqual(1);
    expect(pageErrors).toEqual([]);

    // Edge case 1: adoptedStyleSheets unavailable/blocked -> clean <style> fallback without throwing
    const fallbackPage = await context.newPage();
    const fallbackErrors = [];
    fallbackPage.on('pageerror', (err) => fallbackErrors.push(err.message));
    try {
      await fallbackPage.addInitScript(() => {
        Object.defineProperty(Document.prototype, 'adoptedStyleSheets', {
          configurable: true,
          get() {
            throw new Error('adoptedStyleSheets blocked');
          },
          set() {
            throw new Error('adoptedStyleSheets blocked');
          }
        });
      });
      await fallbackPage.addInitScript({ content: scriptSource });
      await fallbackPage.goto('/login');

      const fallbackState = await fallbackPage.evaluate((src) => {
        (0, eval)(src);
        const els = Array.from(document.querySelectorAll('#exambro-hide-native-password-reveal'));
        return { count: els.length, css: els.map((e) => e.textContent || '').join('\n') };
      }, scriptSource);

      expect(fallbackErrors).toEqual([]);
      expect(fallbackState.count).toBe(1);
      assertSeparatedMsRevealAndClearRules(fallbackState.css);
    } finally {
      await fallbackPage.close();
    }

    // Edge case 2: missing <head> and strict CSP style-src 'self' never throw uncaught errors
    const strictPage = await context.newPage();
    const strictErrors = [];
    strictPage.on('pageerror', (err) => strictErrors.push(err.message));
    try {
      await strictPage.goto('about:blank');
      await strictPage.evaluate((src) => {
        document.head?.remove();
        (0, eval)(src);
        (0, eval)(src);
      }, scriptSource);

      await strictPage.addInitScript({ content: scriptSource });
      await strictPage.goto('/login?csp=strict');
      expect(strictErrors).toEqual([]);
    } finally {
      await strictPage.close();
    }
  });

  test('/login renders single accessible password toggle button with >=44x44 hit box', async ({ page }) => {
    await page.goto('/login');

    const allToggles = page.locator('[data-password-toggle]');
    const pwdToggle = page.locator('[data-password-toggle="password"]');

    await expect(allToggles).toHaveCount(1);
    await expect(pwdToggle).toHaveCount(1);
    await expect(pwdToggle).toHaveAttribute('aria-pressed', 'false');
    await expect(pwdToggle).toHaveAttribute('aria-controls', 'password');

    const ariaLabel = await pwdToggle.getAttribute('aria-label');
    expect(ariaLabel?.trim().length).toBeGreaterThan(0);

    const box = await pwdToggle.boundingBox();
    expect(box).not.toBeNull();
    expect(box.width).toBeGreaterThanOrEqual(44);
    expect(box.height).toBeGreaterThanOrEqual(44);
  });

  test('/login keyboard Tab, Space, and Enter toggle password visibility cleanly', async ({ page }) => {
    await page.goto('/login');

    const username = page.locator('#username');
    const password = page.locator('#password');
    const toggle = page.locator('[data-password-toggle="password"]');

    await username.focus();
    await page.keyboard.press('Tab');
    await expect(password).toBeFocused();

    await page.keyboard.type('RahasiaUjian2026');
    await expect(password).toHaveValue('RahasiaUjian2026');
    await expect(password).toHaveAttribute('type', 'password');

    await page.keyboard.press('Tab');
    await expect(toggle).toBeFocused();

    await page.keyboard.press('Space');
    await expect(password).toHaveAttribute('type', 'text');
    await expect(toggle).toHaveAttribute('aria-pressed', 'true');
    await expect(password).toHaveValue('RahasiaUjian2026');

    await page.keyboard.press('Enter');
    await expect(password).toHaveAttribute('type', 'password');
    await expect(toggle).toHaveAttribute('aria-pressed', 'false');
  });

  test('disables right-click contextmenu everywhere including inputs without recording violations', async ({
    page,
    request
  }) => {
    await page.goto('/exam/essay-workspace/session-essay-ctx');

    const result = await page.evaluate(() => {
      const dispatchCtx = (el) => {
        const ev = new MouseEvent('contextmenu', { bubbles: true, cancelable: true, button: 2 });
        el.dispatchEvent(ev);
        return ev.defaultPrevented;
      };

      const bodyPrevented = dispatchCtx(document.body);
      const promptPrevented = dispatchCtx(document.getElementById('essay-prompt'));
      const inputPrevented = dispatchCtx(document.getElementById('handwritten-essay-note'));

      return {
        bodyPrevented,
        promptPrevented,
        inputPrevented,
        strikes: window.__essayStrikes,
        warningHidden: document.getElementById('anti-cheat-warning-modal')?.classList.contains('hidden'),
        lockedHidden: document.getElementById('anti-cheat-locked-modal')?.classList.contains('hidden')
      };
    });

    expect(result).toEqual({
      bodyPrevented: true,
      promptPrevented: true,
      inputPrevented: true,
      strikes: 0,
      warningHidden: true,
      lockedHidden: true
    });

    const serverState = await (await request.get('/_test/state')).json();
    expect(serverState.violations).toHaveLength(0);
  });

  test('handwritten essay idle session triggers zero false-positive violations across visibility, blur, resize, and screen.isExtended', async ({
    page,
    request
  }) => {
    await page.addInitScript(() => {
      try {
        Object.defineProperty(Screen.prototype, 'isExtended', {
          get: () => true,
          configurable: true
        });
      } catch {}
    });

    // Re-add bridgeScript after Screen override so cbt-bridge.js normalization wins cleanly
    await page.addInitScript({ content: bridgeSource });

    await page.goto('/exam/essay-workspace/session-essay-idle');

    const result = await page.evaluate(() => {
      document.dispatchEvent(new Event('visibilitychange', { bubbles: true }));
      window.dispatchEvent(new Event('pagehide', { bubbles: false }));
      window.dispatchEvent(new Event('blur', { bubbles: false }));
      window.dispatchEvent(new Event('resize', { bubbles: false }));

      const note = document.getElementById('handwritten-essay-note');
      ['copy', 'cut', 'paste'].forEach((type) => {
        note.dispatchEvent(new Event(type, { bubbles: true, cancelable: true }));
      });

      const dispatchKey = (key, keyCode, opts = {}) => {
        const ev = new KeyboardEvent('keydown', { key, keyCode, bubbles: true, cancelable: true, ...opts });
        note.dispatchEvent(ev);
        return ev.defaultPrevented;
      };

      const keysPrevented = {
        f12: dispatchKey('F12', 123),
        printScreen: dispatchKey('PrintScreen', 44),
        contextMenuKey: dispatchKey('ContextMenu', 93),
        ctrlShiftI: dispatchKey('I', 73, { ctrlKey: true, shiftKey: true }),
        ctrlU: dispatchKey('u', 85, { ctrlKey: true }),
        ctrlP: dispatchKey('p', 80, { ctrlKey: true }),
        ctrlS: dispatchKey('s', 83, { ctrlKey: true })
      };

      return {
        hidden: document.hidden,
        visibilityState: document.visibilityState,
        isExtended: window.screen.isExtended,
        multiMonitorTriggered: window.__checkMultiMonitorNow(),
        strikes: window.__essayStrikes,
        warningHidden: document.getElementById('anti-cheat-warning-modal')?.classList.contains('hidden'),
        lockedHidden: document.getElementById('anti-cheat-locked-modal')?.classList.contains('hidden'),
        keysPrevented
      };
    });

    expect(result).toEqual({
      hidden: false,
      visibilityState: 'visible',
      isExtended: false,
      multiMonitorTriggered: false,
      strikes: 0,
      warningHidden: true,
      lockedHidden: true,
      keysPrevented: {
        f12: true,
        printScreen: true,
        contextMenuKey: true,
        ctrlShiftI: true,
        ctrlU: true,
        ctrlP: true,
        ctrlS: true
      }
    });

    const serverState = await (await request.get('/_test/state')).json();
    expect(serverState.violations).toHaveLength(0);
  });

  test('suppresses context_menu, clipboard_action, and devtools_open in /violation fetch interceptor', async ({
    page,
    request
  }) => {
    await page.goto('/exam/workspace/session-contract-preventive');

    const responses = await page.evaluate(async () => {
      const out = [];
      for (const vt of ['context_menu', 'clipboard_action', 'devtools_open']) {
        const res = await fetch('/api/exam/sessions/session-contract-preventive/violation', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ violation_type: vt })
        });
        out.push(await res.json());
      }
      return out;
    });

    for (const r of responses) {
      expect(r.action).toBe('ignored');
      expect(r.is_locked).toBe(false);
    }

    const serverState = await (await request.get('/_test/state')).json();
    expect(serverState.violations).toHaveLength(0);
  });
});
