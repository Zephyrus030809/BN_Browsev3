using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace LocalMediaBrowser
{
    /// <summary>
    /// Apple HIG / SwiftUI spring model (response + dampingFraction), khối lượng = 1.
    /// Không có "duration" cố định: chuyển động do độ cứng (k), giảm chấn (c) và vận tốc ban đầu quyết định.
    /// </summary>
    public readonly struct SpringParameters
    {
        public double Response { get; }
        public double DampingFraction { get; }
        public double Stiffness { get; }
        public double Damping { get; }

        public SpringParameters(double response, double dampingFraction)
        {
            Response = Math.Max(0.05, response);
            DampingFraction = Math.Max(0.05, dampingFraction);

            double omega = 2.0 * Math.PI / Response;
            Stiffness = omega * omega;
            Damping = 2.0 * DampingFraction * omega;
        }

        /// <summary>Tương đương SwiftUI iOS 17 .spring(duration:bounce:). bounce: 0 = mượt, 0.3 = nảy vừa, &lt;0 = quá giảm chấn.</summary>
        public static SpringParameters FromDuration(double duration, double bounce)
        {
            bounce = Math.Clamp(bounce, -0.9, 0.95);
            double ratio = bounce >= 0 ? 1.0 - bounce : 1.0 / (1.0 + bounce);
            return new SpringParameters(duration, ratio);
        }

        /// <summary>Thời gian ước lượng để biên độ còn ~1% (dùng cho CSS transition / hẹn giờ đồng bộ).</summary>
        public double SettlingTime
        {
            get
            {
                double omega = 2.0 * Math.PI / Response;
                double z = DampingFraction;
                double decay = z < 1.0 ? z * omega : omega * (z - Math.Sqrt(z * z - 1.0));
                return Math.Clamp(4.6 / Math.Max(decay, 0.01), 0.1, 3.0);
            }
        }

        /// <summary>
        /// Xuất đường cong spring thành CSS linear() để animation phía web (trang Thẻ mới, lớp làm mờ)
        /// dùng cùng một vật lý với phía WPF.
        /// </summary>
        public (string Easing, double Seconds) ToCssTransition(int samples = 40)
        {
            double duration = SettlingTime;
            var sb = new StringBuilder("linear(");
            double x = 0, v = 0, t = 0;
            const double h = 1.0 / 240.0;

            for (int i = 0; i <= samples; i++)
            {
                double at = i * duration / samples;
                while (t < at)
                {
                    SpringMath.Rk4(ref x, ref v, 1.0, Stiffness, Damping, h);
                    t += h;
                }
                double value = i == samples ? 1.0 : x;
                if (i > 0) sb.Append(", ");
                sb.Append(value.ToString("0.###", CultureInfo.InvariantCulture));
            }
            sb.Append(')');
            return (sb.ToString(), duration);
        }

        /// <summary>Chuyển cảnh mượt, gần như không nảy (0.35 / 0.85).</summary>
        public static readonly SpringParameters Smooth = new(0.35, 0.85);
        /// <summary>Nút bấm vui, nảy rõ (0.30 / 0.70).</summary>
        public static readonly SpringParameters Playful = new(0.30, 0.70);
        /// <summary>Phản hồi tức thì cho trạng thái nhấn / micro-feedback.</summary>
        public static readonly SpringParameters Snappy = new(0.22, 0.84);
        /// <summary>Biến hình chất lỏng cho Dynamic Island và các tấm kính nổi.</summary>
        public static readonly SpringParameters FluidIsland = new(0.38, 0.76);
        /// <summary>Quán tính êm cho ánh sáng phản chiếu theo con trỏ và parallax.</summary>
        public static readonly SpringParameters Gentle = new(0.45, 0.88);
        /// <summary>Bám theo ngón tay/chuột khi đang kéo (SwiftUI interactiveSpring).</summary>
        public static readonly SpringParameters Interactive = new(0.15, 0.86);
        /// <summary>Nảy mạnh cho lúc "xuất hiện" quan trọng (thẻ mới, hoàn tất tải).</summary>
        public static readonly SpringParameters Bouncy = new(0.45, 0.58);
    }

    internal static class SpringMath
    {
        /// <summary>Một bước RK4 cho dao động tắt dần x'' = -k(x - target) - c x'.</summary>
        public static void Rk4(ref double x, ref double v, double target, double k, double c, double h)
        {
            double a1 = -k * (x - target) - c * v;
            double v1 = v;

            double x2 = x + 0.5 * h * v1;
            double v2 = v + 0.5 * h * a1;
            double a2 = -k * (x2 - target) - c * v2;

            double x3 = x + 0.5 * h * v2;
            double v3 = v + 0.5 * h * a2;
            double a3 = -k * (x3 - target) - c * v3;

            double x4 = x + h * v3;
            double v4 = v + h * a3;
            double a4 = -k * (x4 - target) - c * v4;

            x += (h / 6.0) * (v1 + 2.0 * v2 + 2.0 * v3 + v4);
            v += (h / 6.0) * (a1 + 2.0 * a2 + 2.0 * a3 + a4);
        }
    }

    public static class MotionMath
    {
        /// <summary>
        /// Vị trí sẽ dừng lại nếu thả tay với vận tốc hiện tại (giống UIScrollView deceleration).
        /// Dùng để quyết định mở/đóng theo "ý định" của cú vuốt thay vì ngưỡng vận tốc cứng.
        /// </summary>
        public static double Project(double position, double velocity, double decelerationRate = 0.994)
            => position + velocity / 1000.0 * decelerationRate / (1.0 - decelerationRate);

        /// <summary>Kéo quá biên thì có lực cản đàn hồi (rubber-band) như iOS.</summary>
        public static double Rubberband(double value, double min, double max, double resistance = 0.22)
        {
            if (value > max) return max + (value - max) * resistance;
            if (value < min) return min - (min - value) * resistance;
            return value;
        }

        public static double Lerp(double a, double b, double t) => a + (b - a) * t;
    }

    /// <summary>
    /// Spring 1 chiều có thể ngắt giữa chừng (interruptible), bảo toàn động lượng khi đổi đích.
    /// </summary>
    public sealed class SpringScalar
    {
        private readonly AppleMotionEngine _engine;
        private readonly Action<double> _onUpdate;
        private readonly Action? _onSettled;
        private readonly double _precision;
        private Action? _once;
        private bool _settledNotified = true;

        internal bool Registered;

        public double Current { get; private set; }
        public double Target { get; private set; }
        public double Velocity { get; private set; }
        public SpringParameters Parameters { get; private set; }
        public bool IsSettled { get; private set; } = true;

        internal SpringScalar(
            AppleMotionEngine engine,
            double initialValue,
            SpringParameters parameters,
            Action<double> onUpdate,
            Action? onSettled,
            double precision)
        {
            _engine = engine;
            Current = initialValue;
            Target = initialValue;
            Parameters = parameters;
            _onUpdate = onUpdate;
            _onSettled = onSettled;
            _precision = precision;
        }

        /// <summary>
        /// Đổi đích từ đúng vị trí + vận tốc hiện tại. initialVelocity (đơn vị/giây) ghi đè vận tốc nếu có.
        /// onSettledOnce chạy đúng một lần khi spring dừng ở đích này; bị huỷ nếu có SetTarget/Snap mới chen vào.
        /// </summary>
        public void SetTarget(double target, SpringParameters? overrideParams = null, double? initialVelocity = null, Action? onSettledOnce = null)
        {
            if (overrideParams.HasValue) Parameters = overrideParams.Value;
            if (initialVelocity.HasValue) Velocity = initialVelocity.Value;

            Target = target;
            _once = onSettledOnce;

            if (Math.Abs(Target - Current) <= _precision && Math.Abs(Velocity) <= _precision * 10.0)
            {
                Current = Target;
                Velocity = 0;
                IsSettled = true;
                _onUpdate(Current);
                NotifySettled();
                return;
            }

            IsSettled = false;
            _settledNotified = false;
            _engine.Activate(this);
        }

        /// <summary>Cộng thêm xung vận tốc tức thời (bounce, nudge, pulse).</summary>
        public void Impulse(double velocityDelta, SpringParameters? overrideParams = null)
        {
            if (overrideParams.HasValue) Parameters = overrideParams.Value;
            Velocity += velocityDelta;
            IsSettled = false;
            _settledNotified = false;
            _engine.Activate(this);
        }

        /// <summary>Đặt giá trị ngay, không animation, huỷ mọi callback đang chờ.</summary>
        public void Snap(double value)
        {
            Current = value;
            Target = value;
            Velocity = 0;
            IsSettled = true;
            _settledNotified = true;
            _once = null;
            _onUpdate(Current);
        }

        /// <summary>Đóng băng tại vị trí hiện tại (dùng khi người dùng "chộp" lấy phần tử đang bay).</summary>
        public void Stop()
        {
            Target = Current;
            Velocity = 0;
            IsSettled = true;
            _settledNotified = true;
            _once = null;
        }

        private void NotifySettled()
        {
            if (_settledNotified) return;
            _settledNotified = true;

            var once = _once;
            _once = null;
            _onSettled?.Invoke();
            once?.Invoke();
        }

        internal void Step(double dt)
        {
            if (IsSettled) return;

            double k = Parameters.Stiffness;
            double c = Parameters.Damping;
            double x = Current;
            double v = Velocity;
            double target = Target;

            // Chia nhỏ <= 1/120s để RK4 luôn ổn định trên màn 60–240Hz.
            const double maxSubStep = 1.0 / 120.0;
            double remaining = dt;
            while (remaining > 1e-9)
            {
                double h = Math.Min(remaining, maxSubStep);
                remaining -= h;
                SpringMath.Rk4(ref x, ref v, target, k, c, h);
            }

            if (Math.Abs(x - target) <= _precision && Math.Abs(v) <= _precision * 12.0)
            {
                Current = target;
                Velocity = 0;
                IsSettled = true;
                _onUpdate(Current);
                NotifySettled();
            }
            else
            {
                Current = x;
                Velocity = v;
                _onUpdate(Current);
            }
        }
    }

    /// <summary>Đo vận tốc con trỏ trong cửa sổ trượt ~85ms.</summary>
    public sealed class VelocityTracker
    {
        private readonly List<(double time, double pos)> _samples = new(16);
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        public void Reset(double initialPosition)
        {
            _samples.Clear();
            _samples.Add((_clock.Elapsed.TotalSeconds, initialPosition));
        }

        public void AddSample(double position)
        {
            double now = _clock.Elapsed.TotalSeconds;
            _samples.Add((now, position));

            double cutoff = now - 0.085;
            while (_samples.Count > 2 && _samples[0].time < cutoff)
                _samples.RemoveAt(0);
        }

        public double ComputeVelocity(double maxAbsVelocity = 4500.0)
        {
            if (_samples.Count < 2) return 0;

            var first = _samples[0];
            var last = _samples[^1];

            // Dừng tay trước khi thả => không có cú vuốt.
            if (_clock.Elapsed.TotalSeconds - last.time > 0.09) return 0;

            double dt = last.time - first.time;
            if (dt < 0.002) return 0;

            return Math.Clamp((last.pos - first.pos) / dt, -maxAbsVelocity, maxAbsVelocity);
        }
    }

    /// <summary>
    /// Bộ điều phối chuyển động đồng bộ màn hình (CompositionTarget.Rendering).
    /// Chỉ duyệt các spring đang chạy; không còn spring nào thì ngủ (0% CPU).
    /// </summary>
    public sealed class AppleMotionEngine : IDisposable
    {
        private readonly List<SpringScalar> _active = new();
        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
        private long _lastTicks;
        private bool _isRunning;
        private bool _disposed;

        public SpringScalar CreateSpring(
            double initialValue,
            SpringParameters parameters,
            Action<double> onUpdate,
            Action? onSettled = null,
            double precision = 0.0008)
            => new SpringScalar(this, initialValue, parameters, onUpdate, onSettled, precision);

        internal void Activate(SpringScalar spring)
        {
            if (_disposed) return;

            if (!spring.Registered)
            {
                spring.Registered = true;
                _active.Add(spring);
            }

            if (_isRunning) return;
            _isRunning = true;
            _lastTicks = _stopwatch.ElapsedTicks;
            CompositionTarget.Rendering += OnRendering;
        }

        private void OnRendering(object? sender, EventArgs e)
        {
            long now = _stopwatch.ElapsedTicks;
            double dt = (double)(now - _lastTicks) / Stopwatch.Frequency;
            if (dt <= 0.0005) return;          // Rendering có thể bắn 2 lần/khung
            _lastTicks = now;
            if (dt > 0.05) dt = 0.05;          // cửa sổ bị treo/thu nhỏ: không nhảy vọt

            // Callback có thể kích hoạt spring khác (thêm vào cuối) -> chỉ duyệt phần có sẵn lúc đầu khung.
            int count = _active.Count;
            for (int i = 0; i < count; i++)
                _active[i].Step(dt);

            // Dọn các spring đã dừng. Spring bị callback đánh thức lại trong cùng khung sẽ được giữ lại.
            _active.RemoveAll(s =>
            {
                if (!s.IsSettled) return false;
                s.Registered = false;
                return true;
            });

            if (_active.Count == 0)
            {
                _isRunning = false;
                CompositionTarget.Rendering -= OnRendering;
            }
        }

        /// <summary>
        /// Gắn spring xúc giác cho hover / nhấn / thả. Hoạt động đúng cả khi nút chiếm chuột (capture)
        /// và khi thả chuột ra ngoài phần tử.
        /// </summary>
        public void AttachTactileSpring(FrameworkElement element, double hoverScale = 1.06, double pressScale = 0.89)
        {
            element.RenderTransformOrigin = new Point(0.5, 0.5);

            ScaleTransform scale;
            if (element.RenderTransform is ScaleTransform existing && !existing.IsFrozen)
            {
                scale = existing;
            }
            else
            {
                scale = new ScaleTransform(1.0, 1.0);
                element.RenderTransform = scale;
            }

            var spring = CreateSpring(1.0, SpringParameters.Playful, v =>
            {
                scale.ScaleX = v;
                scale.ScaleY = v;
            });

            bool pressed = false;

            void Settle(bool kick)
            {
                double target = element.IsMouseOver ? hoverScale : 1.0;
                spring.SetTarget(
                    target,
                    kick ? SpringParameters.Playful : SpringParameters.Smooth,
                    kick ? 1.6 : (double?)null);
            }

            element.MouseEnter += (_, _) => { if (!pressed) Settle(false); };
            element.MouseLeave += (_, _) => { if (!pressed) Settle(false); };

            element.PreviewMouseLeftButtonDown += (_, _) =>
            {
                pressed = true;
                spring.SetTarget(pressScale, SpringParameters.Snappy);
            };

            element.PreviewMouseLeftButtonUp += (_, _) =>
            {
                pressed = false;
                Settle(true);
            };

            element.LostMouseCapture += (_, _) =>
            {
                if (!pressed) return;
                pressed = false;
                Settle(false);
            };
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            if (_isRunning)
            {
                _isRunning = false;
                CompositionTarget.Rendering -= OnRendering;
            }

            foreach (var s in _active) s.Registered = false;
            _active.Clear();
        }
    }
}
