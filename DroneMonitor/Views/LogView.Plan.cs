using Plugin.BLE.Abstractions.Contracts;
using Microsoft.Maui.ApplicationModel;
using System.Globalization;

namespace DroneMonitor.Views;

// 試験計画（CSV、1行1ケース）。ケースを選ぶとメモ・ステップ・秒数を記録の欄に入れ、
// ドローンのゲインとの差分（例 Roll Kd 12 → 16）を表示して、確認してから送る。スロットルは表示だけ
//
// CSV: 1行目は列名、空欄は「変えない」、# で始まる行はコメント。列:
//   case, memo, throttle, seconds, step_axis, step_deg, step_on, step_off,
//   pitch_kp, pitch_ki, pitch_kd, roll_kp, roll_ki, roll_kd, yaw_kp, yaw_ki, yaw_kd,
//   sched_axes, sched_t_ref, sched_t_zero, note
public partial class LogView
{
    private sealed class PlanCase
    {
        public string Id = "", Memo = "", Note = "", StepAxis = "";
        public float? Throttle, Seconds, StepDeg, StepOn, StepOff, SchedRef, SchedZero;
        public readonly float?[] Gains = new float?[9]; // pitch roll yaw の Kp Ki Kd
        public byte? SchedMask;
        public string? DoneFile;
    }

    private static readonly string[] AxisNames = { "Pitch", "Roll", "Yaw" };
    private static readonly string[] TermNames = { "Kp", "Ki", "Kd" };
    private const byte CMD_GAIN_READ = 21, CMD_GAIN_SCHED = 25, GAIN_KIND_PID = 0, GAIN_KIND_SCHED = 6;

    private readonly List<PlanCase> _plan = new();
    private int _caseIndex = -1;
    private bool _updatingList;
    private float[]? _droneGains;                                // ドローンの PID ゲイン（読み戻し）
    private (byte mask, float tRef, float tZero)? _droneSched;   // ドローンの切り替えの設定（読み戻し）

    // ---- 読み込み ----

    private async void OnPlanOpenClicked(object? sender, EventArgs e)
    {
        try
        {
            var file = await FilePicker.Default.PickAsync(new PickOptions { PickerTitle = "試験計画（CSV）を選ぶ" });
            if (file == null) return;
            using var stream = await file.OpenReadAsync();
            using var reader = new StreamReader(stream);
            var cases = ParsePlan(await reader.ReadToEndAsync());
            if (cases.Count == 0)
            {
                planNameLabel.Text = "ケースがありません（1行目に列名、2行目からケース）";
                planNameLabel.TextColor = Colors.Red;
                return;
            }
            _plan.Clear();
            _plan.AddRange(cases);
            planNameLabel.Text = file.FileName;
            planNameLabel.TextColor = Colors.Black;
            planGrid.IsVisible = true;
            SelectCase(0);
        }
        catch (Exception ex)
        {
            planNameLabel.Text = $"読めませんでした: {ex.Message}";
            planNameLabel.TextColor = Colors.Red;
        }
    }

    private static List<PlanCase> ParsePlan(string text)
    {
        var ci = CultureInfo.InvariantCulture;
        var cases = new List<PlanCase>();
        string[]? header = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().TrimStart('﻿');
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var cells = line.Split(',').Select(c => c.Trim()).ToArray();
            if (header == null) { header = cells; continue; }

            string Get(string name)
            {
                int i = Array.IndexOf(header, name);
                return i >= 0 && i < cells.Length ? cells[i] : "";
            }
            float? Num(string name) => float.TryParse(Get(name), NumberStyles.Float, ci, out var v) ? v : null;

            var c = new PlanCase
            {
                Id = Get("case"), Memo = Get("memo"), Note = Get("note"), StepAxis = Get("step_axis").ToLowerInvariant(),
                Throttle = Num("throttle"), Seconds = Num("seconds"), StepDeg = Num("step_deg"), StepOn = Num("step_on"),
                StepOff = Num("step_off"), SchedRef = Num("sched_t_ref"), SchedZero = Num("sched_t_zero"),
            };
            if (c.Id.Length == 0) continue;
            for (int a = 0; a < 3; a++)
                for (int t = 0; t < 3; t++)
                    c.Gains[a * 3 + t] = Num($"{AxisNames[a].ToLowerInvariant()}_{TermNames[t].ToLowerInvariant()}");
            var sched = Get("sched_axes").ToLowerInvariant();
            if (sched.Length > 0)
                c.SchedMask = (byte)((sched.Contains("pitch") ? 1 : 0) | (sched.Contains("roll") ? 2 : 0) | (sched.Contains("yaw") ? 4 : 0));
            cases.Add(c);
        }
        return cases;
    }

    // ---- ケースの選択 ----

    private void RefreshCaseList()
    {
        _updatingList = true;
        var items = _plan.Select(c => $"{(c.DoneFile != null ? "✓" : "  ")} {c.Id}  {c.Memo}").ToList();
        caseList.ItemsSource = items;
        caseList.SelectedItem = _caseIndex >= 0 && _caseIndex < items.Count ? items[_caseIndex] : null;
        _updatingList = false;
    }

    private void OnCaseSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingList || caseList.ItemsSource is not List<string> items || e.CurrentSelection.FirstOrDefault() is not string s) return;
        int index = items.IndexOf(s);
        if (index >= 0 && index != _caseIndex) SelectCase(index);
    }

    private void OnCaseNextClicked(object? sender, EventArgs e)
    {
        if (_caseIndex + 1 < _plan.Count) SelectCase(_caseIndex + 1);
    }

    // ケースの内容を記録の欄に入れ、ドローンのゲインを読み直して差分を出す
    private void SelectCase(int index)
    {
        _caseIndex = index;
        RefreshCaseList();
        var c = _plan[index];
        var ci = CultureInfo.InvariantCulture;

        caseTitleLabel.Text = $"{c.Id}  {c.Memo}";
        caseNoteLabel.Text = c.Note;
        if (c.Memo.Length > 0) memoEntry.Text = c.Memo;
        if (c.Seconds is float sec) secondsEntry.Text = sec.ToString("0", ci);
        bool step = c.StepDeg is float deg && deg != 0;
        stepCheck.IsChecked = step;
        if (step)
        {
            stepAmpEntry.Text = c.StepDeg!.Value.ToString("0", ci);
            if (c.StepOn is float on) stepOnEntry.Text = on.ToString("0.0", ci);
            if (c.StepOff is float off) stepOffEntry.Text = off.ToString("0.0", ci);
        }
        if (step && c.StepAxis.Length > 0 && c.StepAxis != _rigTag)
            SetStatus($"このケースのステップの軸は {c.StepAxis} です。Gains タブの台の試験で選んでください", Colors.DarkOrange);

        UpdateCaseThrottle();
        UpdateCaseDiff();
        _ = RequestGainReadAsync();
    }

    private async Task RequestGainReadAsync()
    {
        if (_bleService == null || !_bleService.IsConnected) return;
        await _bleService.WriteAsync("Command", new byte[] { CMD_GAIN_READ, 0 });
    }

    // ゲインの読み戻し（[21, 0, float×9] と [21, 6, 軸, 基準, b0]）。Gains タブも同じ通知で表を更新する
    private void OnGainReadbackForPlan(object? sender, byte[] data)
    {
        if (_bleService == null || sender is not ICharacteristic c || data.Length < 2 || data[0] != CMD_GAIN_READ) return;
        if (_bleService.Characteristics.FirstOrDefault(x => x.Value == c).Key != "Command") return;
        if (data[1] == GAIN_KIND_PID && data.Length >= 2 + 36)
        {
            var g = new float[9];
            for (int i = 0; i < 9; i++) g[i] = BitConverter.ToSingle(data, 2 + i * 4);
            MainThread.BeginInvokeOnMainThread(() => { _droneGains = g; UpdateCaseDiff(); });
        }
        else if (data[1] == GAIN_KIND_SCHED && data.Length >= 11)
        {
            var s = (data[2], BitConverter.ToSingle(data, 3), BitConverter.ToSingle(data, 7));
            MainThread.BeginInvokeOnMainThread(() => { _droneSched = s; UpdateCaseDiff(); });
        }
    }

    private void OnDroneStatusForPlan(object? sender, DroneStatus st) => MainThread.BeginInvokeOnMainThread(UpdateCaseThrottle);

    // スロットルは計画の値と機体の値を並べるだけ（自動では変えない）
    private void UpdateCaseThrottle()
    {
        if (_caseIndex < 0 || _caseIndex >= _plan.Count) return;
        var c = _plan[_caseIndex];
        var st = _bleService?.LastDroneStatus;
        if (c.Throttle is not float plan) { caseThrottleLabel.Text = ""; return; }
        caseThrottleLabel.Text = $"スロットル: 計画 {plan:0}%  ／  機体 " + (st != null ? $"{st.Throttle:0}%" : "-");
        caseThrottleLabel.TextColor = st != null && Math.Abs(st.Throttle - plan) >= 1 ? Colors.DarkOrange : Colors.Green;
    }

    // 変わる項目: (軸, 項, 今, 計画)。切り替えは別に返す
    private (List<(int axis, int term, float from, float to)> gains, bool schedChanged) CaseDiff(PlanCase c)
    {
        var list = new List<(int, int, float, float)>();
        if (_droneGains != null)
            for (int i = 0; i < 9; i++)
                if (c.Gains[i] is float to && Math.Abs(to - _droneGains[i]) > 1e-4f) list.Add((i / 3, i % 3, _droneGains[i], to));
        bool sched = c.SchedMask is byte m && (_droneSched is not { } d || d.mask != m
            || (m != 0 && ((c.SchedRef is float r && r != d.tRef) || (c.SchedZero is float z && z != d.tZero))));
        return (list, sched);
    }

    private void UpdateCaseDiff()
    {
        if (_caseIndex < 0 || _caseIndex >= _plan.Count) return;
        if (_droneGains == null)
        {
            caseDiffLabel.Text = "ドローンのゲインを読み込んでいます…（未接続なら接続してください）";
            caseDiffLabel.TextColor = Colors.Gray;
            caseSendButton.IsEnabled = false;
            return;
        }
        var c = _plan[_caseIndex];
        var (gains, sched) = CaseDiff(c);
        var parts = gains.Select(d => $"{AxisNames[d.axis]} {TermNames[d.term]} {d.from:0.###} → {d.to:0.###}").ToList();
        if (sched) parts.Add($"切り替え {SchedText(_droneSched)} → {SchedText((c.SchedMask!.Value, c.SchedRef ?? 30, c.SchedZero ?? 7.1f))}");
        caseDiffLabel.Text = parts.Count == 0 ? "ゲインは計画どおり" : "変わる所: " + string.Join("、", parts);
        caseDiffLabel.TextColor = parts.Count == 0 ? Colors.Green : Colors.DarkOrange;
        caseSendButton.IsEnabled = parts.Count > 0;
    }

    private static string SchedText((byte mask, float tRef, float tZero)? s)
    {
        if (s is not { } v) return "?";
        if (v.mask == 0) return "なし";
        var axes = new[] { (1, "pitch"), (2, "roll"), (4, "yaw") }.Where(a => (v.mask & a.Item1) != 0).Select(a => a.Item2);
        return $"{string.Join("+", axes)} {v.tRef:0.#}/{v.tZero:0.#}";
    }

    private async void OnCaseSendClicked(object? sender, EventArgs e)
    {
        if (_caseIndex < 0 || _bleService == null || !_bleService.IsConnected) return;
        var c = _plan[_caseIndex];
        var (gains, sched) = CaseDiff(c);
        caseSendButton.IsEnabled = false;
        bool ok = true;
        foreach (var (axis, term, _, to) in gains)
        {
            var buf = new byte[6];
            buf[0] = (byte)(11 + axis);
            buf[1] = (byte)term;
            BitConverter.GetBytes(to).CopyTo(buf, 2);
            ok &= await _bleService.WriteAsync("Command", buf);
        }
        if (sched && c.SchedMask is byte m)
        {
            var buf = new byte[10];
            buf[0] = CMD_GAIN_SCHED;
            buf[1] = m;
            BitConverter.GetBytes(c.SchedRef ?? _droneSched?.tRef ?? 30f).CopyTo(buf, 2);
            BitConverter.GetBytes(c.SchedZero ?? _droneSched?.tZero ?? 7.1f).CopyTo(buf, 6);
            ok &= await _bleService.WriteAsync("Command", buf);
        }
        caseDiffLabel.Text = ok ? "送信しました。読み戻しで確かめています…" : "送信に失敗しました";
        caseDiffLabel.TextColor = ok ? Colors.Gray : Colors.Red;
        await RequestGainReadAsync(); // 届いた値で差分を出し直す（計画どおりなら「ゲインは計画どおり」）
    }

    // 記録を保存したら、選んでいたケースを済みにして次のケースへ
    private void OnLogSavedForPlan(string fileName)
    {
        if (_caseIndex < 0 || _caseIndex >= _plan.Count) return;
        _plan[_caseIndex].DoneFile = fileName;
        if (_caseIndex + 1 < _plan.Count) SelectCase(_caseIndex + 1);
        else RefreshCaseList();
    }
}
