// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using Avalonia.Controls;
using Avalonia.Interactivity;
using LibreHaptics.Creator.App.ViewModels;

namespace LibreHaptics.Creator.App.Views;

public partial class ModelCreditsWindow : Window
{
    public ModelCreditsWindow()
    {
        InitializeComponent();
        var vm = new ModelCreditsViewModel();
        vm.Refresh();
        DataContext = vm;
    }

    private void OnCloseClicked(object? sender, RoutedEventArgs e) => Close();
}
