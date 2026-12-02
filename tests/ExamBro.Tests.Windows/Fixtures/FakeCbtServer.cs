using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace ExamBro.Tests.Windows.Fixtures;

/// <summary>
/// In-process Kestrel HTTP server on an ephemeral loopback port simulating the projectCBT contract
/// (workspace, finished route, violation recording, answer saving, redirects, downloads, and chaos drops).
/// </summary>
public sealed class FakeCbtServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    public string BaseUrl { get; }
    public ConcurrentQueue<string> RequestedPaths { get; } = new();
    public ConcurrentQueue<string> RecordedViolations { get; } = new();
    public ConcurrentQueue<string> RecordedAnswers { get; } = new();
    public ConcurrentDictionary<string, bool> ReopenedSessions { get; } = new();
    public volatile string? LastUserAgent;
    public volatile bool DropConnections;
    public volatile bool Return500;
    public int SlowDelayMs { get; set; } = 1500;

    private FakeCbtServer(WebApplication app, string baseUrl)
    {
        _app = app;
        BaseUrl = baseUrl;
    }

    public static async Task<FakeCbtServer> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        var app = builder.Build();
        FakeCbtServer? instance = null;

        app.Use(async (ctx, next) =>
        {
            if (instance != null)
            {
                instance.RequestedPaths.Enqueue(ctx.Request.Path + ctx.Request.QueryString);
                instance.LastUserAgent = ctx.Request.Headers.UserAgent.ToString();
                if (instance.DropConnections)
                {
                    ctx.Abort();
                    return;
                }

                if (instance.Return500)
                {
                    ctx.Response.StatusCode = 500;
                    await ctx.Response.WriteAsync("chaos 500");
                    return;
                }
            }

            await next();
        });

        app.MapGet("/login", () => Results.Content(
            """
            <!doctype html><html><head><meta charset="utf-8"><title>CBT Login</title>
            <style>
              .relative { position: relative; max-width: 360px; }
              .hidden { display: none; }
              #password { width: 100%; height: 48px; padding: 12px 48px 12px 12px; box-sizing: border-box; }
              [data-password-toggle] { position: absolute; top: 50%; transform: translateY(-50%); right: 0; width: 44px; height: 44px; min-width: 44px; min-height: 44px; }
            </style>
            </head>
            <body>
              <h1>Login Ujian</h1>
              <form id="login-form">
                <div class="relative">
                  <input type="password" id="password" name="password" autocomplete="current-password" placeholder="Kata sandi akun" />
                  <button type="button"
                          data-password-toggle="password"
                          aria-pressed="false"
                          aria-controls="password"
                          aria-label="Tampilkan kata sandi"
                          title="Tampilkan kata sandi">
                    <span class="eye-show-icon">Show</span>
                    <span class="hidden eye-hide-icon">Hide</span>
                  </button>
                </div>
              </form>
              <a id="start-link" href="/exam/workspace/e2e-session-1">Masuk Ujian</a>
              <script>
                document.addEventListener('click', function (e) {
                  var btn = e.target && e.target.closest ? e.target.closest('[data-password-toggle]') : null;
                  if (!btn) return;
                  e.preventDefault();
                  var targetId = btn.getAttribute('data-password-toggle');
                  var input = targetId ? document.getElementById(targetId) : null;
                  if (!input) return;
                  var reveal = input.type === 'password';
                  input.type = reveal ? 'text' : 'password';
                  btn.setAttribute('aria-pressed', reveal ? 'true' : 'false');
                  btn.setAttribute('title', reveal ? 'Sembunyikan kata sandi' : 'Tampilkan kata sandi');
                  var showIcon = btn.querySelector('.eye-show-icon');
                  var hideIcon = btn.querySelector('.eye-hide-icon');
                  if (showIcon) showIcon.classList.toggle('hidden', reveal);
                  if (hideIcon) hideIcon.classList.toggle('hidden', !reveal);
                });
              </script>
            </body></html>
            """,
            "text/html"));

        app.MapGet("/exam/workspace/{id}", (string id) => Results.Content(
            $$"""
            <!doctype html>
            <html>
            <head><meta charset="utf-8"><title>Workspace {{id}}</title></head>
            <body>
              <div id="cbt-anti-cheat-root" data-session-uuid="{{id}}" data-max-strikes="3" data-is-exambrowser="0">
                <div id="anti-cheat-fullscreen-gate" class="flex" style="display:flex">Fullscreen Gate</div>
                <textarea id="essay-box"></textarea>
                <a id="ext-link" href="/redirect-external">External Redirect</a>
                <a id="dl-link" href="/download">Download File</a>
                <a id="finish-link" href="/exam/finished/{{id}}">Selesai</a>
              </div>
              <script>
                window.__cbtReportViolation = window.__cbtReportViolation || function(type, meta) {
                  return fetch('/api/exam/sessions/{{id}}/violation', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ violation_type: type, metadata: meta })
                  });
                };
              </script>
            </body>
            </html>
            """,
            "text/html"));

        app.MapGet("/exam/essay-workspace/{id}", (string id) => Results.Content(
            $$"""
            <!doctype html>
            <html>
            <head><meta charset="utf-8"><title>Essay Workspace {{id}}</title></head>
            <body>
              <div id="cbt-anti-cheat-root"
                   data-session-uuid="{{id}}"
                   data-max-strikes="3"
                   data-is-exambrowser="0"
                   data-features='{"enforce_fullscreen":"1","detect_split_screen":"1","detect_multi_monitor":"1","detect_tab_switch":"1","detect_window_blur":"1","block_devtools":"1","block_context_menu":"1","block_clipboard":"1","block_text_selection":"1"}'>
                <p id="essay-prompt">Tuliskan jawaban esai pada lembar kertas ujian yang telah disediakan.</p>
                <textarea id="handwritten-essay-note" rows="4" cols="40"></textarea>
              </div>
              <script>
                (function () {
                  var rootEl = document.getElementById('cbt-anti-cheat-root');
                  var rawFeatures = rootEl.getAttribute('data-features');
                  var features = {};
                  try { features = rawFeatures ? JSON.parse(rawFeatures) : {}; } catch (e) {}
                  var isFeatureEnabled = function (key) {
                    if (!(key in features)) return true;
                    return features[key] === '1' || features[key] === 1 || features[key] === true;
                  };
                  var isExamBrowserApp = rootEl.getAttribute('data-is-exambrowser') === '1';

                  window.__cbtReportViolation = function (type, meta) {
                    return fetch('/api/exam/sessions/{{id}}/violation', {
                      method: 'POST',
                      headers: { 'Content-Type': 'application/json' },
                      body: JSON.stringify({ violation_type: type, metadata: meta || {} })
                    });
                  };

                  document.addEventListener('contextmenu', function (e) {
                    if (!isFeatureEnabled('block_context_menu')) return;
                    e.preventDefault();
                    if (!isExamBrowserApp) {
                      window.__cbtReportViolation('context_menu', { reason: 'Klik kanan diblokir' });
                    }
                  });
                  document.addEventListener('visibilitychange', function () {
                    if (isFeatureEnabled('detect_tab_switch') && document.hidden) {
                      window.__cbtReportViolation('tab_switch', { duration_seconds: 2 });
                    }
                  });
                  window.addEventListener('blur', function () {
                    if (isFeatureEnabled('detect_window_blur') && !isExamBrowserApp) {
                      window.__cbtReportViolation('window_blur', { reason: 'blur' });
                    }
                  });
                })();
              </script>
            </body>
            </html>
            """,
            "text/html"));

        app.MapGet("/exam/finished/{id}", (string id) =>
        {
            if (instance != null && instance.ReopenedSessions.ContainsKey(id))
            {
                return Results.Redirect($"/exam/workspace/{id}");
            }

            return Results.Content(
                $$"""
                <!doctype html><html><body>
                  <h1 id="finished-banner">Ujian {{id}} Selesai</h1>
                  <a id="btn-back-dashboard" href="/siswa/dashboard">Kembali ke Beranda Siswa</a>
                  <script>
                    if (window.LouisVoxExamApp && typeof window.LouisVoxExamApp.onExamFinished === 'function') {
                      window.LouisVoxExamApp.onExamFinished();
                    }
                  </script>
                </body></html>
                """,
                "text/html");
        });

        app.MapGet("/siswa/dashboard", () => Results.Content(
            """
            <!doctype html><html><body>
              <h1 id="dashboard-heading">Beranda Siswa</h1>
            </body></html>
            """,
            "text/html"));

        static async Task<string> ReadRequestBody(HttpRequest req)
        {
            using var reader = new StreamReader(req.Body);
            return await reader.ReadToEndAsync();
        }

        app.MapPost("/api/exam/sessions/{id}/violation", async (HttpRequest req) =>
        {
            string body = await ReadRequestBody(req);
            instance?.RecordedViolations.Enqueue(body);
            return Results.Json(new { action = "recorded", strikes = instance?.RecordedViolations.Count ?? 1, is_locked = false });
        });

        app.MapPost("/violation", async (HttpRequest req) =>
        {
            string body = await ReadRequestBody(req);
            instance?.RecordedViolations.Enqueue(body);
            return Results.Json(new { action = "recorded", strikes = instance?.RecordedViolations.Count ?? 1, is_locked = false });
        });

        app.MapPost("/api/exam/sessions/{id}/answer", async (HttpRequest req) =>
        {
            string body = await ReadRequestBody(req);
            instance?.RecordedAnswers.Enqueue(body);
            return Results.Json(new { ok = true });
        });

        app.MapGet("/slow", async () =>
        {
            await Task.Delay(instance?.SlowDelayMs ?? 1500);
            return Results.Content("<html><body>Slow OK</body></html>", "text/html");
        });

        app.MapGet("/404", () => Results.NotFound("Not Found"));

        app.MapGet("/redirect-external", () => Results.Redirect("https://example.com/"));

        app.MapGet("/download", (HttpResponse resp) =>
        {
            resp.Headers.ContentDisposition = "attachment; filename=\"leak.txt\"";
            return Results.Text("forbidden download", "text/plain");
        });

        await app.StartAsync();
        string baseUrl = app.Urls.First().TrimEnd('/');
        instance = new FakeCbtServer(app, baseUrl);
        return instance;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
