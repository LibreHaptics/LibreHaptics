// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using LibreHaptics.Player.Core.Abstractions;

namespace LibreHaptics.HAL.Windows;

/// <summary>
/// Registers the global Emergency Stop hotkey (<c>Ctrl+Alt+Shift+Escape</c>) on Windows
/// using a dedicated message-only Win32 window (<c>HWND_MESSAGE</c>) and <c>RegisterHotKey</c>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsGlobalHotkeyService : IGlobalHotkeyService
{
    private const int HotkeyId = 0x4C48; // 'LH'
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModNoRepeat = 0x4000;
    private const uint VkEscape = 0x1B;
    private const uint WmClose = 0x0010;
    private const uint WmDestroy = 0x0002;
    private const uint WmHotkey = 0x0312;

    private static readonly IntPtr HwndMessage = new(-3);

    private readonly object _lock = new();
    private Thread? _thread;
    private IntPtr _hwnd;
    private WndProcDelegate? _wndProcDelegate;
    private volatile bool _registered;
    private volatile string _statusText = "Pending registration";
    private bool _disposed;

    public bool IsRegistered => _registered;
    public string StatusText => _statusText;

    public event Action? EmergencyStopTriggered;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!OperatingSystem.IsWindows())
        {
            _statusText = "Windows hotkey unsupported on current OS";
            return;
        }

        lock (_lock)
        {
            if (_thread != null)
                return;

            _thread = new Thread(MessageLoopThread)
            {
                Name = "LibreHaptics.WinHotkey",
                IsBackground = true
            };
            _thread.Start();
        }
    }

    private void MessageLoopThread()
    {
        string className = $"LibreHapticsHotkeyWnd_{Environment.ProcessId}_{Guid.NewGuid():N}";
        IntPtr hInstance = GetModuleHandle(null);
        _wndProcDelegate = WindowProc;

        var wndClass = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
            hInstance = hInstance,
            lpszClassName = className
        };

        ushort atom = RegisterClassEx(ref wndClass);
        if (atom == 0)
        {
            int err = Marshal.GetLastWin32Error();
            _registered = false;
            _statusText = $"Hotkey unavailable (RegisterClassEx failed: {err})";
            return;
        }

        try
        {
            IntPtr hwnd = CreateWindowEx(
                0,
                className,
                "LibreHapticsHotkeySink",
                0,
                0, 0, 0, 0,
                HwndMessage,
                IntPtr.Zero,
                hInstance,
                IntPtr.Zero);

            if (hwnd == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                _registered = false;
                _statusText = $"Hotkey unavailable (CreateWindowEx failed: {err})";
                return;
            }

            _hwnd = hwnd;

            bool ok = RegisterHotKey(
                hwnd,
                HotkeyId,
                ModControl | ModAlt | ModShift | ModNoRepeat,
                VkEscape);

            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                _registered = false;
                _statusText = err == 1409
                    ? "Hotkey conflict (Ctrl+Alt+Shift+Escape already bound)"
                    : $"Hotkey unavailable (RegisterHotKey error {err}: {new Win32Exception(err).Message})";
            }
            else
            {
                _registered = true;
                _statusText = "Active: Ctrl+Alt+Shift+Escape";
            }

            while (GetMessage(out MSG msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }

            if (_registered)
            {
                UnregisterHotKey(hwnd, HotkeyId);
                _registered = false;
            }

            DestroyWindow(hwnd);
            _hwnd = IntPtr.Zero;
        }
        finally
        {
            UnregisterClass(className, hInstance);
            _wndProcDelegate = null;
        }
    }

    private IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            try
            {
                EmergencyStopTriggered?.Invoke();
            }
            catch
            {
                // Hotkey callback errors must not break the message loop
            }
            return IntPtr.Zero;
        }

        if (msg == WmClose)
        {
            PostQuitMessage(0);
            return IntPtr.Zero;
        }

        if (msg == WmDestroy)
        {
            PostQuitMessage(0);
            return IntPtr.Zero;
        }

        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        IntPtr hwnd = _hwnd;
        Thread? thread;
        lock (_lock)
        {
            thread = _thread;
            _thread = null;
        }

        if (hwnd != IntPtr.Zero && OperatingSystem.IsWindows())
        {
            try
            {
                PostMessage(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);
            }
            catch
            {
            }
        }

        if (thread != null)
        {
            try
            {
                thread.Join(400);
            }
            catch
            {
            }
        }
    }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterClass(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);
}
