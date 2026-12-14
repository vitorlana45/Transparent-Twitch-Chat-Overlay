using System;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace TransparentTwitchChatWPF;

/// <summary>
/// Opens pages that a WebView2 asks to open in a new window (sign-in and
/// "Allow" consent screens) in a normal, clickable window on top of the
/// overlay, keeping the link to the page that opened it so the sign-in can
/// report back.
/// </summary>
public static class PopupWindowHelper
{
    public static void Attach(CoreWebView2 core)
    {
        if (core == null) return;
        core.NewWindowRequested += OnNewWindowRequested;
    }

    private static async void OnNewWindowRequested(object sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        var deferral = e.GetDeferral();
        try
        {
            var features = e.WindowFeatures;
            var area = SystemParameters.WorkArea;
            double width = features != null && features.HasSize && features.Width > 200 ? features.Width : 520;
            double height = features != null && features.HasSize && features.Height > 200 ? features.Height : 720;
            width = Math.Min(width, area.Width);
            height = Math.Min(height, area.Height);

            var popup = new Window
            {
                Title = "Login",
                Width = width,
                Height = height,
                Left = area.Left + (area.Width - width) / 2,
                Top = area.Top + (area.Height - height) / 2,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Topmost = true,
                ShowInTaskbar = true,
            };
            var view = new WebView2();
            popup.Content = view;
            popup.Show();
            popup.Activate();

            var env = await WebView2EnvironmentManager.GetEnvironmentAsync();
            await view.EnsureCoreWebView2Async(env);

            // Nested popups (e.g. "Continue with Google") get the same treatment.
            Attach(view.CoreWebView2);
            view.CoreWebView2.WindowCloseRequested += (s, a) => popup.Close();
            view.CoreWebView2.DocumentTitleChanged += (s, a) => popup.Title = view.CoreWebView2.DocumentTitle;
            popup.Closed += (s, a) => { try { view.Dispose(); } catch { } };

            e.NewWindow = view.CoreWebView2;
            e.Handled = true;
        }
        catch (Exception)
        {
            // Fall back to WebView2's own popup handling.
        }
        finally
        {
            deferral.Complete();
        }
    }
}
