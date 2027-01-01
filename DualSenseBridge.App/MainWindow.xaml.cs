using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using DualSenseBridge.Core;
using Microsoft.Win32;
using SDL3;

namespace DualSenseBridge.App;

public partial class MainWindow : Window
{
    private const uint RumbleLeaseDurationMs = 60_000;
    private const double RadiansToDegrees = 180.0 / Math.PI;
    private static readonly TimeSpan RumbleRefreshInterval = TimeSpan.FromSeconds(30);

    private static readonly string ControllerAssignmentsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DualSenseBridge",
        "controller-assignments.json");

    private readonly DispatcherTimer _pollTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly DispatcherTimer _detectTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _flashResetTimer = new() { Interval = TimeSpan.FromMilliseconds(140) };
    private readonly ObservableCollection<ConnectedControllerSession> _controllers = [];
    private readonly ObservableCollection<DashControllerPill> _dashControllerPills = [];
    private readonly ObservableCollection<ActionRule> _displayedActions = [];
    private readonly List<AudioOutputDeviceInfo> _audioDevices = [];
    private readonly List<string> _eventLog = [];
    private Dictionary<string, string> _controllerProfileAssignments = [];

    private sealed record DashControllerPill(int SlotNumber, string Label, bool IsSelected);

    private readonly AxisAngleRotation3D _pitchRotation = new(new Vector3D(1, 0, 0), 0);
    private readonly AxisAngleRotation3D _yawRotation = new(new Vector3D(0, 1, 0), 0);
    private readonly AxisAngleRotation3D _rollRotation = new(new Vector3D(0, 0, 1), 0);
    private readonly Transform3DGroup _controllerRotation = new();
    private readonly Dictionary<int, Point> _controllerTouchPoints = [];

    private ConnectedControllerSession? _activeController;
    private GameProfile _fallbackProfile = new();
    private bool _syncingControllerCombos;

    // Forwarding properties targeting the currently selected controller in the UI.
    private IntPtr _gamepad => _activeController?.Handle ?? IntPtr.Zero;
    private string _controllerName => _activeController?.Name ?? "DualSense Wireless Controller";
    private string _transportLabel => _activeController?.TransportLabel ?? "Disconnected";
    private bool _isUsbConnected => _activeController?.IsUsbConnected ?? false;
    private int _lastSpeakerRouteVolume
    {
        get => _activeController?.LastSpeakerRouteVolume ?? -1;
        set { if (_activeController is not null) _activeController.LastSpeakerRouteVolume = value; }
    }
    private bool _gyroEnabled => _activeController?.GyroEnabled ?? false;
    private bool _accelerometerEnabled => _activeController?.AccelerometerEnabled ?? false;
    private bool _rumbleActive
    {
        get => _activeController?.RumbleActive ?? false;
        set { if (_activeController is not null) _activeController.RumbleActive = value; }
    }
    private DateTime _nextRumbleRefresh
    {
        get => _activeController?.NextRumbleRefresh ?? DateTime.MinValue;
        set { if (_activeController is not null) _activeController.NextRumbleRefresh = value; }
    }
    private bool _lowBatteryWarned
    {
        get => _activeController?.LowBatteryWarned ?? false;
        set { if (_activeController is not null) _activeController.LowBatteryWarned = value; }
    }
    private string? _activeDynamicLightHex
    {
        get => _activeController?.ActiveDynamicLightHex;
        set { if (_activeController is not null) _activeController.ActiveDynamicLightHex = value; }
    }
    private bool _flashActive
    {
        get => _activeController?.FlashActive ?? false;
        set { if (_activeController is not null) _activeController.FlashActive = value; }
    }
    private double _rainbowHue
    {
        get => _activeController?.RainbowHue ?? 0;
        set { if (_activeController is not null) _activeController.RainbowHue = value; }
    }
    private DateTime _lastRainbowTick
    {
        get => _activeController?.LastRainbowTick ?? DateTime.UtcNow;
        set { if (_activeController is not null) _activeController.LastRainbowTick = value; }
    }
    private DateTime _lastLiveLightSent
    {
        get => _activeController?.LastLiveLightSent ?? DateTime.MinValue;
        set { if (_activeController is not null) _activeController.LastLiveLightSent = value; }
    }
    private GameProfile _activeProfile
    {
        get => _activeController?.ActiveProfile ?? _fallbackProfile;
        set
        {
            if (_activeController is not null)
            {
                _activeController.ActiveProfile = value;
            }
            else
            {
                _fallbackProfile = value;
            }
        }
    }

    // UI-view backing fields for the currently selected controller's gyro/touchpad visuals.
    private readonly float[] _gyroData = new float[3];
    private readonly float[] _accelerationData = new float[3];
    private readonly float[] _filteredAcceleration = new float[3];
    private readonly Queue<Point> _touchTrail = new();
    private bool _touchpadWasDown;
    private bool _accelerationFilterInitialized;
    private bool _gravityReferenceSet;
    private bool _twoFingerOrbitActive;
    private bool _freeOrbitEnabled = true;
    private bool _mouseOrbitDragging;
    private double _gravityReferencePitch;
    private double _gravityReferenceRoll;
    private double _pitchAngle;
    private double _yawAngle;
    private double _rollAngle;
    private double _orbitPitchOffset;
    private double _orbitYawOffset;
    private Point _lastOrbitCenter;
    private Point _lastMouseOrbitPoint;
    private DateTime _lastMotionSample = DateTime.MinValue;
    private double _touchStartX;
    private double _touchStartY;
    private double _lastTouchX;
    private double _lastTouchY;
    private DateTime _touchEndedAt = DateTime.MinValue;
    private DateTime _nextDiscovery = DateTime.MinValue;

    private ControllerModel3D? _controllerModel;
    private List<GameProfile> _profiles = [];
    private GameProfile? _selectedProfile;
    private bool _sdlReady;
    private bool _isLightMode;
    private bool _draggingLightbar;
    private bool _draggingDynamicColor;
    private string _studioLightbarHex = "#3B82F6";
    private string _selectedDynamicHex = "#3B82F6";
    private bool _syncingStudioProfileCombo;
    private readonly ObservableCollection<DynamicColorBadge> _dynamicColorBadges = [];

    private sealed record DynamicColorBadge(string Label, Brush Brush);

    public ObservableCollection<ControllerButtonState> ButtonStates { get; } =
    [
        new("△  Triangle", SDL.GamepadButton.North),
        new("○  Circle", SDL.GamepadButton.East),
        new("×  Cross", SDL.GamepadButton.South),
        new("□  Square", SDL.GamepadButton.West),
        new("L1", SDL.GamepadButton.LeftShoulder),
        new("R1", SDL.GamepadButton.RightShoulder),
        new("L3", SDL.GamepadButton.LeftStick),
        new("R3", SDL.GamepadButton.RightStick),
        new("Create", SDL.GamepadButton.Back),
        new("Options", SDL.GamepadButton.Start),
        new("PS", SDL.GamepadButton.Guide),
        new("Touchpad", SDL.GamepadButton.Touchpad),
        new("Mic", SDL.GamepadButton.Misc1),
        new("↑", SDL.GamepadButton.DPadUp),
        new("↓", SDL.GamepadButton.DPadDown),
        new("←", SDL.GamepadButton.DPadLeft),
        new("→", SDL.GamepadButton.DPadRight)
    ];

    public MainWindow()
    {
        InitializeComponent();
        ActionsItemsControl.ItemsSource = _displayedActions;
        DynamicColorsListControl.ItemsSource = _dynamicColorBadges;
        DashControllersListControl.ItemsSource = _dashControllerPills;
        LoadControllerAssignments();

        try
        {
            _controllerModel = ControllerModel3D.Create();
            ControllerModelVisual.Content = _controllerModel.Model;
            _controllerRotation.Children.Add(new RotateTransform3D(_yawRotation));
            _controllerRotation.Children.Add(new RotateTransform3D(_pitchRotation));
            _controllerRotation.Children.Add(new RotateTransform3D(_rollRotation));
            ControllerModelVisual.Transform = _controllerRotation;
        }
        catch (Exception ex)
        {
            LogEvent($"3D DualSense model failed to load: {ex.Message}");
        }

        DataContext = this;
        try { Icon = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/Assets/app.ico")); }
        catch { Icon = CreateDualSenseWindowIcon(); }
        TitleBarIcon.Source = Icon;
        ApplyTheme(isLightMode: false);
        SetNavHighlight(NavDashboardBtn, true);

        _profiles = ProfileStore.LoadOrCreateDefaults();
        _activeProfile = _profiles[0];
        RefreshProfilesList(_activeProfile);
        LoadStudioFromProfile(_activeProfile);
        RefreshAudioDevices();
        UpdateActiveProfileLabels();

        _pollTimer.Tick += PollTimer_Tick;
        _detectTimer.Tick += DetectTimer_Tick;
        _flashResetTimer.Tick += (_, _) =>
        {
            _flashResetTimer.Stop();
            _flashActive = false;
            RestoreBaseOrRainbowLight();
        };

        Loaded += MainWindow_Loaded;
        Closed += MainWindow_Closed;
        LogEvent("DualSense Bridge started. Ready for USB-C or Bluetooth DualSense.");
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            SDL.SetHint(SDL.Hints.JoystickAllowBackgroundEvents, "1");
            SDL.SetHint(SDL.Hints.JoystickHIDAPI, "1");
            SDL.SetHint(SDL.Hints.JoystickHIDAPIPS5, "1");
            SDL.SetHint(SDL.Hints.JoystickEnhancedReports, "1");
            if (!SDL.InitSubSystem(SDL.InitFlags.Gamepad))
            {
                DashControllerTitle.Text = "SDL3 Gamepad Init Failed";
                DashControllerDetail.Text = SDL.GetError();
                SetTesterInputUnavailable($"SDL could not start: {SDL.GetError()}");
                return;
            }

            _sdlReady = true;
            ControllerStatus.Text = "Searching for DualSense";
            ControllerDetail.Text = "Connect a DualSense via USB-C or Bluetooth. Hot-plug detection is active.";
            _pollTimer.Start();
            _detectTimer.Start();
            SyncConnectedControllers();
        }
        catch (Exception ex)
        {
            DashControllerTitle.Text = "Input service error";
            DashControllerDetail.Text = ex.Message;
            SetTesterInputUnavailable($"Input service could not start: {ex.Message}");
        }
    }

    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        _pollTimer.Stop();
        _detectTimer.Stop();
        _flashResetTimer.Stop();
        DisconnectAllGamepads(resetEffects: true);
        if (_sdlReady)
        {
            SDL.QuitSubSystem(SDL.InitFlags.Gamepad);
            _sdlReady = false;
        }
    }

    private void PollTimer_Tick(object? sender, EventArgs e)
    {
        if (!_sdlReady)
        {
            return;
        }

        SDL.PumpEvents();
        while (SDL.PollEvent(out _))
        {
            // WPF owns the UI; SDL supplies live controller state and sensor updates.
        }

        // Remove any unplugged controllers without affecting the others.
        var removedAny = false;
        for (var i = _controllers.Count - 1; i >= 0; i--)
        {
            var ctrl = _controllers[i];
            if (!SDL.GamepadConnected(ctrl.Handle))
            {
                DisconnectSingleController(ctrl, resetEffects: false);
                removedAny = true;
            }
        }

        if (DateTime.UtcNow >= _nextDiscovery)
        {
            SyncConnectedControllers();
            _nextDiscovery = DateTime.UtcNow.AddMilliseconds(500);
        }

        if (removedAny && _controllers.Count == 0)
        {
            UpdateAllControllerUiForSelection();
            return;
        }

        var now = DateTime.UtcNow;
        var globalOn = GlobalEngineToggle.IsChecked == true;

        // Drive ALL connected controllers simultaneously so each keeps its own profile active!
        foreach (var ctrl in _controllers)
        {
            if (ctrl.FlashActive && now >= ctrl.FlashExpiresAt)
            {
                ctrl.FlashActive = false;
                RestoreBaseOrRainbowLightForController(ctrl);
            }

            var l2Pct = AxisToPercent(SDL.GetGamepadAxis(ctrl.Handle, SDL.GamepadAxis.LeftTrigger));
            var r2Pct = AxisToPercent(SDL.GetGamepadAxis(ctrl.Handle, SDL.GamepadAxis.RightTrigger));

            RefreshContinuousRumbleForController(ctrl);

            if (globalOn)
            {
                EvaluateActionRulesForController(ctrl, l2Pct, r2Pct);
            }

            UpdateRainbowWaveForController(ctrl);

            if (ReferenceEquals(ctrl, _activeController))
            {
                DashL2Bar.Value = l2Pct;
                DashR2Bar.Value = r2Pct;
                DashL2Text.Text = $"{l2Pct:0}%";
                DashR2Text.Text = $"{r2Pct:0}%";
                UpdateControllerTesterDisplay(l2Pct, r2Pct);
            }
        }
    }

    private void DetectTimer_Tick(object? sender, EventArgs e)
    {
        if (_activeController is not null)
        {
            UpdateBatteryDisplay();
        }

        if (AutoDetectToggle.IsChecked != true)
        {
            return;
        }

        var matched = RunningGameDetector.DetectMatchingProfile(_profiles, out var procName);
        if (matched is not null)
        {
            DashGameDetectText.Text = $"Detected: {procName}";
            // Auto-switch only controllers currently on Global Default so custom per-controller assignments stay intact.
            foreach (var ctrl in _controllers)
            {
                if (ctrl.ActiveProfile.Id == "global-default" && matched.Id != ctrl.ActiveProfile.Id)
                {
                    AssignProfileToController(ctrl, matched, $"Auto-switched P{ctrl.SlotNumber} to '{matched.Name}' ({procName})");
                }
            }
        }
        else
        {
            DashGameDetectText.Text = "No matching game process running";
        }
    }

    private void SyncConnectedControllers()
    {
        var ids = SDL.GetGamepads(out var count) ?? [];
        count = Math.Min(count, ids.Length);
        var otherControllerCount = 0;
        var usbSpeakers = ControllerSpeakerEngine.GetOutputDevices().Where(d => d.IsDualSenseSpeaker).ToList();
        var addedAny = false;

        for (var i = 0; i < count; i++)
        {
            var id = ids[i];
            if (_controllers.Any(c => c.InstanceId == id))
            {
                continue;
            }

            var name = SDL.GetGamepadNameForID(id) ?? "Game controller";
            var type = SDL.GetGamepadTypeForID(id);
            var vendor = SDL.GetGamepadVendorForID(id);
            var product = SDL.GetGamepadProductForID(id);
            var isDualSense = type == SDL.GamepadType.PS5
                || name.Contains("DualSense", StringComparison.OrdinalIgnoreCase)
                || (vendor == 0x054C && product is 0x0CE6 or 0x0DF2);

            if (!isDualSense)
            {
                otherControllerCount++;
                continue;
            }

            var handle = SDL.OpenGamepad(id);
            if (handle == IntPtr.Zero)
            {
                if (_controllers.Count == 0)
                {
                    SetTesterInputUnavailable($"SDL found {name} but could not open it: {SDL.GetError()}");
                }
                continue;
            }

            var slot = FindNextFreeSlot();
            var serial = SDL.GetGamepadSerial(handle);
            var fullName = SDL.GetGamepadName(handle) ?? "PS5 DualSense";

            // Match Bluetooth HID path first (by serial when available) for wireless 0x36 Opus speaker audio.
            var claimedBtPaths = _controllers
                .Where(c => !string.IsNullOrWhiteSpace(c.BluetoothHidPath))
                .Select(c => c.BluetoothHidPath!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var btEndpoint = DualSenseBluetoothAudio.FindMatchingEndpoint(serial, claimedBtPaths);
            var matchedExactBtSerial = btEndpoint is not null
                && !string.IsNullOrWhiteSpace(serial)
                && !string.IsNullOrWhiteSpace(btEndpoint.Serial)
                && string.Equals(btEndpoint.Serial.Replace(":", ""), serial.Replace(":", ""), StringComparison.OrdinalIgnoreCase);

            // Match unclaimed USB DualSense speaker endpoints to USB-connected controllers.
            var claimedEndpointIds = _controllers
                .Where(c => c.SpeakerDevice?.EndpointId is not null)
                .Select(c => c.SpeakerDevice!.EndpointId!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var availableSpeaker = usbSpeakers.FirstOrDefault(d => d.EndpointId is null || !claimedEndpointIds.Contains(d.EndpointId));

            var isUsb = !matchedExactBtSerial && availableSpeaker is not null;
            var transport = isUsb ? "USB-C" : "Bluetooth";

            var assignedProfile = ResolveSavedProfileForController(serial, slot);
            var ctrl = new ConnectedControllerSession
            {
                InstanceId = id,
                Handle = handle,
                SlotNumber = slot,
                Name = fullName,
                Serial = serial,
                IsUsbConnected = isUsb,
                TransportLabel = transport,
                SpeakerDevice = isUsb ? availableSpeaker : null,
                BluetoothHidPath = !isUsb ? btEndpoint?.Path : null,
                ActiveProfile = assignedProfile,
                RainbowHue = (slot - 1) * 90.0 % 360.0 // slight offset so multiple rainbow controllers look awesome!
            };

            if (!isUsb && ctrl.BluetoothHidPath is not null)
            {
                DualSenseBluetoothAudio.SendSpeakerEnableReport(ctrl.BluetoothHidPath, assignedProfile.SpeakerVolumePercent);
            }

            ctrl.GyroEnabled = SDL.GamepadHasSensor(handle, SDL.SensorType.Gyro)
                && SDL.SetGamepadSensorEnabled(handle, SDL.SensorType.Gyro, true);
            ctrl.AccelerometerEnabled = SDL.GamepadHasSensor(handle, SDL.SensorType.Accel)
                && SDL.SetGamepadSensorEnabled(handle, SDL.SensorType.Accel, true);

            _controllers.Add(ctrl);
            ApplyProfileToControllerInstance(ctrl, assignedProfile);
            LogEvent($"Connected P{ctrl.SlotNumber} · {ctrl.Name} ({ctrl.TransportLabel}) → profile '{assignedProfile.Name}'.");
            addedAny = true;

            if (_activeController is null)
            {
                _activeController = ctrl;
            }
        }

        if (addedAny)
        {
            RefreshAudioDevices();
            RefreshControllerSwitcherUi();
            UpdateAllControllerUiForSelection();
        }
        else if (_controllers.Count == 0)
        {
            ConnectionDot.Fill = new SolidColorBrush(Color.FromRgb(108, 120, 144));
            ControllerStatus.Text = "No DualSense found";
            ControllerDetail.Text = otherControllerCount == 0
                ? "Connect one or more DualSense controllers via USB-C or Bluetooth."
                : $"{otherControllerCount} other controller(s) detected. Connect a DualSense to use this app.";
        }
    }

    private int FindNextFreeSlot()
    {
        var used = _controllers.Select(c => c.SlotNumber).ToHashSet();
        var slot = 1;
        while (used.Contains(slot)) slot++;
        return slot;
    }

    private void DisconnectAllGamepads(bool resetEffects)
    {
        foreach (var ctrl in _controllers.ToList())
        {
            DisconnectSingleController(ctrl, resetEffects);
        }
    }

    private void DisconnectSingleController(ConnectedControllerSession ctrl, bool resetEffects)
    {
        if (resetEffects)
        {
            try
            {
                SDL.RumbleGamepad(ctrl.Handle, 0, 0, 0);
                DualSenseEffects.ApplyTriggerPreset(ctrl.Handle, TriggerEffectPreset.Off);
            }
            catch { }
        }

        try { SDL.CloseGamepad(ctrl.Handle); } catch { }
        _controllers.Remove(ctrl);
        LogEvent($"Disconnected P{ctrl.SlotNumber} · {ctrl.ShortName}.");

        if (ReferenceEquals(_activeController, ctrl))
        {
            _activeController = _controllers.OrderBy(c => c.SlotNumber).FirstOrDefault();
            ResetTouchpadDisplay();
            ResetGyroscopeDisplay();
        }

        RefreshControllerSwitcherUi();
        UpdateAllControllerUiForSelection();
    }

    private void RefreshControllerSwitcherUi()
    {
        var ordered = _controllers.OrderBy(c => c.SlotNumber).ToList();

        _syncingControllerCombos = true;
        SidebarControllerCombo.ItemsSource = ordered;
        SidebarControllerCombo.SelectedItem = _activeController;
        SidebarControllerCombo.Visibility = ordered.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

        TesterControllerCombo.ItemsSource = ordered;
        TesterControllerCombo.SelectedItem = _activeController;
        TesterControllerCombo.Visibility = ordered.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        _syncingControllerCombos = false;

        _dashControllerPills.Clear();
        if (ordered.Count > 1)
        {
            foreach (var c in ordered)
            {
                _dashControllerPills.Add(new DashControllerPill(
                    c.SlotNumber,
                    $"P{c.SlotNumber}: {c.ActiveProfile.Name}",
                    ReferenceEquals(c, _activeController)));
            }
        }
    }

    private void SidebarControllerCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingControllerCombos && SidebarControllerCombo.SelectedItem is ConnectedControllerSession ctrl)
        {
            SelectActiveController(ctrl);
        }
    }

    private void TesterControllerCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingControllerCombos && TesterControllerCombo.SelectedItem is ConnectedControllerSession ctrl)
        {
            SelectActiveController(ctrl);
        }
    }

    private void DashControllerPill_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: int slot })
        {
            var ctrl = _controllers.FirstOrDefault(c => c.SlotNumber == slot);
            if (ctrl is not null)
            {
                SelectActiveController(ctrl);
            }
        }
    }

    private void SelectActiveController(ConnectedControllerSession ctrl)
    {
        if (ReferenceEquals(_activeController, ctrl))
        {
            return;
        }

        _activeController = ctrl;
        ResetTouchpadDisplay();
        ResetGyroscopeDisplay();
        RefreshControllerSwitcherUi();
        UpdateAllControllerUiForSelection();
        LogEvent($"Viewing P{ctrl.SlotNumber} · {ctrl.ShortName} ({ctrl.TransportLabel}) — profile '{ctrl.ActiveProfile.Name}'.");
    }

    private void UpdateAllControllerUiForSelection()
    {
        if (_activeController is null)
        {
            ResetBatteryDisplay();
            RumbleToggleButton.Content = "Start vibration";
            DashControllerTitle.Text = "Searching for DualSense controller...";
            DashControllerDetail.Text = "Connect one or more PS5 DualSense controllers via USB-C or Bluetooth — triggers, haptics, lightbar, and speaker work over both.";
            DashTransportText.Text = "Disconnected";
            DashSpeakerCapText.Text = "Speaker: waiting for device";
            SidebarDot.Fill = new SolidColorBrush(Color.FromRgb(108, 120, 144));
            SidebarConnectionText.Text = "No DualSense";
            SidebarTransportText.Text = "Waiting for USB or Bluetooth...";
            ResetTesterInputDisplay();
            ResetTouchpadDisplay();
            ResetGyroscopeDisplay();
            ControllerStatus.Text = "No DualSense connected";
            ControllerDetail.Text = "Connect a controller to resume live input.";
            TriggerEffectStatus.Text = "Connect a DualSense to try an effect.";
            RumbleStatus.Text = "Ready when a controller is connected.";
            ConnectionDot.Fill = new SolidColorBrush(Color.FromRgb(108, 120, 144));
            return;
        }

        var ctrl = _activeController;
        var countNote = _controllers.Count > 1 ? $" ({_controllers.Count} connected)" : "";
        DashControllerTitle.Text = $"P{ctrl.SlotNumber} · {ctrl.Name}{countNote}";
        DashControllerDetail.Text = ctrl.IsUsbConnected
            ? "USB-C detected — adaptive triggers, haptics, lightbar, and 4ch USB speaker are active."
            : ctrl.BluetoothHidPath is not null
                ? "Bluetooth detected — adaptive triggers, haptics, lightbar, and direct Bluetooth HID speaker (0x36 Opus) are active."
                : "Bluetooth detected — adaptive triggers, haptics, and lightbar active. Speaker cues fall back to PC audio.";
        DashTransportText.Text = ctrl.TransportLabel;
        DashSpeakerCapText.Text = ctrl.IsUsbConnected && ctrl.SpeakerDevice is not null
            ? $"Speaker: {ctrl.SpeakerDevice.Name}"
            : ctrl.BluetoothHidPath is not null
                ? "Speaker: Bluetooth HID (0x36 Opus)"
                : "Speaker: PC fallback";

        SidebarDot.Fill = new SolidColorBrush(Color.FromRgb(92, 224, 154));
        SidebarConnectionText.Text = _controllers.Count > 1
            ? $"{_controllers.Count} DualSense connected"
            : ctrl.ShortName;
        SidebarTransportText.Text = $"Active: P{ctrl.SlotNumber} · {ctrl.TransportLabel}";

        ConnectionDot.Fill = new SolidColorBrush(Color.FromRgb(112, 217, 154));
        ControllerStatus.Text = $"P{ctrl.SlotNumber} · DualSense connected";
        ControllerDetail.Text = $"{ctrl.Name} ({ctrl.TransportLabel}) is ready. Press buttons or move a stick to see input.";
        TriggerEffectStatus.Text = "Select a preset and apply it to both triggers.";
        RumbleToggleButton.Content = ctrl.RumbleActive ? "Stop vibration" : "Start vibration";
        RumbleStatus.Text = ctrl.RumbleActive
            ? "Vibration is running. Press Stop vibration to end it."
            : "Ready. Press Start vibration to begin.";

        GyroStatus.Text = ctrl.GyroEnabled
            ? ctrl.AccelerometerEnabled
                ? "Motion sensors active · hold still in your preferred center position"
                : "Gyroscope active · 3D tilt follows motion"
            : "Gyroscope data is not available from this connection.";
        TouchpadState.Text = SDL.GetNumGamepadTouchpads(ctrl.Handle) > 0
            ? "Swipe across the controller touchpad."
            : "Touchpad data is not available from this connection.";

        _syncingStudioProfileCombo = true;
        StudioProfileCombo.SelectedItem = ctrl.ActiveProfile;
        _syncingStudioProfileCombo = false;

        UpdateActiveProfileLabels();
        LoadStudioFromProfile(ctrl.ActiveProfile);
        UpdateBatteryDisplay();
    }

    private void LoadControllerAssignments()
    {
        try
        {
            if (File.Exists(ControllerAssignmentsPath))
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(ControllerAssignmentsPath));
                if (loaded is not null)
                {
                    _controllerProfileAssignments = loaded;
                }
            }
        }
        catch { }
    }

    private void SaveControllerAssignment(ConnectedControllerSession ctrl, GameProfile profile)
    {
        try
        {
            var key = GetControllerAssignmentKey(ctrl.Serial, ctrl.SlotNumber);
            _controllerProfileAssignments[key] = profile.Id;
            var dir = Path.GetDirectoryName(ControllerAssignmentsPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.WriteAllText(ControllerAssignmentsPath, JsonSerializer.Serialize(_controllerProfileAssignments, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private GameProfile ResolveSavedProfileForController(string? serial, int slot)
    {
        var key = GetControllerAssignmentKey(serial, slot);
        if (_controllerProfileAssignments.TryGetValue(key, out var profileId))
        {
            var match = _profiles.FirstOrDefault(p => p.Id == profileId);
            if (match is not null)
            {
                return match;
            }
        }

        return _profiles[0];
    }

    private static string GetControllerAssignmentKey(string? serial, int slot) =>
        !string.IsNullOrWhiteSpace(serial) ? $"serial:{serial.Trim()}" : $"slot:{slot}";

    private void EvaluateActionRulesForController(ConnectedControllerSession ctrl, double l2Pct, double r2Pct)
    {
        var profile = ctrl.ActiveProfile;
        var currentActive = new HashSet<ControllerInputTrigger>();

        if (l2Pct >= 30) currentActive.Add(ControllerInputTrigger.L2Hold);
        if (r2Pct >= 30) currentActive.Add(ControllerInputTrigger.R2Press);
        if (SDL.GetGamepadButton(ctrl.Handle, SDL.GamepadButton.LeftShoulder)) currentActive.Add(ControllerInputTrigger.L1Press);
        if (SDL.GetGamepadButton(ctrl.Handle, SDL.GamepadButton.RightShoulder)) currentActive.Add(ControllerInputTrigger.R1Press);
        if (SDL.GetGamepadButton(ctrl.Handle, SDL.GamepadButton.South)) currentActive.Add(ControllerInputTrigger.CrossPress);
        if (SDL.GetGamepadButton(ctrl.Handle, SDL.GamepadButton.East)) currentActive.Add(ControllerInputTrigger.CirclePress);
        if (SDL.GetGamepadButton(ctrl.Handle, SDL.GamepadButton.West)) currentActive.Add(ControllerInputTrigger.SquarePress);
        if (SDL.GetGamepadButton(ctrl.Handle, SDL.GamepadButton.North)) currentActive.Add(ControllerInputTrigger.TrianglePress);
        if (SDL.GetGamepadButton(ctrl.Handle, SDL.GamepadButton.DPadUp)) currentActive.Add(ControllerInputTrigger.DpadUpPress);
        if (SDL.GetGamepadButton(ctrl.Handle, SDL.GamepadButton.DPadDown)) currentActive.Add(ControllerInputTrigger.DpadDownPress);
        if (SDL.GetGamepadButton(ctrl.Handle, SDL.GamepadButton.DPadLeft)) currentActive.Add(ControllerInputTrigger.DpadLeftPress);
        if (SDL.GetGamepadButton(ctrl.Handle, SDL.GamepadButton.DPadRight)) currentActive.Add(ControllerInputTrigger.DpadRightPress);
        if (SDL.GetGamepadButton(ctrl.Handle, SDL.GamepadButton.LeftStick)) currentActive.Add(ControllerInputTrigger.L3Press);
        if (SDL.GetGamepadButton(ctrl.Handle, SDL.GamepadButton.RightStick)) currentActive.Add(ControllerInputTrigger.R3Press);

        if (profile.DynamicButtonLightColors.Count > 0)
        {
            string? desiredHex = null;
            foreach (var trigger in currentActive)
            {
                if (profile.DynamicButtonLightColors.TryGetValue(trigger, out var mappedHex) && !string.IsNullOrWhiteSpace(mappedHex))
                {
                    desiredHex = mappedHex;
                    break;
                }
            }

            if (!string.Equals(desiredHex, ctrl.ActiveDynamicLightHex, StringComparison.OrdinalIgnoreCase))
            {
                ctrl.ActiveDynamicLightHex = desiredHex;
                if (desiredHex is not null)
                {
                    ctrl.FlashActive = false;
                    ApplyLightbarOnlyToController(ctrl, desiredHex);
                }
                else
                {
                    RestoreBaseOrRainbowLightForController(ctrl);
                }
            }
        }
        else if (ctrl.ActiveDynamicLightHex is not null)
        {
            ctrl.ActiveDynamicLightHex = null;
            RestoreBaseOrRainbowLightForController(ctrl);
        }

        var anyL2OverrideNow = false;
        foreach (var rule in profile.Actions)
        {
            if (!rule.Enabled || rule.Input == ControllerInputTrigger.None)
            {
                continue;
            }

            var isActive = rule.Input switch
            {
                ControllerInputTrigger.L2Hold => l2Pct >= rule.AnalogThresholdPercent,
                ControllerInputTrigger.R2Press => r2Pct >= rule.AnalogThresholdPercent,
                _ => currentActive.Contains(rule.Input)
            };

            var wasActive = ctrl.PreviousActiveInputs.Contains(rule.Input);
            if (isActive && rule.Input == ControllerInputTrigger.L2Hold && (rule.OverrideRightTrigger || rule.OverrideLeftTrigger))
            {
                anyL2OverrideNow = true;
                if (!wasActive)
                {
                    var state = DualSenseReportBuilder.BuildState(
                        rule.OverrideLeftTrigger ? rule.LeftTrigger : null,
                        rule.OverrideRightTrigger ? rule.RightTrigger : null);
                    SDL.SendGamepadEffect(ctrl.Handle, state, state.Length);
                    ctrl.L2OverrideActive = true;
                }
            }

            if (isActive && !wasActive)
            {
                FireActionRuleForController(ctrl, rule);
            }
        }

        if (ctrl.L2OverrideActive && !anyL2OverrideNow)
        {
            var restore = DualSenseReportBuilder.BuildState(profile.DefaultLeftTrigger, profile.DefaultRightTrigger);
            SDL.SendGamepadEffect(ctrl.Handle, restore, restore.Length);
            ctrl.L2OverrideActive = false;
        }

        ctrl.PreviousActiveInputs.Clear();
        foreach (var key in currentActive)
        {
            ctrl.PreviousActiveInputs.Add(key);
        }
    }

    private void FireActionRule(ActionRule rule)
    {
        if (_activeController is not null)
        {
            FireActionRuleForController(_activeController, rule);
        }
    }

    private void FireActionRuleForController(ConnectedControllerSession ctrl, ActionRule rule)
    {
        var profile = ctrl.ActiveProfile;
        if (ctrl.Handle != IntPtr.Zero && rule.RumbleDurationMs > 0 && !ctrl.RumbleActive)
        {
            var lowScaled = Math.Clamp(rule.RumbleLowPercent * (profile.RumbleGainLowPercent / 100.0), 0, 100);
            var highScaled = Math.Clamp(rule.RumbleHighPercent * (profile.RumbleGainHighPercent / 100.0), 0, 100);
            var low = (ushort)(lowScaled / 100.0 * ushort.MaxValue);
            var high = (ushort)(highScaled / 100.0 * ushort.MaxValue);
            SDL.RumbleGamepad(ctrl.Handle, low, high, (uint)Math.Clamp(rule.RumbleDurationMs, 20, 2000));
        }

        if (rule.SpeakerCue != SpeakerCueKind.None)
        {
            PlayCueForController(ctrl, rule.SpeakerCue, profile.SpeakerVolumePercent, rule.CustomWavPath, isPreview: false);
        }

        if (rule.FlashLightbar && ctrl.Handle != IntPtr.Zero)
        {
            ctrl.FlashActive = true;
            ctrl.FlashExpiresAt = DateTime.UtcNow.AddMilliseconds(140);
            ApplyLightbarOnlyToController(ctrl, rule.LightbarFlashHex);
        }

        LogEvent($"[P{ctrl.SlotNumber} · {profile.Name}] {rule.Name} ({rule.Input}) -> rumble {rule.RumbleLowPercent}/{rule.RumbleHighPercent}% ({rule.RumbleDurationMs}ms), cue {rule.SpeakerCue}");
    }

    private void ApplyProfileToController(GameProfile profile)
    {
        if (_activeController is not null)
        {
            ApplyProfileToControllerInstance(_activeController, profile);
        }
    }

    private static void ApplyProfileToControllerInstance(ConnectedControllerSession ctrl, GameProfile profile)
    {
        var rgb = DualSenseReportBuilder.ParseHexColor(profile.LightbarHex);
        var spkVol = ctrl.IsUsbConnected
            ? DualSenseReportBuilder.PercentToSpeakerHardwareVolume(profile.SpeakerVolumePercent)
            : (byte?)null;
        var spkRoute = ctrl.IsUsbConnected
            ? DualSenseSpeakerRoute.InternalSpeaker
            : (DualSenseSpeakerRoute?)null;
        var state = DualSenseReportBuilder.BuildState(
            profile.DefaultLeftTrigger,
            profile.DefaultRightTrigger,
            rgb,
            profile.PlayerLedsMask,
            spkVol,
            spkRoute);
        var ok = SDL.SendGamepadEffect(ctrl.Handle, state, state.Length);
        if (ok && ctrl.IsUsbConnected)
        {
            ctrl.LastSpeakerRouteVolume = profile.SpeakerVolumePercent;
        }
    }

    private bool EnsureDualSenseSpeakerRoute(int volumePercent) =>
        _activeController is not null && EnsureDualSenseSpeakerRouteForController(_activeController, volumePercent);

    private static bool EnsureDualSenseSpeakerRouteForController(ConnectedControllerSession ctrl, int volumePercent)
    {
        if (ctrl.Handle == IntPtr.Zero || !ctrl.IsUsbConnected)
        {
            return false;
        }

        var state = DualSenseReportBuilder.BuildSpeakerAudioState(volumePercent, DualSenseSpeakerRoute.InternalSpeaker);
        var ok = SDL.SendGamepadEffect(ctrl.Handle, state, state.Length);
        if (ok)
        {
            ctrl.LastSpeakerRouteVolume = volumePercent;
        }

        return ok;
    }

    private void ApplyLightbarOnly(string hex)
    {
        if (_activeController is not null)
        {
            ApplyLightbarOnlyToController(_activeController, hex);
        }
    }

    private static void ApplyLightbarOnlyToController(ConnectedControllerSession ctrl, string hex)
    {
        if (ctrl.Handle == IntPtr.Zero)
        {
            return;
        }

        var rgb = DualSenseReportBuilder.ParseHexColor(hex);
        var state = DualSenseReportBuilder.BuildState(null, null, rgb);
        SDL.SendGamepadEffect(ctrl.Handle, state, state.Length);
    }

    private void RestoreBaseOrRainbowLight()
    {
        if (_activeController is not null)
        {
            RestoreBaseOrRainbowLightForController(_activeController);
        }
    }

    private static void RestoreBaseOrRainbowLightForController(ConnectedControllerSession ctrl)
    {
        if (ctrl.ActiveProfile.EnableRainbowWave)
        {
            var color = HsvToColor(ctrl.RainbowHue, 1.0, 1.0);
            ApplyLightbarOnlyToController(ctrl, ColorToHex(color));
        }
        else
        {
            ApplyLightbarOnlyToController(ctrl, ctrl.ActiveProfile.LightbarHex);
        }
    }

    private void UpdateRainbowWaveForController(ConnectedControllerSession ctrl)
    {
        if (!ctrl.ActiveProfile.EnableRainbowWave || ctrl.Handle == IntPtr.Zero)
        {
            ctrl.LastRainbowTick = DateTime.UtcNow;
            return;
        }

        if (ReferenceEquals(ctrl, _activeController) && (_draggingLightbar || _draggingDynamicColor))
        {
            ctrl.LastRainbowTick = DateTime.UtcNow;
            return;
        }

        var now = DateTime.UtcNow;
        var dt = Math.Clamp((now - ctrl.LastRainbowTick).TotalSeconds, 0.0, 0.25);
        ctrl.LastRainbowTick = now;

        // Always advance hue even during button flashes so rainbow continues smoothly underneath.
        var degreesPerSec = 18.0 + Math.Clamp(ctrl.ActiveProfile.RainbowSpeed, 5, 100) * 1.6;
        ctrl.RainbowHue = (ctrl.RainbowHue + dt * degreesPerSec) % 360.0;

        if (ctrl.FlashActive || ctrl.ActiveDynamicLightHex is not null)
        {
            return;
        }

        if ((now - ctrl.LastLiveLightSent).TotalMilliseconds < 38)
        {
            return;
        }

        ctrl.LastLiveLightSent = now;
        var color = HsvToColor(ctrl.RainbowHue, 1.0, 1.0);
        ApplyLightbarOnlyToController(ctrl, ColorToHex(color));
    }

    private static void RefreshContinuousRumbleForController(ConnectedControllerSession ctrl)
    {
        if (!ctrl.RumbleActive || ctrl.Handle == IntPtr.Zero || DateTime.UtcNow < ctrl.NextRumbleRefresh)
        {
            return;
        }

        if (SDL.RumbleGamepad(ctrl.Handle, 0xBFFF, 0xBFFF, RumbleLeaseDurationMs))
        {
            ctrl.NextRumbleRefresh = DateTime.UtcNow.Add(RumbleRefreshInterval);
        }
        else
        {
            ctrl.RumbleActive = false;
            ctrl.NextRumbleRefresh = DateTime.MinValue;
        }
    }

    private void AssignProfileToController(ConnectedControllerSession ctrl, GameProfile profile, string reason)
    {
        ctrl.ActiveProfile = profile;
        ctrl.ActiveDynamicLightHex = null;
        ctrl.FlashActive = false;
        SaveControllerAssignment(ctrl, profile);
        ApplyProfileToControllerInstance(ctrl, profile);
        RefreshControllerSwitcherUi();

        if (ReferenceEquals(ctrl, _activeController))
        {
            UpdateActiveProfileLabels();
            _syncingStudioProfileCombo = true;
            StudioProfileCombo.SelectedItem = profile;
            _syncingStudioProfileCombo = false;
            LoadStudioFromProfile(profile);
        }

        LogEvent(reason);
    }

    private void SetActiveProfile(GameProfile profile, string reason)
    {
        if (_activeController is not null)
        {
            AssignProfileToController(_activeController, profile, $"[P{_activeController.SlotNumber}] {reason}");
            return;
        }

        _fallbackProfile = profile;
        UpdateActiveProfileLabels();
        _syncingStudioProfileCombo = true;
        StudioProfileCombo.SelectedItem = profile;
        _syncingStudioProfileCombo = false;
        LoadStudioFromProfile(profile);
        LogEvent(reason);
    }

    private void UpdateActiveProfileLabels()
    {
        DashProfileText.Text = _activeProfile.Name;
        SidebarActiveProfileText.Text = _activeController is not null
            ? $"P{_activeController.SlotNumber} profile: {_activeProfile.Name}"
            : $"Profile: {_activeProfile.Name}";
    }

    private void RefreshProfilesList(GameProfile? select = null)
    {
        ProfilesListBox.ItemsSource = null;
        ProfilesListBox.ItemsSource = _profiles;
        ProfilesListBox.SelectedItem = select ?? _profiles.FirstOrDefault();

        _syncingStudioProfileCombo = true;
        StudioProfileCombo.ItemsSource = null;
        StudioProfileCombo.ItemsSource = _profiles;
        StudioProfileCombo.SelectedItem = _activeProfile;
        _syncingStudioProfileCombo = false;
    }

    private void StudioProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingStudioProfileCombo || StudioProfileCombo.SelectedItem is not GameProfile profile || profile.Id == _activeProfile.Id)
        {
            return;
        }

        SetActiveProfile(profile, $"Switched studio & active profile to '{profile.Name}'.");
    }

    private void ProfilesListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProfilesListBox.SelectedItem is not GameProfile profile)
        {
            return;
        }

        _selectedProfile = profile;
        ProfileNameBox.Text = profile.Name;
        ProfileProcessesBox.Text = string.Join(", ", profile.ProcessNames);
        ProfileDescText.Text = profile.Description;

        _displayedActions.Clear();
        foreach (var rule in profile.Actions)
        {
            _displayedActions.Add(rule);
        }
    }

    private void SyncSelectedProfileFields()
    {
        if (_selectedProfile is null)
        {
            return;
        }

        _selectedProfile.Name = string.IsNullOrWhiteSpace(ProfileNameBox.Text) ? "Custom Profile" : ProfileNameBox.Text.Trim();
        _selectedProfile.ProcessNames = ProfileProcessesBox.Text
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        _selectedProfile.Actions = _displayedActions.ToList();
    }

    private void NewProfile_Click(object sender, RoutedEventArgs e)
    {
        var created = new GameProfile
        {
            Name = $"Custom Game {_profiles.Count + 1}",
            Description = "User-created profile with custom DualSense triggers, rumble, and cues.",
            LightbarHex = "#A855F7",
            Actions =
            [
                new ActionRule { Name = "Primary Trigger", Input = ControllerInputTrigger.R2Press, SpeakerCue = SpeakerCueKind.Gunshot }
            ]
        };
        _profiles.Add(created);
        RefreshProfilesList(created);
        ProfileStore.Save(_profiles);
        LogEvent($"Created profile '{created.Name}'.");
    }

    private void SetSelectedProfileActive_Click(object sender, RoutedEventArgs e)
    {
        SyncSelectedProfileFields();
        if (_selectedProfile is not null)
        {
            ProfileStore.Save(_profiles);
            SetActiveProfile(_selectedProfile, $"Switched active profile to '{_selectedProfile.Name}'.");
            RefreshProfilesList(_selectedProfile);
        }
    }

    private void SaveProfiles_Click(object sender, RoutedEventArgs e)
    {
        SyncSelectedProfileFields();
        ProfileStore.Save(_profiles);
        RefreshProfilesList(_selectedProfile);
        UpdateActiveProfileLabels();
        LogEvent($"Saved {_profiles.Count} profile(s) to {ProfileStore.DefaultPath}.");
    }

    private void DeleteProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProfile is null || _profiles.Count <= 1)
        {
            return;
        }

        var removed = _selectedProfile.Name;
        var deleted = _selectedProfile;
        _profiles.Remove(deleted);
        foreach (var ctrl in _controllers)
        {
            if (ctrl.ActiveProfile == deleted)
            {
                AssignProfileToController(ctrl, _profiles[0], $"Deleted '{removed}', reverted P{ctrl.SlotNumber} to '{_profiles[0].Name}'.");
            }
        }
        if (_fallbackProfile == deleted)
        {
            _fallbackProfile = _profiles[0];
        }
        ProfileStore.Save(_profiles);
        RefreshProfilesList(_profiles[0]);
        UpdateActiveProfileLabels();
    }

    private void AddActionRule_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProfile is null)
        {
            return;
        }

        var dialog = new ActionRuleDialog { Owner = this };
        if (dialog.ShowDialog() != true || dialog.ResultRule is null)
        {
            return;
        }

        _displayedActions.Add(dialog.ResultRule);
        _selectedProfile.Actions = _displayedActions.ToList();
        ProfileStore.Save(_profiles);
        LogEvent($"Added action '{dialog.ResultRule.Name}' ({dialog.ResultRule.Input}, sound: {dialog.ResultRule.SpeakerCue}) to '{_selectedProfile.Name}'.");
    }

    private void EditActionRule_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProfile is null || sender is not Button { Tag: ActionRule existing })
        {
            return;
        }

        var idx = _displayedActions.IndexOf(existing);
        if (idx < 0)
        {
            return;
        }

        var dialog = new ActionRuleDialog(existing) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.ResultRule is null)
        {
            return;
        }

        dialog.ResultRule.Id = existing.Id;
        dialog.ResultRule.OverrideLeftTrigger = existing.OverrideLeftTrigger;
        dialog.ResultRule.LeftTrigger = existing.LeftTrigger;
        dialog.ResultRule.OverrideRightTrigger = existing.OverrideRightTrigger;
        dialog.ResultRule.RightTrigger = existing.RightTrigger;

        _displayedActions[idx] = dialog.ResultRule;
        _selectedProfile.Actions = _displayedActions.ToList();
        ProfileStore.Save(_profiles);
        LogEvent($"Updated action '{dialog.ResultRule.Name}' ({dialog.ResultRule.Input}, sound: {dialog.ResultRule.SpeakerCue}).");
    }

    private void TestActionRule_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ActionRule rule })
        {
            FireActionRule(rule);
        }
    }

    private void RemoveActionRule_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ActionRule rule })
        {
            _displayedActions.Remove(rule);
            if (_selectedProfile is not null)
            {
                _selectedProfile.Actions = _displayedActions.ToList();
            }
        }
    }

    private void LoadStudioFromProfile(GameProfile profile)
    {
        L2ModeCombo.SelectedIndex = (int)profile.DefaultLeftTrigger.Mode;
        L2StartSlider.Value = profile.DefaultLeftTrigger.StartPosition;
        L2EndSlider.Value = profile.DefaultLeftTrigger.EndPosition;
        L2ForceSlider.Value = profile.DefaultLeftTrigger.Force;
        L2FreqSlider.Value = Math.Max(1, (int)profile.DefaultLeftTrigger.Frequency);

        R2ModeCombo.SelectedIndex = (int)profile.DefaultRightTrigger.Mode;
        R2StartSlider.Value = profile.DefaultRightTrigger.StartPosition;
        R2EndSlider.Value = profile.DefaultRightTrigger.EndPosition;
        R2ForceSlider.Value = profile.DefaultRightTrigger.Force;
        R2FreqSlider.Value = Math.Max(1, (int)profile.DefaultRightTrigger.Frequency);

        GainLowSlider.Value = profile.RumbleGainLowPercent;
        GainHighSlider.Value = profile.RumbleGainHighPercent;
        SetStudioLightbarHex(profile.LightbarHex, sendLive: false);
        RainbowWaveToggle.IsChecked = profile.EnableRainbowWave;
        RainbowSpeedSlider.Value = Math.Clamp(profile.RainbowSpeed, 5, 100);
        UpdateRainbowSpeedLabel();
        SpeakerVolSlider.Value = profile.SpeakerVolumePercent;

        profile.DynamicButtonLightColors ??= [];
        if (DynamicButtonCombo.SelectedIndex < 0)
        {
            DynamicButtonCombo.SelectedIndex = 0;
        }
        SyncDynamicColorBarToSelectedButton();
        RefreshDynamicColorBadges();
        UpdateStudioSliderLabels();
    }

    private TriggerConfig ReadLeftTriggerFromStudio() => new(
        (TriggerEffectMode)Math.Clamp(L2ModeCombo.SelectedIndex, 0, 3),
        (byte)L2StartSlider.Value,
        (byte)L2EndSlider.Value,
        (byte)L2ForceSlider.Value,
        (byte)L2FreqSlider.Value);

    private TriggerConfig ReadRightTriggerFromStudio() => new(
        (TriggerEffectMode)Math.Clamp(R2ModeCombo.SelectedIndex, 0, 3),
        (byte)R2StartSlider.Value,
        (byte)R2EndSlider.Value,
        (byte)R2ForceSlider.Value,
        (byte)R2FreqSlider.Value);

    private void StudioSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e) =>
        UpdateStudioSliderLabels();

    private void UpdateStudioSliderLabels()
    {
        if (L2StartLabel is null || L2EndLabel is null || L2ForceLabel is null || L2FreqLabel is null ||
            R2StartLabel is null || R2EndLabel is null || R2ForceLabel is null || R2FreqLabel is null ||
            GainLowLabel is null || GainHighLabel is null ||
            L2StartSlider is null || L2EndSlider is null || L2ForceSlider is null || L2FreqSlider is null ||
            R2StartSlider is null || R2EndSlider is null || R2ForceSlider is null || R2FreqSlider is null ||
            GainLowSlider is null || GainHighSlider is null)
        {
            return;
        }

        L2StartLabel.Text = $"Start: {(int)L2StartSlider.Value}";
        L2EndLabel.Text = $"End: {(int)L2EndSlider.Value}";
        L2ForceLabel.Text = $"Force: {(int)L2ForceSlider.Value}";
        L2FreqLabel.Text = $"Pulse Freq: {(int)L2FreqSlider.Value} Hz";
        R2StartLabel.Text = $"Start: {(int)R2StartSlider.Value}";
        R2EndLabel.Text = $"End: {(int)R2EndSlider.Value}";
        R2ForceLabel.Text = $"Force: {(int)R2ForceSlider.Value}";
        R2FreqLabel.Text = $"Pulse Freq: {(int)R2FreqSlider.Value} Hz";
        GainLowLabel.Text = $"Low Motor Gain: {(int)GainLowSlider.Value}%";
        GainHighLabel.Text = $"High Motor Gain: {(int)GainHighSlider.Value}%";
        if (SpeakerVolLabel is not null && SpeakerVolSlider is not null)
        {
            SpeakerVolLabel.Text = $"Speaker Vol: {(int)SpeakerVolSlider.Value}%";
        }
    }

    private void ApplyStudioTriggers_Click(object sender, RoutedEventArgs e)
    {
        if (_gamepad == IntPtr.Zero)
        {
            StudioStatusText.Text = "Connect a DualSense first (USB-C or Bluetooth).";
            return;
        }

        var volPct = (int)SpeakerVolSlider.Value;
        var spkVol = _isUsbConnected
            ? DualSenseReportBuilder.PercentToSpeakerHardwareVolume(volPct)
            : (byte?)null;
        var spkRoute = _isUsbConnected
            ? DualSenseSpeakerRoute.InternalSpeaker
            : (DualSenseSpeakerRoute?)null;
        var state = DualSenseReportBuilder.BuildState(
            ReadLeftTriggerFromStudio(),
            ReadRightTriggerFromStudio(),
            lightbarRgb: null,
            playerLedsMask: _activeProfile.PlayerLedsMask,
            speakerVolume: spkVol,
            speakerRoute: spkRoute);
        var ok = SDL.SendGamepadEffect(_gamepad, state, state.Length);
        if (ok && _isUsbConnected)
        {
            _lastSpeakerRouteVolume = volPct;
        }

        StudioStatusText.Text = ok
            ? $"Applied triggers & speaker for '{_activeProfile.Name}' ({_transportLabel})."
            : $"SDL error: {SDL.GetError()}";
    }

    private void SaveStudioTriggers_Click(object sender, RoutedEventArgs e)
    {
        _activeProfile.DefaultLeftTrigger = ReadLeftTriggerFromStudio();
        _activeProfile.DefaultRightTrigger = ReadRightTriggerFromStudio();
        _activeProfile.RumbleGainLowPercent = (int)GainLowSlider.Value;
        _activeProfile.RumbleGainHighPercent = (int)GainHighSlider.Value;
        _activeProfile.SpeakerVolumePercent = (int)SpeakerVolSlider.Value;
        ProfileStore.Save(_profiles);
        ApplyStudioTriggers_Click(sender, e);
        StudioStatusText.Text = $"Saved triggers & haptics to profile '{_activeProfile.Name}'.";
        LogEvent($"Saved triggers & haptics for '{_activeProfile.Name}'.");
    }

    private void ApplyStudioLight_Click(object sender, RoutedEventArgs e)
    {
        if (_gamepad == IntPtr.Zero)
        {
            LightStatusText.Text = "Connect a DualSense first (USB-C or Bluetooth).";
            return;
        }

        if (RainbowWaveToggle.IsChecked == true)
        {
            _activeProfile.EnableRainbowWave = true;
            _activeProfile.RainbowSpeed = (int)RainbowSpeedSlider.Value;
            LightStatusText.Text = $"Rainbow Wave active ({_activeProfile.RainbowSpeed}% speed) over {_transportLabel}.";
        }
        else
        {
            ApplyLightbarOnly(_studioLightbarHex);
            LightStatusText.Text = $"Applied lightbar {_studioLightbarHex} over {_transportLabel}.";
        }
    }

    private void SaveStudioLight_Click(object sender, RoutedEventArgs e)
    {
        _activeProfile.LightbarHex = _studioLightbarHex;
        _activeProfile.EnableRainbowWave = RainbowWaveToggle.IsChecked == true;
        _activeProfile.RainbowSpeed = (int)RainbowSpeedSlider.Value;
        ProfileStore.Save(_profiles);
        ApplyStudioLight_Click(sender, e);
        LightStatusText.Text = $"Saved lightbar settings to profile '{_activeProfile.Name}'.";
        LogEvent($"Saved lightbar settings for '{_activeProfile.Name}' (Rainbow: {_activeProfile.EnableRainbowWave}).");
    }

    private void RainbowWaveToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        _activeProfile.EnableRainbowWave = RainbowWaveToggle.IsChecked == true;
        _lastRainbowTick = DateTime.UtcNow;
        ProfileStore.Save(_profiles);
        if (!_activeProfile.EnableRainbowWave && !_flashActive && _activeDynamicLightHex is null)
        {
            ApplyLightbarOnly(_studioLightbarHex);
            LightStatusText.Text = $"Rainbow Wave off — using {_studioLightbarHex}.";
        }
        else if (_activeProfile.EnableRainbowWave)
        {
            LightStatusText.Text = "Rainbow Wave ON — rotating colors continuously (button flashes still interrupt & resume).";
        }
    }

    private void RainbowSpeedSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateRainbowSpeedLabel();
        if (IsLoaded)
        {
            _activeProfile.RainbowSpeed = (int)RainbowSpeedSlider.Value;
        }
    }

    private void UpdateRainbowSpeedLabel()
    {
        if (RainbowSpeedLabel is not null && RainbowSpeedSlider is not null)
        {
            RainbowSpeedLabel.Text = $"Rotation Speed: {(int)RainbowSpeedSlider.Value}%";
        }
    }

    private void TestStudioRumble_Click(object sender, RoutedEventArgs e)
    {
        if (_gamepad == IntPtr.Zero)
        {
            StudioStatusText.Text = "Connect a DualSense first.";
            return;
        }

        var low = (ushort)Math.Clamp(GainLowSlider.Value / 100.0 * 0x8000, 0, ushort.MaxValue);
        var high = (ushort)Math.Clamp(GainHighSlider.Value / 100.0 * 0xA000, 0, ushort.MaxValue);
        SDL.RumbleGamepad(_gamepad, low, high, 280);
        StudioStatusText.Text = $"Fired 280 ms test rumble burst (gain {(int)GainLowSlider.Value}% / {(int)GainHighSlider.Value}%).";
    }

    private void ApplyActiveProfile_Click(object sender, RoutedEventArgs e)
    {
        ApplyProfileToController(_activeProfile);
        LogEvent($"Re-applied '{_activeProfile.Name}' ({_transportLabel}).");
    }

    private void ResetTriggers_Click(object sender, RoutedEventArgs e)
    {
        if (_gamepad == IntPtr.Zero)
        {
            return;
        }

        var off = DualSenseReportBuilder.BuildState(TriggerConfig.Off, TriggerConfig.Off);
        SDL.SendGamepadEffect(_gamepad, off, off.Length);
        StudioStatusText.Text = "Both triggers reset to Off.";
        LogEvent("Reset L2/R2 adaptive triggers to Off.");
    }

    private void RefreshAudioDevices()
    {
        var previousEndpointId = GetSelectedAudioDevice()?.EndpointId;
        var previousName = GetSelectedAudioDevice()?.Name;

        _audioDevices.Clear();
        AudioDevicesListBox.Items.Clear();

        var devices = ControllerSpeakerEngine.GetOutputDevices();
        if (devices.Count == 0)
        {
            AudioDevicesListBox.Items.Add("No audio output devices found.");
            return;
        }

        AudioDevicesListBox.Items.Add("Auto (DualSense USB / Bluetooth Speaker → PC fallback)");
        var selectedIndex = 0;

        foreach (var d in devices)
        {
            _audioDevices.Add(d);
            var formatHint = d.Channels > 0 && d.SampleRate > 0
                ? $" [{d.Channels}ch, {d.SampleRate / 1000.0:0.#} kHz]"
                : string.Empty;
            AudioDevicesListBox.Items.Add(d.IsDualSenseSpeaker
                ? $"★ [DualSense USB Speaker] {d.Name}{formatHint}"
                : $"{d.Name}{formatHint}");

            if ((previousEndpointId is not null && d.EndpointId == previousEndpointId)
                || (previousEndpointId is null && previousName is not null && d.Name == previousName))
            {
                selectedIndex = _audioDevices.Count;
            }
        }

        AudioDevicesListBox.SelectedIndex = selectedIndex;
    }

    private AudioOutputDeviceInfo? GetSelectedAudioDevice()
    {
        var idx = AudioDevicesListBox.SelectedIndex;
        if (idx <= 0 || idx - 1 >= _audioDevices.Count)
        {
            return null;
        }

        return _audioDevices[idx - 1];
    }

    private void AudioDevicesListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var selected = GetSelectedAudioDevice();
        if (selected is null)
        {
            SpeakerStatusText.Text = "Output target: Auto (DualSense USB / Bluetooth speaker → PC fallback).";
        }
        else
        {
            SpeakerStatusText.Text = $"Output target: {selected.Name}";
        }
    }

    private void ApplySpeakerRoute_Click(object sender, RoutedEventArgs e)
    {
        var volPct = (int)SpeakerVolSlider.Value;
        var hwVol = DualSenseReportBuilder.PercentToSpeakerHardwareVolume(volPct);

        if (_activeController is null)
        {
            SpeakerStatusText.Text = "Connect a DualSense controller first (USB-C or Bluetooth).";
            return;
        }

        if (_isUsbConnected)
        {
            var ok = EnsureDualSenseSpeakerRoute(volPct);
            SpeakerStatusText.Text = ok
                ? $"Routed USB DualSense speaker ON (enable=0xA0, route=0x30, preamp=2, hwVol=0x{hwVol:X2})."
                : $"Failed to route USB DualSense speaker: {SDL.GetError()}";
        }
        else if (!string.IsNullOrWhiteSpace(_activeController.BluetoothHidPath))
        {
            var res = DualSenseBluetoothAudio.SendSpeakerEnableReport(_activeController.BluetoothHidPath, volPct);
            SpeakerStatusText.Text = res.Message;
        }
        else
        {
            // Re-scan in case Bluetooth HID appeared after initial connect.
            var bt = DualSenseBluetoothAudio.FindMatchingEndpoint(_activeController.Serial, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            if (bt is not null)
            {
                _activeController.BluetoothHidPath = bt.Path;
                var res = DualSenseBluetoothAudio.SendSpeakerEnableReport(bt.Path, volPct);
                SpeakerStatusText.Text = res.Message;
                UpdateAllControllerUiForSelection();
            }
            else
            {
                SpeakerStatusText.Text = "No Bluetooth HID path found for this DualSense.";
            }
        }

        LogEvent(SpeakerStatusText.Text);
    }

    private void RefreshAudioDevices_Click(object sender, RoutedEventArgs e) => RefreshAudioDevices();

    private void PlayCueForController(ConnectedControllerSession? ctrl, SpeakerCueKind cue, int volPct, string? wavPath, bool isPreview)
    {
        var allowFallback = PcFallbackCheckBox.IsChecked == true;
        var explicitDevice = GetSelectedAudioDevice();

        // If user explicitly picked an audio device in the list, honor that selection.
        if (explicitDevice is not null)
        {
            if (explicitDevice.IsDualSenseSpeaker && ctrl is { IsUsbConnected: true })
            {
                EnsureDualSenseSpeakerRouteForController(ctrl, volPct);
            }

            ControllerSpeakerEngine.PlayCueAsync(
                cue,
                volPct,
                preferredDevice: explicitDevice,
                allowPcFallback: allowFallback,
                customWavPath: wavPath,
                onResult: result => ReportSpeakerResult(cue, result, isPreview, ctrl));
            return;
        }

        // USB-C DualSense -> direct 4-channel WASAPI speaker endpoint.
        if (ctrl is { IsUsbConnected: true })
        {
            if (ctrl.LastSpeakerRouteVolume != volPct || isPreview)
            {
                EnsureDualSenseSpeakerRouteForController(ctrl, volPct);
            }

            ControllerSpeakerEngine.PlayCueAsync(
                cue,
                volPct,
                preferredDevice: ctrl.SpeakerDevice,
                allowPcFallback: allowFallback,
                customWavPath: wavPath,
                onResult: result => ReportSpeakerResult(cue, result, isPreview, ctrl));
            return;
        }

        // Bluetooth DualSense -> direct Bluetooth HID 0x36 Opus speaker stream!
        if (ctrl is not null)
        {
            if (string.IsNullOrWhiteSpace(ctrl.BluetoothHidPath))
            {
                var claimed = _controllers
                    .Where(c => !ReferenceEquals(c, ctrl) && !string.IsNullOrWhiteSpace(c.BluetoothHidPath))
                    .Select(c => c.BluetoothHidPath!)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                ctrl.BluetoothHidPath = DualSenseBluetoothAudio.FindMatchingEndpoint(ctrl.Serial, claimed)?.Path;
            }

            if (!string.IsNullOrWhiteSpace(ctrl.BluetoothHidPath))
            {
                DualSenseBluetoothAudio.PlayCueOverBluetoothAsync(
                    ctrl.BluetoothHidPath,
                    cue,
                    volPct,
                    wavPath,
                    btResult =>
                    {
                        if (!btResult.Succeeded && allowFallback)
                        {
                            Dispatcher.BeginInvoke(() => LogEvent($"[BT Speaker Fallback · P{ctrl.SlotNumber}] {btResult.Message} → falling back to PC speakers."));
                            ControllerSpeakerEngine.PlayCueAsync(
                                cue,
                                volPct,
                                preferredDevice: null,
                                allowPcFallback: true,
                                customWavPath: wavPath,
                                onResult: fbResult => ReportSpeakerResult(cue, fbResult, isPreview, ctrl));
                        }
                        else
                        {
                            ReportSpeakerResult(cue, btResult, isPreview, ctrl);
                        }
                    });
                return;
            }
        }

        // No controller connected (or no BT HID path) -> use PC speaker fallback if allowed.
        ControllerSpeakerEngine.PlayCueAsync(
            cue,
            volPct,
            preferredDevice: null,
            allowPcFallback: allowFallback,
            customWavPath: wavPath,
            onResult: result => ReportSpeakerResult(cue, result, isPreview, ctrl));
    }

    private void ReportSpeakerResult(SpeakerCueKind cue, SpeakerPlaybackResult result, bool isPreview, ConnectedControllerSession? ctrl)
    {
        if (!isPreview && result.Succeeded)
        {
            return;
        }

        var prefix = ctrl is not null ? $"P{ctrl.SlotNumber}" : "Speaker";
        Dispatcher.BeginInvoke(() =>
        {
            SpeakerStatusText.Text = result.Message;
            LogEvent(result.Succeeded
                ? $"[Speaker · {prefix}] {cue}: {result.Message}"
                : $"[Speaker Error · {prefix}] {cue}: {result.Message}");
        });
    }

    private void PreviewCue(SpeakerCueKind cue, string? wavPath = null)
    {
        var volPct = (int)SpeakerVolSlider.Value;
        SpeakerStatusText.Text = $"Playing {cue}...";
        PlayCueForController(_activeController, cue, volPct, wavPath, isPreview: true);
    }

    private void PreviewGunshot_Click(object sender, RoutedEventArgs e) => PreviewCue(SpeakerCueKind.Gunshot);
    private void PreviewBowSnap_Click(object sender, RoutedEventArgs e) => PreviewCue(SpeakerCueKind.BowSnap);
    private void PreviewParryClang_Click(object sender, RoutedEventArgs e) => PreviewCue(SpeakerCueKind.ParryClang);
    private void PreviewHeavyImpact_Click(object sender, RoutedEventArgs e) => PreviewCue(SpeakerCueKind.HeavyImpact);
    private void PreviewReloadClick_Click(object sender, RoutedEventArgs e) => PreviewCue(SpeakerCueKind.ReloadClick);

    private void TestCustomWav_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose a .wav audio cue",
            Filter = "WAV audio (*.wav)|*.wav"
        };
        if (dialog.ShowDialog(this) == true)
        {
            PreviewCue(SpeakerCueKind.CustomWav, dialog.FileName);
        }
    }

    private void GlobalEngineToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded)
        {
            LogEvent(GlobalEngineToggle.IsChecked == true ? "Global Action Engine enabled." : "Global Action Engine paused.");
        }
    }

    private void ClearEventLog_Click(object sender, RoutedEventArgs e)
    {
        _eventLog.Clear();
        EventLogTextBox.Clear();
    }

    private void MinimizeWindow_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void MaximizeWindow_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseWindow_Click(object sender, RoutedEventArgs e) =>
        Close();

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        RootShellGrid.Margin = WindowState == WindowState.Maximized
            ? new Thickness(7)
            : new Thickness(0);
    }

    private void LogEvent(string message)
    {
        _eventLog.Add($"[{DateTime.Now:HH:mm:ss}] {message}");
        if (_eventLog.Count > 120)
        {
            _eventLog.RemoveAt(0);
        }

        EventLogTextBox.Text = string.Join(Environment.NewLine, _eventLog);
        EventLogTextBox.ScrollToEnd();
    }

    private static double AxisToPercent(short raw) =>
        Math.Clamp(raw / 32767.0 * 100.0, 0, 100);

    private void NavigateTo(string page, string title, string subtitle)
    {
        DashboardPanel.Visibility = page == "dashboard" ? Visibility.Visible : Visibility.Collapsed;
        ControllerPanel.Visibility = page == "controller" ? Visibility.Visible : Visibility.Collapsed;
        ProfilesPanel.Visibility = page == "profiles" ? Visibility.Visible : Visibility.Collapsed;
        StudioPanel.Visibility = page == "studio" ? Visibility.Visible : Visibility.Collapsed;
        SpeakerPanel.Visibility = page == "speaker" ? Visibility.Visible : Visibility.Collapsed;
        AboutPanel.Visibility = page == "about" ? Visibility.Visible : Visibility.Collapsed;

        PageTitleText.Text = title;
        PageSubtitleText.Text = subtitle;

        SetNavHighlight(NavDashboardBtn, page == "dashboard");
        SetNavHighlight(NavControllerBtn, page == "controller");
        SetNavHighlight(NavProfilesBtn, page == "profiles");
        SetNavHighlight(NavStudioBtn, page == "studio");
        SetNavHighlight(NavSpeakerBtn, page == "speaker");
        SetNavHighlight(NavAboutBtn, page == "about");
    }

    private void SetNavHighlight(Button button, bool active)
    {
        if (active)
        {
            button.Background = (Brush)Application.Current.Resources["NavActiveBg"];
            button.Foreground = (Brush)Application.Current.Resources["NavActiveFg"];
            button.BorderBrush = (Brush)Application.Current.Resources["NavActiveBg"];
        }
        else
        {
            button.Background = Brushes.Transparent;
            button.Foreground = (Brush)Application.Current.Resources["NavIdleFg"];
            button.BorderBrush = Brushes.Transparent;
        }
    }

    private void ThemeToggle_Click(object sender, RoutedEventArgs e)
    {
        ApplyTheme(isLightMode: ThemeToggleButton.IsChecked == true);
    }

    private void ApplyTheme(bool isLightMode)
    {
        _isLightMode = isLightMode;
        var res = Application.Current.Resources;

        static SolidColorBrush B(byte r, byte g, byte b) => new(Color.FromRgb(r, g, b));

        if (isLightMode)
        {
            // Light mode: white majority, black minority
            res["WindowBg"] = B(244, 244, 246);
            res["SidebarBg"] = B(255, 255, 255);
            res["Surface"] = B(255, 255, 255);
            res["SurfaceAlt"] = B(239, 239, 243);
            res["HeroBg"] = B(255, 255, 255);
            res["InputBg"] = B(245, 245, 248);
            res["BorderBrushSoft"] = B(216, 216, 224);
            res["TextPrimary"] = B(17, 17, 19);
            res["TextSecondary"] = B(92, 92, 104);
            res["Accent"] = B(17, 17, 19);
            res["AccentBlue"] = B(37, 99, 235);
            res["AccentGreen"] = B(22, 163, 74);
            res["AccentWarn"] = B(217, 119, 6);
            res["BtnBg"] = B(17, 17, 19);
            res["BtnFg"] = B(255, 255, 255);
            res["BtnBorder"] = B(17, 17, 19);
            res["BtnSecondaryBg"] = B(232, 232, 238);
            res["BtnSecondaryFg"] = B(17, 17, 19);
            res["BtnSecondaryBorder"] = B(204, 204, 214);
            res["NavActiveBg"] = B(17, 17, 19);
            res["NavActiveFg"] = B(255, 255, 255);
            res["NavIdleFg"] = B(64, 64, 74);
            res["LogFg"] = B(28, 28, 34);
            ThemeToggleButton.Content = "☾  Dark mode";
        }
        else
        {
            // Dark mode: black majority, white minority
            res["WindowBg"] = B(11, 11, 13);
            res["SidebarBg"] = B(16, 16, 19);
            res["Surface"] = B(22, 22, 26);
            res["SurfaceAlt"] = B(31, 31, 36);
            res["HeroBg"] = B(25, 25, 30);
            res["InputBg"] = B(14, 14, 17);
            res["BorderBrushSoft"] = B(44, 44, 52);
            res["TextPrimary"] = B(245, 245, 247);
            res["TextSecondary"] = B(154, 154, 166);
            res["Accent"] = B(245, 245, 247);
            res["AccentBlue"] = B(76, 141, 255);
            res["AccentGreen"] = B(92, 224, 154);
            res["AccentWarn"] = B(245, 184, 100);
            res["BtnBg"] = B(245, 245, 247);
            res["BtnFg"] = B(11, 11, 13);
            res["BtnBorder"] = B(245, 245, 247);
            res["BtnSecondaryBg"] = B(34, 34, 40);
            res["BtnSecondaryFg"] = B(245, 245, 247);
            res["BtnSecondaryBorder"] = B(58, 58, 68);
            res["NavActiveBg"] = B(245, 245, 247);
            res["NavActiveFg"] = B(11, 11, 13);
            res["NavIdleFg"] = B(200, 200, 210);
            res["LogFg"] = B(228, 228, 234);
            ThemeToggleButton.Content = "☀  Light mode";
        }

        // Refresh active sidebar nav highlight & battery colors for the new theme.
        SetNavHighlight(NavDashboardBtn, DashboardPanel.Visibility == Visibility.Visible);
        SetNavHighlight(NavControllerBtn, ControllerPanel.Visibility == Visibility.Visible);
        SetNavHighlight(NavProfilesBtn, ProfilesPanel.Visibility == Visibility.Visible);
        SetNavHighlight(NavStudioBtn, StudioPanel.Visibility == Visibility.Visible);
        SetNavHighlight(NavSpeakerBtn, SpeakerPanel.Visibility == Visibility.Visible);
        SetNavHighlight(NavAboutBtn, AboutPanel.Visibility == Visibility.Visible);
        UpdateBatteryDisplay();
    }

    private static ImageSource CreateDualSenseWindowIcon()
    {
        var group = new DrawingGroup();
        var body = Geometry.Parse("M 18,16 C 28,13 38,14 48,14 C 58,14 68,13 78,16 C 85,19 90,30 92,44 C 95,57 92,69 83,70 C 76,71 72,62 67,53 C 64,48 60,46 48,46 C 36,46 32,48 29,53 C 24,62 20,71 13,70 C 4,69 1,57 4,44 C 6,30 11,19 18,16 Z");
        var grip = Geometry.Parse("M 26,34 C 32,38 37,39 48,39 C 59,39 64,38 70,34 L 74,49 C 71,54 68,54 65,49 C 62,44 59,43 48,43 C 37,43 34,44 31,49 C 28,54 25,54 22,49 Z");
        var touchpad = Geometry.Parse("M 32,14 L 64,14 L 61,31 C 60.5,33 58,34 48,34 C 38,34 35.5,33 35,31 Z");

        group.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(244, 244, 247)), new Pen(new SolidColorBrush(Color.FromRgb(24, 24, 30)), 2.2), body));
        group.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(20, 20, 24)), null, grip));
        group.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(236, 236, 242)), new Pen(new SolidColorBrush(Color.FromRgb(76, 141, 255)), 2.4), touchpad));
        group.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(16, 16, 20)), null, new EllipseGeometry(new Point(32, 43), 6.2, 6.2)));
        group.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(16, 16, 20)), null, new EllipseGeometry(new Point(64, 43), 6.2, 6.2)));
        var img = new DrawingImage(group);
        img.Freeze();
        return img;
    }

    private void NavDashboard_Click(object sender, RoutedEventArgs e) =>
        NavigateTo("dashboard", "Dashboard", "Live DualSense USB/Bluetooth status, auto game detection, and global action engine.");
    private void NavController_Click(object sender, RoutedEventArgs e) =>
        NavigateTo("controller", "Controller Tester", "Inspect live buttons, sticks, triggers, touchpad swipe, adaptive triggers, vibration, and 3D gyro.");
    private void NavProfiles_Click(object sender, RoutedEventArgs e) =>
        NavigateTo("profiles", "Game Profiles & Actions", "Configure per-game triggers, vibration, speaker cues, and auto-detect .exe names.");
    private void NavStudio_Click(object sender, RoutedEventArgs e)
    {
        NavigateTo("studio", "Triggers & Haptics Studio", "Tune L2/R2 adaptive triggers, motor gain, lightbar RGB, and speaker volume live.");
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            PositionSpectrumThumb(LightbarSpectrumBar, LightbarThumb, _studioLightbarHex);
            PositionSpectrumThumb(DynamicColorBar, DynamicColorThumb, _selectedDynamicHex);
        });
    }
    private void NavSpeaker_Click(object sender, RoutedEventArgs e) =>
        NavigateTo("speaker", "Speaker & Audio Cues", "Preview synthesized in-game cues and check DualSense USB speaker availability.");
    private void NavAbout_Click(object sender, RoutedEventArgs e) =>
        NavigateTo("about", "Bluetooth & Architecture", "How DualSense works over Bluetooth vs USB and how DualSense Bridge handles both.");

    // ---------------- Controller Tester (ported from PS5 Simulator) ----------------

    private void UpdateControllerTesterDisplay(double leftTrigger, double rightTrigger)
    {
        foreach (var buttonState in ButtonStates)
        {
            buttonState.IsPressed = SDL.GetGamepadButton(_gamepad, buttonState.Button);
            _controllerModel?.SetButtonPressed(buttonState.Button, buttonState.IsPressed);
        }

        var leftX = NormalizeStick(SDL.GetGamepadAxis(_gamepad, SDL.GamepadAxis.LeftX));
        var leftY = NormalizeStick(SDL.GetGamepadAxis(_gamepad, SDL.GamepadAxis.LeftY));
        var rightX = NormalizeStick(SDL.GetGamepadAxis(_gamepad, SDL.GamepadAxis.RightX));
        var rightY = NormalizeStick(SDL.GetGamepadAxis(_gamepad, SDL.GamepadAxis.RightY));
        MoveStickDot(LeftStickDot, leftX, leftY);
        MoveStickDot(RightStickDot, rightX, rightY);
        _controllerModel?.SetStickPosition(true, leftX, leftY);
        _controllerModel?.SetStickPosition(false, rightX, rightY);
        LeftStickValue.Text = $"X {leftX:+0.00;-0.00;0.00}   Y {leftY:+0.00;-0.00;0.00}";
        RightStickValue.Text = $"X {rightX:+0.00;-0.00;0.00}   Y {rightY:+0.00;-0.00;0.00}";

        LeftTriggerBar.Value = leftTrigger;
        RightTriggerBar.Value = rightTrigger;
        _controllerModel?.SetTriggerTravel(true, leftTrigger / 100.0);
        _controllerModel?.SetTriggerTravel(false, rightTrigger / 100.0);
        LeftTriggerValue.Text = $"{leftTrigger:0}%";
        RightTriggerValue.Text = $"{rightTrigger:0}%";

        UpdateTouchpadDisplay();
        UpdateGyroscopeDisplay();
    }

    private void SetTesterInputUnavailable(string message)
    {
        ControllerStatus.Text = "Input service unavailable";
        ControllerDetail.Text = message;
        ConnectionDot.Fill = new SolidColorBrush(Color.FromRgb(237, 170, 87));
        ResetTesterInputDisplay();
        ResetTouchpadDisplay();
        ResetGyroscopeDisplay();
        TriggerEffectStatus.Text = "Connect a DualSense to try an effect.";
        _rumbleActive = false;
        _nextRumbleRefresh = DateTime.MinValue;
        RumbleToggleButton.Content = "Start vibration";
        RumbleStatus.Text = "Ready when a controller is connected.";
    }

    private void ResetTesterInputDisplay()
    {
        foreach (var buttonState in ButtonStates)
        {
            buttonState.IsPressed = false;
            _controllerModel?.SetButtonPressed(buttonState.Button, false);
        }

        MoveStickDot(LeftStickDot, 0, 0);
        MoveStickDot(RightStickDot, 0, 0);
        _controllerModel?.SetStickPosition(true, 0, 0);
        _controllerModel?.SetStickPosition(false, 0, 0);
        _controllerModel?.SetTriggerTravel(true, 0);
        _controllerModel?.SetTriggerTravel(false, 0);
        LeftStickValue.Text = "X 0.00   Y 0.00";
        RightStickValue.Text = "X 0.00   Y 0.00";
        LeftTriggerBar.Value = 0;
        RightTriggerBar.Value = 0;
        LeftTriggerValue.Text = "0%";
        RightTriggerValue.Text = "0%";
    }

    private void ApplyTriggerPreset_Click(object sender, RoutedEventArgs e)
    {
        var selectedItem = TriggerPresetCombo.SelectedItem as ComboBoxItem;
        if (!Enum.TryParse<TriggerEffectPreset>(selectedItem?.Tag?.ToString(), out var preset))
        {
            TriggerEffectStatus.Text = "Choose a trigger preset first.";
            return;
        }

        SendTriggerPreset(preset);
    }

    private void ClearTriggerEffects_Click(object sender, RoutedEventArgs e) =>
        SendTriggerPreset(TriggerEffectPreset.Off);

    private void SendTriggerPreset(TriggerEffectPreset preset)
    {
        if (_gamepad == IntPtr.Zero)
        {
            TriggerEffectStatus.Text = "Connect a DualSense before applying trigger effects.";
            return;
        }

        try
        {
            var sent = DualSenseEffects.ApplyTriggerPreset(_gamepad, preset);
            TriggerEffectStatus.Text = sent
                ? preset == TriggerEffectPreset.Off
                    ? "Both trigger effects cleared."
                    : $"{preset} sent to L2 and R2. Clear it before closing if needed."
                : $"This connection rejected the trigger effect: {SDL.GetError()}";
            LogEvent($"[Tester] Trigger preset {preset}: {(sent ? "applied" : SDL.GetError())}");
        }
        catch (Exception exception)
        {
            TriggerEffectStatus.Text = $"Trigger effect failed: {exception.Message}";
        }
    }

    private void ToggleRumble_Click(object sender, RoutedEventArgs e)
    {
        if (_gamepad == IntPtr.Zero)
        {
            RumbleStatus.Text = "Connect a DualSense before starting vibration.";
            return;
        }

        if (_rumbleActive)
        {
            StopContinuousRumble();
            return;
        }

        try
        {
            if (!SDL.RumbleGamepad(_gamepad, 0xBFFF, 0xBFFF, RumbleLeaseDurationMs))
            {
                RumbleStatus.Text = $"Vibration is unavailable: {SDL.GetError()}";
                return;
            }

            _rumbleActive = true;
            _nextRumbleRefresh = DateTime.UtcNow.Add(RumbleRefreshInterval);
            RumbleToggleButton.Content = "Stop vibration";
            RumbleStatus.Text = "Vibration is running. Press Stop vibration to end it.";
        }
        catch (Exception exception)
        {
            RumbleStatus.Text = $"Vibration failed: {exception.Message}";
        }
    }

    private void RefreshContinuousRumble()
    {
        if (!_rumbleActive || _gamepad == IntPtr.Zero || DateTime.UtcNow < _nextRumbleRefresh)
        {
            return;
        }

        if (SDL.RumbleGamepad(_gamepad, 0xBFFF, 0xBFFF, RumbleLeaseDurationMs))
        {
            _nextRumbleRefresh = DateTime.UtcNow.Add(RumbleRefreshInterval);
            return;
        }

        _rumbleActive = false;
        _nextRumbleRefresh = DateTime.MinValue;
        RumbleToggleButton.Content = "Start vibration";
        RumbleStatus.Text = $"Vibration stopped unexpectedly: {SDL.GetError()}";
    }

    private void StopContinuousRumble()
    {
        if (_gamepad == IntPtr.Zero)
        {
            _rumbleActive = false;
            RumbleToggleButton.Content = "Start vibration";
            RumbleStatus.Text = "No controller is connected.";
            return;
        }

        try
        {
            if (!SDL.RumbleGamepad(_gamepad, 0, 0, 0))
            {
                RumbleStatus.Text = $"Could not stop vibration: {SDL.GetError()}";
                return;
            }

            _rumbleActive = false;
            _nextRumbleRefresh = DateTime.MinValue;
            RumbleToggleButton.Content = "Start vibration";
            RumbleStatus.Text = "Vibration stopped.";
        }
        catch (Exception exception)
        {
            RumbleStatus.Text = $"Could not stop vibration: {exception.Message}";
        }
    }

    private void UpdateTouchpadDisplay()
    {
        if (SDL.GetNumGamepadTouchpads(_gamepad) == 0
            || !SDL.GetGamepadTouchpadFinger(_gamepad, 0, 0, out var isDown, out var x, out var y, out var pressure))
        {
            return;
        }

        if (isDown)
        {
            if (!_touchpadWasDown)
            {
                _touchStartX = x;
                _touchStartY = y;
                _touchTrail.Clear();
                _touchpadWasDown = true;
            }

            _lastTouchX = x;
            _lastTouchY = y;
            var width = TouchpadCanvas.ActualWidth > 0 ? TouchpadCanvas.ActualWidth : 440;
            var height = TouchpadCanvas.ActualHeight > 0 ? TouchpadCanvas.ActualHeight : 180;
            var point = new Point(x * width, y * height);
            if (_touchTrail.Count == 0 || Math.Abs(point.X - _touchTrail.Last().X) + Math.Abs(point.Y - _touchTrail.Last().Y) > 2)
            {
                _touchTrail.Enqueue(point);
                while (_touchTrail.Count > 22)
                {
                    _touchTrail.Dequeue();
                }
            }

            TouchpadTrail.Points = new PointCollection(_touchTrail);
            Canvas.SetLeft(TouchpadGlow, point.X - TouchpadGlow.Width / 2);
            Canvas.SetTop(TouchpadGlow, point.Y - TouchpadGlow.Height / 2);
            TouchpadGlow.Opacity = 0.35 + Math.Clamp(pressure, 0, 1) * 0.6;
            TouchpadEmptyText.Opacity = 0;
            TouchpadState.Text = $"Touch at {x:P0}, {y:P0} · pressure {pressure:0.00}";
            return;
        }

        if (_touchpadWasDown)
        {
            var deltaX = _lastTouchX - _touchStartX;
            var deltaY = _lastTouchY - _touchStartY;
            if (Math.Max(Math.Abs(deltaX), Math.Abs(deltaY)) >= 0.12)
            {
                var direction = Math.Abs(deltaX) >= Math.Abs(deltaY)
                    ? deltaX < 0 ? "Left" : "Right"
                    : deltaY < 0 ? "Up" : "Down";
                TouchpadState.Text = $"{direction} swipe detected";
            }
            else
            {
                TouchpadState.Text = "Touchpad tap detected";
            }

            _touchpadWasDown = false;
            _touchEndedAt = DateTime.UtcNow;
            TouchpadGlow.Opacity = 0.38;
        }
        else if (DateTime.UtcNow - _touchEndedAt > TimeSpan.FromMilliseconds(700))
        {
            TouchpadTrail.Points = new PointCollection();
            TouchpadGlow.Opacity = 0;
            TouchpadEmptyText.Opacity = 1;
            TouchpadState.Text = "Swipe across the controller touchpad.";
        }
    }

    private void UpdateGyroscopeDisplay()
    {
        if (!_gyroEnabled || !SDL.GetGamepadSensorData(_gamepad, SDL.SensorType.Gyro, _gyroData, 3))
        {
            return;
        }

        var now = DateTime.UtcNow;
        var elapsed = _lastMotionSample == DateTime.MinValue
            ? 1.0 / 60.0
            : Math.Clamp((now - _lastMotionSample).TotalSeconds, 0.001, 0.05);
        _lastMotionSample = now;

        var predictedPitch = _pitchAngle + _gyroData[0] * elapsed * RadiansToDegrees;
        var predictedYaw = _yawAngle + _gyroData[1] * elapsed * RadiansToDegrees;
        var predictedRoll = _rollAngle + _gyroData[2] * elapsed * RadiansToDegrees;

        if (_accelerometerEnabled && SDL.GetGamepadSensorData(_gamepad, SDL.SensorType.Accel, _accelerationData, 3))
        {
            var accelerationBlend = _accelerationFilterInitialized ? 1 - Math.Exp(-elapsed * 12) : 1;
            for (var axis = 0; axis < 3; axis++)
            {
                _filteredAcceleration[axis] += (float)((_accelerationData[axis] - _filteredAcceleration[axis]) * accelerationBlend);
            }

            _accelerationFilterInitialized = true;
            var accelerationMagnitude = Math.Sqrt(
                _filteredAcceleration[0] * _filteredAcceleration[0]
                + _filteredAcceleration[1] * _filteredAcceleration[1]
                + _filteredAcceleration[2] * _filteredAcceleration[2]);

            if (accelerationMagnitude is > 7.0 and < 12.5)
            {
                // SDL's gamepad axes use +Y as up, so Z corrects pitch and X corrects roll.
                var accelerationPitch = Math.Atan2(-_filteredAcceleration[2], _filteredAcceleration[1]) * RadiansToDegrees;
                var accelerationRoll = Math.Atan2(_filteredAcceleration[0], _filteredAcceleration[1]) * RadiansToDegrees;

                if (!_gravityReferenceSet)
                {
                    _gravityReferencePitch = accelerationPitch;
                    _gravityReferenceRoll = accelerationRoll;
                    _gravityReferenceSet = true;
                }

                var stablePitch = NormalizeAngle(accelerationPitch - _gravityReferencePitch);
                var stableRoll = NormalizeAngle(accelerationRoll - _gravityReferenceRoll);
                var gyroWeight = Math.Pow(0.965, elapsed * 60.0);
                predictedPitch = gyroWeight * predictedPitch + (1 - gyroWeight) * stablePitch;
                predictedRoll = gyroWeight * predictedRoll + (1 - gyroWeight) * stableRoll;
            }
        }

        _pitchAngle = Math.Clamp(predictedPitch, -70, 70);
        _yawAngle = Math.Clamp(predictedYaw, -65, 65);
        _rollAngle = Math.Clamp(predictedRoll, -70, 70);
        ApplyControllerRotation();

        GyroXValue.Text = $"Pitch  {_pitchAngle:+0.0;-0.0;0.0}°";
        GyroYValue.Text = $"Yaw  {_yawAngle:+0.0;-0.0;0.0}°";
        GyroZValue.Text = $"Roll  {_rollAngle:+0.0;-0.0;0.0}°";
        GyroXBar.Value = Math.Clamp(Math.Abs(_pitchAngle) / 70.0 * 100, 0, 100);
        GyroYBar.Value = Math.Clamp(Math.Abs(_yawAngle) / 65.0 * 100, 0, 100);
        GyroZBar.Value = Math.Clamp(Math.Abs(_rollAngle) / 70.0 * 100, 0, 100);
    }

    private void ControllerZoomSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ControllerCamera is null)
        {
            return;
        }

        var distance = 6.2 - 3.2 * (e.NewValue / 100.0);
        ControllerCamera.Position = new Point3D(0, 0, distance);
        ControllerCamera.LookDirection = new Vector3D(0, 0, -distance);
    }

    private void ControllerViewport_TouchDown(object sender, TouchEventArgs e)
    {
        if (!_freeOrbitEnabled)
        {
            return;
        }

        _controllerTouchPoints[e.TouchDevice.Id] = e.GetTouchPoint(ControllerViewport).Position;
        ControllerViewport.CaptureTouch(e.TouchDevice);
        _twoFingerOrbitActive = _controllerTouchPoints.Count == 2;
        if (_twoFingerOrbitActive)
        {
            _lastOrbitCenter = GetTouchCenter();
        }

        e.Handled = true;
    }

    private void ControllerViewport_TouchMove(object sender, TouchEventArgs e)
    {
        if (!_controllerTouchPoints.ContainsKey(e.TouchDevice.Id))
        {
            return;
        }

        _controllerTouchPoints[e.TouchDevice.Id] = e.GetTouchPoint(ControllerViewport).Position;
        if (_twoFingerOrbitActive && _controllerTouchPoints.Count == 2)
        {
            var center = GetTouchCenter();
            ApplyOrbitDelta(center - _lastOrbitCenter);
            _lastOrbitCenter = center;
        }

        e.Handled = true;
    }

    private void ControllerViewport_TouchUp(object sender, TouchEventArgs e)
    {
        _controllerTouchPoints.Remove(e.TouchDevice.Id);
        ControllerViewport.ReleaseTouchCapture(e.TouchDevice);
        _twoFingerOrbitActive = _controllerTouchPoints.Count == 2;
        if (_twoFingerOrbitActive)
        {
            _lastOrbitCenter = GetTouchCenter();
        }

        e.Handled = true;
    }

    private void ControllerViewport_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_freeOrbitEnabled)
        {
            return;
        }

        _mouseOrbitDragging = true;
        _lastMouseOrbitPoint = e.GetPosition(ControllerViewport);
        ControllerViewport.CaptureMouse();
        e.Handled = true;
    }

    private void ControllerViewport_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_mouseOrbitDragging || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var point = e.GetPosition(ControllerViewport);
        ApplyOrbitDelta(point - _lastMouseOrbitPoint);
        _lastMouseOrbitPoint = point;
        e.Handled = true;
    }

    private void ControllerViewport_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_mouseOrbitDragging)
        {
            return;
        }

        _mouseOrbitDragging = false;
        ControllerViewport.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void FreeOrbitToggle_Click(object sender, RoutedEventArgs e)
    {
        _freeOrbitEnabled = FreeOrbitToggle.IsChecked == true;
        FreeOrbitToggle.Content = _freeOrbitEnabled ? "Free orbit: On" : "Free orbit: Off";
        if (!_freeOrbitEnabled)
        {
            _controllerTouchPoints.Clear();
            _twoFingerOrbitActive = false;
            _mouseOrbitDragging = false;
            ControllerViewport.ReleaseMouseCapture();
        }
    }

    private Point GetTouchCenter()
    {
        var touches = _controllerTouchPoints.Values.ToArray();
        return new Point(touches.Average(point => point.X), touches.Average(point => point.Y));
    }

    private void ApplyOrbitDelta(Vector delta)
    {
        _orbitYawOffset = NormalizeAngle(_orbitYawOffset + delta.X * 0.42);
        _orbitPitchOffset = Math.Clamp(_orbitPitchOffset - delta.Y * 0.42, -180, 180);
        ApplyControllerRotation();
    }

    private void ApplyControllerRotation()
    {
        _pitchRotation.Angle = _pitchAngle + _orbitPitchOffset;
        _yawRotation.Angle = _yawAngle + _orbitYawOffset;
        _rollRotation.Angle = _rollAngle;
    }

    private void RecenterController_Click(object sender, RoutedEventArgs e)
    {
        _pitchAngle = 0;
        _yawAngle = 0;
        _rollAngle = 0;
        _orbitPitchOffset = 0;
        _orbitYawOffset = 0;
        ApplyControllerRotation();
        _lastMotionSample = DateTime.UtcNow;

        if (_accelerometerEnabled
            && _gamepad != IntPtr.Zero
            && SDL.GetGamepadSensorData(_gamepad, SDL.SensorType.Accel, _accelerationData, 3)
            && GetGravityAngles(_accelerationData, out _gravityReferencePitch, out _gravityReferenceRoll))
        {
            Array.Copy(_accelerationData, _filteredAcceleration, _accelerationData.Length);
            _accelerationFilterInitialized = true;
            _gravityReferenceSet = true;
        }
        else
        {
            _gravityReferenceSet = false;
        }

        GyroXValue.Text = "Pitch  0.0°";
        GyroYValue.Text = "Yaw  0.0°";
        GyroZValue.Text = "Roll  0.0°";
        GyroXBar.Value = 0;
        GyroYBar.Value = 0;
        GyroZBar.Value = 0;
        GyroStatus.Text = _gyroEnabled ? "3D view recentered to the current controller position." : "Connect a controller to recenter the 3D view.";
    }

    private void ResetTouchpadDisplay()
    {
        _touchTrail.Clear();
        _touchpadWasDown = false;
        TouchpadTrail.Points = new PointCollection();
        TouchpadGlow.Opacity = 0;
        TouchpadEmptyText.Opacity = 1;
        TouchpadState.Text = "Waiting for a swipe";
    }

    private void ResetGyroscopeDisplay()
    {
        Array.Clear(_gyroData);
        Array.Clear(_accelerationData);
        Array.Clear(_filteredAcceleration);
        _accelerationFilterInitialized = false;
        _gravityReferenceSet = false;
        _gravityReferencePitch = 0;
        _gravityReferenceRoll = 0;
        _pitchAngle = 0;
        _yawAngle = 0;
        _rollAngle = 0;
        _orbitPitchOffset = 0;
        _orbitYawOffset = 0;
        _controllerTouchPoints.Clear();
        _twoFingerOrbitActive = false;
        _lastMotionSample = DateTime.MinValue;
        ApplyControllerRotation();
        GyroXValue.Text = "Pitch  0.0°";
        GyroYValue.Text = "Yaw  0.0°";
        GyroZValue.Text = "Roll  0.0°";
        GyroXBar.Value = 0;
        GyroYBar.Value = 0;
        GyroZBar.Value = 0;
        GyroStatus.Text = "Waiting for controller sensor data";
    }

    private static double NormalizeAngle(double angle)
    {
        while (angle > 180)
        {
            angle -= 360;
        }

        while (angle < -180)
        {
            angle += 360;
        }

        return angle;
    }

    private static bool GetGravityAngles(float[] acceleration, out double pitch, out double roll)
    {
        var magnitude = Math.Sqrt(
            acceleration[0] * acceleration[0]
            + acceleration[1] * acceleration[1]
            + acceleration[2] * acceleration[2]);
        if (magnitude is < 7.0 or > 12.5)
        {
            pitch = 0;
            roll = 0;
            return false;
        }

        pitch = Math.Atan2(-acceleration[2], acceleration[1]) * RadiansToDegrees;
        roll = Math.Atan2(acceleration[0], acceleration[1]) * RadiansToDegrees;
        return true;
    }

    private void ResetBatteryDisplay()
    {
        var mutedBrush = new SolidColorBrush(Color.FromRgb(147, 160, 184));
        BatteryPercentText.Text = "—%";
        BatteryStateDetailText.Text = "Connect a DualSense";
        BatteryBadgeText.Text = "—";
        BatteryBadgeText.Foreground = mutedBrush;
        BatteryBadgeBorder.Background = new SolidColorBrush(Color.FromRgb(29, 40, 61));
        BatteryLevelBar.Value = 0;
        BatteryLevelBar.Foreground = new SolidColorBrush(Color.FromRgb(234, 240, 250));
        UpdateBatteryIcon(hasPercent: false, percent: 0, isCharging: false, color: Color.FromRgb(147, 160, 184), outlineColor: Color.FromRgb(147, 160, 184));
        SidebarBatteryText.Text = "Battery: —";
        SidebarBatteryText.Foreground = mutedBrush;
        DashBatteryText.Text = "Battery: —";
        DashBatteryText.Foreground = mutedBrush;
    }

    private void UpdateBatteryIcon(bool hasPercent, int percent, bool isCharging, Color color, Color outlineColor)
    {
        var fraction = hasPercent ? Math.Clamp(percent / 100.0, 0.0, 1.0) : 0.0;
        var fillBrush = new SolidColorBrush(color);
        var outlineBrush = new SolidColorBrush(outlineColor);

        // Main Controller Tester battery icon (30×16 outer, 1.5 border + 1.5 padding → 24px inner max width)
        BatteryIconFill.Width = Math.Round(fraction * 24.0, 1);
        BatteryIconFill.Background = fillBrush;
        BatteryIconOutline.BorderBrush = outlineBrush;
        BatteryIconNub.Background = outlineBrush;
        BatteryIconBolt.Visibility = isCharging ? Visibility.Visible : Visibility.Collapsed;

        // Compact Sidebar battery icon (18×10 outer, 1 border + 1 padding → 14px inner max width)
        SidebarBatteryFill.Width = Math.Round(fraction * 14.0, 1);
        SidebarBatteryFill.Background = fillBrush;
        SidebarBatteryOutline.BorderBrush = outlineBrush;
        SidebarBatteryNub.Background = outlineBrush;
        SidebarBatteryBolt.Visibility = isCharging ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateBatteryDisplay()
    {
        if (_gamepad == IntPtr.Zero)
        {
            ResetBatteryDisplay();
            return;
        }

        var state = SDL.GetGamepadPowerInfo(_gamepad, out var percent);
        var hasPercent = percent is >= 0 and <= 100;
        if (state == SDL.PowerState.Charged && !hasPercent)
        {
            percent = 100;
            hasPercent = true;
        }

        var pctLabel = hasPercent ? $"{percent}%" : "—%";
        var isCharging = state == SDL.PowerState.Charging;

        // Phone-style icon color rules: 90–100% green, <= 20% red, normal white (dark mode) / black (light mode).
        var normalFg = _isLightMode ? Color.FromRgb(17, 17, 19) : Color.FromRgb(245, 245, 247);
        var mutedFg = _isLightMode ? Color.FromRgb(110, 110, 122) : Color.FromRgb(154, 154, 166);
        var iconColor = hasPercent switch
        {
            true when percent >= 90 => _isLightMode ? Color.FromRgb(22, 163, 74) : Color.FromRgb(92, 224, 154),
            true when percent <= 20 => Color.FromRgb(239, 68, 68),
            true => normalFg,
            _ => mutedFg
        };
        var outlineColor = hasPercent && percent <= 20
            ? Color.FromRgb(239, 68, 68)
            : _isLightMode ? Color.FromRgb(50, 50, 58) : Color.FromRgb(210, 220, 238);

        string badge;
        string detail;
        Color badgeTextColor;
        Color badgeBg;

        switch (state)
        {
            case SDL.PowerState.Charging:
                badge = "CHARGING";
                detail = hasPercent && percent >= 95 ? "Almost full · USB power" : "Plugged in & charging";
                badgeTextColor = iconColor;
                badgeBg = _isLightMode ? Color.FromRgb(232, 232, 238) : Color.FromRgb(34, 34, 42);
                _lowBatteryWarned = false;
                break;
            case SDL.PowerState.Charged:
                badge = "FULL";
                detail = "Battery fully charged";
                iconColor = _isLightMode ? Color.FromRgb(22, 163, 74) : Color.FromRgb(92, 224, 154);
                badgeTextColor = iconColor;
                badgeBg = _isLightMode ? Color.FromRgb(220, 252, 231) : Color.FromRgb(26, 56, 40);
                _lowBatteryWarned = false;
                break;
            case SDL.PowerState.OnBattery:
                if (hasPercent && percent <= 20)
                {
                    badge = "LOW";
                    detail = "Low battery — plug in USB-C";
                    badgeTextColor = iconColor;
                    badgeBg = _isLightMode ? Color.FromRgb(254, 226, 226) : Color.FromRgb(64, 26, 30);
                    if (!_lowBatteryWarned)
                    {
                        _lowBatteryWarned = true;
                        LogEvent($"[Power] DualSense battery is low ({percent}%). Connect USB-C to charge.");
                    }
                }
                else if (hasPercent && percent >= 90)
                {
                    badge = "BATTERY";
                    detail = "Running on battery";
                    badgeTextColor = iconColor;
                    badgeBg = _isLightMode ? Color.FromRgb(220, 252, 231) : Color.FromRgb(26, 56, 40);
                    _lowBatteryWarned = false;
                }
                else
                {
                    badge = "BATTERY";
                    detail = "Running on battery";
                    badgeTextColor = iconColor;
                    badgeBg = _isLightMode ? Color.FromRgb(232, 232, 238) : Color.FromRgb(34, 34, 42);
                    _lowBatteryWarned = false;
                }
                break;
            case SDL.PowerState.NoBattery:
                badge = "WIRED";
                detail = "External USB power";
                badgeTextColor = normalFg;
                badgeBg = _isLightMode ? Color.FromRgb(232, 232, 238) : Color.FromRgb(34, 34, 42);
                break;
            default:
                badge = "UNKNOWN";
                detail = "Power status unavailable";
                badgeTextColor = mutedFg;
                badgeBg = _isLightMode ? Color.FromRgb(232, 232, 238) : Color.FromRgb(34, 34, 42);
                break;
        }

        var iconBrush = new SolidColorBrush(iconColor);
        var badgeBrush = new SolidColorBrush(badgeTextColor);
        BatteryPercentText.Text = pctLabel;
        BatteryPercentText.Foreground = iconBrush;
        BatteryStateDetailText.Text = detail;
        BatteryBadgeText.Text = badge;
        BatteryBadgeText.Foreground = badgeBrush;
        BatteryBadgeBorder.Background = new SolidColorBrush(badgeBg);
        BatteryLevelBar.Value = hasPercent ? percent : 0;
        BatteryLevelBar.Foreground = iconBrush;
        UpdateBatteryIcon(hasPercent, percent, isCharging, iconColor, outlineColor);

        var summary = state switch
        {
            SDL.PowerState.Charging => $"Battery: {pctLabel} · Charging",
            SDL.PowerState.Charged => $"Battery: {pctLabel} · Full",
            SDL.PowerState.OnBattery => hasPercent && percent <= 20
                ? $"Battery: {pctLabel} · Low"
                : $"Battery: {pctLabel} · On battery",
            SDL.PowerState.NoBattery => "Power: Wired (no battery)",
            _ => "Battery: Unknown"
        };

        SidebarBatteryText.Text = summary;
        SidebarBatteryText.Foreground = iconBrush;
        DashBatteryText.Text = summary;
        DashBatteryText.Foreground = iconBrush;
    }

    private static double NormalizeStick(short value) =>
        value < 0 ? value / 32768.0 : value / 32767.0;

    // ---------------- Draggable Lightbar & Dynamic Button Lighting ----------------

    private void LightbarSpectrumBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _draggingLightbar = true;
        LightbarSpectrumBar.CaptureMouse();
        UpdateLightbarFromPointer(e.GetPosition(LightbarSpectrumBar).X);
        e.Handled = true;
    }

    private void LightbarSpectrumBar_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_draggingLightbar || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        UpdateLightbarFromPointer(e.GetPosition(LightbarSpectrumBar).X);
    }

    private void LightbarSpectrumBar_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_draggingLightbar)
        {
            return;
        }

        _draggingLightbar = false;
        LightbarSpectrumBar.ReleaseMouseCapture();
        SetStudioLightbarHex(_studioLightbarHex, sendLive: true);
    }

    private void UpdateLightbarFromPointer(double x)
    {
        var width = Math.Max(1.0, LightbarSpectrumBar.ActualWidth);
        var ratio = Math.Clamp(x / width, 0.0, 1.0);
        var hex = ColorToHex(HsvToColor(ratio * 360.0, 1.0, 1.0));
        SetStudioLightbarHex(hex, sendLive: true, thumbRatio: ratio);
    }

    private void SetLightbarWhite_Click(object sender, RoutedEventArgs e) =>
        SetStudioLightbarHex("#FFFFFF", sendLive: true);

    private void SetStudioLightbarHex(string? hex, bool sendLive, double? thumbRatio = null)
    {
        var rgb = DualSenseReportBuilder.ParseHexColor(hex);
        var color = Color.FromRgb(rgb.R, rgb.G, rgb.B);
        _studioLightbarHex = ColorToHex(color);
        LightbarHexLabel.Text = _studioLightbarHex;
        LightbarPreviewSwatch.Background = new SolidColorBrush(color);
        LightbarPreviewGlow.Color = color;
        PositionSpectrumThumb(LightbarSpectrumBar, LightbarThumb, _studioLightbarHex, thumbRatio);

        if (sendLive && _gamepad != IntPtr.Zero)
        {
            var now = DateTime.UtcNow;
            if ((now - _lastLiveLightSent).TotalMilliseconds >= 28 || !_draggingLightbar)
            {
                _lastLiveLightSent = now;
                ApplyLightbarOnly(_studioLightbarHex);
            }
        }
    }

    private void DynamicButtonCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded)
        {
            SyncDynamicColorBarToSelectedButton();
        }
    }

    private void SyncDynamicColorBarToSelectedButton()
    {
        var trigger = GetSelectedDynamicTrigger();
        var hex = _activeProfile.DynamicButtonLightColors.TryGetValue(trigger, out var saved)
            ? saved
            : _selectedDynamicHex;
        SetSelectedDynamicColor(hex);
    }

    private void DynamicColorBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _draggingDynamicColor = true;
        DynamicColorBar.CaptureMouse();
        UpdateDynamicColorFromPointer(e.GetPosition(DynamicColorBar).X);
        e.Handled = true;
    }

    private void DynamicColorBar_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_draggingDynamicColor || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        UpdateDynamicColorFromPointer(e.GetPosition(DynamicColorBar).X);
    }

    private void DynamicColorBar_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_draggingDynamicColor)
        {
            return;
        }

        _draggingDynamicColor = false;
        DynamicColorBar.ReleaseMouseCapture();
    }

    private void UpdateDynamicColorFromPointer(double x)
    {
        var width = Math.Max(1.0, DynamicColorBar.ActualWidth);
        var ratio = Math.Clamp(x / width, 0.0, 1.0);
        var hex = ColorToHex(HsvToColor(ratio * 360.0, 1.0, 1.0));
        SetSelectedDynamicColor(hex, thumbRatio: ratio);
        if (_gamepad != IntPtr.Zero && (DateTime.UtcNow - _lastLiveLightSent).TotalMilliseconds >= 32)
        {
            _lastLiveLightSent = DateTime.UtcNow;
            ApplyLightbarOnly(hex);
        }
    }

    private void SetSelectedDynamicColor(string hex, double? thumbRatio = null)
    {
        var rgb = DualSenseReportBuilder.ParseHexColor(hex);
        var color = Color.FromRgb(rgb.R, rgb.G, rgb.B);
        _selectedDynamicHex = ColorToHex(color);
        DynamicColorHexLabel.Text = _selectedDynamicHex;
        DynamicColorSwatch.Background = new SolidColorBrush(color);
        PositionSpectrumThumb(DynamicColorBar, DynamicColorThumb, _selectedDynamicHex, thumbRatio);
    }

    private void SaveDynamicButtonColor_Click(object sender, RoutedEventArgs e)
    {
        var trigger = GetSelectedDynamicTrigger();
        _activeProfile.DynamicButtonLightColors[trigger] = _selectedDynamicHex;
        _activeProfile.EnableDynamicButtonLighting = true;
        ProfileStore.Save(_profiles);
        RefreshDynamicColorBadges();
        DynamicLightingStatusText.Text = $"Saved {FormatTriggerName(trigger)} → {_selectedDynamicHex}.";
        LogEvent($"[Lighting] {FormatTriggerName(trigger)} set to {_selectedDynamicHex}.");
    }

    private void TestDynamicButtonColor_Click(object sender, RoutedEventArgs e)
    {
        if (_gamepad == IntPtr.Zero)
        {
            DynamicLightingStatusText.Text = "Connect a DualSense first to preview the glow.";
            return;
        }

        if (_activeController is not null)
        {
            _activeController.FlashActive = true;
            _activeController.FlashExpiresAt = DateTime.UtcNow.AddMilliseconds(300);
            ApplyLightbarOnlyToController(_activeController, _selectedDynamicHex);
            DynamicLightingStatusText.Text = $"Previewing {_selectedDynamicHex} on P{_activeController.SlotNumber}.";
        }
    }

    private void RemoveDynamicButtonColor_Click(object sender, RoutedEventArgs e)
    {
        var trigger = GetSelectedDynamicTrigger();
        if (_activeProfile.DynamicButtonLightColors.Remove(trigger))
        {
            ProfileStore.Save(_profiles);
            RefreshDynamicColorBadges();
            DynamicLightingStatusText.Text = $"Removed custom color for {FormatTriggerName(trigger)}.";
        }
    }

    private void ClearDynamicButtonColors_Click(object sender, RoutedEventArgs e)
    {
        _activeProfile.DynamicButtonLightColors.Clear();
        _activeDynamicLightHex = null;
        ProfileStore.Save(_profiles);
        RestoreBaseOrRainbowLight();
        RefreshDynamicColorBadges();
        DynamicLightingStatusText.Text = "Cleared all custom button colors.";
    }

    private void RefreshDynamicColorBadges()
    {
        _dynamicColorBadges.Clear();
        foreach (var pair in _activeProfile.DynamicButtonLightColors.OrderBy(p => p.Key))
        {
            var rgb = DualSenseReportBuilder.ParseHexColor(pair.Value);
            var brush = new SolidColorBrush(Color.FromRgb(rgb.R, rgb.G, rgb.B));
            _dynamicColorBadges.Add(new DynamicColorBadge($"{FormatTriggerName(pair.Key)} · {pair.Value}", brush));
        }

        if (_dynamicColorBadges.Count == 0)
        {
            DynamicLightingStatusText.Text = "No custom button colors assigned yet.";
        }
    }

    private ControllerInputTrigger GetSelectedDynamicTrigger()
    {
        if (DynamicButtonCombo.SelectedItem is ComboBoxItem { Tag: string tag }
            && Enum.TryParse<ControllerInputTrigger>(tag, out var parsed))
        {
            return parsed;
        }

        return ControllerInputTrigger.CrossPress;
    }

    private static string FormatTriggerName(ControllerInputTrigger trigger) => trigger switch
    {
        ControllerInputTrigger.CrossPress => "× Cross",
        ControllerInputTrigger.CirclePress => "○ Circle",
        ControllerInputTrigger.SquarePress => "□ Square",
        ControllerInputTrigger.TrianglePress => "△ Triangle",
        ControllerInputTrigger.L1Press => "L1",
        ControllerInputTrigger.R1Press => "R1",
        ControllerInputTrigger.L2Hold => "L2",
        ControllerInputTrigger.R2Press => "R2",
        ControllerInputTrigger.L3Press => "L3",
        ControllerInputTrigger.R3Press => "R3",
        ControllerInputTrigger.DpadUpPress => "D-Up",
        ControllerInputTrigger.DpadDownPress => "D-Down",
        ControllerInputTrigger.DpadLeftPress => "D-Left",
        ControllerInputTrigger.DpadRightPress => "D-Right",
        _ => trigger.ToString()
    };

    private static void PositionSpectrumThumb(Border bar, Border thumb, string hex, double? ratioOverride = null)
    {
        var width = bar.ActualWidth > 0 ? bar.ActualWidth : 300;
        var ratio = ratioOverride ?? HueFromHex(hex) / 360.0;
        var left = Math.Clamp(ratio * width - thumb.Width / 2.0, -2.0, Math.Max(0.0, width - thumb.Width + 2.0));
        Canvas.SetLeft(thumb, left);
    }

    private static double HueFromHex(string hex)
    {
        var (r8, g8, b8) = DualSenseReportBuilder.ParseHexColor(hex);
        double r = r8 / 255.0, g = g8 / 255.0, b = b8 / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;
        if (delta < 1e-5)
        {
            return 0.6;
        }

        double hue;
        if (Math.Abs(max - r) < 1e-5) hue = ((g - b) / delta) % 6.0;
        else if (Math.Abs(max - g) < 1e-5) hue = (b - r) / delta + 2.0;
        else hue = (r - g) / delta + 4.0;
        hue *= 60.0;
        return hue < 0 ? hue + 360.0 : hue;
    }

    private static Color HsvToColor(double hue, double saturation, double value)
    {
        hue = ((hue % 360.0) + 360.0) % 360.0;
        var c = value * saturation;
        var x = c * (1.0 - Math.Abs((hue / 60.0) % 2.0 - 1.0));
        var m = value - c;
        double r, g, b;
        if (hue < 60) (r, g, b) = (c, x, 0);
        else if (hue < 120) (r, g, b) = (x, c, 0);
        else if (hue < 180) (r, g, b) = (0, c, x);
        else if (hue < 240) (r, g, b) = (0, x, c);
        else if (hue < 300) (r, g, b) = (x, 0, c);
        else (r, g, b) = (c, 0, x);
        return Color.FromRgb(
            (byte)Math.Clamp((int)Math.Round((r + m) * 255.0), 0, 255),
            (byte)Math.Clamp((int)Math.Round((g + m) * 255.0), 0, 255),
            (byte)Math.Clamp((int)Math.Round((b + m) * 255.0), 0, 255));
    }

    private static string ColorToHex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    private static void MoveStickDot(System.Windows.Shapes.Ellipse dot, double x, double y)
    {
        const double center = 60;
        const double travel = 43;
        Canvas.SetLeft(dot, center + Math.Clamp(x, -1, 1) * travel - dot.Width / 2);
        Canvas.SetTop(dot, center + Math.Clamp(y, -1, 1) * travel - dot.Height / 2);
    }
}
