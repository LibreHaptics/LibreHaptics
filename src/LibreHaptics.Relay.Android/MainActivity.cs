// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Provider;
using Android.Views;
using Android.Widget;
using LibreHaptics.HAL;
using LibreHaptics.Ingress.Lite;
using LibreHaptics.Player.Core;

namespace LibreHaptics.Relay.Android;

/// <summary>
/// Lightweight portrait-first native Android UI binding to <see cref="RelayForegroundService"/>
/// for pairing PIN, LAN endpoint display, BLE device management, intensity sliders, and E-STOP control.
/// </summary>
[Activity(
    Name = "org.librehaptics.relay.android.MainActivity",
    Label = "LibreHaptics Relay",
    MainLauncher = true,
    LaunchMode = LaunchMode.SingleTop,
    WindowSoftInputMode = SoftInput.StateHidden | SoftInput.AdjustResize,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density | ConfigChanges.KeyboardHidden,
    Exported = true)]
public sealed class MainActivity : Activity
{
    private const int PermissionRequestCode = 3001;
    private const int UiRefreshIntervalMs = 350;

    private readonly Handler _uiHandler = new(Looper.MainLooper!);
    private Java.Lang.Runnable? _refreshRunnable;
    private ServiceConnection? _connection;
    private RelayForegroundService? _service;
    private bool _isBound;
    private bool _isUpdatingUi;
    private bool _hasHydratedConfigFields;
    private bool _exitRequested;
    private bool _isDraggingSlider;
    private Action? _bannerAction;
    private string _lastDiscoveredSignature = string.Empty;

    // Header & hero controls
    private TextView _txtVersion = null!;
    private TextView _pillRelayState = null!;
    private Button _btnEstop = null!;
    private LinearLayout _bannerAlert = null!;
    private TextView _txtBannerMessage = null!;
    private Button _btnBannerAction = null!;

    // Relay card
    private Switch _switchRelayEnabled = null!;
    private TextView _txtLocalEndpoint = null!;
    private Button _btnRefreshIp = null!;
    private EditText _editPin = null!;
    private Button _btnRegenPin = null!;
    private EditText _editPort = null!;
    private Button _btnApplyRelay = null!;
    private TextView _txtRelayStatus = null!;
    private TextView _txtRelayStats = null!;
    private Button _btnTestPulse = null!;

    // TrueGear card
    private Switch _switchTrueGearEnabled = null!;
    private TextView _txtTrueGearStatus = null!;
    private Button _btnTgScan = null!;
    private Button _btnTgTestVibro = null!;
    private Button _btnTgTestEms = null!;
    private SeekBar _seekTgVest = null!;
    private TextView _txtTgVestPct = null!;
    private SeekBar _seekTgEms = null!;
    private TextView _txtTgEmsPct = null!;
    private SeekBar _seekEmsMaxMa = null!;
    private TextView _txtEmsMaxMa = null!;

    // bHaptics card
    private Switch _switchBhapticsVest = null!;
    private Switch _switchBhapticsTactosy = null!;
    private Spinner _spinnerBhapticsModel = null!;
    private TextView _txtBhapticsVestStatus = null!;
    private TextView _txtBhapticsArmsStatus = null!;
    private Button _btnBhapticsScan = null!;
    private Button _btnBhapticsTestVest = null!;
    private Button _btnBhapticsTestArms = null!;
    private LinearLayout _containerDiscoveredBle = null!;
    private SeekBar _seekBhapticsVest = null!;
    private TextView _txtBhapticsVestPct = null!;
    private SeekBar _seekBhapticsTactosy = null!;
    private TextView _txtBhapticsTactosyPct = null!;

    // Background service card
    private Button _btnBatteryOpt = null!;
    private Button _btnStopService = null!;

    private sealed class ServiceConnection(MainActivity activity) : Java.Lang.Object, IServiceConnection
    {
        public void OnServiceConnected(ComponentName? name, IBinder? service)
        {
            if (service is RelayForegroundService.RelayServiceBinder binder)
            {
                activity.AttachService(binder.Service);
            }
        }

        public void OnServiceDisconnected(ComponentName? name)
        {
            activity.DetachService();
        }
    }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        SetContentView(Resource.Layout.activity_main);

        BindViews();
        WireEvents();

        _txtVersion.Text = $"Android BLE Bridge · {ResolveAppVersion()}";
        _refreshRunnable = new Java.Lang.Runnable(() =>
        {
            RefreshUi();
            if (!_exitRequested && !IsFinishing && !IsDestroyed)
            {
                _uiHandler.PostDelayed(_refreshRunnable!, UiRefreshIntervalMs);
            }
        });

        RequestRuntimePermissionsIfNeeded();
        StartRelayServiceSafe();
    }

    protected override void OnStart()
    {
        base.OnStart();
        if (_exitRequested) return;

        _connection ??= new ServiceConnection(this);
        var intent = new Intent(this, typeof(RelayForegroundService));
        BindService(intent, _connection, Bind.AutoCreate);
    }

    protected override void OnResume()
    {
        base.OnResume();
        if (_refreshRunnable != null)
        {
            _uiHandler.RemoveCallbacks(_refreshRunnable);
            _uiHandler.Post(_refreshRunnable);
        }
        UpdateBatteryOptimizationButton();
    }

    protected override void OnPause()
    {
        if (_refreshRunnable != null)
        {
            _uiHandler.RemoveCallbacks(_refreshRunnable);
        }
        base.OnPause();
    }

    protected override void OnStop()
    {
        DetachService();
        if (_isBound && _connection != null)
        {
            try { UnbindService(_connection); } catch { }
            _isBound = false;
        }
        base.OnStop();
    }

    protected override void OnDestroy()
    {
        _uiHandler.RemoveCallbacksAndMessages(null);
        DetachService();
        _connection?.Dispose();
        _connection = null;
        base.OnDestroy();
    }

    private void BindViews()
    {
        _txtVersion = FindViewById<TextView>(Resource.Id.txt_version)!;
        _pillRelayState = FindViewById<TextView>(Resource.Id.pill_relay_state)!;
        _btnEstop = FindViewById<Button>(Resource.Id.btn_estop)!;
        _bannerAlert = FindViewById<LinearLayout>(Resource.Id.banner_alert)!;
        _txtBannerMessage = FindViewById<TextView>(Resource.Id.txt_banner_message)!;
        _btnBannerAction = FindViewById<Button>(Resource.Id.btn_banner_action)!;

        _switchRelayEnabled = FindViewById<Switch>(Resource.Id.switch_relay_enabled)!;
        _txtLocalEndpoint = FindViewById<TextView>(Resource.Id.txt_local_endpoint)!;
        _btnRefreshIp = FindViewById<Button>(Resource.Id.btn_refresh_ip)!;
        _editPin = FindViewById<EditText>(Resource.Id.edit_pin)!;
        _btnRegenPin = FindViewById<Button>(Resource.Id.btn_regen_pin)!;
        _editPort = FindViewById<EditText>(Resource.Id.edit_port)!;
        _btnApplyRelay = FindViewById<Button>(Resource.Id.btn_apply_relay)!;
        _txtRelayStatus = FindViewById<TextView>(Resource.Id.txt_relay_status)!;
        _txtRelayStats = FindViewById<TextView>(Resource.Id.txt_relay_stats)!;
        _btnTestPulse = FindViewById<Button>(Resource.Id.btn_test_pulse)!;

        _switchTrueGearEnabled = FindViewById<Switch>(Resource.Id.switch_truegear_enabled)!;
        _txtTrueGearStatus = FindViewById<TextView>(Resource.Id.txt_truegear_status)!;
        _btnTgScan = FindViewById<Button>(Resource.Id.btn_tg_scan)!;
        _btnTgTestVibro = FindViewById<Button>(Resource.Id.btn_tg_test_vibro)!;
        _btnTgTestEms = FindViewById<Button>(Resource.Id.btn_tg_test_ems)!;
        _seekTgVest = FindViewById<SeekBar>(Resource.Id.seek_tg_vest)!;
        _txtTgVestPct = FindViewById<TextView>(Resource.Id.txt_tg_vest_pct)!;
        _seekTgEms = FindViewById<SeekBar>(Resource.Id.seek_tg_ems)!;
        _txtTgEmsPct = FindViewById<TextView>(Resource.Id.txt_tg_ems_pct)!;
        _seekEmsMaxMa = FindViewById<SeekBar>(Resource.Id.seek_ems_max_ma)!;
        _txtEmsMaxMa = FindViewById<TextView>(Resource.Id.txt_ems_max_ma)!;

        _switchBhapticsVest = FindViewById<Switch>(Resource.Id.switch_bhaptics_vest)!;
        _switchBhapticsTactosy = FindViewById<Switch>(Resource.Id.switch_bhaptics_tactosy)!;
        _spinnerBhapticsModel = FindViewById<Spinner>(Resource.Id.spinner_bhaptics_model)!;
        _txtBhapticsVestStatus = FindViewById<TextView>(Resource.Id.txt_bhaptics_vest_status)!;
        _txtBhapticsArmsStatus = FindViewById<TextView>(Resource.Id.txt_bhaptics_arms_status)!;
        _btnBhapticsScan = FindViewById<Button>(Resource.Id.btn_bhaptics_scan)!;
        _btnBhapticsTestVest = FindViewById<Button>(Resource.Id.btn_bhaptics_test_vest)!;
        _btnBhapticsTestArms = FindViewById<Button>(Resource.Id.btn_bhaptics_test_arms)!;
        _containerDiscoveredBle = FindViewById<LinearLayout>(Resource.Id.container_discovered_ble)!;
        _seekBhapticsVest = FindViewById<SeekBar>(Resource.Id.seek_bhaptics_vest)!;
        _txtBhapticsVestPct = FindViewById<TextView>(Resource.Id.txt_bhaptics_vest_pct)!;
        _seekBhapticsTactosy = FindViewById<SeekBar>(Resource.Id.seek_bhaptics_tactosy)!;
        _txtBhapticsTactosyPct = FindViewById<TextView>(Resource.Id.txt_bhaptics_tactosy_pct)!;

        _btnBatteryOpt = FindViewById<Button>(Resource.Id.btn_battery_opt)!;
        _btnStopService = FindViewById<Button>(Resource.Id.btn_stop_service)!;

        var adapter = new ArrayAdapter<string>(
            this,
            global::Android.Resource.Layout.SimpleSpinnerItem,
            ["TactSuit X40", "TactSuit X16"]);
        adapter.SetDropDownViewResource(global::Android.Resource.Layout.SimpleSpinnerDropDownItem);
        _spinnerBhapticsModel.Adapter = adapter;
    }

    private void WireEvents()
    {
        _btnEstop.Click += (_, _) =>
        {
            if (_service == null) return;
            var snap = _service.GetSnapshot();
            _service.SetKillSwitch(!snap.KillSwitchActive);
        };

        _btnBannerAction.Click += (_, _) => _bannerAction?.Invoke();

        _switchRelayEnabled.CheckedChange += (_, e) =>
        {
            if (_isUpdatingUi || _service == null) return;
            ApplyRelayInputs(e.IsChecked);
        };

        _btnRefreshIp.Click += (_, _) => _service?.RefreshNetworkInfo();

        _btnRegenPin.Click += (_, _) =>
        {
            string newPin = LanNetworkHelper.GenerateRandomPin();
            _isUpdatingUi = true;
            _editPin.Text = newPin;
            _isUpdatingUi = false;
            ApplyRelayInputs(_switchRelayEnabled.Checked, overridePin: newPin);
        };

        _btnApplyRelay.Click += (_, _) => ApplyRelayInputs(_switchRelayEnabled.Checked);
        _btnTestPulse.Click += (_, _) => _service?.TriggerTestPulse();

        _switchTrueGearEnabled.CheckedChange += (_, e) =>
        {
            if (_isUpdatingUi) return;
            _service?.SetTrueGearEnabled(e.IsChecked);
        };
        _btnTgScan.Click += (_, _) =>
        {
            if (!EnsureBluetoothPermissionsForScan()) return;
            _service?.ScanTrueGear();
        };
        _btnTgTestVibro.Click += (_, _) => _service?.TriggerTestTrueGearVibro();
        _btnTgTestEms.Click += (_, _) => _service?.TriggerTestTrueGearEms();

        _seekTgVest.StartTrackingTouch += (_, _) => _isDraggingSlider = true;
        _seekTgVest.ProgressChanged += (_, e) =>
        {
            _txtTgVestPct.Text = $"{e.Progress}%";
            if (_isUpdatingUi || !e.FromUser) return;
            _service?.UpdateTrueGearIntensities((byte)_seekTgVest.Progress, (byte)_seekTgEms.Progress, _seekEmsMaxMa.Progress + 5, persist: false);
        };
        _seekTgVest.StopTrackingTouch += (_, _) =>
        {
            _isDraggingSlider = false;
            _service?.UpdateTrueGearIntensities((byte)_seekTgVest.Progress, (byte)_seekTgEms.Progress, _seekEmsMaxMa.Progress + 5, persist: true);
        };

        _seekTgEms.StartTrackingTouch += (_, _) => _isDraggingSlider = true;
        _seekTgEms.ProgressChanged += (_, e) =>
        {
            _txtTgEmsPct.Text = $"{e.Progress}%";
            if (_isUpdatingUi || !e.FromUser) return;
            _service?.UpdateTrueGearIntensities((byte)_seekTgVest.Progress, (byte)_seekTgEms.Progress, _seekEmsMaxMa.Progress + 5, persist: false);
        };
        _seekTgEms.StopTrackingTouch += (_, _) =>
        {
            _isDraggingSlider = false;
            _service?.UpdateTrueGearIntensities((byte)_seekTgVest.Progress, (byte)_seekTgEms.Progress, _seekEmsMaxMa.Progress + 5, persist: true);
        };

        _seekEmsMaxMa.StartTrackingTouch += (_, _) => _isDraggingSlider = true;
        _seekEmsMaxMa.ProgressChanged += (_, e) =>
        {
            int ma = e.Progress + 5;
            _txtEmsMaxMa.Text = $"{ma} mA";
            if (_isUpdatingUi || !e.FromUser) return;
            _service?.UpdateTrueGearIntensities((byte)_seekTgVest.Progress, (byte)_seekTgEms.Progress, ma, persist: false);
        };
        _seekEmsMaxMa.StopTrackingTouch += (_, _) =>
        {
            _isDraggingSlider = false;
            _service?.UpdateTrueGearIntensities((byte)_seekTgVest.Progress, (byte)_seekTgEms.Progress, _seekEmsMaxMa.Progress + 5, persist: true);
        };

        _switchBhapticsVest.CheckedChange += (_, e) =>
        {
            if (_isUpdatingUi) return;
            _service?.SetBhapticsVestEnabled(e.IsChecked);
        };
        _switchBhapticsTactosy.CheckedChange += (_, e) =>
        {
            if (_isUpdatingUi) return;
            _service?.SetBhapticsTactosyEnabled(e.IsChecked);
        };
        _spinnerBhapticsModel.ItemSelected += (_, e) =>
        {
            if (_isUpdatingUi || _service == null) return;
            var model = e.Position == 1 ? BhapticsDeviceModel.TactSuitX16 : BhapticsDeviceModel.TactSuitX40;
            _service.SetBhapticsModel(model);
        };
        _btnBhapticsScan.Click += (_, _) =>
        {
            if (!EnsureBluetoothPermissionsForScan()) return;
            _service?.ScanBhaptics();
        };
        _btnBhapticsTestVest.Click += (_, _) => _service?.TriggerTestPulse();
        _btnBhapticsTestArms.Click += (_, _) => _service?.TriggerTestTactosyArms();

        _seekBhapticsVest.StartTrackingTouch += (_, _) => _isDraggingSlider = true;
        _seekBhapticsVest.ProgressChanged += (_, e) =>
        {
            _txtBhapticsVestPct.Text = $"{e.Progress}%";
            if (_isUpdatingUi || !e.FromUser) return;
            _service?.UpdateBhapticsIntensities((byte)_seekBhapticsVest.Progress, (byte)_seekBhapticsTactosy.Progress, persist: false);
        };
        _seekBhapticsVest.StopTrackingTouch += (_, _) =>
        {
            _isDraggingSlider = false;
            _service?.UpdateBhapticsIntensities((byte)_seekBhapticsVest.Progress, (byte)_seekBhapticsTactosy.Progress, persist: true);
        };

        _seekBhapticsTactosy.StartTrackingTouch += (_, _) => _isDraggingSlider = true;
        _seekBhapticsTactosy.ProgressChanged += (_, e) =>
        {
            _txtBhapticsTactosyPct.Text = $"{e.Progress}%";
            if (_isUpdatingUi || !e.FromUser) return;
            _service?.UpdateBhapticsIntensities((byte)_seekBhapticsVest.Progress, (byte)_seekBhapticsTactosy.Progress, persist: false);
        };
        _seekBhapticsTactosy.StopTrackingTouch += (_, _) =>
        {
            _isDraggingSlider = false;
            _service?.UpdateBhapticsIntensities((byte)_seekBhapticsVest.Progress, (byte)_seekBhapticsTactosy.Progress, persist: true);
        };

        _btnBatteryOpt.Click += (_, _) => RequestIgnoreBatteryOptimization();
        _btnStopService.Click += (_, _) =>
        {
            _exitRequested = true;
            _service?.ShutdownAndStop();
            Finish();
        };
    }

    private void AttachService(RelayForegroundService service)
    {
        if (ReferenceEquals(_service, service)) return;
        DetachService();

        _service = service;
        _isBound = true;
        _service.StateChanged += OnServiceStateChanged;
        _service.ServiceStopping += OnServiceStopping;
        RunOnUiThread(RefreshUi);
    }

    private void DetachService()
    {
        if (_service != null)
        {
            _service.StateChanged -= OnServiceStateChanged;
            _service.ServiceStopping -= OnServiceStopping;
            _service = null;
        }
    }

    private void OnServiceStateChanged()
    {
        RunOnUiThread(RefreshUi);
    }

    private void OnServiceStopping()
    {
        _exitRequested = true;
        RunOnUiThread(() =>
        {
            if (!IsFinishing && !IsDestroyed)
            {
                Finish();
            }
        });
    }

    private void ApplyRelayInputs(bool enabled, string? overridePin = null)
    {
        if (_service == null) return;
        string pin = overridePin ?? _editPin.Text ?? string.Empty;
        if (!int.TryParse(_editPort.Text?.Trim(), out int port) || port is < 1 or > 65535)
        {
            port = LanRelayProtocol.DefaultRelayPort;
        }

        _service.UpdateRelaySettings(enabled, pin, port);
        _hasHydratedConfigFields = false;
        RefreshUi();
    }

    private void RefreshUi()
    {
        if (_service == null || IsFinishing || IsDestroyed) return;

        var snap = _service.GetSnapshot();
        _isUpdatingUi = true;
        try
        {
            // Status pill & hero E-STOP
            if (snap.KillSwitchActive)
            {
                SetPill("STOPPED", GetColor(Resource.Color.status_danger));
                _btnEstop.Text = "RESUME HAPTICS";
                _btnEstop.SetBackgroundResource(Resource.Drawable.bg_btn_success);
            }
            else if (!snap.RelayEnabled)
            {
                SetPill("OFF", GetColor(Resource.Color.status_muted));
                _btnEstop.Text = "EMERGENCY STOP";
                _btnEstop.SetBackgroundResource(Resource.Drawable.bg_btn_danger);
            }
            else if (snap.Relay.IsPeerConnected)
            {
                SetPill("CONNECTED", GetColor(Resource.Color.status_ok));
                _btnEstop.Text = "EMERGENCY STOP";
                _btnEstop.SetBackgroundResource(Resource.Drawable.bg_btn_danger);
            }
            else if (snap.Relay.IsRunning)
            {
                SetPill("WAITING", GetColor(Resource.Color.status_warn));
                _btnEstop.Text = "EMERGENCY STOP";
                _btnEstop.SetBackgroundResource(Resource.Drawable.bg_btn_danger);
            }
            else
            {
                SetPill("ERROR", GetColor(Resource.Color.status_danger));
                _btnEstop.Text = "EMERGENCY STOP";
                _btnEstop.SetBackgroundResource(Resource.Drawable.bg_btn_danger);
            }

            // Relay card
            _switchRelayEnabled.Checked = snap.RelayEnabled;
            string endpoint = !string.IsNullOrWhiteSpace(snap.Relay.LocalAddressDisplay) && snap.Relay.LocalAddressDisplay.Contains(':')
                ? snap.Relay.LocalAddressDisplay
                : $"{LanNetworkHelper.GetPrimaryLocalLanIpv4()}:{snap.RelayListenPort}";
            _txtLocalEndpoint.Text = endpoint;

            if (!_hasHydratedConfigFields || !_editPin.HasFocus)
            {
                if (!string.Equals(_editPin.Text, snap.RelayPin, StringComparison.Ordinal))
                    _editPin.Text = snap.RelayPin;
            }
            if (!_hasHydratedConfigFields || !_editPort.HasFocus)
            {
                string portText = snap.RelayListenPort.ToString();
                if (!string.Equals(_editPort.Text, portText, StringComparison.Ordinal))
                    _editPort.Text = portText;
            }
            _hasHydratedConfigFields = true;

            _txtRelayStatus.Text = snap.Relay.StatusText;
            _txtRelayStats.Text = $"RX: {snap.Relay.ReceivedPackets} · Voices: {snap.ActiveVoices} · Game: {snap.ActiveGameId} · Bad PIN: {snap.Relay.AuthRejectedCount}";

            // TrueGear card
            _switchTrueGearEnabled.Checked = snap.TrueGearEnabled;
            _btnTgScan.Text = snap.TrueGearScanning ? "Scanning..." : "Scan & Connect";
            _txtTrueGearStatus.Text = FormatTrueGearStatus(snap);
            if (!_isDraggingSlider)
            {
                if (_seekTgVest.Progress != snap.TrueGearVestIntensityPct)
                    _seekTgVest.Progress = snap.TrueGearVestIntensityPct;
                _txtTgVestPct.Text = $"{snap.TrueGearVestIntensityPct}%";
                if (_seekTgEms.Progress != snap.TrueGearEmsIntensityPct)
                    _seekTgEms.Progress = snap.TrueGearEmsIntensityPct;
                _txtTgEmsPct.Text = $"{snap.TrueGearEmsIntensityPct}%";
                int maProgress = Math.Clamp((int)MathF.Round(snap.EmsMaxCurrentMa) - 5, 0, 95);
                if (_seekEmsMaxMa.Progress != maProgress)
                    _seekEmsMaxMa.Progress = maProgress;
                _txtEmsMaxMa.Text = $"{MathF.Round(snap.EmsMaxCurrentMa):F0} mA";
            }

            // bHaptics card
            _switchBhapticsVest.Checked = snap.BhapticsVestEnabled;
            _switchBhapticsTactosy.Checked = snap.BhapticsTactosyEnabled;
            int targetModelPos = snap.BhapticsModel == BhapticsDeviceModel.TactSuitX16 ? 1 : 0;
            if (_spinnerBhapticsModel.SelectedItemPosition != targetModelPos)
                _spinnerBhapticsModel.SetSelection(targetModelPos);
            _btnBhapticsScan.Text = snap.BhapticsScanning ? "Scanning..." : "Scan BLE";
            _txtBhapticsVestStatus.Text = FormatBhapticsVestStatus(snap);
            _txtBhapticsArmsStatus.Text = FormatBhapticsArmsStatus(snap);
            if (!_isDraggingSlider)
            {
                if (_seekBhapticsVest.Progress != snap.BhapticsVestIntensityPct)
                    _seekBhapticsVest.Progress = snap.BhapticsVestIntensityPct;
                _txtBhapticsVestPct.Text = $"{snap.BhapticsVestIntensityPct}%";
                if (_seekBhapticsTactosy.Progress != snap.BhapticsTactosyIntensityPct)
                    _seekBhapticsTactosy.Progress = snap.BhapticsTactosyIntensityPct;
                _txtBhapticsTactosyPct.Text = $"{snap.BhapticsTactosyIntensityPct}%";
            }

            RenderDiscoveredBleDevices(snap.DiscoveredDevices);
            UpdateAlertBanner(snap);
            UpdateBatteryOptimizationButton();
        }
        finally
        {
            _isUpdatingUi = false;
        }
    }

    private void SetPill(string label, int color)
    {
        _pillRelayState.Text = label;
        if (_pillRelayState.Background is GradientDrawable drawable)
        {
            drawable.Mutate();
            drawable.SetColor(color);
        }
    }

    private static string FormatTrueGearStatus(RelayBridgeSnapshot snap)
    {
        if (!snap.TrueGearEnabled) return "Disabled";
        if (snap.TrueGearConnected)
        {
            string batt = snap.TrueGearBatteryPct > 0 ? $"{snap.TrueGearBatteryPct}%" : "--";
            string left = snap.TrueGearLeftArmConnected
                ? $"L Arm: {(snap.TrueGearLeftArmBatteryPct > 0 ? $"{snap.TrueGearLeftArmBatteryPct}%" : "OK")}"
                : "L Arm: off";
            string right = snap.TrueGearRightArmConnected
                ? $"R Arm: {(snap.TrueGearRightArmBatteryPct > 0 ? $"{snap.TrueGearRightArmBatteryPct}%" : "OK")}"
                : "R Arm: off";
            return $"Connected · Vest {batt} · {left} · {right}";
        }
        return snap.TrueGearScanning ? "Scanning for TrueGear vest..." : "Disconnected";
    }

    private static string FormatBhapticsVestStatus(RelayBridgeSnapshot snap)
    {
        string modelLabel = snap.BhapticsModel == BhapticsDeviceModel.TactSuitX16 ? "X16" : "X40";
        if (!snap.BhapticsVestEnabled) return $"Vest ({modelLabel}): Disabled";
        if (snap.BhapticsVestConnected)
        {
            string batt = snap.BhapticsVestHasBattery ? $" · {snap.BhapticsVestBatteryPct}%" : string.Empty;
            return $"Vest ({modelLabel}): Connected{batt}";
        }
        return string.IsNullOrWhiteSpace(snap.BhapticsVestAddress)
            ? $"Vest ({modelLabel}): Not paired (tap Scan BLE)"
            : $"Vest ({modelLabel}): Connecting to {snap.BhapticsVestAddress}...";
    }

    private static string FormatBhapticsArmsStatus(RelayBridgeSnapshot snap)
    {
        if (!snap.BhapticsTactosyEnabled) return "Arms: Disabled";
        string left = snap.BhapticsLeftConnected
            ? $"L: Connected{(snap.BhapticsLeftHasBattery ? $" ({snap.BhapticsLeftBatteryPct}%)" : string.Empty)}"
            : (string.IsNullOrWhiteSpace(snap.BhapticsTactosyLeftAddress) ? "L: not set" : $"L: {snap.BhapticsTactosyLeftAddress}");
        string right = snap.BhapticsRightConnected
            ? $"R: Connected{(snap.BhapticsRightHasBattery ? $" ({snap.BhapticsRightBatteryPct}%)" : string.Empty)}"
            : (string.IsNullOrWhiteSpace(snap.BhapticsTactosyRightAddress) ? "R: not set" : $"R: {snap.BhapticsTactosyRightAddress}");
        return $"Arms · {left} · {right}";
    }

    private void RenderDiscoveredBleDevices(IReadOnlyList<DiscoveredBleDevice> devices)
    {
        string sig = string.Join("|", devices.Select(d => $"{d.Address}:{d.Name}:{d.Rssi}"));
        if (string.Equals(_lastDiscoveredSignature, sig, StringComparison.Ordinal))
            return;

        _lastDiscoveredSignature = sig;
        _containerDiscoveredBle.RemoveAllViews();

        foreach (var dev in devices)
        {
            var row = new LinearLayout(this)
            {
                Orientation = Orientation.Vertical
            };
            row.SetBackgroundResource(Resource.Drawable.bg_input);
            int pad = Dp(10);
            row.SetPadding(pad, pad, pad, pad);
            var rowParams = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.WrapContent);
            rowParams.BottomMargin = Dp(6);
            row.LayoutParameters = rowParams;

            var title = new TextView(this)
            {
                Text = dev.ToString(),
                TextSize = 12f
            };
            title.SetTextColor(new global::Android.Graphics.Color(GetColor(Resource.Color.text_primary)));
            row.AddView(title);

            var btnRow = new LinearLayout(this)
            {
                Orientation = Orientation.Horizontal
            };
            var btnRowParams = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.WrapContent);
            btnRowParams.TopMargin = Dp(6);
            btnRow.LayoutParameters = btnRowParams;

            if (dev.IsTactosy)
            {
                var btnLeft = CreateSmallActionButton("Set Left", () => _service?.ConnectTactosyLeft(dev.Address));
                var lp = new LinearLayout.LayoutParams(0, Dp(34), 1f) { RightMargin = Dp(6) };
                btnLeft.LayoutParameters = lp;
                btnRow.AddView(btnLeft);

                var btnRight = CreateSmallActionButton("Set Right", () => _service?.ConnectTactosyRight(dev.Address));
                var rp = new LinearLayout.LayoutParams(0, Dp(34), 1f);
                btnRight.LayoutParameters = rp;
                btnRow.AddView(btnRight);
            }
            else
            {
                var btnConnect = CreateSmallActionButton("Connect Vest", () => _service?.ConnectBhapticsVest(dev.Address));
                var cp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(34));
                btnConnect.LayoutParameters = cp;
                btnRow.AddView(btnConnect);
            }

            row.AddView(btnRow);
            _containerDiscoveredBle.AddView(row);
        }
    }

    private Button CreateSmallActionButton(string text, Action onClick)
    {
        var btn = new Button(this)
        {
            Text = text,
            TextSize = 12f
        };
        btn.SetAllCaps(false);
        btn.SetBackgroundResource(Resource.Drawable.bg_btn_primary);
        btn.SetTextColor(new global::Android.Graphics.Color(GetColor(Resource.Color.text_primary)));
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void UpdateAlertBanner(RelayBridgeSnapshot snap)
    {
        if (!HasRequiredBluetoothPermissions())
        {
            _bannerAlert.Visibility = ViewStates.Visible;
            _txtBannerMessage.Text = "Bluetooth permission is required to scan and connect haptic hardware.";
            _btnBannerAction.Visibility = ViewStates.Visible;
            _btnBannerAction.Text = "Grant";
            _bannerAction = RequestRuntimePermissionsIfNeeded;
            return;
        }

        if (!string.IsNullOrWhiteSpace(snap.LastError))
        {
            _bannerAlert.Visibility = ViewStates.Visible;
            _txtBannerMessage.Text = snap.LastError;
            _btnBannerAction.Visibility = ViewStates.Gone;
            _bannerAction = null;
            return;
        }

        if (!IsIgnoringBatteryOptimizations())
        {
            _bannerAlert.Visibility = ViewStates.Visible;
            _txtBannerMessage.Text = "Battery optimization is active. Disable it to prevent dropped packets when the screen turns off.";
            _btnBannerAction.Visibility = ViewStates.Visible;
            _btnBannerAction.Text = "Fix";
            _bannerAction = RequestIgnoreBatteryOptimization;
            return;
        }

        _bannerAction = null;
        _bannerAlert.Visibility = ViewStates.Gone;
    }

    private void UpdateBatteryOptimizationButton()
    {
        bool exempt = IsIgnoringBatteryOptimizations();
        _btnBatteryOpt.Text = exempt
            ? "Battery Optimization Disabled"
            : "Disable Battery Optimization";
        _btnBatteryOpt.Enabled = !exempt;
        _btnBatteryOpt.Alpha = exempt ? 0.6f : 1.0f;
    }

    private bool IsIgnoringBatteryOptimizations()
    {
        try
        {
            var pm = GetSystemService(PowerService) as PowerManager;
            return pm?.IsIgnoringBatteryOptimizations(PackageName) ?? true;
        }
        catch
        {
            return true;
        }
    }

    private void RequestIgnoreBatteryOptimization()
    {
        try
        {
            var intent = new Intent(Settings.ActionRequestIgnoreBatteryOptimizations);
            intent.SetData(global::Android.Net.Uri.Parse($"package:{PackageName}"));
            StartActivity(intent);
        }
        catch
        {
            try
            {
                StartActivity(new Intent(Settings.ActionIgnoreBatteryOptimizationSettings));
            }
            catch
            {
            }
        }
    }

    private bool HasRequiredBluetoothPermissions()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            return CheckSelfPermission(Manifest.Permission.BluetoothScan) == Permission.Granted
                && CheckSelfPermission(Manifest.Permission.BluetoothConnect) == Permission.Granted;
        }

        return CheckSelfPermission(Manifest.Permission.AccessFineLocation) == Permission.Granted;
    }

    private bool EnsureBluetoothPermissionsForScan()
    {
        if (HasRequiredBluetoothPermissions()) return true;
        RequestRuntimePermissionsIfNeeded();
        return false;
    }

    private void RequestRuntimePermissionsIfNeeded()
    {
        var missing = new List<string>();
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            if (CheckSelfPermission(Manifest.Permission.BluetoothScan) != Permission.Granted)
                missing.Add(Manifest.Permission.BluetoothScan);
            if (CheckSelfPermission(Manifest.Permission.BluetoothConnect) != Permission.Granted)
                missing.Add(Manifest.Permission.BluetoothConnect);
        }
        else if (CheckSelfPermission(Manifest.Permission.AccessFineLocation) != Permission.Granted)
        {
            missing.Add(Manifest.Permission.AccessFineLocation);
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            if (CheckSelfPermission(Manifest.Permission.PostNotifications) != Permission.Granted)
                missing.Add(Manifest.Permission.PostNotifications);
        }

        if (missing.Count > 0)
        {
            RequestPermissions(missing.ToArray(), PermissionRequestCode);
        }
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == PermissionRequestCode)
        {
            _service?.OnPermissionsUpdated();
            RefreshUi();
        }
    }

    private void StartRelayServiceSafe()
    {
        var intent = new Intent(this, typeof(RelayForegroundService));
        intent.SetAction(RelayForegroundService.ActionStart);
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(26))
                StartForegroundService(intent);
            else
                StartService(intent);
        }
        catch
        {
        }
    }

    private string ResolveAppVersion()
    {
        try
        {
            PackageInfo? pkg;
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
            {
                pkg = PackageManager?.GetPackageInfo(PackageName!, PackageManager.PackageInfoFlags.Of(0L));
            }
            else
            {
#pragma warning disable CA1422
                pkg = PackageManager?.GetPackageInfo(PackageName!, 0);
#pragma warning restore CA1422
            }

            if (!string.IsNullOrWhiteSpace(pkg?.VersionName))
                return $"v{pkg.VersionName}";
        }
        catch
        {
        }
        return "v0.6.0-rc.1";
    }

    private int Dp(int value)
    {
        float density = Resources?.DisplayMetrics?.Density ?? 1f;
        return (int)MathF.Round(value * density);
    }
}
