using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.Win32;

namespace Norn.App.Services;

/// <summary>What the tray icon asks for: a click, or a choice from its menu.</summary>
internal enum TrayCommand
{
    Open = 1,
    AddTask,
    Sync,
    Quit,
}

/// <summary>
/// Norn's icon in the notification area (design: "Background, reminders and Windows
/// integration"). Clicking it opens Norn; right-clicking shows Open, Add a task, Sync now and Quit.
/// Win32's Shell_NotifyIcon, with a hidden window of its own to receive the icon's messages (and
/// Explorer's "TaskbarCreated", to put the icon back after Explorer restarts). Create it on the UI
/// thread: its window's messages arrive through that thread's message loop.
/// </summary>
internal sealed unsafe partial class TrayIcon : IDisposable
{
    private const string ClassName = "Norn.TrayIcon";
    private const uint CallbackMessage = 0x8000 + 1; // WM_APP + 1
    private const uint IconId = 1;

    private static readonly uint s_taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    private static TrayIcon? s_current; // one icon per process; the window procedure finds it here
    private static bool s_classRegistered;

    // uxtheme.dll and two of its functions, once loaded (see MatchMenuToTaskbar).
    private static nint s_uxTheme;
    private static nint s_setPreferredAppMode;
    private static nint s_flushMenuThemes;

    private readonly DispatcherQueue _queue;
    private readonly string _tip;
    private readonly nint _window;
    private readonly nint _icon;
    private bool _disposed;

    public TrayIcon(DispatcherQueue queue, string iconPath, string tip)
    {
        _queue = queue;
        _tip = tip;
        nint instance = GetModuleHandleW(null);
        if (!s_classRegistered)
        {
            fixed (char* name = ClassName)
            {
                WindowClass windowClass = new()
                {
                    Size = (uint)sizeof(WindowClass),
                    WindowProcedure = (nint)(delegate* unmanaged<nint, uint, nint, nint, nint>)&WindowProcedure,
                    Instance = instance,
                    ClassName = name,
                };
                if (RegisterClassExW(&windowClass) == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            s_classRegistered = true;
        }

        s_current = this;
        // A hidden top-level window, not a message-only one: only top-level windows hear Explorer's
        // TaskbarCreated broadcast.
        _window = CreateWindowExW(0x80 /* WS_EX_TOOLWINDOW */, ClassName, "Norn", 0x80000000 /* WS_POPUP */,
            0, 0, 0, 0, 0, 0, instance, 0);
        if (_window == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        _icon = LoadImageW(0, iconPath, 1 /* IMAGE_ICON */, GetSystemMetrics(49 /* SM_CXSMICON */),
            GetSystemMetrics(50 /* SM_CYSMICON */), 0x10 /* LR_LOADFROMFILE */);
        if (_icon == 0) AppLog.For("Norn").TrayIconFailed($"loaded from {iconPath}");
        Add();
    }

    /// <summary>Raised on the UI thread (queued, so never inside the menu's own message loop).</summary>
    public event EventHandler<TrayCommand>? Invoked;

    /// <summary>Windows is signing out or shutting down: raised on the UI thread, before the process ends.</summary>
    public event EventHandler? SessionEnding;

    /// <summary>A one-off message from the icon (shown by Windows as a notification).</summary>
    public void ShowTip(string title, string text)
    {
        if (_disposed) return;
        NotifyIconData data = Data(0x10 /* NIF_INFO */);
        Copy(title, data.InfoTitle, 64);
        Copy(text, data.Info, 256);
        data.InfoFlags = 0x80; // NIIF_NONE | NIIF_RESPECT_QUIET_TIME
        _ = ShellNotifyIconW(1 /* NIM_MODIFY */, &data);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        NotifyIconData data = Data(0);
        _ = ShellNotifyIconW(2 /* NIM_DELETE */, &data);
        _ = DestroyWindow(_window);
        if (_icon != 0) _ = DestroyIcon(_icon);
        if (s_current == this) s_current = null;
    }

    private void Add()
    {
        NotifyIconData data = Data(0x01 | 0x02 | 0x04 | 0x80); // NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP
        data.CallbackMessage = CallbackMessage;
        data.Icon = _icon;
        Copy(_tip, data.Tip, 128);
        // Fails when Explorer isn't running yet (an early sign-in); its TaskbarCreated adds it then.
        if (!ShellNotifyIconW(0 /* NIM_ADD */, &data)) AppLog.For("Norn").TrayIconFailed("added");
        // Version 4: NIN_SELECT for a click, WM_CONTEXTMENU (with where) for a right-click or menu key.
        data.Version = 4;
        _ = ShellNotifyIconW(4 /* NIM_SETVERSION */, &data);
    }

    private NotifyIconData Data(uint flags) => new()
    {
        Size = (uint)sizeof(NotifyIconData),
        Window = _window,
        Id = IconId,
        Flags = flags,
    };

    private static void Copy(string text, char* destination, int capacity)
    {
        int length = Math.Min(text.Length, capacity - 1);
        text.AsSpan(0, length).CopyTo(new Span<char>(destination, capacity));
        destination[length] = '\0';
    }

    /// <summary>
    /// Win32 menus are light unless told otherwise, and only undocumented uxtheme exports can:
    /// SetPreferredAppMode (ordinal 135) and FlushMenuThemes (136), as Notepad++ and Windows
    /// Terminal use. The menu follows the taskbar's theme ("Windows mode"), since it opens from
    /// there; read each time, so a theme change applies. If the exports are missing, it stays light.
    /// </summary>
    private static void MatchMenuToTaskbar()
    {
        if (s_uxTheme == 0)
        {
            s_uxTheme = LoadLibraryExW("uxtheme.dll", 0, 0x800 /* LOAD_LIBRARY_SEARCH_SYSTEM32 */);
            if (s_uxTheme == 0) return;
            s_setPreferredAppMode = GetProcAddress(s_uxTheme, 135);
            s_flushMenuThemes = GetProcAddress(s_uxTheme, 136);
        }
        if (s_setPreferredAppMode == 0 || s_flushMenuThemes == 0) return;
        bool light = Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 1) is 1;
        _ = ((delegate* unmanaged<int, int>)s_setPreferredAppMode)(light ? 3 /* ForceLight */ : 2 /* ForceDark */);
        ((delegate* unmanaged<void>)s_flushMenuThemes)();
    }

    private void ShowMenu(int x, int y)
    {
        MatchMenuToTaskbar();
        nint menu = CreatePopupMenu();
        try
        {
            _ = AppendMenuW(menu, 0 /* MF_STRING */, (nuint)TrayCommand.Open, "&Open Norn");
            _ = AppendMenuW(menu, 0, (nuint)TrayCommand.AddTask, "&Add a task…");
            _ = AppendMenuW(menu, 0, (nuint)TrayCommand.Sync, "&Sync now");
            _ = AppendMenuW(menu, 0x800 /* MF_SEPARATOR */, 0, null);
            _ = AppendMenuW(menu, 0, (nuint)TrayCommand.Quit, "&Quit Norn");
            _ = SetMenuDefaultItem(menu, (uint)TrayCommand.Open, 0);
            // The menu closes when clicked away from only if Norn is in the foreground.
            _ = SetForegroundWindow(_window);
            uint align = GetSystemMetrics(40 /* SM_MENUDROPALIGNMENT */) != 0 ? 0x8u /* TPM_RIGHTALIGN */ : 0u;
            int chosen = TrackPopupMenuEx(menu, align | 0x20 /* TPM_BOTTOMALIGN */ | 0x2 /* TPM_RIGHTBUTTON */ | 0x100 /* TPM_RETURNCMD */,
                x, y, _window, 0);
            _ = PostMessageW(_window, 0 /* WM_NULL */, 0, 0); // documented: lets the menu close properly
            if (chosen != 0) Raise((TrayCommand)chosen);
        }
        finally
        {
            _ = DestroyMenu(menu);
        }
    }

    private void Raise(TrayCommand command) => _queue.Run(() =>
    {
        if (!_disposed) Invoked?.Invoke(this, command);
    });

    [UnmanagedCallersOnly]
    private static nint WindowProcedure(nint window, uint message, nint wParam, nint lParam)
    {
        // An exception can't cross back into Windows (it would end the process unlogged).
        try
        {
            if (s_current is { _disposed: false } tray && tray._window == window)
            {
                if (message == CallbackMessage)
                {
                    switch ((uint)(lParam & 0xFFFF))
                    {
                        case 0x400: // NIN_SELECT: clicked
                        case 0x401: // NIN_KEYSELECT: Enter or Space on the focused icon
                            tray.Raise(TrayCommand.Open);
                            break;
                        case 0x7B: // WM_CONTEXTMENU: right-clicked, or the menu key
                            tray.ShowMenu((short)(wParam & 0xFFFF), (short)((wParam >> 16) & 0xFFFF));
                            break;
                    }
                    return 0;
                }
                if (message == s_taskbarCreated)
                {
                    tray.Add(); // Explorer restarted: the icon went with it
                    return 0;
                }
                if (message == 0x16 /* WM_ENDSESSION */ && wParam != 0)
                {
                    // Windows won't wait for queued work here: tidy up now.
                    tray.SessionEnding?.Invoke(tray, EventArgs.Empty);
                    return 0;
                }
            }
        }
        catch (Exception ex)
        {
            UiErrors.Report(ex);
        }
        return DefWindowProcW(window, message, wParam, lParam);
    }

    // ---- Win32 ----

    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIconData
    {
        public uint Size;
        public nint Window;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public nint Icon;
        public fixed char Tip[128];
        public uint State;
        public uint StateMask;
        public fixed char Info[256];
        public uint Version; // also uTimeout
        public fixed char InfoTitle[64];
        public uint InfoFlags;
        public Guid Item;
        public nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowClass
    {
        public uint Size;
        public uint Style;
        public nint WindowProcedure;
        public int ClassExtra;
        public int WindowExtra;
        public nint Instance;
        public nint Icon;
        public nint Cursor;
        public nint Background;
        public char* MenuName;
        public char* ClassName;
        public nint SmallIcon;
    }

    [LibraryImport("shell32.dll", EntryPoint = "Shell_NotifyIconW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShellNotifyIconW(uint message, NotifyIconData* data);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterWindowMessageW(string name);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial ushort RegisterClassExW(WindowClass* windowClass);

    [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowExW(uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint window);

    [LibraryImport("user32.dll")]
    private static partial nint DefWindowProcW(nint window, uint message, nint wParam, nint lParam);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandleW(string? name);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint LoadImageW(nint instance, string name, uint type, int width, int height, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(nint icon);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    [LibraryImport("user32.dll")]
    private static partial nint CreatePopupMenu();

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AppendMenuW(nint menu, uint flags, nuint id, string? text);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetMenuDefaultItem(nint menu, uint item, uint byPosition);

    [LibraryImport("user32.dll")]
    private static partial int TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint window, nint parameters);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyMenu(nint menu);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(nint window, uint message, nint wParam, nint lParam);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint LoadLibraryExW(string name, nint file, uint flags);

    /// <summary>By ordinal: <paramref name="ordinal"/> stands in for the name pointer, as Win32 allows.</summary>
    [LibraryImport("kernel32.dll")]
    private static partial nint GetProcAddress(nint module, nint ordinal);
}
