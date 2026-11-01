using System.Diagnostics;

namespace DroneMonitor
{
    public partial class App : Application
    {
        public App()
        {
            InitializeComponent();
        }

        // アプリが裏に回った（ホームボタン・電話の着信など）。スマホの操縦画面はこれでアームを解除する
        public static event EventHandler? WentToBackground;

        protected override Window CreateWindow(IActivationState? activationState)
        {
            var window = new Window(new AppShell());
            window.Stopped += (s, e) => WentToBackground?.Invoke(this, EventArgs.Empty);
            window.Deactivated += (s, e) => WentToBackground?.Invoke(this, EventArgs.Empty);
            return window;
        }
    }
}