#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LocalMediaBrowser.Core.Adblock
{
    public enum NativeFilterListFormat : byte
    {
        Standard = 0,
        Hosts = 1
    }

    public sealed class FilterListCompileEntry
    {
        public string Name { get; init; } = string.Empty;
        public string RulesText { get; init; } = string.Empty;
        public NativeFilterListFormat Format { get; init; } = NativeFilterListFormat.Standard;
        public byte Permissions { get; init; } = 0xFF;
    }

    /// <summary>
    /// Zero-heap-allocation value struct returned by native network evaluation.
    /// On the 90%+ allowed hot path, all reference fields remain null (0 GC pressure on the UI Thread).
    /// </summary>
    public readonly struct NativeNetworkDecision
    {
        public bool ShouldBlock { get; init; }
        public bool HasException { get; init; }
        public bool IsImportant { get; init; }
        public bool HasRedirect { get; init; }
        public string? RedirectMimeType { get; init; }
        public byte[]? RedirectBody { get; init; }
        public string? RewrittenUrl { get; init; }
    }

    public sealed class NativeCosmeticResources
    {
        public static readonly NativeCosmeticResources Empty = new();

        public string ElementHideCss { get; init; } = string.Empty;
        public string InjectedScript { get; init; } = string.Empty;
        public string ProceduralActionsJson { get; init; } = string.Empty;
        public string ExceptionsJson { get; init; } = string.Empty;
        public int HideSelectorCount { get; init; }
        public bool GenericHide { get; init; }
    }

    /// <summary>
    /// SafeHandle owning a native <c>BnEngineHandle*</c> from <c>Tools/bn_adblock.dll</c>.
    /// Guarantees deterministic native cleanup and thread-safe reference counting across hot swaps.
    /// </summary>
    public sealed class SafeAdBlockEngineHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeAdBlockEngineHandle() : base(ownsHandle: true) { }

        internal SafeAdBlockEngineHandle(IntPtr existingHandle) : base(ownsHandle: true)
        {
            SetHandle(existingHandle);
        }

        protected override bool ReleaseHandle()
        {
            if (handle != IntPtr.Zero)
            {
                try
                {
                    NativeAdBlockInterop.bn_adblock_engine_destroy(handle);
                }
                catch
                {
                    // Never throw inside CriticalFinalizerObject.ReleaseHandle
                }
            }
            return true;
        }
    }

    /// <summary>
    /// P/Invoke (<see cref="LibraryImportAttribute"/>) interop layer for <c>Tools/bn_adblock.dll</c> (<c>brave/adblock-rust</c>).
    /// Automatically probes <c>Tools\bn_adblock.dll</c> and falls back cleanly without throwing if missing or incompatible.
    /// </summary>
    public static partial class NativeAdBlockInterop
    {
        private const string DllName = "bn_adblock";
        public const uint ExpectedAbiVersion = 1;

        private static readonly object s_probeSync = new();
        private static bool s_probed;
        private static bool s_available;
        private static string s_statusReason = "Not probed";

        static NativeAdBlockInterop()
        {
            try
            {
                NativeLibrary.SetDllImportResolver(typeof(NativeAdBlockInterop).Assembly, ResolveNativeDll);
            }
            catch
            {
                // Ignore if a resolver was already registered on the assembly
            }
        }

        private static IntPtr ResolveNativeDll(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
        {
            if (!string.Equals(libraryName, DllName, StringComparison.OrdinalIgnoreCase))
                return IntPtr.Zero;

            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string toolsDll = Path.Combine(baseDir, "Tools", "bn_adblock.dll");
            if (File.Exists(toolsDll) && NativeLibrary.TryLoad(toolsDll, out IntPtr toolsHandle))
                return toolsHandle;

            string rootDll = Path.Combine(baseDir, "bn_adblock.dll");
            if (File.Exists(rootDll) && NativeLibrary.TryLoad(rootDll, out IntPtr rootHandle))
                return rootHandle;

            return IntPtr.Zero;
        }

        public static string NativeStatusReason
        {
            get
            {
                EnsureProbed();
                return s_statusReason;
            }
        }

        public static bool IsAvailable
        {
            get
            {
                EnsureProbed();
                return s_available;
            }
        }

        private static void EnsureProbed()
        {
            if (s_probed) return;
            lock (s_probeSync)
            {
                if (s_probed) return;
                try
                {
                    uint abi = bn_adblock_abi_version();
                    if (abi == ExpectedAbiVersion)
                    {
                        s_available = true;
                        s_statusReason = $"Native adblock-rust active (ABI v{abi})";
                    }
                    else
                    {
                        s_available = false;
                        s_statusReason = $"ABI mismatch (expected v{ExpectedAbiVersion}, found v{abi}) — using C# fallback";
                    }
                }
                catch (DllNotFoundException)
                {
                    s_available = false;
                    s_statusReason = "Tools\\bn_adblock.dll not found — using C# fallback";
                }
                catch (BadImageFormatException)
                {
                    s_available = false;
                    s_statusReason = "Tools\\bn_adblock.dll architecture mismatch — using C# fallback";
                }
                catch (Exception ex)
                {
                    s_available = false;
                    s_statusReason = $"Native DLL unavailable ({ex.GetType().Name}) — using C# fallback";
                }
                finally
                {
                    s_probed = true;
                }
            }
        }

        // ════════════════════════ C-ABI STRUCTS (MATCHING RUST #[repr(C)]) ════════════════════════

        [StructLayout(LayoutKind.Sequential)]
        internal struct BnByteBuffer
        {
            public IntPtr Ptr;
            public nuint Len;
            public nuint Cap;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal unsafe struct BnFilterListInput
        {
            public byte* TextPtr;
            public nuint TextLen;
            public byte Format;
            public byte Permissions;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BnCompileStats
        {
            public uint ListCount;
            public uint ApproxNetworkRules;
            public uint ApproxCosmeticRules;
            public uint ResourceCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct BnNetworkResult
        {
            public byte Matched;
            public byte HasException;
            public byte Important;
            public byte HasRedirect;
            public IntPtr RedirectMime;
            public BnByteBuffer RedirectBody;
            public IntPtr RewrittenUrl;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct BnCosmeticResult
        {
            public IntPtr ElementHideCss;
            public IntPtr InjectedScript;
            public IntPtr ProceduralActionsJson;
            public IntPtr ExceptionsJson;
            public uint HideSelectorCount;
            public byte GenericHide;
        }

        // ════════════════════════ SOURCE-GENERATED P/INVOKE (LibraryImport, UTF-8) ════════════════════════

        [LibraryImport(DllName)]
        internal static partial uint bn_adblock_abi_version();

        [LibraryImport(DllName, StringMarshalling = StringMarshalling.Utf8)]
        internal static partial int bn_adblock_assemble_ubo_resources(
            string webAccessibleDir,
            string redirectMapJsPath,
            out BnByteBuffer outJson);

        [LibraryImport(DllName)]
        internal static unsafe partial int bn_adblock_compile_to_blob(
            BnFilterListInput* listsPtr,
            nuint listsLen,
            byte* extraResourcesJsonPtr,
            nuint extraResourcesJsonLen,
            out BnByteBuffer outBlob,
            out BnCompileStats outStats);

        [LibraryImport(DllName)]
        internal static unsafe partial IntPtr bn_adblock_engine_from_blob(
            byte* blobPtr,
            nuint blobLen,
            byte* extraResourcesJsonPtr,
            nuint extraResourcesJsonLen);

        [LibraryImport(DllName)]
        internal static partial void bn_adblock_engine_get_counts(
            IntPtr handle,
            out uint outNetworkRules,
            out uint outCosmeticRules);

        [LibraryImport(DllName)]
        internal static partial void bn_adblock_engine_destroy(IntPtr handle);

        [LibraryImport(DllName, StringMarshalling = StringMarshalling.Utf8)]
        internal static partial int bn_adblock_check_network(
            IntPtr handle,
            string url,
            string sourceUrl,
            string requestType,
            out BnNetworkResult outResult);

        [LibraryImport(DllName, StringMarshalling = StringMarshalling.Utf8)]
        internal static partial int bn_adblock_url_cosmetic_resources(
            IntPtr handle,
            string url,
            out BnCosmeticResult outResult);

        [LibraryImport(DllName, StringMarshalling = StringMarshalling.Utf8)]
        internal static partial int bn_adblock_hidden_class_id_selectors(
            IntPtr handle,
            string classesJson,
            string idsJson,
            string exceptionsJson,
            out IntPtr outCss);

        [LibraryImport(DllName)]
        internal static partial void bn_adblock_free_buffer(BnByteBuffer buf);

        [LibraryImport(DllName)]
        internal static partial void bn_adblock_free_string(IntPtr ptr);

        [LibraryImport(DllName)]
        internal static partial void bn_adblock_free_network_result(ref BnNetworkResult res);

        [LibraryImport(DllName)]
        internal static partial void bn_adblock_free_cosmetic_result(ref BnCosmeticResult res);

        // ════════════════════════ SAFE MANAGED WRAPPERS ════════════════════════

        public static string? TryAssembleUboResourcesJson(string webAccessibleDir, string redirectResourcesJsPath)
        {
            if (!IsAvailable) return null;
            if (!Directory.Exists(webAccessibleDir) || !File.Exists(redirectResourcesJsPath))
                return null;

            BnByteBuffer buf = default;
            try
            {
                int rc = bn_adblock_assemble_ubo_resources(webAccessibleDir, redirectResourcesJsPath, out buf);
                if (rc != 0 || buf.Ptr == IntPtr.Zero || buf.Len == 0)
                    return null;

                int byteLen = checked((int)buf.Len);
                unsafe
                {
                    return Encoding.UTF8.GetString((byte*)buf.Ptr, byteLen);
                }
            }
            catch
            {
                return null;
            }
            finally
            {
                if (buf.Ptr != IntPtr.Zero)
                    bn_adblock_free_buffer(buf);
            }
        }

        public static unsafe bool TryCompileListsToBlob(
            IReadOnlyList<FilterListCompileEntry> entries,
            string? extraResourcesJson,
            out byte[] blobBytes,
            out BnCompileStats stats)
        {
            blobBytes = Array.Empty<byte>();
            stats = default;

            if (!IsAvailable || entries.Count == 0)
                return false;

            var utf8Buffers = new byte[entries.Count][];
            var handles = new GCHandle[entries.Count];
            var nativeInputs = new BnFilterListInput[entries.Count];
            byte[] extraResUtf8 = string.IsNullOrWhiteSpace(extraResourcesJson)
                ? Array.Empty<byte>()
                : Encoding.UTF8.GetBytes(extraResourcesJson);

            BnByteBuffer outBlob = default;
            try
            {
                for (int i = 0; i < entries.Count; i++)
                {
                    utf8Buffers[i] = Encoding.UTF8.GetBytes(entries[i].RulesText ?? string.Empty);
                    handles[i] = GCHandle.Alloc(utf8Buffers[i], GCHandleType.Pinned);
                    nativeInputs[i] = new BnFilterListInput
                    {
                        TextPtr = (byte*)handles[i].AddrOfPinnedObject(),
                        TextLen = (nuint)utf8Buffers[i].Length,
                        Format = (byte)entries[i].Format,
                        Permissions = entries[i].Permissions
                    };
                }

                fixed (BnFilterListInput* pInputs = nativeInputs)
                fixed (byte* pExtra = extraResUtf8)
                {
                    int rc = bn_adblock_compile_to_blob(
                        pInputs,
                        (nuint)nativeInputs.Length,
                        pExtra,
                        (nuint)extraResUtf8.Length,
                        out outBlob,
                        out stats);

                    if (rc != 0 || outBlob.Ptr == IntPtr.Zero || outBlob.Len == 0)
                        return false;

                    int len = checked((int)outBlob.Len);
                    blobBytes = new byte[len];
                    Marshal.Copy(outBlob.Ptr, blobBytes, 0, len);
                    return true;
                }
            }
            catch
            {
                blobBytes = Array.Empty<byte>();
                return false;
            }
            finally
            {
                if (outBlob.Ptr != IntPtr.Zero)
                    bn_adblock_free_buffer(outBlob);

                for (int i = 0; i < handles.Length; i++)
                {
                    if (handles[i].IsAllocated)
                        handles[i].Free();
                }
            }
        }

        public static unsafe SafeAdBlockEngineHandle? TryLoadEngineFromBlob(
            ReadOnlySpan<byte> blobBytes,
            string? extraResourcesJson = null)
        {
            if (!IsAvailable || blobBytes.IsEmpty)
                return null;

            byte[] extraUtf8 = string.IsNullOrWhiteSpace(extraResourcesJson)
                ? Array.Empty<byte>()
                : Encoding.UTF8.GetBytes(extraResourcesJson);

            try
            {
                fixed (byte* pBlob = blobBytes)
                fixed (byte* pExtra = extraUtf8)
                {
                    IntPtr rawHandle = bn_adblock_engine_from_blob(
                        pBlob,
                        (nuint)blobBytes.Length,
                        pExtra,
                        (nuint)extraUtf8.Length);

                    if (rawHandle == IntPtr.Zero)
                        return null;

                    return new SafeAdBlockEngineHandle(rawHandle);
                }
            }
            catch
            {
                return null;
            }
        }

        public static (int NetworkRules, int CosmeticRules) GetEngineRuleCounts(SafeAdBlockEngineHandle? engineHandle)
        {
            if (engineHandle == null || engineHandle.IsClosed || engineHandle.IsInvalid)
                return (0, 0);

            bool addedRef = false;
            try
            {
                engineHandle.DangerousAddRef(ref addedRef);
                if (!addedRef) return (0, 0);
                bn_adblock_engine_get_counts(engineHandle.DangerousGetHandle(), out uint net, out uint cos);
                return ((int)net, (int)cos);
            }
            catch
            {
                return (0, 0);
            }
            finally
            {
                if (addedRef) engineHandle.DangerousRelease();
            }
        }

        /// <summary>
        /// Evaluates a network request on the native <c>adblock-rust</c> engine.
        /// When the request is allowed without redirect/rewrite, returns immediately with 0 managed heap allocations.
        /// </summary>
        public static bool TryCheckNetworkRequest(
            SafeAdBlockEngineHandle? engineHandle,
            string url,
            string? sourceUrl,
            string requestType,
            out NativeNetworkDecision decision)
        {
            decision = default;
            if (engineHandle == null || engineHandle.IsClosed || engineHandle.IsInvalid || string.IsNullOrEmpty(url))
                return false;

            bool addedRef = false;
            BnNetworkResult raw = default;
            try
            {
                engineHandle.DangerousAddRef(ref addedRef);
                if (!addedRef) return false;

                int rc = bn_adblock_check_network(
                    engineHandle.DangerousGetHandle(),
                    url,
                    sourceUrl ?? string.Empty,
                    requestType,
                    out raw);

                if (rc != 0)
                    return false;

                // Fast path (90%+ of requests): 0 output pointers allocated by Rust -> skip free P/Invoke & skip heap allocs!
                if (raw.Matched == 0 && raw.HasRedirect == 0 && raw.RewrittenUrl == IntPtr.Zero)
                {
                    if (raw.HasException != 0)
                    {
                        decision = new NativeNetworkDecision { HasException = true };
                    }
                    return true;
                }

                string? mime = raw.RedirectMime != IntPtr.Zero
                    ? Marshal.PtrToStringUTF8(raw.RedirectMime)
                    : null;

                byte[]? body = null;
                if (raw.HasRedirect != 0 && raw.RedirectBody.Ptr != IntPtr.Zero)
                {
                    int bodyLen = checked((int)raw.RedirectBody.Len);
                    body = bodyLen > 0 ? new byte[bodyLen] : Array.Empty<byte>();
                    if (bodyLen > 0)
                        Marshal.Copy(raw.RedirectBody.Ptr, body, 0, bodyLen);
                }
                else if (raw.HasRedirect != 0)
                {
                    body = Array.Empty<byte>();
                }

                string? rewritten = raw.RewrittenUrl != IntPtr.Zero
                    ? Marshal.PtrToStringUTF8(raw.RewrittenUrl)
                    : null;

                decision = new NativeNetworkDecision
                {
                    ShouldBlock = raw.Matched != 0,
                    HasException = raw.HasException != 0,
                    IsImportant = raw.Important != 0,
                    HasRedirect = raw.HasRedirect != 0 && !string.IsNullOrEmpty(mime) && body != null,
                    RedirectMimeType = mime,
                    RedirectBody = body,
                    RewrittenUrl = rewritten
                };
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (raw.RedirectMime != IntPtr.Zero || raw.RedirectBody.Ptr != IntPtr.Zero || raw.RewrittenUrl != IntPtr.Zero)
                {
                    try { bn_adblock_free_network_result(ref raw); } catch { }
                }
                if (addedRef)
                    engineHandle.DangerousRelease();
            }
        }

        public static NativeCosmeticResources GetUrlCosmeticResources(
            SafeAdBlockEngineHandle? engineHandle,
            string? url)
        {
            if (engineHandle == null || engineHandle.IsClosed || engineHandle.IsInvalid || string.IsNullOrWhiteSpace(url))
                return NativeCosmeticResources.Empty;

            bool addedRef = false;
            BnCosmeticResult raw = default;
            try
            {
                engineHandle.DangerousAddRef(ref addedRef);
                if (!addedRef) return NativeCosmeticResources.Empty;

                int rc = bn_adblock_url_cosmetic_resources(engineHandle.DangerousGetHandle(), url, out raw);
                if (rc != 0)
                    return NativeCosmeticResources.Empty;

                return new NativeCosmeticResources
                {
                    ElementHideCss = raw.ElementHideCss != IntPtr.Zero
                        ? (Marshal.PtrToStringUTF8(raw.ElementHideCss) ?? string.Empty)
                        : string.Empty,
                    InjectedScript = raw.InjectedScript != IntPtr.Zero
                        ? (Marshal.PtrToStringUTF8(raw.InjectedScript) ?? string.Empty)
                        : string.Empty,
                    ProceduralActionsJson = raw.ProceduralActionsJson != IntPtr.Zero
                        ? (Marshal.PtrToStringUTF8(raw.ProceduralActionsJson) ?? string.Empty)
                        : string.Empty,
                    ExceptionsJson = raw.ExceptionsJson != IntPtr.Zero
                        ? (Marshal.PtrToStringUTF8(raw.ExceptionsJson) ?? string.Empty)
                        : string.Empty,
                    HideSelectorCount = (int)raw.HideSelectorCount,
                    GenericHide = raw.GenericHide != 0
                };
            }
            catch
            {
                return NativeCosmeticResources.Empty;
            }
            finally
            {
                if (raw.ElementHideCss != IntPtr.Zero ||
                    raw.InjectedScript != IntPtr.Zero ||
                    raw.ProceduralActionsJson != IntPtr.Zero ||
                    raw.ExceptionsJson != IntPtr.Zero)
                {
                    try { bn_adblock_free_cosmetic_result(ref raw); } catch { }
                }
                if (addedRef)
                    engineHandle.DangerousRelease();
            }
        }
    }
}
