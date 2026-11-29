using System;
using System.Runtime.InteropServices;
using System.Text;

namespace LocalMediaBrowser
{
    /// <summary>
    /// Biên dịch HLSL lúc chạy bằng d3dcompiler_47.dll (có sẵn trong Windows 10/11).
    /// Nhờ vậy dự án không cần bước fxc/MSBuild riêng cho shader và có thể thử nhiều biến thể (QUALITY).
    /// </summary>
    internal static class HlslCompiler
    {
        [ComImport, Guid("8BA5FB08-5195-40e2-AC58-0D989C3A0102"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ID3DBlob
        {
            [PreserveSig] IntPtr GetBufferPointer();
            [PreserveSig] UIntPtr GetBufferSize();
        }

        [DllImport("d3dcompiler_47.dll", EntryPoint = "D3DCompile", CallingConvention = CallingConvention.StdCall)]
        private static extern int D3DCompile(
            byte[] srcData, UIntPtr srcDataSize,
            [MarshalAs(UnmanagedType.LPStr)] string? sourceName,
            IntPtr defines, IntPtr include,
            [MarshalAs(UnmanagedType.LPStr)] string entryPoint,
            [MarshalAs(UnmanagedType.LPStr)] string target,
            uint flags1, uint flags2,
            [MarshalAs(UnmanagedType.Interface)] out ID3DBlob code,
            [MarshalAs(UnmanagedType.Interface)] out ID3DBlob? errors);

        private const uint D3DCOMPILE_OPTIMIZATION_LEVEL3 = 1u << 15;

        private static byte[] ReadBlob(ID3DBlob blob)
        {
            int size = checked((int)blob.GetBufferSize().ToUInt32());
            var bytes = new byte[size];
            Marshal.Copy(blob.GetBufferPointer(), bytes, 0, size);
            return bytes;
        }

        /// <summary>Trả về bytecode; ném InvalidOperationException kèm thông báo lỗi của trình biên dịch nếu thất bại.</summary>
        public static byte[] Compile(string source, string entryPoint, string target, int quality)
        {
            string full = $"#define QUALITY {quality}\n{source}";
            byte[] data = Encoding.UTF8.GetBytes(full);

            int hr = D3DCompile(data, (UIntPtr)data.Length, "LiquidGlass.hlsl", IntPtr.Zero, IntPtr.Zero,
                                entryPoint, target, D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, out var code, out var errors);

            if (hr < 0)
            {
                string msg = errors != null ? Encoding.ASCII.GetString(ReadBlob(errors)) : $"HRESULT 0x{hr:X8}";
                throw new InvalidOperationException("HLSL: " + msg);
            }
            return ReadBlob(code);
        }
    }
}
