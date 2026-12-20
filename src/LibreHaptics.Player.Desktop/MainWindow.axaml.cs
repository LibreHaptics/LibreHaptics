// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using Avalonia.Controls;
using Avalonia.Input;
using LibreHaptics.Player.UI.ViewModels;

namespace LibreHaptics.Player.Desktop;

/// <summary>
/// Primary desktop shell window wrapping shared <see cref="LibreHaptics.Player.UI.Views.MainView"/>
/// with close-to-tray behavior and <c>Ctrl+Q</c> explicit shutdown shortcut.
/// </summary>
public partial class MainWindow : Window
{
    private readonly Action? _onHiddenToTray;
    private readonly Action? _onExplicitQuitRequested;
    private bool _allowExplicitClose;

    public MainWindow()
        : this(null, null)
    {
    }

    public MainWindow(Action? onHiddenToTray, Action? onExplicitQuitRequested)
    {
        _onHiddenToTray = onHiddenToTray;
        _onExplicitQuitRequested = onExplicitQuitRequested;
        InitializeComponent();
    }

    internal void PrepareExplicitClose()
    {
        _allowExplicitClose = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Q && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            e.Handled = true;
            _allowExplicitClose = true;
            _onExplicitQuitRequested?.Invoke();
            return;
        }

        base.OnKeyDown(e);
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (_allowExplicitClose || e.CloseReason == WindowCloseReason.ApplicationShutdown || e.CloseReason == WindowCloseReason.OSShutdown)
        {
            base.OnClosing(e);
            return;
        }

        if (DataContext is MainViewModel vm && vm.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            _onHiddenToTray?.Invoke();
            return;
        }

        e.Cancel = true;
        _allowExplicitClose = true;
        _onExplicitQuitRequested?.Invoke();
    }
}
