using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace LocalMediaBrowser
{
    /// <summary>
    /// Border dùng góc liên tục ("squircle") thay cho góc tròn cung. Kế thừa Border nên mọi
    /// Background / BorderBrush / BorderThickness / CornerRadius / Padding và Trigger cũ đều dùng được.
    /// CornerRadius lấy theo góc trên-trái (bo đều). Khi bán kính &gt;= nửa cạnh ngắn thì tự thành viên thuốc.
    /// </summary>
    public sealed class SquircleBorder : Border
    {
        public static readonly DependencyProperty SmoothingProperty = DependencyProperty.Register(
            nameof(Smoothing), typeof(double), typeof(SquircleBorder),
            new FrameworkPropertyMetadata(0.6, FrameworkPropertyMetadataOptions.AffectsRender));

        /// <summary>0 = góc tròn thường, 0.6 = độ mượt của iOS.</summary>
        public double Smoothing
        {
            get => (double)GetValue(SmoothingProperty);
            set => SetValue(SmoothingProperty, value);
        }

        private Geometry? _outer;
        private Geometry? _ring;
        private (double w, double h, double r, double s, Thickness t) _key;

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w <= 0 || h <= 0) return;

            double r = CornerRadius.TopLeft;
            double s = Math.Clamp(Smoothing, 0.0, 1.0);
            Thickness t = BorderThickness;

            var key = (w, h, r, s, t);
            if (_outer == null || !key.Equals(_key))
            {
                _key = key;
                _outer = Build(new Rect(0, 0, w, h), r, s);

                bool hasBorder = t.Left > 0 || t.Top > 0 || t.Right > 0 || t.Bottom > 0;
                if (hasBorder)
                {
                    double iw = Math.Max(0, w - t.Left - t.Right);
                    double ih = Math.Max(0, h - t.Top - t.Bottom);
                    double ir = Math.Max(0, r - (t.Left + t.Top + t.Right + t.Bottom) / 4.0);
                    var inner = Build(new Rect(t.Left, t.Top, iw, ih), ir, s);
                    var ring = new CombinedGeometry(GeometryCombineMode.Exclude, _outer, inner);
                    ring.Freeze();
                    _ring = ring;
                }
                else
                {
                    _ring = null;
                }
            }

            if (Background != null) dc.DrawGeometry(Background, null, _outer);
            if (BorderBrush != null && _ring != null) dc.DrawGeometry(BorderBrush, null, _ring);
        }

        // ---------- hình học ----------

        private readonly record struct CornerParams(double A, double B, double C, double D, double P, double Arc, double R);

        private static double Rad(double deg) => deg * Math.PI / 180.0;

        private static CornerParams ComputeCorner(double r, double smoothing, double budget)
        {
            double s = smoothing;
            double p = (1.0 + s) * r;

            // Không đủ chỗ cho phần chuyển tiếp: ưu tiên giữ bán kính, giảm độ mượt.
            double maxS = budget / r - 1.0;
            s = Math.Min(s, maxS);
            p = Math.Min(p, budget);

            double arcMeasure = 90.0 * (1.0 - s);
            double arc = Math.Sin(Rad(arcMeasure / 2.0)) * r * Math.Sqrt(2.0);

            double alpha = (90.0 - arcMeasure) / 2.0;
            double p3p4 = r * Math.Tan(Rad(alpha / 2.0));

            double beta = 45.0 * s;
            double c = p3p4 * Math.Cos(Rad(beta));
            double d = c * Math.Tan(Rad(beta));

            double b = (p - arc - c - d) / 3.0;
            double a = 2.0 * b;

            return new CornerParams(a, b, c, d, p, arc, r);
        }

        private static Geometry Build(Rect rect, double radius, double smoothing)
        {
            double w = rect.Width, h = rect.Height;
            double r = Math.Min(radius, Math.Min(w, h) / 2.0);

            if (r <= 0.01 || w <= 0 || h <= 0)
            {
                var plain = new RectangleGeometry(rect);
                plain.Freeze();
                return plain;
            }

            double budget = Math.Min(w, h) / 2.0;
            var q = ComputeCorner(r, smoothing, budget);

            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                // Duyệt theo chiều kim đồng hồ: cạnh trên -> góc TR -> cạnh phải -> góc BR -> cạnh dưới -> góc BL -> cạnh trái -> góc TL
                Point start = new(rect.Right - q.P, rect.Top);
                ctx.BeginFigure(start, true, true);

                Corner(ctx, new Point(rect.Right, rect.Top), new Vector(1, 0), new Vector(0, 1), q);
                Corner(ctx, new Point(rect.Right, rect.Bottom), new Vector(0, 1), new Vector(-1, 0), q);
                Corner(ctx, new Point(rect.Left, rect.Bottom), new Vector(-1, 0), new Vector(0, -1), q);
                Corner(ctx, new Point(rect.Left, rect.Top), new Vector(0, -1), new Vector(1, 0), q);
            }
            geo.Freeze();
            return geo;
        }

        /// <param name="v">đỉnh góc</param>
        /// <param name="din">hướng đi dọc cạnh vào góc</param>
        /// <param name="dout">hướng đi dọc cạnh ra khỏi góc</param>
        private static void Corner(StreamGeometryContext ctx, Point v, Vector din, Vector dout, CornerParams q)
        {
            Point s = v - din * q.P;
            ctx.LineTo(s, true, false);

            Point c1 = s + din * q.A;
            Point c2 = s + din * (q.A + q.B);
            Point e1 = s + din * (q.A + q.B + q.C) + dout * q.D;
            ctx.BezierTo(c1, c2, e1, true, false);

            Point e2 = e1 + din * q.Arc + dout * q.Arc;
            ctx.ArcTo(e2, new Size(q.R, q.R), 0, false, SweepDirection.Clockwise, true, false);

            Point c3 = e2 + din * q.D + dout * q.C;
            Point c4 = e2 + din * q.D + dout * (q.B + q.C);
            Point e3 = v + dout * q.P;
            ctx.BezierTo(c3, c4, e3, true, false);
        }
    }
}
