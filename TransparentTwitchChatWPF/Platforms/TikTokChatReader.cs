using System.Text.Json;
using System.Windows;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace TransparentTwitchChatWPF.Platforms;

/// <summary>
/// Reads a TikTok LIVE chat by opening https://www.tiktok.com/@user/live in a
/// WebView2 window kept off-screen, and watching the page for new chat rows.
///
/// TikTok has no public chat API. Reading the page the same way a viewer sees it
/// needs no signing service or API key; the trade-off is that TikTok may change
/// its markup. The window can be brought on-screen (ShowForLogin) to sign in or
/// solve a captcha; cookies are kept in the app's WebView2 profile.
/// </summary>
public sealed class TikTokChatReader : IDisposable
{
    private readonly string _user;
    private readonly ILogger _logger;
    private Window _window;
    private WebView2 _webView;
    private System.Windows.Threading.DispatcherTimer _watchdog;
    private DateTime _lastActivity = DateTime.UtcNow;
    private bool _disposed;
    private bool _promptedForLogin;

    public event Action<PlatformChatMessage> MessageReceived;
    public event Action<PlatformStatus> StatusChanged;

    public TikTokChatReader(string user, ILogger logger)
    {
        _user = user.Trim().TrimStart('@');
        _logger = logger;
    }

    public string LiveUrl => $"https://www.tiktok.com/@{Uri.EscapeDataString(_user)}/live";

    /// <summary>Must be called on the UI thread.</summary>
    public async Task StartAsync()
    {
        _window = new Window
        {
            Title = $"TikTok LIVE – @{_user} (feche para esconder)",
            Width = 1280,
            Height = 800,
            ShowInTaskbar = false,
            ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000,
            Top = -20000,
        };
        _window.Closing += (s, e) =>
        {
            if (_disposed) return;
            // Closing only hides it again; the reader keeps running.
            e.Cancel = true;
            HideWindow();
        };

        _webView = new WebView2();
        _window.Content = _webView;
        _window.Show();

        var env = await WebView2EnvironmentManager.GetEnvironmentAsync();
        await _webView.EnsureCoreWebView2Async(env);
        var core = _webView.CoreWebView2;
        core.IsMuted = true;
        core.Settings.AreDefaultContextMenusEnabled = true;
        core.WebMessageReceived += OnWebMessage;
#if DEBUG
        await core.AddScriptToExecuteOnDocumentCreatedAsync("window.__ttcoDebug = true;");
#endif
        await core.AddScriptToExecuteOnDocumentCreatedAsync(CaptureScript);

        Report("connecting", $"@{_user}", true);
        core.Navigate(LiveUrl);

        // If nothing (not even a heartbeat) arrives for 3 minutes, reload the page.
        _watchdog = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _watchdog.Tick += (s, e) =>
        {
            if (DateTime.UtcNow - _lastActivity > TimeSpan.FromMinutes(3))
            {
                _lastActivity = DateTime.UtcNow;
                _logger.LogInformation("TikTok reader idle; reloading {Url}", LiveUrl);
                _webView?.CoreWebView2?.Navigate(LiveUrl);
            }
        };
        _watchdog.Start();
    }

    /// <summary>Brings the TikTok window on-screen so the user can sign in or solve a captcha.</summary>
    public void ShowForLogin()
    {
        if (_window == null) return;
        var area = SystemParameters.WorkArea;
        _window.Left = area.Left + (area.Width - _window.Width) / 2;
        _window.Top = area.Top + (area.Height - _window.Height) / 2;
        _window.ShowInTaskbar = true;
        _window.Activate();
    }

    private void HideWindow()
    {
        if (_window == null) return;
        _window.Left = -20000;
        _window.Top = -20000;
        _window.ShowInTaskbar = false;
        // Reload so capture restarts cleanly after a login.
        _webView?.CoreWebView2?.Navigate(LiveUrl);
    }

    private void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("ttco", out var kindEl)) return;
            _lastActivity = DateTime.UtcNow;

            switch (kindEl.GetString())
            {
#if DEBUG
                case "debug":
                    System.IO.File.AppendAllText(
                        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TransparentTwitchChatWPF", "tiktok-debug.log"),
                        "----\n" + Str(root, "parent") + "\n>>> " + Str(root, "html") + "\n");
                    break;
#endif
                case "chat":
                case "gift":
                    var msg = new PlatformChatMessage
                    {
                        Platform = "tiktok",
                        Kind = kindEl.GetString(),
                        Id = "tt-" + Guid.NewGuid().ToString("N"),
                        User = Str(root, "user"),
                        UserId = Str(root, "user"),
                    };
                    // Text and emoji images, in the order they appear in the comment.
                    if (root.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var p in parts.EnumerateArray())
                        {
                            if (p.TryGetProperty("t", out var t) && t.ValueKind == JsonValueKind.String)
                                msg.Runs.Add(PlatformChatMessage.TextRun(t.GetString()));
                            else if (p.TryGetProperty("i", out var i) && i.ValueKind == JsonValueKind.String && IsSafeImage(i.GetString()))
                                msg.Runs.Add(PlatformChatMessage.ImageRun(i.GetString()));
                        }
                    }
                    else if (!string.IsNullOrEmpty(Str(root, "text")))
                    {
                        msg.Runs.Add(PlatformChatMessage.TextRun(Str(root, "text")));
                    }
                    if (!string.IsNullOrEmpty(msg.User) && msg.Runs.Count > 0)
                        MessageReceived?.Invoke(msg);
                    break;

                case "state":
                    string state = Str(root, "state");
                    string detail = state switch
                    {
                        "live" => $"@{_user} conectado",
                        "offline" => $"@{_user} não está ao vivo",
                        "login" => "TikTok pediu login – abra a janela do TikTok nas configurações",
                        "captcha" => "TikTok pediu verificação – abra a janela do TikTok nas configurações",
                        _ => state
                    };
                    Report(state == "live" ? "connected" : state, detail, true);
                    // TikTok only shows LIVE to signed-in users: bring the window up once so the user can sign in.
                    if ((state == "login" || state == "captcha") && !_promptedForLogin)
                    {
                        _promptedForLogin = true;
                        ShowForLogin();
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Ignoring malformed TikTok message");
        }
    }

    private static bool IsSafeImage(string src) =>
        !string.IsNullOrEmpty(src) &&
        (src.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
         System.Text.RegularExpressions.Regex.IsMatch(src, @"^data:image/(png|webp|gif|jpeg);base64,[A-Za-z0-9+/=]+$"));

    private static string Str(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : "";

    private void Report(string state, string detail, bool notify) =>
        StatusChanged?.Invoke(new PlatformStatus { Platform = "tiktok", State = state, Detail = detail, Notify = notify });

    public void Dispose()
    {
        _disposed = true;
        _watchdog?.Stop();
        try { _webView?.Dispose(); } catch { }
        try { _window?.Close(); } catch { }
        _webView = null;
        _window = null;
    }

    // Runs inside the TikTok page. Watches for new chat rows and posts them to the host.
    private const string CaptureScript = """
(() => {
  if (window.top !== window || window.__ttcoCapture) return;
  window.__ttcoCapture = true;

  // The window lives off-screen; TikTok stops updating chat when the page
  // thinks it is hidden. Always report "visible".
  try {
    Object.defineProperty(Document.prototype, 'visibilityState', { get: () => 'visible', configurable: true });
    Object.defineProperty(Document.prototype, 'hidden', { get: () => false, configurable: true });
    Document.prototype.hasFocus = () => true;
    const stop = (e) => e.stopImmediatePropagation();
    document.addEventListener('visibilitychange', stop, true);
    window.addEventListener('blur', stop, true);
    window.addEventListener('pagehide', stop, true);
  } catch (e) {}
  const post = (m) => { try { window.chrome.webview.postMessage(Object.assign({ ttco: '' }, m)); } catch (e) {} };
  let lastState = '';
  const setState = (s) => { if (s !== lastState) { lastState = s; post({ ttco: 'state', state: s }); } };

  const textOf = (el) => (el ? (el.innerText || el.textContent || '') : '').replace(/\s+/g, ' ').trim();

  const imagesIn = (el, skip) => Array.from(el ? el.querySelectorAll('img[src^="https://"]') : [])
    .filter((img) => !skip || !skip.contains(img))
    .filter((img) => !/avatar/i.test(img.className + ' ' + (img.alt || '')))
    .map((img) => img.src).slice(0, 4);

  // TikTok renders chat in a virtualised list: each row is a wrapper with a
  // data-index, and DOM nodes are recycled. A message is identified by its
  // data-index + author + text, and found through its author element.
  const SKIP_ROWS = '[data-e2e="enter-message"], [data-e2e="social-message"]';
  const seenKeys = new Set();
  let primed = false;

  function rowOf(nameEl) {
    return nameEl.closest('[data-index]') || nameEl.closest('[data-e2e="chat-message"]') || nameEl.parentElement && nameEl.parentElement.parentElement;
  }

  function readRow(row, nameEl) {
    if (nameEl.closest(SKIP_ROWS) || row.closest(SKIP_ROWS) || row.querySelector(SKIP_ROWS)) return null;
    const user = (nameEl.getAttribute('title') || textOf(nameEl)).trim();
    if (!user) return null;

    // Row layout: [avatar] [column: (badges + name line) (message body)].
    // Read only the message body, keeping text and emoji images in order.
    const nameLine = (nameEl.closest('.inline-flex') || nameEl).parentElement;
    let body = nameLine && nameLine.nextElementSibling;
    if (!body || body.contains(nameEl)) body = row.querySelector('.break-words.align-middle');
    if (!body || body.contains(nameEl)) return null;

    const parts = [];
    const walk = (node) => {
      node.childNodes.forEach((c) => {
        if (c.nodeType === 3) { if (c.textContent) parts.push({ t: c.textContent }); }
        else if (c.nodeType === 1 && c.tagName === 'IMG') {
          const src = c.getAttribute('src') || '';
          if (/^https:\/\//.test(src) || /^data:image\/(png|webp|gif|jpeg);base64,/.test(src)) parts.push({ i: src });
        }
        else if (c.nodeType === 1) walk(c);
      });
    };
    walk(body);
    const text = parts.filter((p) => p.t).map((p) => p.t).join('').replace(/\s+/g, ' ').trim();
    if (!text && !parts.some((p) => p.i)) return null;

    // Likes, shares and follows are events, not comments.
    if (/^(curtiu a live|liked the live|compartilhou (a|esta) live|shared the live|seguiu (o|a) (host|anfitri)|followed the host|começou a seguir|started following)/i.test(text)) return null;

    const isGift = !!row.querySelector('[class*="Gift"], [class*="gift"]') || /\b(enviou|sent)\b.*\bx\s?\d+/i.test(text);
    return { kind: isGift ? 'gift' : 'chat', user, text, parts };
  }

  function sweep() {
    document.querySelectorAll('[data-e2e="message-owner-name"]').forEach((nameEl) => {
      const row = rowOf(nameEl);
      if (!row) return;
      if (window.__ttcoDebug && (window.__ttcoDebugRows = (window.__ttcoDebugRows || 0) + 1) <= 6 && !row.querySelector(SKIP_ROWS)) {
        post({ ttco: 'debug', html: row.outerHTML.replace(/<svg[\s\S]*?<\/svg>/g, '<svg/>').slice(0, 4000), parent: 'ROW' });
      }
      const msg = readRow(row, nameEl);
      if (!msg) return;
      const key = (row.getAttribute('data-index') || '') + '|' + msg.user + '|' + msg.text;
      if (seenKeys.has(key)) return;
      seenKeys.add(key);
      if (seenKeys.size > 2000) seenKeys.delete(seenKeys.values().next().value);
      if (primed) post({ ttco: msg.kind, user: msg.user, text: msg.text, parts: msg.parts });
      else if (window.__ttcoDebug) post({ ttco: 'debug', html: row.outerHTML.slice(0, 3000), parent: 'HISTORY' });
    });
  }

  function checkPageState() {
    const body = textOf(document.body).toLowerCase();
    if (/^\/login/.test(location.pathname)) setState('login');
    else if (document.querySelector('[data-e2e="message-owner-name"], [data-e2e="chat-room"], [data-e2e="live-chat-container"], [data-e2e="enter-message"]')) setState('live');
    else if (document.querySelector('#captcha-verify-image, [class*="captcha"]')) setState('captcha');
    else if (/live (has )?ended|live encerrada|a live terminou|não está ao vivo|is not live|live has ended/.test(body)) setState('offline');
    else if (document.querySelector('[data-e2e="modal-title"]') && /log in|entrar|login/.test(body)) setState('login');
    post({ ttco: 'heartbeat' });
  }

  function start() {
    let pending = false;
    new MutationObserver(() => {
      if (pending) return;
      pending = true;
      setTimeout(() => { pending = false; sweep(); }, 150);
    }).observe(document.body, { childList: true, subtree: true, characterData: true });
    // Whatever is in the chat during the first seconds is history: remember it, don't send it.
    setTimeout(() => { sweep(); primed = true; }, 4000);
    setInterval(checkPageState, 5000);
    checkPageState();
  }

  if (document.body) start(); else document.addEventListener('DOMContentLoaded', start, { once: true });
})();
""";
}
