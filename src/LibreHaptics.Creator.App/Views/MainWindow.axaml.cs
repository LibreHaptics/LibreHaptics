// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.IO;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using LibreHaptics.Creator.App.Localization;

namespace LibreHaptics.Creator.App.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        // MenuItem.Click does not exist in Avalonia 12: attach handlers in code-behind.
        if (this.FindControl<MenuItem>("MenuOpenProject") is { } open)
            open.Click += OnFileOpenClicked;
        if (this.FindControl<MenuItem>("MenuSaveProject") is { } save)
            save.Click += OnFileSaveClicked;
        if (this.FindControl<MenuItem>("MenuSaveProjectAs") is { } saveAs)
            saveAs.Click += OnFileSaveAsClicked;
        if (this.FindControl<MenuItem>("MenuImportTact") is { } tact)
            tact.Click += OnImportTactClicked;
        if (this.FindControl<MenuItem>("MenuImportOwo") is { } owo)
            owo.Click += OnImportOwoClicked;
        if (this.FindControl<MenuItem>("MenuImportTrueGear") is { } tg)
            tg.Click += OnImportTrueGearClicked;
        if (this.FindControl<MenuItem>("MenuImportAudio") is { } audio)
            audio.Click += OnImportAudioClicked;
        if (this.FindControl<MenuItem>("MenuExportLhfx") is { } export)
            export.Click += OnExportLhfxClicked;
        if (this.FindControl<MenuItem>("MenuPackagePack") is { } pack)
            pack.Click += OnPackageClicked;
        if (this.FindControl<MenuItem>("MenuHelp") is { } help)
            help.Click += (s, e) => OpenHelpWindow();
        if (this.FindControl<MenuItem>("MenuCopyMcpConfig") is { } mcpCfg)
            mcpCfg.Click += OnCopyMcpConfigClicked;
        if (this.FindControl<MenuItem>("MenuModelCredits") is { } credits)
            credits.Click += (s, e) => OpenModelCreditsWindow();

        // Keyboard shortcuts (HotKeyGesture is unavailable on MenuItem in Avalonia 12)
        AddHandler(KeyDownEvent, OnGlobalKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Closed += (_, _) =>
        {
            if (DataContext is IDisposable disposable)
            {
                disposable.Dispose();
            }
        };
    }

    /// <summary>Opens the help window (F1), created lazily.</summary>
    private void OpenHelpWindow()
    {
        var help = new HelpWindow();
        help.ShowDialog(this);
    }

    /// <summary>Opens the 3D model license notice window (CC-BY-4.0, credit.txt).</summary>
    private void OpenModelCreditsWindow()
    {
        var credits = new ModelCreditsWindow();
        credits.ShowDialog(this);
    }

    private bool IsTextInputFocused(KeyEventArgs e)
    {
        static bool IsEditableInput(Visual? visual)
        {
            while (visual != null)
            {
                if (visual is TextBox or NumericUpDown or AutoCompleteBox)
                    return true;
                visual = visual.GetVisualParent();
            }
            return false;
        }

        if (IsEditableInput(e.Source as Visual)) return true;
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual;
        return IsEditableInput(focused);
    }

    private void OnGlobalKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not LibreHaptics.Creator.App.ViewModels.MainWindowViewModel vm) return;
        bool ctrl = (e.KeyModifiers & KeyModifiers.Control) != 0;
        bool shift = (e.KeyModifiers & KeyModifiers.Shift) != 0;

        // Global safety and file commands always work even when editing text inputs.
        if (e.Key == Key.Escape) { vm.EmergencyKillSwitchCommand.Execute(null); e.Handled = true; return; }
        if (e.Key == Key.F1) { OpenHelpWindow(); e.Handled = true; return; }
        if (ctrl && shift && e.Key == Key.S) { OnFileSaveAsClicked(sender, e); e.Handled = true; return; }
        if (ctrl && e.Key == Key.S) { OnFileSaveClicked(sender, e); e.Handled = true; return; }
        if (ctrl && e.Key == Key.O) { OnFileOpenClicked(sender, e); e.Handled = true; return; }
        if (ctrl && e.Key == Key.N) { vm.NewProjectCommand.Execute(null); e.Handled = true; return; }

        // Never hijack typing, spacebar, numpad digits, delete, or text undo/redo inside input controls.
        if (IsTextInputFocused(e)) return;

        if (ctrl && e.Key == Key.Z) vm.UndoCommand.Execute(null);
        else if (ctrl && e.Key == Key.Y) vm.RedoCommand.Execute(null);
        else if (e.Key == Key.Space) vm.TimelineVM.TogglePlayCommand.Execute(null);
        else if (e.Key == Key.Delete && vm.TimelineVM.SelectedLayer != null) vm.TimelineVM.DeleteLayerCommand.Execute(vm.TimelineVM.SelectedLayer);
        else if (ctrl && e.Key == Key.NumPad1) vm.ViewportVM.CameraBackCommand.Execute(null);
        else if (e.Key == Key.NumPad1) vm.ViewportVM.CameraFrontCommand.Execute(null);
        else if (e.Key == Key.NumPad3) vm.ViewportVM.CameraRightCommand.Execute(null);
        else if (e.Key == Key.NumPad7) vm.ViewportVM.CameraTopCommand.Execute(null);
        else if (e.Key == Key.NumPad5) vm.ViewportVM.ToggleProjectionCommand.Execute(null);
        else return;
        e.Handled = true;
    }

    private void OnFileSaveClicked(object? sender, System.EventArgs e)
    {
        if (DataContext is not LibreHaptics.Creator.App.ViewModels.MainWindowViewModel vm) return;
        if (vm.HasSavedProjectPath)
        {
            vm.SaveProjectCommand.Execute(null);
        }
        else
        {
            OnFileSaveAsClicked(sender, e);
        }
    }

    private async void OnFileSaveAsClicked(object? sender, System.EventArgs e)
    {
        if (DataContext is not LibreHaptics.Creator.App.ViewModels.MainWindowViewModel vm) return;

        var path = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = LocalizationService.Instance.Get("menu.file_save_as"),
            SuggestedFileName = "HapticProject.lhfxproj",
            DefaultExtension = "lhfxproj",
            FileTypeChoices = new[]
            {
                new FilePickerFileType(LocalizationService.Instance.Get("dialog.filetype_lhfxproj"))
                {
                    Patterns = new[] { "*.lhfxproj" },
                    MimeTypes = new[] { "application/json" }
                }
            }
        });

        if (path != null)
        {
            vm.SaveProject(path.Path.LocalPath);
        }
    }

    private async void OnCopyMcpConfigClicked(object? sender, System.EventArgs e)
    {
        if (DataContext is not LibreHaptics.Creator.App.ViewModels.MainWindowViewModel vm) return;
        try
        {
            string? appImagePath = Environment.GetEnvironmentVariable("APPIMAGE");
            string command;
            string[] args;
            if (!string.IsNullOrWhiteSpace(appImagePath) && File.Exists(appImagePath))
            {
                command = appImagePath;
                args = new[] { "--lh-mcp" };
            }
            else
            {
                string adjacent = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "lh-mcp.exe" : "lh-mcp");
                command = File.Exists(adjacent) ? adjacent : "dotnet";
                args = File.Exists(adjacent)
                    ? Array.Empty<string>()
                    : new[] { "run", "--project", "src/LibreHaptics.Creator.Mcp/LibreHaptics.Creator.Mcp.csproj", "-c", "Release" };
            }

            var snippet = new
            {
                mcpServers = new
                {
                    librehaptics_creator = new
                    {
                        command,
                        args
                    }
                }
            };
            string json = JsonSerializer.Serialize(snippet, new JsonSerializerOptions { WriteIndented = true })
                .Replace("\"librehaptics_creator\"", "\"librehaptics-creator\"");

            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard != null)
            {
                await clipboard.SetTextAsync(json);
                vm.StatusMessage = string.Format(LocalizationService.Instance.Get("msg.mcp_config_copied"), command);
            }
            else
            {
                vm.StatusMessage = string.Format(LocalizationService.Instance.Get("msg.mcp_config_copy_error"), "Clipboard unavailable");
            }
        }
        catch (Exception ex)
        {
            vm.StatusMessage = string.Format(LocalizationService.Instance.Get("msg.mcp_config_copy_error"), ex.Message);
        }
    }

    private async void OnFileOpenClicked(object? sender, System.EventArgs e)
    {
        if (DataContext is not LibreHaptics.Creator.App.ViewModels.MainWindowViewModel vm) return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = LocalizationService.Instance.Get("dialog.open_project_title"),
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType(LocalizationService.Instance.Get("dialog.filetype_all_lh"))
                {
                    Patterns = new[] { "*.lhfxproj", "*.lhfx" },
                    MimeTypes = new[] { "application/json" }
                },
                new FilePickerFileType(LocalizationService.Instance.Get("dialog.filetype_lhfxproj"))
                {
                    Patterns = new[] { "*.lhfxproj" },
                    MimeTypes = new[] { "application/json" }
                },
                new FilePickerFileType(LocalizationService.Instance.Get("dialog.filetype_lhfx"))
                {
                    Patterns = new[] { "*.lhfx" },
                    MimeTypes = new[] { "application/json" }
                }
            }
        });

        if (files != null && files.Count > 0)
        {
            string localPath = files[0].Path.LocalPath;
            if (localPath.EndsWith(".lhfx", System.StringComparison.OrdinalIgnoreCase))
            {
                vm.OpenLhfx(localPath);
            }
            else
            {
                vm.OpenProject(localPath);
            }
        }
    }

    private async void OnImportTactClicked(object? sender, System.EventArgs e)
    {
        if (DataContext is not LibreHaptics.Creator.App.ViewModels.MainWindowViewModel vm) return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = LocalizationService.Instance.Get("dialog.import_tact_title"),
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType(LocalizationService.Instance.Get("dialog.filetype_tact"))
                {
                    Patterns = new[] { "*.tact" },
                    MimeTypes = new[] { "application/json" }
                }
            }
        });

        if (files != null && files.Count > 0)
        {
            vm.ImportTact(files[0].Path.LocalPath);
        }
    }

    private async void OnImportOwoClicked(object? sender, System.EventArgs e)
    {
        if (DataContext is not LibreHaptics.Creator.App.ViewModels.MainWindowViewModel vm) return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = LocalizationService.Instance.Get("dialog.import_owo_title"),
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType(LocalizationService.Instance.Get("dialog.filetype_owo"))
                {
                    Patterns = new[] { "*.owo" },
                    MimeTypes = new[] { "text/plain" }
                }
            }
        });

        if (files != null && files.Count > 0)
        {
            vm.ImportOwo(files[0].Path.LocalPath);
        }
    }

    private async void OnImportTrueGearClicked(object? sender, System.EventArgs e)
    {
        if (DataContext is not LibreHaptics.Creator.App.ViewModels.MainWindowViewModel vm) return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = LocalizationService.Instance.Get("dialog.import_truegear_title"),
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType(LocalizationService.Instance.Get("dialog.filetype_truegear"))
                {
                    Patterns = new[] { "*.eff_asset", "*.json" },
                    MimeTypes = new[] { "application/json" }
                }
            }
        });

        if (files != null && files.Count > 0)
        {
            vm.ImportTrueGear(files[0].Path.LocalPath);
        }
    }

    private async void OnExportLhfxClicked(object? sender, System.EventArgs e)
    {
        if (DataContext is not LibreHaptics.Creator.App.ViewModels.MainWindowViewModel vm) return;

        var path = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = LocalizationService.Instance.Get("dialog.export_lhfx_title"),
            FileTypeChoices = new[]
            {
                new FilePickerFileType(LocalizationService.Instance.Get("dialog.filetype_lhfx"))
                {
                    Patterns = new[] { "*.lhfx" },
                    MimeTypes = new[] { "application/json" }
                }
            }
        });

        if (path != null)
        {
            vm.ExportLhfx(path.Path.LocalPath);
        }
    }

    private async void OnPackageClicked(object? sender, System.EventArgs e)
    {
        if (DataContext is not LibreHaptics.Creator.App.ViewModels.MainWindowViewModel vm) return;

        var path = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = LocalizationService.Instance.Get("dialog.pack_title"),
            FileTypeChoices = new[]
            {
                new FilePickerFileType(LocalizationService.Instance.Get("dialog.filetype_pack"))
                {
                    Patterns = new[] { "*.lhfxpack" },
                    MimeTypes = new[] { "application/zip" }
                }
            }
        });

        if (path != null)
        {
            vm.PackageLhfxPack(path.Path.LocalPath);
        }
    }

    private async void OnImportAudioClicked(object? sender, System.EventArgs e)
    {
        if (DataContext is not LibreHaptics.Creator.App.ViewModels.MainWindowViewModel vm) return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = LocalizationService.Instance.Get("dialog.import_audio_title"),
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType(LocalizationService.Instance.Get("dialog.filetype_wav"))
                {
                    Patterns = new[] { "*.wav" },
                    MimeTypes = new[] { "audio/wav", "audio/x-wav" }
                }
            }
        });

        if (files != null && files.Count > 0)
        {
            vm.ImportAudioFile(files[0].Path.LocalPath);
        }
    }
}
