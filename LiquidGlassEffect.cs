#nullable enable
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Media3D;
using LocalMediaBrowser.Core.Configuration;

namespace LocalMediaBrowser
{
    /// <summary>
    /// Apple-style Liquid Glass HLSL PixelShader (PS 3.0) with persistent bytecode disk caching
    /// (<c>%LOCALAPPDATA%\Aurelius\ShaderCache\</c>) and background pre-warming so <c>d3dcompiler_47.dll</c>
    /// never blocks application startup on the UI Thread.
    /// </summary>
    public sealed class LiquidGlassEffect : ShaderEffect
    {
        private static readonly object BytecodeSync = new();
        private static byte[]? _highBytecode;
        private static byte[]? _lowBytecode;
        private static bool _highCompileAttempted;
        private static bool _lowCompileAttempted;

        private static PixelShader? _high;
        private static PixelShader? _low;

        public static string? LastError { get; private set; }

        /// <summary>
        /// Pre-loads or compiles PS 3.0 bytecode on a background thread (zero UI-thread <c>D3DCompile</c> cost).
        /// </summary>
        public static void WarmupBytecodeCacheInBackground()
        {
            _ = GetOrLoadBytecode(high: true);
            _ = GetOrLoadBytecode(high: false);
        }

        public static bool IsBytecodeReady(bool high) =>
            (high ? _highBytecode : _lowBytecode) != null;

        /// <summary>True if the GPU supports PS 3.0 and the shader compiles/loads cleanly.</summary>
        public static bool IsAvailable(bool high)
        {
            try { return Load(high) != null; }
            catch (Exception ex) { LastError = ex.Message; return false; }
        }

        private static byte[]? GetOrLoadBytecode(bool high)
        {
            lock (BytecodeSync)
            {
                ref byte[]? slot = ref (high ? ref _highBytecode : ref _lowBytecode);
                ref bool attempted = ref (high ? ref _highCompileAttempted : ref _lowCompileAttempted);
                if (slot != null) return slot;
                if (attempted) return null;
                attempted = true;

                int quality = high ? 1 : 0;
                string cacheFile = GetShaderCacheFilePath(quality);

                try
                {
                    if (File.Exists(cacheFile))
                    {
                        byte[] cached = File.ReadAllBytes(cacheFile);
                        if (cached.Length > 64)
                        {
                            slot = cached;
                            return slot;
                        }
                    }
                }
                catch { }

                try
                {
                    byte[] compiled = HlslCompiler.Compile(LiquidGlassHlsl.Source, "main", "ps_3_0", quality);
                    slot = compiled;

                    try
                    {
                        string? dir = Path.GetDirectoryName(cacheFile);
                        if (!string.IsNullOrEmpty(dir))
                            Directory.CreateDirectory(dir);
                        string tmp = cacheFile + ".tmp";
                        File.WriteAllBytes(tmp, compiled);
                        File.Move(tmp, cacheFile, overwrite: true);
                    }
                    catch { }

                    return slot;
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    return null;
                }
            }
        }

        private static string GetShaderCacheFilePath(int quality)
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"v2_apple_lg_q{quality}\n{LiquidGlassHlsl.Source}"));
            string shortHex = Convert.ToHexString(hash.AsSpan(0, 8));
            return Path.Combine(
                AureliusPaths.ShaderCacheDir,
                $"liquid_glass_q{quality}_{shortHex}.ps3");
        }

        private static PixelShader? Load(bool high)
        {
            ref PixelShader? slot = ref (high ? ref _high : ref _low);
            if (slot != null) return slot;

            if (!RenderCapability.IsPixelShaderVersionSupported(3, 0) || (RenderCapability.Tier >> 16) < 2)
            {
                LastError = "GPU/driver does not support Pixel Shader 3.0 or is below Tier 2.";
                return null;
            }

            try
            {
                byte[]? bytecode = GetOrLoadBytecode(high);
                if (bytecode == null) return null;

                var ps = new PixelShader();
                ps.SetStreamSource(new MemoryStream(bytecode, writable: false));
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
        public static readonly DependencyProperty SpecularColProperty = Reg("SpecularCol", 8);

        public static readonly DependencyProperty GlassTintProperty = DependencyProperty.Register(
            nameof(GlassTint),
            typeof(Color),
            typeof(LiquidGlassEffect),
            new UIPropertyMetadata(Color.FromRgb(0xFF, 0xFB, 0xF7), OnHighLevelTintChanged));

        public static readonly DependencyProperty TintOpacityProperty = DependencyProperty.Register(
            nameof(TintOpacity),
            typeof(double),
            typeof(LiquidGlassEffect),
            new UIPropertyMetadata(0.52, OnHighLevelTintChanged));

        public static readonly DependencyProperty SpecularColorProperty = DependencyProperty.Register(
            nameof(SpecularColor),
            typeof(Color),
            typeof(LiquidGlassEffect),
            new UIPropertyMetadata(Colors.White, OnSpecularColorChanged));

        private static void OnHighLevelTintChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not LiquidGlassEffect fx) return;
            Color c = fx.GlassTint;
            double a = Math.Clamp(fx.TintOpacity, 0.0, 1.0);
            fx.TintLight = new Point4D(c.R / 255.0, c.G / 255.0, c.B / 255.0, a);
        }

        private static void OnSpecularColorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not LiquidGlassEffect fx) return;
            Color c = fx.SpecularColor;
            fx.SpecularCol = new Point4D(c.R / 255.0, c.G / 255.0, c.B / 255.0, fx.SpecularCol.W);
        }

        public Brush Input { get => (Brush)GetValue(InputProperty); set => SetValue(InputProperty, value); }
        public Point4D Geo { get => (Point4D)GetValue(GeoProperty); set => SetValue(GeoProperty, value); }
        public Point4D Size { get => (Point4D)GetValue(SizeProperty); set => SetValue(SizeProperty, value); }
        public Point4D Opt { get => (Point4D)GetValue(OptProperty); set => SetValue(OptProperty, value); }
        public Point4D TintDark { get => (Point4D)GetValue(TintDarkProperty); set => SetValue(TintDarkProperty, value); }
        public Point4D TintLight { get => (Point4D)GetValue(TintLightProperty); set => SetValue(TintLightProperty, value); }
        public Point4D Light { get => (Point4D)GetValue(LightProperty); set => SetValue(LightProperty, value); }
        public Point4D Adapt { get => (Point4D)GetValue(AdaptProperty); set => SetValue(AdaptProperty, value); }
        public Point4D BaseCol { get => (Point4D)GetValue(BaseColProperty); set => SetValue(BaseColProperty, value); }
        public Point4D SpecularCol { get => (Point4D)GetValue(SpecularColProperty); set => SetValue(SpecularColProperty, value); }
        public Color GlassTint { get => (Color)GetValue(GlassTintProperty); set => SetValue(GlassTintProperty, value); }
        public double TintOpacity { get => (double)GetValue(TintOpacityProperty); set => SetValue(TintOpacityProperty, value); }
        public Color SpecularColor { get => (Color)GetValue(SpecularColorProperty); set => SetValue(SpecularColorProperty, value); }

        public LiquidGlassEffect(bool high)
        {
            PixelShader = Load(high) ?? throw new InvalidOperationException(LastError ?? "Shader unavailable");

            SpecularCol = new Point4D(1.0, 1.0, 1.0, 1.0);

            UpdateShaderValue(InputProperty);
            UpdateShaderValue(GeoProperty);
            UpdateShaderValue(SizeProperty);
            UpdateShaderValue(OptProperty);
            UpdateShaderValue(TintDarkProperty);
            UpdateShaderValue(TintLightProperty);
            UpdateShaderValue(LightProperty);
            UpdateShaderValue(AdaptProperty);
            UpdateShaderValue(BaseColProperty);
            UpdateShaderValue(SpecularColProperty);
        }
    }
}
