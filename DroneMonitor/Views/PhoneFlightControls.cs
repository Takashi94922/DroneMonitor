namespace DroneMonitor.Views;

// スマホの操縦画面のスティック（GraphicsView に描く）。値は X・Y とも −1〜1（Y は上が +）
public class StickDrawable : IDrawable
{
    public float X { get; set; }
    public float Y { get; set; }
    public string Title { get; set; } = "";
    public string ValueText { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool Touching { get; set; }

    public void Draw(ICanvas canvas, RectF rect)
    {
        var area = rect.Inflate(-6, -6);
        canvas.StrokeSize = 2;
        canvas.StrokeColor = Enabled ? Colors.Gray : Colors.LightGray;
        canvas.FillColor = Enabled ? Color.FromArgb("#F4F6FA") : Color.FromArgb("#FAFAFA");
        canvas.FillRoundedRectangle(area, 16);
        canvas.DrawRoundedRectangle(area, 16);
        canvas.StrokeColor = Colors.LightGray;
        canvas.StrokeSize = 1;
        canvas.DrawLine(area.Center.X, area.Top + 10, area.Center.X, area.Bottom - 10);
        canvas.DrawLine(area.Left + 10, area.Center.Y, area.Right - 10, area.Center.Y);

        float r = Math.Min(area.Width, area.Height) * 0.13f;
        float kx = area.Center.X + X * (area.Width / 2 - r - 4);
        float ky = area.Center.Y - Y * (area.Height / 2 - r - 4);
        canvas.FillColor = !Enabled ? Colors.LightGray : Touching ? Colors.RoyalBlue : Colors.SteelBlue;
        canvas.FillCircle(kx, ky, r);

        canvas.FontColor = Colors.DimGray;
        canvas.FontSize = 12;
        canvas.DrawString(Title, area.X + 8, area.Y + 6, area.Width - 16, 16, HorizontalAlignment.Left, VerticalAlignment.Top);
        canvas.FontColor = Colors.Black;
        canvas.FontSize = 15;
        canvas.DrawString(ValueText, area.X + 8, area.Bottom - 24, area.Width - 16, 18, HorizontalAlignment.Right, VerticalAlignment.Bottom);
    }
}

// アームのスライダー。右端まで滑らせるとアーム、アーム中はタップで解除
public class ArmSliderDrawable : IDrawable
{
    public float Knob { get; set; }   // 0〜1（つまみの位置）
    public bool Armed { get; set; }
    public bool Enabled { get; set; } = true;

    public void Draw(ICanvas canvas, RectF rect)
    {
        var area = rect.Inflate(-2, -2);
        float h = area.Height;
        canvas.FillColor = Armed ? Color.FromArgb("#D32F2F") : Enabled ? Color.FromArgb("#E3E7EE") : Color.FromArgb("#F2F2F2");
        canvas.FillRoundedRectangle(area, h / 2);
        canvas.FontSize = 14;
        canvas.FontColor = Armed ? Colors.White : Enabled ? Colors.DimGray : Colors.LightGray;
        string text = Armed ? "アーム中 ― タップで停止" : "スライドでアーム ▶▶";
        canvas.DrawString(text, area.X + h, area.Y, area.Width - h * 1.2f, h, HorizontalAlignment.Center, VerticalAlignment.Center);
        if (!Armed)
        {
            float x = area.Left + h / 2 + Knob * (area.Width - h);
            canvas.FillColor = Enabled ? Colors.SteelBlue : Colors.LightGray;
            canvas.FillCircle(x, area.Center.Y, h / 2 - 3);
        }
    }
}
