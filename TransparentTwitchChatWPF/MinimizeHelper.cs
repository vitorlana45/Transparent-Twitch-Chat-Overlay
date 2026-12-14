using System.Windows;

namespace TransparentTwitchChatWPF;

/// <summary>
/// A window without a taskbar button that gets minimized is turned by Windows
/// into a small strip on the desktop that shows only the top of the window and
/// cannot be restored easily. For such windows minimizing is replaced: the main
/// overlay hides itself (it comes back from the tray icon) and widgets simply
/// stay where they are.
/// </summary>
public static class MinimizeHelper
{
    public static void Attach(Window window, bool hideInstead)
    {
        window.StateChanged += (s, e) =>
        {
            if (window.WindowState != WindowState.Minimized || window.ShowInTaskbar) return;

            window.WindowState = WindowState.Normal;
            if (hideInstead) window.Hide();
        };
    }

    /// <summary>Shows a window hidden by <see cref="Attach"/> again.</summary>
    public static void Restore(Window window)
    {
        if (!window.IsVisible) window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }
}
