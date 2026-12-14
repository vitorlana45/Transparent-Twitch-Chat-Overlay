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
            Width = 480,
            Height = 760,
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
                    string text = Str(root, "text");
                    if (!string.IsNullOrEmpty(text)) msg.Runs.Add(PlatformChatMessage.TextRun(text));
                    if (root.TryGetProperty("images", out var imgs) && imgs.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var img in imgs.EnumerateArray())
                        {
                            string url = img.GetString();
                            if (!string.IsNullOrEmpty(url) && url.StartsWith("https://"))
                                msg.Runs.Add(PlatformChatMessage.ImageRun(url));
                        }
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
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Ignoring malformed TikTok message");
        }
    }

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
  const post = (m) => { try { window.chrome.webview.postMessage(Object.assign({ ttco: '' }, m)); } catch (e) {} };
  const seen = new WeakSet();
  let lastState = '';
  const setState = (s) => { if (s !== lastState) { lastState = s; post({ ttco: 'state', state: s }); } };

  const textOf = (el) => (el ? (el.innerText || el.textContent || '') : '').replace(/\s+/g, ' ').trim();

  const imagesIn = (el, skip) => Array.from(el ? el.querySelectorAll('img[src^="https://"]') : [])
    .filter((img) => !skip || !skip.contains(img))
    .filter((img) => !/avatar/i.test(img.className + ' ' + (img.alt || '')))
    .map((img) => img.src).slice(0, 4);

  function handleRow(row) {
    if (seen.has(row)) return;
    seen.add(row);
    const nameEl = row.querySelector('[data-e2e="message-owner-name"]');
    const user = textOf(nameEl);
    if (!user) return;

    const isGift = !!row.querySelector('[class*="Gift"], [class*="gift"]');
    let text = '';
    const body = row.querySelector('.break-words') || row.querySelector('[class*="Comment"]');
    if (body && !(nameEl && body.contains(nameEl))) {
      text = textOf(body);
    } else {
      text = textOf(row);
      if (text.startsWith(user)) text = text.slice(user.length);
    }
    text = text.replace(/^[:\s]+/, '').trim();

    const imgs = isGift ? imagesIn(row, nameEl && nameEl.parentElement) : imagesIn(body, null);
    if (!text && imgs.length === 0) return;
    post({ ttco: isGift ? 'gift' : 'chat', user, text, images: imgs });
  }

  function scan(root) {
    if (!(root instanceof Element)) return;
    if (root.matches('[data-e2e="chat-message"]')) handleRow(root);
    root.querySelectorAll('[data-e2e="chat-message"]').forEach(handleRow);
  }

  function checkPageState() {
    const body = textOf(document.body).toLowerCase();
    if (document.querySelector('[data-e2e="chat-message"], [data-e2e="chat-room"], [data-e2e="live-chat-container"]')) setState('live');
    else if (document.querySelector('#captcha-verify-image, [class*="captcha"]')) setState('captcha');
    else if (/live (has )?ended|live encerrada|a live terminou|não está ao vivo|is not live|live has ended/.test(body)) setState('offline');
    else if (document.querySelector('[data-e2e="modal-title"]') && /log in|entrar|login/.test(body)) setState('login');
    post({ ttco: 'heartbeat' });
  }

  function start() {
    // Existing rows are history: mark them seen without sending.
    document.querySelectorAll('[data-e2e="chat-message"]').forEach((r) => seen.add(r));
    new MutationObserver((mutations) => {
      for (const m of mutations) m.addedNodes.forEach(scan);
    }).observe(document.body, { childList: true, subtree: true });
    setInterval(checkPageState, 5000);
    checkPageState();
  }

  if (document.body) start(); else document.addEventListener('DOMContentLoaded', start, { once: true });
})();
""";
}
