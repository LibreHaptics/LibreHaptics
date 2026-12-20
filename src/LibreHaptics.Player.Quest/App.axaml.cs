// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using LibreHaptics.Player.Quest.Services;
using LibreHaptics.Player.UI.ViewModels;
using LibreHaptics.Player.UI.Views;

namespace LibreHaptics.Player.Quest;

public sealed class App : Avalonia.Application
{
    internal static MainViewModel? SharedViewModel { get; private set; }
    internal static MainView? SharedMainView { get; private set; }
    internal static QuestAppPaths? SharedPaths { get; private set; }
    internal static QuestGamePlatformInstaller? SharedInstaller { get; private set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var activity = MainActivity.CurrentInstance;
        MainViewModel vm;

        if (SharedViewModel != null)
        {
            vm = SharedViewModel;
        }
        else if (activity != null)
        {
            var paths = new QuestAppPaths(activity);
            var installer = new QuestGamePlatformInstaller(activity);
            SharedPaths = paths;
            SharedInstaller = installer;
            vm = new MainViewModel(activity, paths, activity, installer);
            SharedViewModel = vm;
            activity.ViewModel = vm;
            activity.Installer = installer;
            vm.LoadFromDisk();
        }
        else
        {
            vm = new MainViewModel();
            SharedViewModel = vm;
        }

        if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
        {
            var mainView = new MainView { DataContext = vm };
            SharedMainView = mainView;
            singleView.MainView = mainView;
            if (activity != null)
            {
                activity.RootVisual = mainView;
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
