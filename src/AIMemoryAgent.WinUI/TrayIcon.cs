using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using AIMemoryAgent.Access;

namespace AIMemoryAgent.WinUI;

internal enum TrayAction : uint
{
    Open = 1,
    RunManual,
    ToggleAutomatic,
    Exit
}

internal sealed class TrayIcon : IDisposable
{
    private const uint CallbackMessage = 0x8001;
    private const uint LeftDoubleClick = 0x0203;
    private const uint RightButtonUp = 0x0205;
    private const uint ReturnCommand = 0x0100;
    private const uint RightButton = 0x0002;
    private const uint DisabledItem = 0x0003;
    private const uint LoadFromFile = 0x0010;
    private const uint DefaultSize = 0x0040;
    private const uint IconImage = 1;
    private const uint AddIcon = 0;
    private const uint ModifyIcon = 1;
    private const uint DeleteIcon = 2;
    private const nuint SubclassId = 1;
    private readonly IntPtr _window;
    private readonly SubclassCallback _callback;
    private readonly Func<ValueTask<ExtractionControlView>> _readControl;
    private readonly Action<TrayAction, bool> _execute;
    private NotifyIconData _data;
    private bool _menuOpen;
    private bool _disposed;

    public TrayIcon(IntPtr window, Func<ValueTask<ExtractionControlView>> readControl, Action<TrayAction, bool> execute)
    {
        _window = window;
        _readControl = readControl;
        _execute = execute;
        _callback = OnWindowMessage;
        var path = Path.Combine(AppContext.BaseDirectory, "Tray.ico");
        var icon = LoadImageW(IntPtr.Zero, path, IconImage, 0, 0, LoadFromFile | DefaultSize);
        if (icon == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法加载托盘图标。");
        _data = new NotifyIconData
        {
            Size = (uint)Marshal.SizeOf<NotifyIconData>(),
            Window = window,
            Id = 1,
            Flags = 0x0001 | 0x0002 | 0x0004,
            Callback = CallbackMessage,
            Icon = icon,
            Tip = "AI 记忆馆",
            Info = "",
            InfoTitle = ""
        };

        if (!SetWindowSubclass(window, _callback, SubclassId, 0) || !Shell_NotifyIconW(AddIcon, ref _data))
        {
            Dispose();
            throw new InvalidOperationException("无法创建托盘图标。");
        }
    }

    public void SetActivity(string activities)
    {
        var tip = activities.Length == 0 ? "AI 记忆馆" : $"AI 记忆馆正在进行：{activities}。";
        if (tip.Length > 127) tip = tip[..126] + "…";
        if (_disposed || _data.Tip == tip) return;
        var update = _data;
        update.Flags = 0x0004;
        update.Tip = tip;
        if (Shell_NotifyIconW(ModifyIcon, ref update)) _data.Tip = tip;
    }

    private IntPtr OnWindowMessage(IntPtr window, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        if (message == CallbackMessage)
        {
            if ((uint)lParam == LeftDoubleClick) _execute(TrayAction.Open, false);
            if ((uint)lParam == RightButtonUp) _ = OpenMenuAsync();
            return IntPtr.Zero;
        }
        return DefSubclassProc(window, message, wParam, lParam);
    }

    private async Task OpenMenuAsync()
    {
        if (_menuOpen || _disposed) return;
        _menuOpen = true;
        try
        {
            var control = await _readControl();
            if (_disposed || !GetCursorPos(out var cursor)) return;
            var menu = CreatePopupMenu();
            if (menu == IntPtr.Zero) return;
            uint selected;
            try
            {
                AppendMenuW(menu, 0, (uint)TrayAction.Open, "打开");
                AppendMenuW(menu, control.CanRunNow ? 0 : DisabledItem, (uint)TrayAction.RunManual, "立即整理");
                AppendMenuW(menu, control.IsPaused ? control.CanResume ? 0 : DisabledItem : control.CanPause ? 0 : DisabledItem,
                    (uint)TrayAction.ToggleAutomatic, control.IsPaused ? "恢复自动整理" : "暂停自动整理");
                AppendMenuW(menu, 0, (uint)TrayAction.Exit, "退出");
                SetForegroundWindow(_window);
                selected = TrackPopupMenuEx(menu, ReturnCommand | RightButton, cursor.X, cursor.Y, _window, IntPtr.Zero);
                PostMessageW(_window, 0, 0, 0);
            }
            finally { DestroyMenu(menu); }
            if (selected != 0 && !_disposed) _execute((TrayAction)selected, control.IsPaused);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { Debug.WriteLine($"TRAY_MENU_FAILED: {exception}"); }
        finally { _menuOpen = false; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Shell_NotifyIconW(DeleteIcon, ref _data);
        RemoveWindowSubclass(_window, _callback, SubclassId);
        DestroyIcon(_data.Icon);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public IntPtr Window;
        public uint Id;
        public uint Flags;
        public uint Callback;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State;
        public uint StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid ItemGuid;
        public IntPtr BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X; public int Y; }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr SubclassCallback(IntPtr window, uint message, nuint wParam, nint lParam, nuint id, nuint data);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern bool Shell_NotifyIconW(uint operation, ref NotifyIconData data);
    [DllImport("comctl32.dll", ExactSpelling = true)]
    private static extern bool SetWindowSubclass(IntPtr window, SubclassCallback callback, nuint id, nuint data);
    [DllImport("comctl32.dll", ExactSpelling = true)]
    private static extern bool RemoveWindowSubclass(IntPtr window, SubclassCallback callback, nuint id);
    [DllImport("comctl32.dll", ExactSpelling = true)]
    private static extern IntPtr DefSubclassProc(IntPtr window, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImageW(IntPtr module, string path, uint type, int x, int y, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr menu, uint flags, nuint id, string text);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr owner, IntPtr parameters);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool PostMessageW(IntPtr window, uint message, nuint wParam, nint lParam);
}
