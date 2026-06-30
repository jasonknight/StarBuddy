using System.Windows;
using System.Windows.Forms;
using StarBuddy.Helpers;
using StarBuddy.Services;
using Application = System.Windows.Application;

namespace StarBuddy;

public partial class App : Application
{
    private OverlayWindow  _overlay  = null!;
    private BrowserWindow? _browser;
    private NotifyIcon     _tray     = null!;
    private KeyboardHook   _hook     = null!;
    private bool           _overlayVisible = true;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Logger.Info("OnStartup called");

        DispatcherUnhandledException += (_, ex) =>
        {
            Logger.Error($"Unhandled exception: {ex.Exception}");
            ex.Handled = true;
        };

        _overlay = new OverlayWindow();
        Logger.Info("OverlayWindow created");
        _overlay.Show();
        Logger.Info("OverlayWindow shown");

        SetupTray();
        SetupHotkeys();
    }

    // ── Tray ──────────────────────────────────────────────────────────────

    private void SetupTray()
    {
        Logger.Info("Setting up tray icon");
        _tray = new NotifyIcon
        {
            Icon    = SystemIcons.Application,
            Text    = "StarBuddy",
            Visible = true,
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add("Toggle Overlay (Ctrl+Shift+O)", null, (_, _) => ToggleOverlay());
        menu.Items.Add("Grab Screen (Ctrl+Shift+G)",    null, (_, _) => TakeScreenshot());
        menu.Items.Add("Check vs Route Chain (Ctrl+Shift+C)", null, (_, _) => CheckContract());
        menu.Items.Add("Browse Screenshots",            null, (_, _) => ShowBrowser());
        menu.Items.Add("Open Log File",                 null, (_, _) => OpenLog());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => Quit());

        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ToggleOverlay();
        Logger.Info("Tray icon ready");
    }

    // ── Hotkeys ───────────────────────────────────────────────────────────

    private void SetupHotkeys()
    {
        Logger.Info("Installing low-level keyboard hook");
        _hook = new KeyboardHook();

        _hook.Register(KeyboardHook.MOD_CTRL | KeyboardHook.MOD_SHIFT, Win32.VK_O,
            "Ctrl+Shift+O (toggle overlay)", ToggleOverlay);

        _hook.Register(KeyboardHook.MOD_CTRL | KeyboardHook.MOD_SHIFT, Win32.VK_G,
            "Ctrl+Shift+G (screenshot)", TakeScreenshot);

        _hook.Register(KeyboardHook.MOD_CTRL | KeyboardHook.MOD_SHIFT, Win32.VK_C,
            "Ctrl+Shift+C (check against route chain)", CheckContract);

        _hook.Install();
    }

    // ── Actions ───────────────────────────────────────────────────────────

    private void ToggleOverlay()
    {
        _overlayVisible = !_overlayVisible;
        Logger.Info($"ToggleOverlay → visible={_overlayVisible}");
        _overlay.Visibility = _overlayVisible ? Visibility.Visible : Visibility.Hidden;
    }

    private void TakeScreenshot()
    {
        Logger.Info("TakeScreenshot triggered");
        _overlay.TakeScreenshot();
        _browser?.Refresh();
    }

    private void CheckContract()
    {
        Logger.Info("CheckContract triggered");
        _overlay.CheckContractAgainstChain();
        _browser?.Refresh();
    }

    public static void ShowBrowser()
    {
        Logger.Info("ShowBrowser called");
        var app = (App)Current;
        if (app._browser is null || !app._browser.IsLoaded)
        {
            app._browser = new BrowserWindow();
            app._browser.Show();
        }
        else
        {
            app._browser.Refresh();
            app._browser.Activate();
        }
    }

    private static void OpenLog()
    {
        Logger.Info("Opening log file");
        System.Diagnostics.Process.Start("explorer.exe", Logger.LogPath);
    }

    /// <summary>Exits the app (used by the overlay's close button).</summary>
    public static void QuitApp() => ((App)Current).Quit();

    private void Quit()
    {
        Logger.Info("Quit — cleaning up");
        _hook.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Logger.Info("OnExit");
        _tray?.Dispose();
        base.OnExit(e);
    }
}
