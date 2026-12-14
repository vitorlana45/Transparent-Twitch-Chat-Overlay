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
    private readonly HashSet<string> _recentKeys = new();
    private readonly Queue<string> _recentOrder = new();

    public event Action<PlatformChatMessage> MessageReceived;
    public event Action<PlatformStatus> StatusChanged;
    public event Action<PlatformStats> StatsChanged;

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
        PopupWindowHelper.Attach(core);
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
                case "message":
                    string kind = Str(root, "kind");
                    if (kind is not ("chat" or "gift" or "event" or "system")) break;
                    string user = Str(root, "user");
                    if (kind == "system") user = "TikTok";

                    // Rows already on the page when it (re)loads come as history:
                    // skip the ones this reader already forwarded.
                    string key = kind + "|" + user + "|" + Str(root, "text");
                    bool isHistory = root.TryGetProperty("history", out var h) && h.ValueKind == JsonValueKind.True;
                    if (isHistory && _recentKeys.Contains(key)) break;
                    if (_recentKeys.Add(key))
                    {
                        _recentOrder.Enqueue(key);
                        while (_recentOrder.Count > 600) _recentKeys.Remove(_recentOrder.Dequeue());
                    }

                    var msg = new PlatformChatMessage
                    {
                        Platform = "tiktok",
                        Kind = kind == "gift" ? "gift" : kind == "chat" ? "chat" : "event",
                        Id = (kind is "event" or "system" ? "tt-ev-" : "tt-") + Guid.NewGuid().ToString("N"),
                        User = user,
                        UserId = user,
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

                case "stats":
                    StatsChanged?.Invoke(new PlatformStats { Platform = "tiktok", Viewers = Str(root, "viewers"), Likes = Str(root, "likes") });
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

  // Mirror of the TikTok chat: every row the page shows (comments, gifts,
  // joins, likes, shares, follows, system notices) is forwarded as-is.
  // TikTok renders the chat as a virtualised list: rows are wrappers with a
  // data-index and DOM nodes are recycled, so a row is identified by its
  // data-index + content.
  const CHAT_ROW_MARK = '[data-e2e="message-owner-name"], [data-e2e="enter-message"], [data-e2e="social-message"], [data-e2e="chat-message"]';
  const EVENT_ROWS = '[data-e2e="enter-message"], [data-e2e="social-message"]';
  const seenKeys = new Set();
  let primed = false;

  const isAvatar = (img) => /-avt-|avatar/i.test((img.getAttribute('src') || '') + ' ' + img.className) ||
    !!img.closest('[class*="rounded-[50%]"]');

  // Text and images of a node, in order. `skip` is a subtree to leave out.
  function partsOf(node, skip) {
    const parts = [];
    const walk = (n) => {
      n.childNodes.forEach((c) => {
        if (skip && c === skip) return;
        if (c.nodeType === 3) { if (c.textContent) parts.push({ t: c.textContent }); }
        else if (c.nodeType === 1 && c.tagName === 'IMG') {
          const src = c.getAttribute('src') || '';
          if (!isAvatar(c) && (/^https:\/\//.test(src) || /^data:image\/(png|webp|gif|jpeg);base64,/.test(src))) parts.push({ i: src });
        }
        else if (c.nodeType === 1 && !/^(SVG|BUTTON|STYLE|SCRIPT)$/i.test(c.tagName) && c.getAttribute('data-e2e') !== 'more-action-button') walk(c);
      });
    };
    walk(node);
    return parts;
  }
  const joinText = (parts) => parts.filter((p) => p.t).map((p) => p.t).join('').replace(/\s+/g, ' ').trim();

  function chatRows() {
    const mark = document.querySelector(CHAT_ROW_MARK);
    const first = mark && mark.closest('[data-index]');
    if (!first || !first.parentElement) return [];
    return Array.from(first.parentElement.children).filter((r) => r.hasAttribute('data-index'));
  }

  function readRow(row) {
    const nameEl = row.querySelector('[data-e2e="message-owner-name"]');
    const user = nameEl ? (nameEl.getAttribute('title') || textOf(nameEl)).trim() : '';
    // The author line holds badges + name; leave it out of the message.
    const nameBox = nameEl ? (nameEl.closest('.inline-flex') || nameEl) : null;

    if (!user) {
      // System notice (welcome text, LIVE rules...).
      // Leave out TikTok's "New" divider that shares the row with the notice.
      const parts = partsOf(row).filter((p) => !(p.t && /^\s*(novo|new|novas mensagens|new messages)\s*$/i.test(p.t)));
      const text = joinText(parts);
      return text ? { kind: 'system', user: '', text, parts } : null;
    }

    const isEvent = !!row.querySelector(EVENT_ROWS) || !!row.closest(EVENT_ROWS);
    const nameLine = nameBox.parentElement;
    const body = !isEvent && nameLine && nameLine.nextElementSibling && !nameLine.nextElementSibling.contains(nameEl)
      ? nameLine.nextElementSibling : null;

    const parts = body ? partsOf(body) : partsOf(row, nameBox);
    const text = joinText(parts);
    if (!text && !parts.some((p) => p.i)) return null;

    const isGift = !!row.querySelector('[class*="Gift"], [class*="gift"]') || /\b(enviou|sent)\b.*\bx\s?\d+/i.test(text);
    const kind = isGift ? 'gift' : (body ? 'chat' : 'event');
    return { kind, user, text, parts };
  }

  function sweep() {
    chatRows().forEach((row) => {
      const msg = readRow(row);
      if (!msg) return;
      const key = (row.getAttribute('data-index') || '') + '|' + msg.kind + '|' + msg.user + '|' + msg.text;
      if (seenKeys.has(key)) return;
      seenKeys.add(key);
      if (seenKeys.size > 3000) seenKeys.delete(seenKeys.values().next().value);
      post({ ttco: 'message', kind: msg.kind, user: msg.user, text: msg.text, parts: msg.parts, history: !primed });
    });

    // On busy lives TikTok shows joins in a bar pinned under the chat, outside the list.
    document.querySelectorAll(EVENT_ROWS).forEach((el) => {
      if (el.closest('[data-index]')) return;
      const msg = readRow(el);
      if (!msg) return;
      const key = 'bar|' + msg.user + '|' + msg.text;
      if (seenKeys.has(key)) return;
      seenKeys.add(key);
      post({ ttco: 'message', kind: 'event', user: msg.user, text: msg.text, parts: msg.parts, history: !primed });
    });
  }

  // Viewer count (chat header "Espectadores · 180") and the room's like total.
  let lastStats = '';
  function readStats() {
    let viewers = '';
    const label = Array.from(document.querySelectorAll('div, span')).find((el) =>
      el.children.length === 0 && /^(espectadores|viewers)$/i.test((el.textContent || '').trim()));
    if (label && label.nextElementSibling) viewers = (label.nextElementSibling.textContent || '').replace(/[^0-9.,KkMm]/g, '');
    const likeEl = document.querySelector('[data-e2e="room-header-like-count"]');
    const likes = likeEl ? (likeEl.textContent || '').replace(/[^0-9.,KkMm]/g, '') : '';
    const stats = viewers + '|' + likes;
    if (stats !== lastStats && (viewers || likes)) { lastStats = stats; post({ ttco: 'stats', viewers, likes }); }
  }

  function checkPageState() {
    const body = textOf(document.body).toLowerCase();
    if (/^\/login/.test(location.pathname)) setState('login');
    else if (document.querySelector('[data-e2e="message-owner-name"], [data-e2e="chat-room"], [data-e2e="live-chat-container"], [data-e2e="enter-message"]')) setState('live');
    else if (document.querySelector('#captcha-verify-image, [class*="captcha"]')) setState('captcha');
    else if (/live (has )?ended|live encerrada|a live terminou|não está ao vivo|is not live|live has ended/.test(body)) setState('offline');
    else if (document.querySelector('[data-e2e="modal-title"]') && /log in|entrar|login/.test(body)) setState('login');
    post({ ttco: 'heartbeat' });
    if (lastState === 'live') readStats();
  }

  function start() {
    let pending = false;
    new MutationObserver(() => {
      if (pending) return;
      pending = true;
      setTimeout(() => { pending = false; sweep(); }, 150);
    }).observe(document.body, { childList: true, subtree: true, characterData: true });
    // Rows already in the chat when the page opens are sent as history; the host
    // drops any it already showed (e.g. after a reload).
    setTimeout(() => { sweep(); primed = true; }, 4000);
    setInterval(checkPageState, 5000);
    checkPageState();
  }

  if (document.body) start(); else document.addEventListener('DOMContentLoaded', start, { once: true });
})();
""";
}
