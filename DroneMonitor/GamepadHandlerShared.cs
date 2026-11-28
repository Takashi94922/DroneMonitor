

namespace DroneMonitor
{
    public abstract class GamepadHandler
    {
        public bool IsControlByPad { get; set; } = false;
        public bool IsThrottleByPad { get; set; } = false;
        // スティックでピッチ・ロールの目標角を出す（PID のとき）。IsControlByPad（サーボを直接動かす）とは同時に使わない
        public bool IsTargetByPad { get; set; } = false;
        // パッドのボタンで記録を始めたいとき（記録画面が受け取る）
        public event EventHandler? RecordRequested;
        protected void RequestRecord() => RecordRequested?.Invoke(this, EventArgs.Empty);
        public List<float> U5 { get; protected set; } = new() { 0, 0, 0, 0, 0 };
        public List<float> PID_tar { get; protected set; } = new() { 5, 0, 0 };

        protected IDispatcherTimer? _gamepadTimer;
        protected readonly Slider[] sliders;
        protected readonly Label msgPad;
        protected readonly Stepper[] steppers;
        public GamepadHandler(Slider[] sliderArray, Label messageLabel, Stepper[] stepperArray)
        {
            // Initialize fields
            this.sliders = sliderArray;
            this.msgPad = messageLabel;
            this.steppers = stepperArray;
            Init();
        }
        public abstract void Start();
        public abstract void Dispose();
        public abstract void Init();

        // パッドのスロットル操作をOFFにし、パッド側のスロットル値も0に戻す。
        // BLEの切断・再接続時に呼ぶ（ONのままだと、再接続した直後に前のスロットル値が送られてしまう）
        public void ResetThrottle()
        {
            IsThrottleByPad = false;
            U5[0] = 0;
            steppers[0].IsEnabled = true;
            sliders[0].IsEnabled = true;
        }
    }
}
