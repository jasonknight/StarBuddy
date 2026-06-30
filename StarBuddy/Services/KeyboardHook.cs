using System.Diagnostics;
using System.Runtime.InteropServices;
using StarBuddy.Helpers;

namespace StarBuddy.Services;

/// <summary>
/// Global low-level keyboard hook (WH_KEYBOARD_LL).
/// Fires for every key event system-wide before any application (including games) can consume it.
/// Must be installed on the WPF UI thread (which has a message pump).
/// </summary>
public sealed class KeyboardHook : IDisposable
{
    public record Hotkey(int Modifiers, int VirtualKey, string Label);

    // Modifier flags we track manually via GetAsyncKeyState
    public const int MOD_CTRL  = 1 << 0;
    public const int MOD_SHIFT = 1 << 1;

    private readonly Win32.LowLevelKeyboardProc _proc;
    private IntPtr _hook = IntPtr.Zero;
    private readonly List<(Hotkey key, Action callback)> _bindings = new();

    public KeyboardHook()
    {
        // Keep a reference to the delegate so it isn't GC'd while the hook is active
        _proc = HookCallback;
    }

    public void Install()
    {
        using var process = Process.GetCurrentProcess();
        using var module  = process.MainModule!;
        var hMod = Win32.GetModuleHandle(module.ModuleName);

        _hook = Win32.SetWindowsHookEx(Win32.WH_KEYBOARD_LL, _proc, hMod, 0);
        int err = Marshal.GetLastWin32Error();

        if (_hook == IntPtr.Zero)
            Logger.Warn($"SetWindowsHookEx FAILED — error {err}");
        else
            Logger.Info($"WH_KEYBOARD_LL hook installed — handle=0x{_hook:X}");
    }

    public void Register(int modifiers, int vk, string label, Action callback)
    {
        var hotkey = new Hotkey(modifiers, vk, label);
        _bindings.Add((hotkey, callback));
        Logger.Info($"Hotkey registered: {label} (mods=0x{modifiers:X} vk=0x{vk:X})");
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (wParam == Win32.WM_KEYDOWN || wParam == Win32.WM_SYSKEYDOWN))
        {
            var kb = Marshal.PtrToStructure<Win32.KBDLLHOOKSTRUCT>(lParam);
            int vk = (int)kb.vkCode;

            // Sample modifier state at the moment of key press
            int mods = 0;
            if ((Win32.GetAsyncKeyState(Win32.VK_CONTROL) & 0x8000) != 0) mods |= MOD_CTRL;
            if ((Win32.GetAsyncKeyState(Win32.VK_SHIFT)   & 0x8000) != 0) mods |= MOD_SHIFT;

            Logger.Info($"Key down — vk=0x{vk:X} mods=0x{mods:X}");

            foreach (var (hotkey, callback) in _bindings)
            {
                if (hotkey.VirtualKey == vk && hotkey.Modifiers == mods)
                {
                    Logger.Info($"Hotkey matched: {hotkey.Label}");
                    // Marshal back to the UI thread
                    System.Windows.Application.Current.Dispatcher.BeginInvoke(callback);
                    // Don't call next hook — consume the key so the game doesn't see it
                    return new IntPtr(1);
                }
            }
        }

        return Win32.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero)
        {
            Win32.UnhookWindowsHookEx(_hook);
            Logger.Info("WH_KEYBOARD_LL hook removed");
            _hook = IntPtr.Zero;
        }
    }
}
