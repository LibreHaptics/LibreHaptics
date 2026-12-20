// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using LibreHaptics.Player.Core;
using LibreHaptics.Player.Desktop.Services;
using LibreHaptics.Player.UI.ViewModels;

namespace LibreHaptics.Player.Desktop;

/// <summary>
/// Desktop Avalonia application hosting <see cref="MainWindow"/>, explicit tray lifecycle,
/// single-instance pipe activation, and safe shutdown cleanup.
/// </summary>
public sealed class DesktopApp : Application
{
    private static DesktopBootstrapContext? _bootstrap;

    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private DesktopAppPaths? _paths;
    private DesktopPlatformHost? _platformHost;
    private InProcessLoomController? _controller;
    private DesktopControlPipeServer? _pipeServer;
    private DesktopGamePlatformInstaller? _installer;
    private MainViewModel? _viewModel;
    private MainWindow? _mainWindow;
    private WindowIcon? _appIcon;
    private TrayIcon? _trayIcon;
    private bool _shuttingDown;

    internal static void ConfigureBootstrap(DesktopBootstrapContext context)
    {
        _bootstrap = context;
    }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _desktop = desktop;
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            desktop.ShutdownRequested += OnDesktopShutdownRequested;

            _paths = _bootstrap?.Paths ?? new DesktopAppPaths();
            _platformHost = new DesktopPlatformHost(_paths, () => _mainWindow);
            _controller = new InProcessLoomController(_paths, _platformHost.Capabilities);
            _controller.StatusUpdated += OnControllerStatusUpdated;
            _installer = new DesktopGamePlatformInstaller(() => _controller?.ProcessWatcher);

            _viewModel = new MainViewModel(_platformHost, _paths, _controller, _installer);
            _viewModel.LoadFromDisk();

            _appIcon = TryLoadAppIcon();

            var cfg = PlayerConfigStore.Load(_paths.ConfigDirectory, _platformHost.Capabilities, _paths.DefaultPacksDirectory);
            _mainWindow = new MainWindow(
                onHiddenToTray: () => _controller?.SendCommand(LoomIpcContract.ActionUiDetached),
                onExplicitQuitRequested: ShutdownApplication)
            {
                DataContext = _viewModel,
                Width = Math.Clamp(cfg.WindowWidth, 960, 3840),
                Height = Math.Clamp(cfg.WindowHeight, 620, 2160)
            };

            if (_appIcon != null)
            {
                _mainWindow.Icon = _appIcon;
            }

            _mainWindow.Activated += (_, _) => _viewModel?.OnHostActivated();

            InitializeTrayIcon();

            _pipeServer = new DesktopControlPipeServer();
            _pipeServer.ShowWindowRequested += () => Dispatcher.UIThread.Post(ShowAndFocusWindow);
            _pipeServer.EmergencyStopRequested += () => _controller?.SendCommand(LoomIpcContract.ActionKillSwitch);
            _pipeServer.QuitRequested += () => Dispatcher.UIThread.Post(ShutdownApplication);

            _controller.Start();
            _pipeServer.Start();

            bool startMinimized = (_bootstrap?.StartMinimized ?? false) || cfg.StartMinimized;
            if (!startMinimized)
            {
                desktop.MainWindow = _mainWindow;
                _controller.SendCommand(LoomIpcContract.ActionUiAttached);
            }
            else
            {
                _controller.SendCommand(LoomIpcContract.ActionUiDetached);
            }

            if (_controller.LastStatus != null)
            {
                _viewModel.ApplyServiceStatus(_controller.LastStatus);
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void OnControllerStatusUpdated(LoomServiceStatusDto dto)
    {
        var vm = _viewModel;
        if (vm == null || _shuttingDown)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!_shuttingDown)
                vm.ApplyServiceStatus(dto);
        });
    }

    private void InitializeTrayIcon()
    {
        try
        {
            var showHideItem = new NativeMenuItem("Show / Hide Window");
            showHideItem.Click += (_, _) => ToggleWindowVisibility();

            var estopItem = new NativeMenuItem("EMERGENCY STOP");
            estopItem.Click += (_, _) => _controller?.SendCommand(LoomIpcContract.ActionKillSwitch);

            var quitItem = new NativeMenuItem("Quit LibreHaptics");
            quitItem.Click += (_, _) => ShutdownApplication();

            var menu = new NativeMenu();
            menu.Items.Add(showHideItem);
            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(estopItem);
            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(quitItem);

            _trayIcon = new TrayIcon
            {
                ToolTipText = "LibreHaptics Player (PC)",
                Menu = menu,
                IsVisible = true
            };

            if (_appIcon != null)
            {
                _trayIcon.Icon = _appIcon;
            }

            _trayIcon.Clicked += (_, _) => ShowAndFocusWindow();

            var icons = new TrayIcons { _trayIcon };
            TrayIcon.SetIcons(this, icons);
        }
        catch
        {
            // Headless or minimal Linux compositors without StatusNotifierItem fall back gracefully
        }
    }

    private static WindowIcon? TryLoadAppIcon()
    {
        try
        {
            using Stream stream = AssetLoader.Open(new Uri("avares://LibreHaptics/Assets/librehaptics-icon.png"));
            return new WindowIcon(stream);
        }
        catch
        {
            return null;
        }
    }

    private void ToggleWindowVisibility()
    {
        if (_mainWindow == null)
            return;

        if (_mainWindow.IsVisible && _mainWindow.WindowState != WindowState.Minimized)
        {
            _mainWindow.Hide();
            _controller?.SendCommand(LoomIpcContract.ActionUiDetached);
        }
        else
        {
            ShowAndFocusWindow();
        }
    }

    private void ShowAndFocusWindow()
    {
        if (_mainWindow == null || _shuttingDown)
            return;

        if (_desktop != null && _desktop.MainWindow == null)
        {
            _desktop.MainWindow = _mainWindow;
        }

        if (!_mainWindow.IsVisible)
        {
            _mainWindow.Show();
        }

        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }

        _mainWindow.Activate();
        _controller?.SendCommand(LoomIpcContract.ActionUiAttached);
    }

    private void OnDesktopShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        PerformShutdownCleanup();
    }

    private void ShutdownApplication()
    {
        PerformShutdownCleanup();
        _desktop?.Shutdown(0);
    }

    private void PerformShutdownCleanup()
    {
        if (_shuttingDown)
            return;
        _shuttingDown = true;

        PersistWindowDimensions();

        try { _controller?.SendCommand(LoomIpcContract.ActionKillSwitch); } catch { }
        try { _pipeServer?.Dispose(); } catch { }
        try { _controller?.Dispose(); } catch { }
        try { _viewModel?.Dispose(); } catch { }

        if (_trayIcon != null)
        {
            try
            {
                _trayIcon.IsVisible = false;
                _trayIcon.Dispose();
            }
            catch
            {
            }
            _trayIcon = null;
        }

        try { _mainWindow?.PrepareExplicitClose(); _mainWindow?.Close(); } catch { }
        try { _bootstrap?.ReleaseLock(); } catch { }
    }

    private void PersistWindowDimensions()
    {
        if (_paths == null || _platformHost == null || _mainWindow == null)
            return;

        try
        {
            int width = (int)Math.Round(_mainWindow.Width);
            int height = (int)Math.Round(_mainWindow.Height);
            if (width < 960 || height < 620)
                return;

            var cfg = PlayerConfigStore.Load(_paths.ConfigDirectory, _platformHost.Capabilities, _paths.DefaultPacksDirectory);
            if (cfg.WindowWidth != width || cfg.WindowHeight != height)
            {
                cfg.WindowWidth = width;
                cfg.WindowHeight = height;
                PlayerConfigStore.Save(_paths.ConfigDirectory, cfg);
            }
        }
        catch
        {
        }
    }
}

internal sealed class DesktopBootstrapContext
{
    private FileStream? _lockStream;
    private readonly string? _lockFilePath;

    public DesktopAppPaths Paths { get; }
    public bool StartMinimized { get; }

    public DesktopBootstrapContext(DesktopAppPaths paths, bool startMinimized, FileStream? lockStream, string? lockFilePath)
    {
        Paths = paths;
        StartMinimized = startMinimized;
        _lockStream = lockStream;
        _lockFilePath = lockFilePath;
    }

    public void ReleaseLock()
    {
        var stream = Interlocked.Exchange(ref _lockStream, null);
        if (stream == null)
            return;

        try { stream.Dispose(); } catch { }

        if (!string.IsNullOrEmpty(_lockFilePath))
        {
            try
            {
                if (File.Exists(_lockFilePath))
                    File.Delete(_lockFilePath);
            }
            catch
            {
            }
        }
    }
}
