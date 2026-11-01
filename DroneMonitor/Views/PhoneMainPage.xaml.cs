using Plugin.BLE.Abstractions.Contracts;
using Microsoft.Maui.ApplicationModel;

namespace DroneMonitor.Views;

// スマホ横向きの画面（Android）。状態の 1 行、Flight / Monitor / Gains / Log のタブ
public partial class PhoneMainPage : ContentPage
{
    private BleService? _bleService;
    private Func<Task>? _toggleConnection;
    private readonly AttitudeDrawable _attitude = new();
    private bool _locked;
    private uint _lastOverrun;

    private static readonly string[] ControlModeNames = { "None", "MIMO", "PID" };

    public PhoneMainPage()
    {
        InitializeComponent();
        attitudeGraphics.Drawable = _attitude;

        // 台の試験の状態は状態の行と記録画面（CSV のファイル名・コメント）に知らせる
        gainView.RigModeChanged += (s, rig) =>
        {
            rigLabel.IsVisible = rig.Tag != "none";
            rigLabel.Text = $"台の試験: {rig.Name}";
            logView.SetRigAxis(rig.Tag, rig.Name);
        };
        gainView.CompactMode = true;
        logView.CompactMode = true;

        // ロック中（アーム中は自動でロック）はタブを切り替えられない
        flightView.LockChanged += (s, locked) =>
        {
            _locked = locked;
            foreach (var b in TabButtons) b.IsEnabled = !locked || b == flightTabButton;
            if (locked) SelectTab(flightTabButton);
        };

        SelectTab(flightTabButton);
    }

    private Button[] TabButtons => new[] { flightTabButton, monitorTabButton, gainsTabButton, logTabButton };

    // AppShell から BleService と接続・切断の処理を渡す（タブの切り替えなどで何度か呼ばれる）
    public void SetBleService(BleService svc, Func<Task> toggleConnection)
    {
        _toggleConnection = toggleConnection;
        if (_bleService == svc) return;
        if (_bleService != null)
        {
            _bleService.ConnectionStateChanged -= OnStateChanged;
            _bleService.DroneStatusChanged -= OnDroneStatusChanged;
            _bleService.NotificationReceived -= OnNotificationReceived;
        }
        _bleService = svc;
        svc.ConnectionStateChanged += OnStateChanged;
        svc.DroneStatusChanged += OnDroneStatusChanged;
        svc.NotificationReceived += OnNotificationReceived;

        flightView.SetBleService(svc);
        controlView.SetBleService(svc);
        gainView.SetBleService(svc);
        logView.SetBleService(svc);
        UpdateState();
    }

    private async void OnConnectClicked(object? sender, EventArgs e)
    {
        if (_toggleConnection == null) return;
        connectButton.IsEnabled = false;
        try { await _toggleConnection(); }
        finally { connectButton.IsEnabled = true; }
        // 接続し直したら各画面に BleService を渡し直す（通知の開始など）
        if (_bleService != null && _bleService.IsConnected)
        {
            controlView.SetBleService(_bleService);
            logView.SetBleService(_bleService);
        }
        UpdateState();
    }

    private void OnTabClicked(object? sender, EventArgs e)
    {
        if (sender is Button button && (!_locked || button == flightTabButton)) SelectTab(button);
    }

    private void SelectTab(Button selected)
    {
        flightView.IsVisible = selected == flightTabButton;
        monitorView.IsVisible = selected == monitorTabButton;
        gainView.IsVisible = selected == gainsTabButton;
        logView.IsVisible = selected == logTabButton;
        foreach (var b in TabButtons)
        {
            bool on = b == selected;
            b.BackgroundColor = on ? Colors.Blue : Colors.LightGray;
            b.TextColor = on ? Colors.White : Colors.Black;
            b.FontAttributes = on ? FontAttributes.Bold : FontAttributes.None;
        }
    }

    private void OnStateChanged(object? sender, EventArgs e) => MainThread.BeginInvokeOnMainThread(UpdateState);
    private void OnDroneStatusChanged(object? sender, DroneStatus s) => MainThread.BeginInvokeOnMainThread(UpdateState);

    private void UpdateState()
    {
        if (_bleService == null) return;
        bool connected = _bleService.State == BleConnectionState.Connected;
        connectButton.Text = connected ? "切断" : _bleService.State == BleConnectionState.Connecting ? "スキャン中…" : "BLE接続";
        connectButton.BackgroundColor = connected ? Colors.Red : Colors.Blue;
        connectionLabel.Text = connected ? "接続中" : _bleService.State == BleConnectionState.Connecting ? "スキャン中" : "未接続";
        connectionLabel.TextColor = connected ? Colors.Green : Colors.Gray;

        var status = connected ? _bleService.LastDroneStatus : null;
        byte mode = status?.Mode ?? _bleService.IsControlBySelf;
        modeLabel.Text = mode < ControlModeNames.Length ? ControlModeNames[mode] : mode.ToString();
        modeLabel.TextColor = mode == 0 ? Colors.Black : Colors.Blue;
        droneThrottleLabel.Text = status != null ? $"機体 {status.Throttle:F0}%" : "機体 -";
        failsafeLabel.IsVisible = status?.Failsafe == true;
        recLabel.IsVisible = status?.LogRecording == true || status?.LogSending == true;
        recLabel.Text = status?.LogRecording == true ? "● 記録中" : "送信中";
        if (!connected) loopStatsLabel.Text = "制御ループ -";
    }

    private void OnNotificationReceived(object? sender, byte[] data)
    {
        if (_bleService == null || sender is not ICharacteristic characteristic) return;
        var key = _bleService.Characteristics.FirstOrDefault(x => x.Value == characteristic).Key;
        if (key == "PRY_Telem" && data.Length >= 12)
        {
            float p = BitConverter.ToSingle(data, 0), r = BitConverter.ToSingle(data, 4), y = BitConverter.ToSingle(data, 8);
            MainThread.BeginInvokeOnMainThread(() =>
            {
                _attitude.Set(p, r, y);
                if (monitorView.IsVisible) attitudeGraphics.Invalidate();
            });
        }
        else if (key == "LoopStats_Telem" && data.Length >= 12)
        {
            // ファームウェアの loop_stats_t: max_exec_us, overrun(累計), period_us の uint32 x3
            uint maxExecUs = BitConverter.ToUInt32(data, 0), overrun = BitConverter.ToUInt32(data, 4), periodUs = BitConverter.ToUInt32(data, 8);
            uint load = periodUs > 0 ? maxExecUs * 100 / periodUs : 0;
            MainThread.BeginInvokeOnMainThread(() =>
            {
                loopStatsLabel.Text = $"制御ループ {maxExecUs}/{periodUs} µs（{load}%）取りこぼし {overrun}";
                loopStatsLabel.TextColor = overrun > _lastOverrun || load >= 80 ? Colors.Red : Colors.Black;
                _lastOverrun = overrun;
            });
        }
    }
}
