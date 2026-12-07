using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace DevDesk.Services;

/// <summary>Own-window notification-area icon and minimize/close-to-tray lifecycle.</summary>
public sealed class SystemTrayService : IDisposable
{
    private const uint WmClose = 0x0010;
    private const uint WmSize = 0x0005;
    private const uint WmApp = 0x8000;
    private const uint WmNull = 0x0000;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmLButtonDoubleClick = 0x0203;
    private const uint NinBalloonUserClick = 0x0405;
    private const uint SizeMinimized = 1;
    private const uint TrayCallback = WmApp + 73;
    private const uint NimAdd = 0;
    private const uint NimModify = 1;
    private const uint NimDelete = 2;
    private const uint NifMessage = 1;
    private const uint NifIcon = 2;
    private const uint NifTip = 4;
    private const uint NifInfo = 0x10;
    private const uint NiifInfo = 1;
    private const uint ImageIcon = 1;
    private const uint LoadFromFile = 0x0010;
    private const uint MenuString = 0;
    private const uint MenuSeparator = 0x0800;
    private const uint TrackReturnCommand = 0x0100;
    private const uint SwHide = 0;
    private const uint SwRestore = 9;
    private const uint IdOpen = 1;
    private const uint IdScan = 2;
    private const uint IdExit = 3;

    private static readonly UIntPtr SubclassId = new(0xD35D);
    private readonly IntPtr _window;
    private readonly Action _open;
    private readonly Action _scan;
    private readonly Action _exit;
    private readonly Action _notificationActivated;
    private readonly SubclassProc _subclass;
    private readonly bool _ownsIcon;
    private IntPtr _icon;
    private bool _added;
    private bool _disposed;
    private string _tooltip;

    public SystemTrayService(
        IntPtr window,
        string tooltip,
        Action open,
        Action scan,
        Action exit,
        Action? notificationActivated = null)
    {
        if (window == IntPtr.Zero)
        {
            throw new ArgumentException("A valid window handle is required.", nameof(window));
        }

        _window = window;
        _tooltip = tooltip;
        _open = open ?? throw new ArgumentNullException(nameof(open));
        _scan = scan ?? throw new ArgumentNullException(nameof(scan));
        _exit = exit ?? throw new ArgumentNullException(nameof(exit));
        _notificationActivated = notificationActivated ?? _open;
        _subclass = WindowSubclass;

        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
        _icon = File.Exists(iconPath)
            ? LoadImage(IntPtr.Zero, iconPath, ImageIcon, 0, 0, LoadFromFile)
            : IntPtr.Zero;
        _ownsIcon = _icon != IntPtr.Zero;
        if (_icon == IntPtr.Zero)
        {
            _icon = LoadIcon(IntPtr.Zero, new IntPtr(32512));
        }

        if (_icon == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "The DevDesk tray icon could not be loaded.");
        }

        if (!SetWindowSubclass(_window, _subclass, SubclassId, UIntPtr.Zero))
        {
            ReleaseIcon();
            throw new Win32Exception(Marshal.GetLastWin32Error(), "DevDesk could not register its tray window handler.");
        }

        var data = CreateData();
        if (!Shell_NotifyIcon(NimAdd, ref data))
        {
            RemoveWindowSubclass(_window, _subclass, SubclassId);
            ReleaseIcon();
            throw new Win32Exception(Marshal.GetLastWin32Error(), "DevDesk could not create its notification-area icon.");
        }

        _added = true;
    }

    public bool IsWindowHidden { get; private set; }

    public void UpdateTooltip(string tooltip)
    {
        _tooltip = tooltip;
        if (!_added)
        {
            return;
        }

        var data = CreateData();
        if (!Shell_NotifyIcon(NimModify, ref data))
        {
            LoggingService.Log.Warning(
                "Could not update the DevDesk tray tooltip ({Error})",
                Marshal.GetLastWin32Error());
        }
    }

    public void ShowNotification(string title, string message)
    {
        if (!_added)
        {
            return;
        }

        var data = CreateData();
        data.Flags |= NifInfo;
        data.InfoTitle = title.Length <= 63 ? title : title[..63];
        data.Info = message.Length <= 255 ? message : message[..255];
        data.InfoFlags = NiifInfo;
        if (!Shell_NotifyIcon(NimModify, ref data))
        {
            LoggingService.Log.Warning(
                "Could not show a DevDesk notification ({Error})",
                Marshal.GetLastWin32Error());
        }
    }

    public void RestoreWindow()
    {
        ShowWindow(_window, SwRestore);
        SetForegroundWindow(_window);
        IsWindowHidden = false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        RemoveWindowSubclass(_window, _subclass, SubclassId);
        if (_added)
        {
            var data = CreateData();
            Shell_NotifyIcon(NimDelete, ref data);
            _added = false;
        }

        ReleaseIcon();
    }

    private IntPtr WindowSubclass(
        IntPtr window,
        uint message,
        UIntPtr wParam,
        IntPtr lParam,
        UIntPtr subclassId,
        UIntPtr referenceData)
    {
        if (message == WmClose)
        {
            HideWindow();
            return IntPtr.Zero;
        }

        if (message == WmSize && wParam.ToUInt32() == SizeMinimized)
        {
            HideWindow();
        }

        if (message == TrayCallback)
        {
            var mouseMessage = unchecked((uint)lParam.ToInt64());
            if (mouseMessage == NinBalloonUserClick)
            {
                _notificationActivated();
            }
            else if (mouseMessage is WmLButtonUp or WmLButtonDoubleClick)
            {
                RestoreWindow();
            }
            else if (mouseMessage == WmRButtonUp)
            {
                ShowContextMenu();
            }
        }

        return DefSubclassProc(window, message, wParam, lParam);
    }

    private void HideWindow()
    {
        ShowWindow(_window, SwHide);
        IsWindowHidden = true;
    }

    private void ShowContextMenu()
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            LoggingService.Log.Warning("Could not create the DevDesk tray menu ({Error})", Marshal.GetLastWin32Error());
            return;
        }

        try
        {
            AppendMenu(menu, MenuString, IdOpen, "Open DevDesk");
            AppendMenu(menu, MenuString, IdScan, "Scan now");
            AppendMenu(menu, MenuSeparator, 0, string.Empty);
            AppendMenu(menu, MenuString, IdExit, "Exit");
            SetForegroundWindow(_window);
            var command = TrackPopupMenu(
                menu,
                TrackReturnCommand,
                GetCursorX(),
                GetCursorY(),
                0,
                _window,
                IntPtr.Zero);
            SendMessage(_window, WmNull, UIntPtr.Zero, IntPtr.Zero);
            switch (command)
            {
                case IdOpen:
                    _open();
                    break;
                case IdScan:
                    _scan();
                    break;
                case IdExit:
                    _exit();
                    break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private NotifyIconData CreateData() => new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIconData>(),
        Window = _window,
        Id = 1,
        Flags = NifMessage | NifIcon | NifTip,
        CallbackMessage = TrayCallback,
        Icon = _icon,
        Tip = _tooltip.Length <= 127 ? _tooltip : _tooltip[..127],
        Info = string.Empty,
        InfoTitle = string.Empty,
    };

    private void ReleaseIcon()
    {
        if (_ownsIcon && _icon != IntPtr.Zero)
        {
            DestroyIcon(_icon);
        }

        _icon = IntPtr.Zero;
    }

    private static int GetCursorX()
    {
        GetCursorPos(out var point);
        return point.X;
    }

    private static int GetCursorY()
    {
        GetCursorPos(out var point);
        return point.Y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public IntPtr Window;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string? Tip;
        public uint State;
        public uint StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string? Info;
        public uint TimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string? InfoTitle;
        public uint InfoFlags;
        public Guid ItemGuid;
        public IntPtr BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    private delegate IntPtr SubclassProc(
        IntPtr window,
        uint message,
        UIntPtr wParam,
        IntPtr lParam,
        UIntPtr subclassId,
        UIntPtr referenceData);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(IntPtr window, SubclassProc callback, UIntPtr id, UIntPtr referenceData);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(IntPtr window, SubclassProc callback, UIntPtr id);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr window, uint message, UIntPtr wParam, IntPtr lParam);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIcon(uint message, ref NotifyIconData data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImage(IntPtr instance, string name, uint type, int width, int height, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr LoadIcon(IntPtr instance, IntPtr iconName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr window, uint command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenu(IntPtr menu, uint flags, uint id, string text);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenu(
        IntPtr menu,
        uint flags,
        int x,
        int y,
        int reserved,
        IntPtr window,
        IntPtr rectangle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr window, uint message, UIntPtr wParam, IntPtr lParam);
}
