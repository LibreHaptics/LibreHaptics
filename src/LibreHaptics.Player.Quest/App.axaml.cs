using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using LibreHaptics.Player.Quest.ViewModels;
using LibreHaptics.Player.Quest.Views;

namespace LibreHaptics.Player.Quest;

public sealed class App : Avalonia.Application
{
    internal static MainViewModel? SharedViewModel { get; private set; }
    internal static MainView? SharedMainView { get; private set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var vm = SharedViewModel ?? new MainViewModel();
        SharedViewModel = vm;
        if (MainActivity.CurrentInstance != null)
        {
            MainActivity.CurrentInstance.ViewModel = vm;
            vm.LoadFromDisk();
        }

        if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
        {
            var mainView = new MainView { DataContext = vm };
            SharedMainView = mainView;
            singleView.MainView = mainView;
            if (MainActivity.CurrentInstance != null)
            {
                MainActivity.CurrentInstance.RootVisual = mainView;
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
