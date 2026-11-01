using Plugin.BLE.Abstractions.Contracts;
using Microsoft.Maui.ApplicationModel;
using System.Diagnostics;

namespace DroneMonitor.Views;

// スマホの操縦画面。意図しないスロットル操作を防ぐため:
//   1. アームはスロットル 0 のときだけ（ディスアーム中は左スティックの縦を動かせない）
//   2. スティックは触った位置に飛ばず、ドラッグした分だけ動く
//   3. スロットルを上げる速さを制限する（下げる方向は制限しない）
//   4. スロットル 0 が続く・アプリが裏に回る・BLE が切れる・機体が緊急動作に入ると、アームを解除する
// 停止はアームの解除（タップ）。解除するとスロットル 0 をすぐ送る
public partial class PhoneFlightView : ContentView
{
    private BleService? _bleService;

    private const float MaxAngleDeg = 15f;        // 右スティックを倒しきったときの目標角
    private const float ServoRange = 30f;         // サーボ直接のとき、倒しきったときの振れ [%]
    private const float ThrottleRisePerSec = 30f; // スロットルを上げる速さの上限 [%/s]
    private const float AutoDisarmSec = 5f;       // スロットル 0 がこれだけ続いたらアームを解除
    private const float YawRateDeg = 60f;         // 左スティックの横を倒しきったときのヨーの目標の回る速さ [°/s]
    private const float ArmThreshold = 0.85f;     // アームのつまみをここより右で放すとアーム
    private const int SendIntervalMs = 50;

    private const byte CMD_THROTTLE = 0, CMD_SERVOS = 10, CMD_TARGET_PITCH = 15;

    // ファームウェアの KPID（Motion_control.h）。サーボ u1〜u4 の行、列は pitch roll yaw
    private static readonly float[,] Mixer = { { -1, 1, 1 }, { -1, -1, 1 }, { 1, -1, 1 }, { 1, 1, 1 } };

    private readonly StickDrawable _left = new() { Title = "スロットル ↕ / ヨー ↔" };
    private readonly StickDrawable _right = new() { Title = "ピッチ ↕ / ロール ↔" };
    private readonly ArmSliderDrawable _arm = new();
    private readonly IDispatcherTimer _timer;

    private bool _armed, _locked, _servoDirect;
    private float _stickThrottle;   // スティックの位置 [%]
    private float _cmdThrottle;     // 送るスロットル（上げる速さを制限した後）[%]
    private float _zeroTime;        // スロットル 0 が続いている時間 [s]
    private float _trimPitch, _trimRoll, _yawTarget; // [deg] アームしたときの機体の目標
    private DateTime _lastTick = DateTime.Now;

    // ドラッグの起点（触った位置に飛ばないよう、起点からの移動量で動かす）
    private PointF _leftStart, _rightStart, _armStart;
    private float _leftStartThrottle;
    private bool _armDragging;

    // 最後に送った値（変わったときだけ送る）
    private int _sentThrottle = -1;
    private readonly float[] _sentTargets = { float.NaN, float.NaN, float.NaN };
    private byte[]? _sentServos;
    private bool _sending;

    public event EventHandler<bool>? LockChanged;

    public PhoneFlightView()
    {
        InitializeComponent();
        leftStick.Drawable = _left;
        rightStick.Drawable = _right;
        armGraphics.Drawable = _arm;
        _timer = Application.Current!.Dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(SendIntervalMs);
        _timer.Tick += OnTick;
        App.WentToBackground += (s, e) => MainThread.BeginInvokeOnMainThread(() => Disarm("アプリが裏に回ったのでアームを解除しました"));
        SetLocked(false);
        UpdateView();
    }

    public void SetBleService(BleService svc)
    {
        if (_bleService != null)
        {
            _bleService.ConnectionStateChanged -= OnConnectionChanged;
            _bleService.DroneStatusChanged -= OnDroneStatusChanged;
            _bleService.NotificationReceived -= OnNotificationReceived;
        }
        _bleService = svc;
        svc.ConnectionStateChanged += OnConnectionChanged;
        svc.DroneStatusChanged += OnDroneStatusChanged;
        svc.NotificationReceived += OnNotificationReceived;
        _timer.Start();
    }

    // ---- アーム・ロック ----

    private void TryArm()
    {
        if (_bleService == null || !_bleService.IsConnected) { Message("BLE が接続されていません"); return; }
        var st = _bleService.LastDroneStatus;
        if (_stickThrottle > 0 || (st != null && st.Throttle > 0)) { Message("スロットルが 0 でないのでアームできません"); return; }
        if (st?.Failsafe == true) { Message("機体が緊急動作中です"); return; }

        // 今の機体の目標を基準（トリム）にして、右スティックはそこからの差にする
        const float d = 180f / MathF.PI;
        _trimPitch = st != null ? st.PitchTarget * d : 0;
        _trimRoll = st != null ? st.RollTarget * d : 0;
        _yawTarget = st != null ? st.YawTarget * d : 0;
        _armed = true;
        _cmdThrottle = _stickThrottle = 0;
        _zeroTime = 0;
        SetLocked(true);
        Message(_servoDirect && st?.Mode != 0 ? "サーボ直接は制御モード None のときだけ効きます" : "アームしました");
        UpdateView();
    }

    // アームを解除して、スロットル 0 をすぐ送る
    private async void Disarm(string reason)
    {
        if (!_armed) return;
        _armed = false;
        _stickThrottle = _cmdThrottle = 0;
        Message(reason);
        UpdateView();
        if (_bleService != null && _bleService.IsConnected)
        {
            if (await _bleService.WriteAsync("Command", new byte[] { CMD_THROTTLE, 0 })) _sentThrottle = 0;
        }
    }

    private void OnLockClicked(object? sender, EventArgs e) => SetLocked(!_locked);

    private void SetLocked(bool locked)
    {
        _locked = locked;
        lockButton.Text = locked ? "ロック中" : "ロック";
        lockButton.BackgroundColor = locked ? Colors.DarkOrange : Colors.LightGray;
        lockButton.TextColor = locked ? Colors.White : Colors.Black;
        UpdateModeButtons();
        LockChanged?.Invoke(this, locked);
    }

    private void OnStickModeClicked(object? sender, EventArgs e)
    {
        if (_locked) return;
        _servoDirect = sender == servoModeButton;
        _sentServos = null;
        for (int i = 0; i < 3; i++) _sentTargets[i] = float.NaN;
        UpdateModeButtons();
    }

    private void UpdateModeButtons()
    {
        foreach (var (b, on) in new[] { (angleModeButton, !_servoDirect), (servoModeButton, _servoDirect) })
        {
            b.IsEnabled = !_locked;
            b.BackgroundColor = on ? Colors.Blue : Colors.LightGray;
            b.TextColor = on ? Colors.White : Colors.Black;
        }
    }

    private void OnArmStart(object? sender, TouchEventArgs e)
    {
        _armStart = e.Touches[0];
        _armDragging = !_armed;
    }

    private void OnArmDrag(object? sender, TouchEventArgs e)
    {
        if (!_armDragging) return;
        float w = (float)armGraphics.Width - (float)armGraphics.Height;
        _arm.Knob = Math.Clamp((e.Touches[0].X - _armStart.X) / Math.Max(1, w), 0, 1);
        armGraphics.Invalidate();
    }

    private void OnArmEnd(object? sender, TouchEventArgs e)
    {
        if (_armed) Disarm("アームを解除しました");
        else if (_armDragging && _arm.Knob >= ArmThreshold) TryArm();
        _armDragging = false;
        _arm.Knob = 0;
        UpdateView();
    }

    // ---- スティック ----

    private void OnLeftStart(object? sender, TouchEventArgs e)
    {
        _leftStart = e.Touches[0];
        _leftStartThrottle = _stickThrottle;
        _left.Touching = true;
    }

    private void OnLeftDrag(object? sender, TouchEventArgs e)
    {
        var p = e.Touches[0];
        float h = (float)leftStick.Height, w = (float)leftStick.Width;
        // 縦はスロットル。アーム中だけ動かせる
        if (_armed) _stickThrottle = Math.Clamp(_leftStartThrottle + (_leftStart.Y - p.Y) / Math.Max(1, h * 0.8f) * 100f, 0, 100);
        _left.X = Math.Clamp((p.X - _leftStart.X) / Math.Max(1, w * 0.4f), -1, 1);
        UpdateView();
    }

    private void OnLeftEnd(object? sender, TouchEventArgs e)
    {
        _left.X = 0; // ヨーは離すと中央。スロットルは残す
        _left.Touching = false;
        UpdateView();
    }

    private void OnRightStart(object? sender, TouchEventArgs e)
    {
        _rightStart = e.Touches[0];
        _right.Touching = true;
    }

    private void OnRightDrag(object? sender, TouchEventArgs e)
    {
        var p = e.Touches[0];
        float h = (float)rightStick.Height, w = (float)rightStick.Width;
        _right.X = Math.Clamp((p.X - _rightStart.X) / Math.Max(1, w * 0.4f), -1, 1);
        _right.Y = Math.Clamp((_rightStart.Y - p.Y) / Math.Max(1, h * 0.4f), -1, 1);
        UpdateView();
    }

    private void OnRightEnd(object? sender, TouchEventArgs e)
    {
        _right.X = _right.Y = 0;
        _right.Touching = false;
        UpdateView();
    }

    // ---- 定期処理と送信 ----

    private async void OnTick(object? sender, EventArgs e)
    {
        var now = DateTime.Now;
        float dt = (float)Math.Min(0.2, (now - _lastTick).TotalSeconds);
        _lastTick = now;

        if (_armed)
        {
            // 上げる速さを制限する。下げるのはすぐ
            _cmdThrottle = _stickThrottle > _cmdThrottle ? Math.Min(_stickThrottle, _cmdThrottle + ThrottleRisePerSec * dt) : _stickThrottle;
            _zeroTime = _cmdThrottle < 0.5f ? _zeroTime + dt : 0;
            if (_zeroTime >= AutoDisarmSec) Disarm($"スロットル 0 が {AutoDisarmSec:0} 秒続いたのでアームを解除しました");
            if (Math.Abs(_left.X) > 0.05f) _yawTarget = Wrap180(_yawTarget + _left.X * YawRateDeg * dt);
        }
        else
        {
            _cmdThrottle = 0;
        }
        UpdateView();

        if (_sending || _bleService == null || !_bleService.IsConnected) return;
        _sending = true;
        try
        {
            await SendAsync(_bleService);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"操縦の送信で例外: {ex}");
        }
        finally
        {
            _sending = false;
        }
    }

    private async Task SendAsync(BleService ble)
    {
        int throttle = (int)Math.Round(_armed ? _cmdThrottle : 0);
        if (throttle != _sentThrottle)
        {
            if (!await ble.WriteAsync("Command", new byte[] { CMD_THROTTLE, (byte)throttle })) return;
            _sentThrottle = throttle;
        }

        if (_servoDirect)
        {
            // サーボ直接（制御モード None で効く）。スティックをそのまま PID の出力の代わりにしてミキサーで配る
            float[] u = { _right.Y * ServoRange, _right.X * ServoRange, _left.X * ServoRange };
            var buf = new byte[5];
            buf[0] = CMD_SERVOS;
            for (int i = 0; i < 4; i++)
                buf[i + 1] = (byte)Math.Clamp(Math.Round(50 + Mixer[i, 0] * u[0] + Mixer[i, 1] * u[1] + Mixer[i, 2] * u[2]), 0, 100);
            if (_sentServos == null || !buf.SequenceEqual(_sentServos))
            {
                if (!await ble.WriteAsync("Command", buf)) return;
                _sentServos = buf;
            }
            return;
        }

        // 目標角（アーム中だけ。アームしていないときは機体の目標を変えない）
        if (!_armed) return;
        float[] targets = { _trimPitch + _right.Y * MaxAngleDeg, _trimRoll + _right.X * MaxAngleDeg, _yawTarget };
        for (int i = 0; i < 3; i++)
        {
            if (!float.IsNaN(_sentTargets[i]) && Math.Abs(targets[i] - _sentTargets[i]) < 0.1f) continue;
            var buf = new byte[5];
            buf[0] = (byte)(CMD_TARGET_PITCH + i);
            BitConverter.GetBytes(targets[i] * MathF.PI / 180f).CopyTo(buf, 1);
            if (!await ble.WriteAsync("Command", buf)) return;
            _sentTargets[i] = targets[i];
        }
    }

    private static float Wrap180(float deg) => deg > 180 ? deg - 360 : deg < -180 ? deg + 360 : deg;

    // ---- 機体からの情報 ----

    private void OnConnectionChanged(object? sender, EventArgs e)
    {
        if (_bleService?.State == BleConnectionState.Connected) return;
        MainThread.BeginInvokeOnMainThread(() =>
        {
            _sentThrottle = -1;
            _sentServos = null;
            for (int i = 0; i < 3; i++) _sentTargets[i] = float.NaN;
            Disarm("BLE が切れたのでアームを解除しました");
        });
    }

    private void OnDroneStatusChanged(object? sender, DroneStatus st)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (st.Failsafe) Disarm("機体が緊急動作に入ったのでアームを解除しました");
            UpdateView();
        });
    }

    private void OnNotificationReceived(object? sender, byte[] data)
    {
        if (_bleService == null || sender is not ICharacteristic c) return;
        if (_bleService.Characteristics.FirstOrDefault(x => x.Value == c).Key != "PRY_Telem" || data.Length < 12) return;
        float d = 180f / MathF.PI, p = BitConverter.ToSingle(data, 0) * d, r = BitConverter.ToSingle(data, 4) * d;
        MainThread.BeginInvokeOnMainThread(() => attitudeLabel.Text = $"P {p:+0.0;-0.0}°  R {r:+0.0;-0.0}°");
    }

    private void Message(string text) => messageLabel.Text = text;

    private void UpdateView()
    {
        _left.Y = _stickThrottle / 50f - 1f;
        _left.Enabled = _armed;
        _left.ValueText = $"{_stickThrottle:0}%";
        _right.ValueText = _servoDirect ? "サーボ直接" : $"{_right.Y * MaxAngleDeg:+0;-0} / {_right.X * MaxAngleDeg:+0;-0}°";
        _arm.Armed = _armed;
        _arm.Enabled = _bleService?.IsConnected == true;
        leftStick.Invalidate();
        rightStick.Invalidate();
        armGraphics.Invalidate();

        var st = _bleService?.LastDroneStatus;
        throttleLabel.Text = $"{_cmdThrottle:0}% / " + (st != null ? $"{st.Throttle:0}%" : "-");
        targetLabel.Text = _servoDirect ? "サーボ直接"
            : _armed ? $"P {_trimPitch + _right.Y * MaxAngleDeg:+0.0;-0.0}°  R {_trimRoll + _right.X * MaxAngleDeg:+0.0;-0.0}°"
            : st != null ? $"P {st.PitchTarget * 180 / MathF.PI:+0.0;-0.0}°  R {st.RollTarget * 180 / MathF.PI:+0.0;-0.0}°" : "P -  R -";
    }
}
