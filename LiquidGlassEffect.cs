using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Media3D;

namespace LocalMediaBrowser
{
    /// <summary>
    /// Hiệu ứng pixel-shader HLSL: blur biến thiên + khúc xạ SDF + tán sắc + ánh sáng viền / điểm sáng + dither.
    /// Tham số được tính lại mỗi khung hình từ kích thước phần tử, nội dung phía sau, con trỏ và trạng thái hệ thống.
    /// </summary>
    public sealed class LiquidGlassEffect : ShaderEffect
    {
        private static PixelShader? _high;
        private static PixelShader? _low;

        public static string? LastError { get; private set; }

        /// <summary>true nếu GPU hỗ trợ PS 3.0 và shader biên dịch được.</summary>
        public static bool IsAvailable(bool high)
        {
            try { return Load(high) != null; }
            catch (Exception ex) { LastError = ex.Message; return false; }
        }

        private static PixelShader? Load(bool high)
        {
            ref PixelShader? slot = ref (high ? ref _high : ref _low);
            if (slot != null) return slot;

            if (!RenderCapability.IsPixelShaderVersionSupported(3, 0) || (RenderCapability.Tier >> 16) < 2)
            {
                LastError = "GPU/driver không hỗ trợ Pixel Shader 3.0 hoặc đang ở render tier thấp.";
                return null;
            }

            try
            {
                byte[] bytecode = HlslCompiler.Compile(LiquidGlassHlsl.Source, "main", "ps_3_0", high ? 1 : 0);
                var ps = new PixelShader();
                ps.SetStreamSource(new MemoryStream(bytecode));
                slot = ps;
                return ps;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                return null;
            }
        }

        public static readonly DependencyProperty InputProperty =
            RegisterPixelShaderSamplerProperty("Input", typeof(LiquidGlassEffect), 0, SamplingMode.Bilinear);

        private static DependencyProperty Reg(string name, int register) =>
            DependencyProperty.Register(name, typeof(Point4D), typeof(LiquidGlassEffect),
                new UIPropertyMetadata(new Point4D(0, 0, 0, 0), PixelShaderConstantCallback(register)));

        public static readonly DependencyProperty GeoProperty = Reg("Geo", 0);
        public static readonly DependencyProperty SizeProperty = Reg("Size", 1);
        public static readonly DependencyProperty OptProperty = Reg("Opt", 2);
        public static readonly DependencyProperty TintDarkProperty = Reg("TintDark", 3);
        public static readonly DependencyProperty TintLightProperty = Reg("TintLight", 4);
        public static readonly DependencyProperty LightProperty = Reg("Light", 5);
        public static readonly DependencyProperty AdaptProperty = Reg("Adapt", 6);
        public static readonly DependencyProperty BaseColProperty = Reg("BaseCol", 7);

        public Brush Input { get => (Brush)GetValue(InputProperty); set => SetValue(InputProperty, value); }
        public Point4D Geo { get => (Point4D)GetValue(GeoProperty); set => SetValue(GeoProperty, value); }
        public Point4D Size { get => (Point4D)GetValue(SizeProperty); set => SetValue(SizeProperty, value); }
        public Point4D Opt { get => (Point4D)GetValue(OptProperty); set => SetValue(OptProperty, value); }
        public Point4D TintDark { get => (Point4D)GetValue(TintDarkProperty); set => SetValue(TintDarkProperty, value); }
        public Point4D TintLight { get => (Point4D)GetValue(TintLightProperty); set => SetValue(TintLightProperty, value); }
        public Point4D Light { get => (Point4D)GetValue(LightProperty); set => SetValue(LightProperty, value); }
        public Point4D Adapt { get => (Point4D)GetValue(AdaptProperty); set => SetValue(AdaptProperty, value); }
        public Point4D BaseCol { get => (Point4D)GetValue(BaseColProperty); set => SetValue(BaseColProperty, value); }

        public LiquidGlassEffect(bool high)
        {
            PixelShader = Load(high) ?? throw new InvalidOperationException(LastError ?? "Shader không khả dụng");

            UpdateShaderValue(InputProperty);
            UpdateShaderValue(GeoProperty);
            UpdateShaderValue(SizeProperty);
            UpdateShaderValue(OptProperty);
            UpdateShaderValue(TintDarkProperty);
            UpdateShaderValue(TintLightProperty);
            UpdateShaderValue(LightProperty);
            UpdateShaderValue(AdaptProperty);
            UpdateShaderValue(BaseColProperty);
        }
    }
}
