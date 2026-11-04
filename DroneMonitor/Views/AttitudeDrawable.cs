namespace DroneMonitor.Views;

// 機体の姿勢を 3D の線画で描く（Monitor タブ）。斜め後ろ上から見た図。
// 描画用の座標: x 前、y 右、z 下（ピッチは機首上げが +、ロールは右下がりが +）。表示用なので向きの細部は気にしない。
// ファームの機体座標（z が上、ロール = 機体 x、ピッチ = 機体 y）とは別物。届いた PRY の角度をそのまま当てはめている
public class AttitudeDrawable : IDrawable
{
    private float _pitch, _roll, _yaw; // [rad]

    public void Set(float pitch, float roll, float yaw)
    {
        _pitch = pitch; _roll = roll; _yaw = yaw;
    }

    public void Draw(ICanvas canvas, RectF rect)
    {
        float cx = rect.Center.X, cy = rect.Center.Y + rect.Height * 0.05f;
        float s = Math.Min(rect.Width, rect.Height) * 0.38f;

        // 機体座標 → 世界座標（Z-Y-X、ヨーは表示しないで向きを固定する）
        float cp = MathF.Cos(_pitch), sp = MathF.Sin(_pitch), cr = MathF.Cos(_roll), sr = MathF.Sin(_roll);
        (float x, float y, float z) Body(float x, float y, float z)
        {
            // ロール（x 軸まわり）→ ピッチ（y 軸まわり）
            float y1 = y * cr - z * sr, z1 = y * sr + z * cr;
            return (x * cp + z1 * sp, y1, -x * sp + z1 * cp);
        }
        // 世界座標 → 画面。後ろ上 25° から見る（x は奥、y は右、z は下）
        const float tilt = 0.44f;
        float ct = MathF.Cos(tilt), st = MathF.Sin(tilt);
        PointF Screen((float x, float y, float z) p)
        {
            float depth = p.x * ct - p.z * st;
            float up = p.x * st - p.z * ct; // 奥（前）ほど画面の上、z（下）は画面の下
            float k = 1f / (1f + depth * 0.25f); // 少しだけ遠近をつける
            return new PointF(cx + p.y * s * k, cy - up * s * k);
        }

        // 水平の基準（地面の枠）
        canvas.StrokeColor = Colors.LightGray;
        canvas.StrokeSize = 1;
        var g = new[] { (1f, -1f, 0.35f), (1f, 1f, 0.35f), (-1f, 1f, 0.35f), (-1f, -1f, 0.35f) }.Select(Screen).ToArray();
        for (int i = 0; i < 4; i++) canvas.DrawLine(g[i], g[(i + 1) % 4]);

        // 胴体（前後）と左右の腕、推力の向き（上）
        var nose = Screen(Body(0.9f, 0, 0)); var tail = Screen(Body(-0.7f, 0, 0));
        var left = Screen(Body(0, -0.8f, 0)); var right = Screen(Body(0, 0.8f, 0));
        var top = Screen(Body(0, 0, -0.6f)); var center = Screen(Body(0, 0, 0));
        canvas.StrokeSize = 4;
        canvas.StrokeColor = Colors.DimGray; canvas.DrawLine(tail, nose);
        canvas.StrokeColor = Colors.SteelBlue; canvas.DrawLine(left, right);
        canvas.StrokeColor = Colors.OrangeRed; canvas.StrokeSize = 2; canvas.DrawLine(center, top);
        canvas.FillColor = Colors.Red; canvas.FillCircle(nose, 5);
        canvas.FillColor = Colors.SteelBlue; canvas.FillCircle(right, 4);

        canvas.FontSize = 13;
        canvas.FontColor = Colors.Black;
        float d = 180f / MathF.PI;
        canvas.DrawString($"P {_pitch * d:+0.0;-0.0}°  R {_roll * d:+0.0;-0.0}°  Y {_yaw * d:+0;-0}°",
                          rect.X, rect.Y + 2, rect.Width, 18, HorizontalAlignment.Center, VerticalAlignment.Top);
        canvas.FontSize = 11;
        canvas.FontColor = Colors.Gray;
        canvas.DrawString("赤＝機首、青＝右", rect.X, rect.Bottom - 16, rect.Width, 14, HorizontalAlignment.Center, VerticalAlignment.Bottom);
    }
}
