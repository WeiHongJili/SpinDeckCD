using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace SpinDeckCD.Services;

public enum HotkeyAction
{
    PlayPause = 9001,
    PreviousTrack = 9002,
    NextTrack = 9003,
    VolumeUp = 9004,
    VolumeDown = 9005,
    Eject = 9006,
    ToggleVisibility = 9007
}

/// <summary>
/// Registers system-wide Win32 hotkeys (Ctrl+Alt+...) so the user can control CD playback even when minimized to tray.
/// </summary>
public sealed class GlobalHotkeyManager : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_NOREPEAT = 0x4000;

    private const uint VK_SPACE = 0x20;
    private const uint VK_LEFT = 0x25;
    private const uint VK_UP = 0x26;
    private const uint VK_RIGHT = 0x27;
    private const uint VK_DOWN = 0x28;
    private const uint VK_D = 0x44;
    private const uint VK_E = 0x45;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private HwndSource? _hwndSource;
    private IntPtr _hwnd = IntPtr.Zero;
    private readonly List<int> _registeredIds = new();
    private bool _enabled = true;

    public event Action<HotkeyAction>? HotkeyPressed;

    public bool IsEnabled => _enabled;

    public void Attach(IntPtr hwnd, bool enabled)
    {
        _hwnd = hwnd;
        _enabled = enabled;
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);

        if (_enabled)
            RegisterAll();
    }

    public void SetEnabled(bool enabled)
    {
        if (_enabled == enabled)
            return;

        _enabled = enabled;
        if (_enabled)
            RegisterAll();
        else
            UnregisterAll();
    }

    private void RegisterAll()
    {
        UnregisterAll();
        if (_hwnd == IntPtr.Zero)
            return;

        uint mods = MOD_CONTROL | MOD_ALT | MOD_NOREPEAT;
        uint modsRepeat = MOD_CONTROL | MOD_ALT;

        TryRegister(HotkeyAction.PlayPause, mods, VK_SPACE);
        TryRegister(HotkeyAction.PreviousTrack, mods, VK_LEFT);
        TryRegister(HotkeyAction.NextTrack, mods, VK_RIGHT);
        TryRegister(HotkeyAction.VolumeUp, modsRepeat, VK_UP);
        TryRegister(HotkeyAction.VolumeDown, modsRepeat, VK_DOWN);
        TryRegister(HotkeyAction.Eject, mods, VK_E);
        TryRegister(HotkeyAction.ToggleVisibility, mods, VK_D);
    }

    private void TryRegister(HotkeyAction action, uint mods, uint vk)
    {
        int id = (int)action;
        if (RegisterHotKey(_hwnd, id, mods, vk))
        {
            _registeredIds.Add(id);
        }
    }

    private void UnregisterAll()
    {
        if (_hwnd == IntPtr.Zero)
            return;

        foreach (int id in _registeredIds)
        {
            UnregisterHotKey(_hwnd, id);
        }
        _registeredIds.Clear();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (Enum.IsDefined(typeof(HotkeyAction), id))
            {
                HotkeyPressed?.Invoke((HotkeyAction)id);
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    public static string GetCheatsheetText() =>
        "全域快捷鍵（縮小至系統匣也有效）：\n" +
        "• Ctrl + Alt + Space ：播放 / 暫停\n" +
        "• Ctrl + Alt + ← / → ：上一首 / 下一首\n" +
        "• Ctrl + Alt + ↑ / ↓ ：音量大 / 音量小\n" +
        "• Ctrl + Alt + E ：退片\n" +
        "• Ctrl + Alt + D ：顯示 / 隱藏播放器\n\n" +
        "視窗內快捷鍵：\n" +
        "• Space 播放/暫停 | ←/→ 切歌 | ↑/↓ 音量\n" +
        "• M 靜音 | S 隨機 | R 循環 | L 曲目清單 | K 專輯庫 | T 置頂";

    public void Dispose()
    {
        UnregisterAll();
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
    }
}
