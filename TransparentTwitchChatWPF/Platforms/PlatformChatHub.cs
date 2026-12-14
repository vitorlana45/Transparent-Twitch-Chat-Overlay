using System.Text.Json;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;

namespace TransparentTwitchChatWPF.Platforms;

/// <summary>
/// Owns the Kick and TikTok readers and forwards what they receive to the
/// NativeChat overlay. Apply() is called each time NativeChat (re)loads.
/// </summary>
public sealed class PlatformChatHub : IDisposable
{
    private readonly ILogger _logger;
    private readonly Dispatcher _dispatcher;
    private readonly Func<CoreWebView2> _overlay;

    private KickChatClient _kick;
    private string _kickChannel = "";
    private TikTokChatReader _tiktok;
    private string _tiktokUser = "";

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public PlatformChatHub(Func<CoreWebView2> overlay, Dispatcher dispatcher, ILogger logger)
    {
        _overlay = overlay;
        _dispatcher = dispatcher;
        _logger = logger;
    }

    /// <summary>The running hub, for the settings page's "show TikTok window" button.</summary>
    public static PlatformChatHub Current { get; set; }

    public bool HasTikTok => _tiktok != null;

    /// <summary>Starts, restarts or stops readers to match the settings. UI thread.</summary>
    public async Task ApplyAsync(string kickChannel, string tiktokUser)
    {
        kickChannel = (kickChannel ?? "").Trim();
        tiktokUser = (tiktokUser ?? "").Trim().TrimStart('@');

        if (!string.Equals(kickChannel, _kickChannel, StringComparison.OrdinalIgnoreCase) || (_kick == null && kickChannel != ""))
        {
            _kick?.Dispose();
            _kick = null;
            _kickChannel = kickChannel;
            if (kickChannel != "")
            {
                _kick = new KickChatClient(kickChannel, _logger);
                _kick.MessageReceived += Forward;
                _kick.StatusChanged += ForwardStatus;
                _kick.Start();
            }
        }

        if (!string.Equals(tiktokUser, _tiktokUser, StringComparison.OrdinalIgnoreCase) || (_tiktok == null && tiktokUser != ""))
        {
            _tiktok?.Dispose();
            _tiktok = null;
            _tiktokUser = tiktokUser;
            if (tiktokUser != "")
            {
                _tiktok = new TikTokChatReader(tiktokUser, _logger);
                _tiktok.MessageReceived += Forward;
                _tiktok.StatusChanged += ForwardStatus;
                _tiktok.StatsChanged += stats => Post("platformStats", stats);
                try
                {
                    await _tiktok.StartAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Could not start the TikTok reader");
                    ForwardStatus(new PlatformStatus { Platform = "tiktok", State = "error", Detail = ex.Message, Notify = true });
                }
            }
        }
    }

    /// <summary>Set by the (modal) settings page; MainWindow opens the window once settings close.</summary>
    public bool ShowTikTokWindowRequested { get; set; }

    public void ShowTikTokWindow() => _tiktok?.ShowForLogin();

    private void Forward(PlatformChatMessage message) => Post("platformMessage", message);

    private void ForwardStatus(PlatformStatus status)
    {
        _logger.LogInformation("[{Platform}] {State} {Detail}", status.Platform, status.State, status.Detail);
        Post("platformStatus", status);
    }

    private void Post(string type, object payload)
    {
        string json = JsonSerializer.Serialize(new { type, payload }, JsonOptions);
        _dispatcher.BeginInvoke(() =>
        {
            try
            {
                _overlay()?.PostWebMessageAsJson(json);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Overlay not ready for platform message");
            }
        });
    }

    public void Dispose()
    {
        _kick?.Dispose();
        _kick = null;
        _tiktok?.Dispose();
        _tiktok = null;
    }
}
