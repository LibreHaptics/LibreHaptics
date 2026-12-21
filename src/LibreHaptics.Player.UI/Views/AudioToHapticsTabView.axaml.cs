// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using Avalonia;
using Avalonia.Controls;

namespace LibreHaptics.Player.UI.Views;

public partial class AudioToHapticsTabView : UserControl
{
    private const double StackBreakpointWidth = 700.0;
    private bool? _isDynamicsEqStacked;

    public AudioToHapticsTabView()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateResponsiveLayout(Bounds.Width);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateResponsiveLayout(e.NewSize.Width);
    }

    private void UpdateResponsiveLayout(double availableWidth)
    {
        if (availableWidth <= 1.0)
            return;

        bool shouldStack = availableWidth < StackBreakpointWidth;
        if (_isDynamicsEqStacked == shouldStack)
            return;

        var grid = this.FindControl<Grid>("DynamicsEqGrid");
        var dynamicsCard = this.FindControl<Border>("DynamicsCard");
        var eqCard = this.FindControl<Border>("EqCard");
        if (grid == null || dynamicsCard == null || eqCard == null)
            return;

        if (shouldStack)
        {
            grid.ColumnDefinitions = ColumnDefinitions.Parse("*");
            grid.RowDefinitions = RowDefinitions.Parse("Auto,Auto");
            grid.ColumnSpacing = 0;
            grid.RowSpacing = 12;
            Grid.SetRow(dynamicsCard, 0);
            Grid.SetColumn(dynamicsCard, 0);
            Grid.SetRow(eqCard, 1);
            Grid.SetColumn(eqCard, 0);
        }
        else
        {
            grid.ColumnDefinitions = ColumnDefinitions.Parse("*,*");
            grid.RowDefinitions = RowDefinitions.Parse("Auto");
            grid.ColumnSpacing = 12;
            grid.RowSpacing = 0;
            Grid.SetRow(dynamicsCard, 0);
            Grid.SetColumn(dynamicsCard, 0);
            Grid.SetRow(eqCard, 0);
            Grid.SetColumn(eqCard, 1);
        }

        _isDynamicsEqStacked = shouldStack;
    }
}
