using Plugin.BLE;
using Plugin.BLE.Abstractions;
using Plugin.BLE.Abstractions.Contracts;
using Plugin.BLE.Abstractions.EventArgs;
using Plugin.BLE.Abstractions.Extensions;
using System.Diagnostics;

// ドローン側の状態（Command の通知 [20, mode, flags, 0, throttle, target pitch/roll/yaw] を読んだもの）
public record DroneStatus(byte Mode, bool Failsafe, bool Calibrating, bool HeartbeatArmed, bool MagInUse,
                          bool LogRecording, bool LogSending,
                          float Throttle, float PitchTarget, float RollTarget, float YawTarget);

public enum BleConnectionState
{
    Disconnected,
    Connecting,
    Connected,
}

public class BleService
{
    public IAdapter Adapter { get; }
    public IBluetoothLE Ble { get; }
    public IDevice? Device { get; private set; }
    public IService? Service { get; private set; }
    public bool IsConnected => Device != null && Adapter.ConnectedDevices.Contains(Device);

    // 画面表示用の接続状態。変化は ConnectionStateChanged で通知する（UIスレッド以外から呼ばれることがある）
    public BleConnectionState State { get; private set; } = BleConnectionState.Disconnected;
    public event EventHandler? ConnectionStateChanged;
    private void SetState(BleConnectionState state)
    {
        if (State == state) return;
        State = state;
        ConnectionStateChanged?.Invoke(this, EventArgs.Empty);
    }

    // 制御方法。変更時は ControlStateChanged で各画面に知らせる
    private byte _isControlBySelf = 0;
    public byte IsControlBySelf
    {
        get => _isControlBySelf;
        set
        {
            if (_isControlBySelf == value) return;
            _isControlBySelf = value;
            ControlStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }
    public event EventHandler? ControlStateChanged;

    // ドローンから定期的（約0.2秒ごと）に届く状態。未受信・切断後は null
    private const byte CMD_STATUS = 20;
    public DroneStatus? LastDroneStatus { get; private set; }
    public event EventHandler<DroneStatus>? DroneStatusChanged;

    // GATT操作は同時に1つしか実行できない（Androidでは重なると busy で失敗する）ので、
    // 書き込みと通知の開始・停止はこのロックで直列化する
    private readonly SemaphoreSlim _gattLock = new(1, 1);

    // ハートビート。ドローン側は一定時間（1秒）コマンドが届かないと緊急動作に入るので、それより短い周期で送る
    private const byte CMD_HEARTBEAT = 18;
    private const int HEARTBEAT_INTERVAL_MS = 250;
    private CancellationTokenSource? _heartbeatCts;

    // 複数Characteristicを保持するDictionaryを追加
    public Dictionary<string, ICharacteristic> Characteristics { get; } = new();

    // サービス・キャラクタリスティックUUIDを16bitから128bitに変換
    private static Guid To128BitUuid(ushort uuid16) =>
        new Guid($"0000{uuid16:X4}-0000-1000-8000-00805F9B34FB");

    private readonly Guid SERVICE_UUID = To128BitUuid(0x00FF);
    private readonly Guid CHAR_UUID_Sensor_Telem = To128BitUuid(0xFF01);
    private readonly Guid CHAR_UUID_PRY_Telem = To128BitUuid(0xFF02);
    private readonly Guid CHAR_UUID_contU_TelemWrite = To128BitUuid(0xFF03);
    private readonly Guid CHAR_UUID_ContGain_Upd = To128BitUuid(0xFF04);
    private readonly Guid CHAR_UUID_Command = To128BitUuid(0xFF05);
    private readonly Guid CHAR_UUID_LoopStats_Telem = To128BitUuid(0xFF07);
    private readonly Guid CHAR_UUID_Log_Telem = To128BitUuid(0xFF08);

    public event EventHandler<byte[]>? NotificationReceived;
    public event EventHandler<IDevice>? UnexpectedDisconnected;

    public BleService()
    {
        Ble = CrossBluetoothLE.Current;
        Adapter = CrossBluetoothLE.Current.Adapter;

        Adapter.DeviceDisconnected += OnDeviceDisconnected;
        Adapter.DeviceConnectionLost += OnDeviceDisconnected;
    }
    async Task<bool> RequestBlePermissionsAsync()
    {
        // 位置情報権限をチェック＆リクエスト
        var status = await Permissions.CheckStatusAsync<Permissions.LocationWhenInUse>();
        if (status != PermissionStatus.Granted)
            status = await Permissions.RequestAsync<Permissions.LocationWhenInUse>();

#if ANDROID
        // Android 12 以降はスキャン・接続に「付近のデバイス」（BLUETOOTH_SCAN / BLUETOOTH_CONNECT）の許可が要る。
        // 位置情報だけでは何も見つからない
        var bt = await Permissions.CheckStatusAsync<Permissions.Bluetooth>();
        if (bt != PermissionStatus.Granted)
            bt = await Permissions.RequestAsync<Permissions.Bluetooth>();
        return status == PermissionStatus.Granted && bt == PermissionStatus.Granted;
#else
        return status == PermissionStatus.Granted;
#endif

    }
    // 接続処理。状態を Connecting → Connected / Disconnected と通知する
    public async Task<bool> ConnectToDeviceAsync(string deviceName, CancellationToken? token = null)
    {
        SetState(BleConnectionState.Connecting);
        bool ok = false;
        try
        {
            ok = await ConnectCoreAsync(deviceName, token);
        }
        finally
        {
            SetState(ok ? BleConnectionState.Connected : BleConnectionState.Disconnected);
        }
        return ok;
    }

    private async Task<bool> ConnectCoreAsync(string deviceName, CancellationToken? token)
    {
        Device = null;
        Service = null;
        Characteristics.Clear();
        LastDroneStatus = null;
        await RequestBlePermissionsAsync();

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        
        // スキャン時に使うフィルタ設定を作成
        var filter = new ScanFilterOptions
        {
            // サービス UUID で絞り込み
            //ServiceUuids = new[] { SERVICE_UUID },
            //DeviceAddresses = new[] { "4c:11:ae:eb:91:86" }
            // (必要ならDeviceName, ManufacturerDataFiltersなども指定可能)
        };

        var tcs = new TaskCompletionSource<IDevice>();

        // ★ ハンドラを1つだけ登録
        EventHandler<DeviceEventArgs>? handler = null;
        handler = (s, e) =>
        {
            if (e.Device.Name?.Contains(deviceName) == true)
            {
                tcs.TrySetResult(e.Device);
            }
        };
        Adapter.DeviceDiscovered += handler;

        try
        {
            var scanningTask = Adapter.StartScanningForDevicesAsync(filter, cts.Token);
            Device = await Task.WhenAny(tcs.Task, Task.Delay(5000)) == tcs.Task ? tcs.Task.Result : null;
            await Adapter.StopScanningForDevicesAsync();

            if (Device == null)
                return false;

            await scanningTask;
            await Adapter.ConnectToDeviceAsync(Device);
#if ANDROID

            await Device.RequestMtuAsync(500);
#endif
            Service = await Device.GetServiceAsync(SERVICE_UUID);
            var uuids = new[]
            {
                CHAR_UUID_Sensor_Telem,
                CHAR_UUID_PRY_Telem,
                CHAR_UUID_contU_TelemWrite,
                CHAR_UUID_ContGain_Upd,
                CHAR_UUID_Command,
                CHAR_UUID_LoopStats_Telem,
                CHAR_UUID_Log_Telem
            };
            var keys = new[]
            {
                "Sensor_Telem",
                "PRY_Telem",
                "contU_TelemWrite",
                "ContGain_Upd",
                "Command",
                "LoopStats_Telem", // 古いファームウェアには無いので null なら登録されない
                "Log_Telem"        // 制御周期の記録（同上）
            };

            var tasks = uuids.Select(u => Service.GetCharacteristicAsync(u));
            var chars = await Task.WhenAll(tasks);

            for (int i = 0; i < uuids.Length; i++)
            {
                if (chars[i] != null)
                {
                    // 例: uuids と同じ順番で "Sensor_Telem" などのキーを用意しておく
                    Characteristics[keys[i]] = chars[i];
                }
            }

            StartHeartbeat();
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            // 接続のタイムアウト（Android の GATT が ConnectionTimeout で失敗する）などで落とさず、接続失敗として返す
            Debug.WriteLine($"接続に失敗: {ex.Message}");
            Device = null;
            Service = null;
            Characteristics.Clear();
            return false;
        }
        finally
        {
            Adapter.DeviceDiscovered -= handler;
        }
    }
    private void OnDeviceDisconnected(object? sender, DeviceEventArgs e)
    {
        if (Device != null && e.Device.Id == Device.Id)
        {
            StopHeartbeat();
            Device = null;
            Service = null;
            Characteristics.Clear();
            LastDroneStatus = null;
            SetState(BleConnectionState.Disconnected);
            UnexpectedDisconnected?.Invoke(this, e.Device);
        }
    }

    // キーで指定したCharacteristicに書き込む。他のGATT操作と重ならないよう直列化する
    public async Task<bool> WriteAsync(string key, byte[] data)
    {
        if (!Characteristics.TryGetValue(key, out var characteristic))
            return false;

        await _gattLock.WaitAsync();
        try
        {
            await characteristic.WriteAsync(data);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"BLE書き込み失敗 {key}: {ex.Message}");
            return false;
        }
        finally
        {
            _gattLock.Release();
        }
    }

    // 通知開始・停止もキーで指定できるように
    public async Task<bool> StartNotificationAsync(string key)
    {
        if (!Characteristics.TryGetValue(key, out var characteristic))
            return false;

        await _gattLock.WaitAsync();
        try
        {
            characteristic.ValueUpdated -= OnValueUpdated; // 二重登録防止
            characteristic.ValueUpdated += OnValueUpdated;
            await characteristic.StartUpdatesAsync();
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"通知開始失敗 {key}: {ex.Message}");
            return false;
        }
        finally
        {
            _gattLock.Release();
        }
    }

    public async Task<bool> StopNotificationAsync(string key)
    {
        if (!Characteristics.TryGetValue(key, out var characteristic))
            return false;

        await _gattLock.WaitAsync();
        try
        {
            characteristic.ValueUpdated -= OnValueUpdated;
            await characteristic.StopUpdatesAsync();
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"通知停止失敗 {key}: {ex.Message}");
            return false;
        }
        finally
        {
            _gattLock.Release();
        }
    }

    public async Task DisconnectAsync()
    {
        StopHeartbeat();
        if (IsConnected)
        {
            // ① 通知をすべて停止してイベント解除
            foreach (var kv in Characteristics)
            {
                var c = kv.Value;
                try
                {
                    c.ValueUpdated -= OnValueUpdated;

                    if (c.CanUpdate)
                        await c.StopUpdatesAsync();
                }
                catch
                {
                    // 切断中は GATT エラーが出ることがあるので握りつぶす
                }
            }

            // ② デバイス切断
            try
            {
                    await Adapter.DisconnectDeviceAsync(Device);
            }
            catch
            {
                // Android では切断中に例外が出ることがあるので無視
            }

        }
        SetState(BleConnectionState.Disconnected);
    }

    private void StartHeartbeat()
    {
        StopHeartbeat();
        _heartbeatCts = new CancellationTokenSource();
        _ = HeartbeatLoopAsync(_heartbeatCts.Token);
    }

    private void StopHeartbeat()
    {
        _heartbeatCts?.Cancel();
        _heartbeatCts = null;
    }

    // 接続中は HEARTBEAT_INTERVAL_MS ごとに生存通知を送る（書き込みキューを通すので他の送信とは重ならない）
    private async Task HeartbeatLoopAsync(CancellationToken token)
    {
        byte seq = 0;
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(HEARTBEAT_INTERVAL_MS, token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            if (!IsConnected) continue;
            await WriteAsync("Command", new byte[] { CMD_HEARTBEAT, seq++ });
        }
    }

    private void OnValueUpdated(object? sender, CharacteristicUpdatedEventArgs e)
    {
        var data = e.Characteristic.Value;
        if (Characteristics.TryGetValue("Command", out var command) && e.Characteristic == command)
        {
            TryUpdateDroneStatus(data);
        }
        NotificationReceived?.Invoke(e.Characteristic, data);
    }

    // ドローンの状態を読み、制御モードもドローン側に合わせる（モニターの表示がずれたままにならないように）
    private void TryUpdateDroneStatus(byte[] data)
    {
        if (data.Length < 20 || data[0] != CMD_STATUS) return;
        byte flags = data[2];
        var status = new DroneStatus(
            Mode: data[1],
            Failsafe: (flags & 0x01) != 0,
            Calibrating: (flags & 0x02) != 0,
            HeartbeatArmed: (flags & 0x04) != 0,
            MagInUse: (flags & 0x08) != 0,
            LogRecording: (flags & 0x10) != 0,
            LogSending: (flags & 0x20) != 0,
            Throttle: BitConverter.ToSingle(data, 4),
            PitchTarget: BitConverter.ToSingle(data, 8),
            RollTarget: BitConverter.ToSingle(data, 12),
            YawTarget: BitConverter.ToSingle(data, 16));
        LastDroneStatus = status;
        IsControlBySelf = status.Mode;
        DroneStatusChanged?.Invoke(this, status);
    }
}