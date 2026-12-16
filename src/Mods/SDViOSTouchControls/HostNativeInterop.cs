using System;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace SDViOSTouchControls
{
    [StructLayout(LayoutKind.Sequential)]
    public struct NativeTileInfo
    {
        public byte Present;
        public byte SheetIdx;
        public byte KindFlags;
        public byte Pad;
        public ushort TileIdx;
        public ushort AnimFrameCount;
        public int AnimIntervalMs;
    }

    /// <summary>
    /// Fast, Windows-compilable FFI + Host reflection bridge to `libsdv_native.a` and `SDViOS` host services.
    /// On iOS, calls directly into statically linked `__Internal` C ABI exports; on desktop builds, degrades safely to no-op.
    /// </summary>
    public static unsafe class HostNativeInterop
    {
        private const string LibName = "__Internal";

        private static bool _initialized;
        private static bool _nativeAvailable;
        private static bool _jitEnabled;
        private static bool _metalAvailable;
        private static bool _aotBundled;

        private static Action? _markBootHealthyAction;
        private static Func<IntPtr, int, int, int, IntPtr>? _createMetalNoCopyTex;

        public static bool IsNativeAvailable => _nativeAvailable;
        public static bool IsJitEnabled => _jitEnabled;
        public static bool IsMetalAvailable => _metalAvailable;
        public static bool IsAotBundled => _aotBundled;

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern uint sdv_native_version();

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern void sdv_native_free_buffer(IntPtr ptr, nuint len);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern ulong sdv_map_builder_new();

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sdv_map_builder_add_sheet(ulong builder, byte* namePtr, nuint nameLen);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sdv_map_builder_add_layer(ulong builder, byte* namePtr, nuint nameLen, ushort width, ushort height);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sdv_map_builder_set_tile(ulong builder, ushort layerIdx, ushort x, ushort y, byte sheetIdx, ushort tileIdx, byte kindFlags);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sdv_map_builder_set_animated_tile(ulong builder, ushort layerIdx, ushort x, ushort y, byte sheetIdx, ushort firstTileIdx, ushort frameCount, int intervalMs, byte kindFlags);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sdv_map_builder_add_tile_prop(ulong builder, ushort layerIdx, ushort x, ushort y, byte* keyPtr, nuint keyLen, byte valType, byte* valPtr, nuint valLen);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sdv_map_builder_finish_to_file(ulong builder, byte* outPathPtr, nuint outPathLen);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern void sdv_map_builder_free(ulong builder);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern ulong sdv_map_open(byte* pathPtr, nuint pathLen);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern void sdv_map_close(ulong handle);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sdv_map_get_layer_index(ulong handle, byte* namePtr, nuint nameLen);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sdv_map_get_tile(ulong handle, ushort layerIdx, ushort x, ushort y, NativeTileInfo* outTile);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sdv_map_set_tile_cow(ulong handle, ushort layerIdx, ushort x, ushort y, byte sheetIdx, ushort tileIdx, byte kindFlags);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sdv_map_get_prop(ulong handle, ushort layerIdx, ushort x, ushort y, byte* keyPtr, nuint keyLen, byte* outBuf, nuint outCap, byte* outType);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sdv_map_set_prop_cow(ulong handle, ushort layerIdx, ushort x, ushort y, byte* keyPtr, nuint keyLen, byte valType, byte* valPtr, nuint valLen);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern void sdv_map_stats(uint* outMaps, ulong* outMmapBytes, ulong* outCowEntries);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sdv_texvault_write_v2(byte* pathPtr, nuint pathLen, int width, int height, byte* rgbaPtr, nuint rgbaLen);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sdv_texvault_map_v2(byte* pathPtr, nuint pathLen, ulong* outHandle, int* outWidth, int* outHeight, IntPtr* outPixelPtr, nuint* outPixelLen);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern void sdv_texvault_defer_unmap(ulong handle);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern void sdv_texvault_unmap_now(ulong handle);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sdv_pak_build_from_dir(byte* modsDirPtr, nuint modsDirLen, byte* outPakPtr, nuint outPakLen, uint* outFileCount, ulong* outTotalBytes);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern ulong sdv_pak_open(byte* pathPtr, nuint pathLen);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern void sdv_pak_close(ulong handle);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sdv_pak_lookup(ulong handle, byte* keyPtr, nuint keyLen, IntPtr* outPtr, ulong* outLen);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern uint sdv_pak_entry_count(ulong handle);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sdv_audio_decode_bytes(byte* dataPtr, nuint dataLen, IntPtr* outPcm, nuint* outPcmLen, int* outSampleRate, int* outChannels);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern void sdv_audio_cache_stats(uint* outEntries, ulong* outBytes, ulong* outEvictions);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern void sdv_audio_cache_clear();

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sdv_xml_sanitize_monsters(byte* inPtr, nuint inLen, IntPtr* outPtr, nuint* outLen, uint* outRemovedCount);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sdv_quicksave_encode(byte* jsonPtr, nuint jsonLen, IntPtr* outPtr, nuint* outLen);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sdv_quicksave_decode(byte* binPtr, nuint binLen, IntPtr* outJsonPtr, nuint* outJsonLen);

        public static void Initialize()
        {
            if (_initialized) return;
            _initialized = true;

            try
            {
                var hostAsm = AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => string.Equals(a.GetName().Name, "SDViOS", StringComparison.OrdinalIgnoreCase));

                if (hostAsm != null)
                {
                    var nbType = hostAsm.GetType("SDViOS.Compatibility.NativeBridge");
                    if (nbType != null)
                    {
                        var availProp = nbType.GetProperty("IsAvailable", BindingFlags.Public | BindingFlags.Static);
                        if (availProp?.GetValue(null) is bool b) _nativeAvailable = b;
                    }

                    var jitType = hostAsm.GetType("SDViOS.Compatibility.RuntimeJitDetector");
                    if (jitType != null)
                    {
                        if (jitType.GetProperty("IsJitAvailable", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) is bool j)
                            _jitEnabled = j;
                        if (jitType.GetProperty("IsAotCoreBundled", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) is bool a)
                            _aotBundled = a;
                    }

                    var metalType = hostAsm.GetType("SDViOS.Graphics.MetalSurfaceBridge");
                    if (metalType != null)
                    {
                        if (metalType.GetProperty("IsAvailable", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) is bool m)
                            _metalAvailable = m;

                        var mCreate = metalType.GetMethod("CreateNoCopyTextureFromPageAlignedRgba", BindingFlags.Public | BindingFlags.Static);
                        if (mCreate != null)
                            _createMetalNoCopyTex = (Func<IntPtr, int, int, int, IntPtr>)Delegate.CreateDelegate(typeof(Func<IntPtr, int, int, int, IntPtr>), mCreate);
                    }

                    var weaverType = hostAsm.GetType("SDViOS.Compatibility.StaticHarmonyWeaver");
                    var mHealthy = weaverType?.GetMethod("MarkBootHealthy", BindingFlags.Public | BindingFlags.Static);
                    if (mHealthy != null)
                        _markBootHealthyAction = (Action)Delegate.CreateDelegate(typeof(Action), mHealthy);
                }

                if (!_nativeAvailable && OperatingSystem.IsIOS())
                {
                    try { _nativeAvailable = sdv_native_version() > 0; } catch { _nativeAvailable = false; }
                }
            }
            catch
            {
                _nativeAvailable = false;
            }
        }

        public static void MarkWeaverBootHealthy()
        {
            try { _markBootHealthyAction?.Invoke(); } catch { }
        }

        public static IntPtr CreateMetalNoCopyTexture(IntPtr pixelPtr, int pixelBytes, int width, int height)
        {
            if (!_metalAvailable || _createMetalNoCopyTex == null) return IntPtr.Zero;
            try { return _createMetalNoCopyTex(pixelPtr, pixelBytes, width, height); }
            catch { return IntPtr.Zero; }
        }

        // Tilemap helpers
        public static ulong MapBuilderNew() => _nativeAvailable ? sdv_map_builder_new() : 0;

        public static int MapBuilderAddSheet(ulong builder, string name)
        {
            if (!_nativeAvailable || builder == 0) return -1;
            byte[] b = Encoding.UTF8.GetBytes(name);
            fixed (byte* p = b) return sdv_map_builder_add_sheet(builder, p, (nuint)b.Length);
        }

        public static int MapBuilderAddLayer(ulong builder, string name, ushort width, ushort height)
        {
            if (!_nativeAvailable || builder == 0) return -1;
            byte[] b = Encoding.UTF8.GetBytes(name);
            fixed (byte* p = b) return sdv_map_builder_add_layer(builder, p, (nuint)b.Length, width, height);
        }

        public static int MapBuilderSetTile(ulong builder, ushort layerIdx, ushort x, ushort y, byte sheetIdx, ushort tileIdx, byte kindFlags)
            => _nativeAvailable && builder != 0 ? sdv_map_builder_set_tile(builder, layerIdx, x, y, sheetIdx, tileIdx, kindFlags) : -1;

        public static int MapBuilderSetAnimatedTile(ulong builder, ushort layerIdx, ushort x, ushort y, byte sheetIdx, ushort firstTileIdx, ushort frameCount, int intervalMs, byte kindFlags)
            => _nativeAvailable && builder != 0 ? sdv_map_builder_set_animated_tile(builder, layerIdx, x, y, sheetIdx, firstTileIdx, frameCount, intervalMs, kindFlags) : -1;

        public static int MapBuilderAddTileProp(ulong builder, ushort layerIdx, ushort x, ushort y, string key, byte valType, byte[] valBytes)
        {
            if (!_nativeAvailable || builder == 0) return -1;
            byte[] k = Encoding.UTF8.GetBytes(key);
            fixed (byte* kp = k)
            fixed (byte* vp = valBytes)
                return sdv_map_builder_add_tile_prop(builder, layerIdx, x, y, kp, (nuint)k.Length, valType, vp, (nuint)(valBytes?.Length ?? 0));
        }

        public static bool MapBuilderFinishToFile(ulong builder, string outPath)
        {
            if (!_nativeAvailable || builder == 0) return false;
            byte[] p = Encoding.UTF8.GetBytes(outPath);
            fixed (byte* pp = p) return sdv_map_builder_finish_to_file(builder, pp, (nuint)p.Length) == 0;
        }

        public static void MapBuilderFree(ulong builder)
        {
            if (_nativeAvailable && builder != 0) sdv_map_builder_free(builder);
        }

        public static ulong OpenMap(string path)
        {
            if (!_nativeAvailable || string.IsNullOrEmpty(path)) return 0;
            byte[] p = Encoding.UTF8.GetBytes(path);
            fixed (byte* pp = p) return sdv_map_open(pp, (nuint)p.Length);
        }

        public static void CloseMap(ulong handle)
        {
            if (_nativeAvailable && handle != 0) sdv_map_close(handle);
        }

        public static int GetMapLayerIndex(ulong handle, string name)
        {
            if (!_nativeAvailable || handle == 0) return -1;
            byte[] n = Encoding.UTF8.GetBytes(name);
            fixed (byte* np = n) return sdv_map_get_layer_index(handle, np, (nuint)n.Length);
        }

        public static bool GetMapTile(ulong handle, ushort layerIdx, ushort x, ushort y, out NativeTileInfo tile)
        {
            tile = default;
            if (!_nativeAvailable || handle == 0) return false;
            fixed (NativeTileInfo* tp = &tile) return sdv_map_get_tile(handle, layerIdx, x, y, tp) == 0;
        }

        public static bool SetMapTileCow(ulong handle, ushort layerIdx, ushort x, ushort y, byte sheetIdx, ushort tileIdx, byte kindFlags)
            => _nativeAvailable && handle != 0 && sdv_map_set_tile_cow(handle, layerIdx, x, y, sheetIdx, tileIdx, kindFlags) == 0;

        public static int GetMapProp(ulong handle, ushort layerIdx, ushort x, ushort y, string key, byte[] outBuf, out byte outType)
        {
            outType = 0;
            if (!_nativeAvailable || handle == 0 || outBuf == null || outBuf.Length == 0) return -1;
            byte[] k = Encoding.UTF8.GetBytes(key);
            byte t = 0;
            int rc;
            fixed (byte* kp = k)
            fixed (byte* ob = outBuf)
                rc = sdv_map_get_prop(handle, layerIdx, x, y, kp, (nuint)k.Length, ob, (nuint)outBuf.Length, &t);
            outType = t;
            return rc;
        }

        public static bool SetMapPropCow(ulong handle, ushort layerIdx, ushort x, ushort y, string key, byte valType, byte[] valBytes)
        {
            if (!_nativeAvailable || handle == 0) return false;
            byte[] k = Encoding.UTF8.GetBytes(key);
            fixed (byte* kp = k)
            fixed (byte* vp = valBytes)
                return sdv_map_set_prop_cow(handle, layerIdx, x, y, kp, (nuint)k.Length, valType, vp, (nuint)(valBytes?.Length ?? 0)) == 0;
        }

        public static (uint maps, ulong mmapBytes, ulong cowEntries) GetMapStats()
        {
            if (!_nativeAvailable) return (0, 0, 0);
            uint m = 0; ulong b = 0, c = 0;
            sdv_map_stats(&m, &b, &c);
            return (m, b, c);
        }

        // TextureVault v2 helpers
        public static bool WriteVaultV2(string path, int width, int height, IntPtr rgbaPtr, int rgbaLen)
        {
            if (!_nativeAvailable || rgbaPtr == IntPtr.Zero) return false;
            byte[] p = Encoding.UTF8.GetBytes(path);
            fixed (byte* pp = p) return sdv_texvault_write_v2(pp, (nuint)p.Length, width, height, (byte*)rgbaPtr, (nuint)rgbaLen) == 0;
        }

        public static bool MapVaultV2(string path, out ulong handle, out int width, out int height, out IntPtr pixelPtr, out int pixelLen)
        {
            handle = 0; width = 0; height = 0; pixelPtr = IntPtr.Zero; pixelLen = 0;
            if (!_nativeAvailable) return false;
            byte[] p = Encoding.UTF8.GetBytes(path);
            ulong h = 0; int w = 0, ht = 0; IntPtr ptr = IntPtr.Zero; nuint len = 0;
            int rc;
            fixed (byte* pp = p) rc = sdv_texvault_map_v2(pp, (nuint)p.Length, &h, &w, &ht, &ptr, &len);
            if (rc != 0) return false;
            handle = h; width = w; height = ht; pixelPtr = ptr; pixelLen = (int)len;
            return true;
        }

        public static void DeferUnmapVault(ulong handle)
        {
            if (_nativeAvailable && handle != 0) sdv_texvault_defer_unmap(handle);
        }

        public static void UnmapVaultNow(ulong handle)
        {
            if (_nativeAvailable && handle != 0) sdv_texvault_unmap_now(handle);
        }

        // .sdvpak helpers
        public static bool BuildModPak(string modsDir, string outPakPath, out uint fileCount, out ulong totalBytes)
        {
            fileCount = 0; totalBytes = 0;
            if (!_nativeAvailable) return false;
            byte[] m = Encoding.UTF8.GetBytes(modsDir);
            byte[] o = Encoding.UTF8.GetBytes(outPakPath);
            uint fc = 0; ulong tb = 0;
            int rc;
            fixed (byte* mp = m)
            fixed (byte* op = o)
                rc = sdv_pak_build_from_dir(mp, (nuint)m.Length, op, (nuint)o.Length, &fc, &tb);
            fileCount = fc; totalBytes = tb;
            return rc == 0;
        }

        public static ulong OpenModPak(string path)
        {
            if (!_nativeAvailable) return 0;
            byte[] p = Encoding.UTF8.GetBytes(path);
            fixed (byte* pp = p) return sdv_pak_open(pp, (nuint)p.Length);
        }

        public static void CloseModPak(ulong handle)
        {
            if (_nativeAvailable && handle != 0) sdv_pak_close(handle);
        }

        public static bool LookupModPak(ulong handle, string key, out IntPtr ptr, out long len)
        {
            ptr = IntPtr.Zero; len = 0;
            if (!_nativeAvailable || handle == 0) return false;
            byte[] k = Encoding.UTF8.GetBytes(key);
            IntPtr p = IntPtr.Zero; ulong l = 0;
            int rc;
            fixed (byte* kp = k) rc = sdv_pak_lookup(handle, kp, (nuint)k.Length, &p, &l);
            if (rc != 0) return false;
            ptr = p; len = (long)l;
            return true;
        }

        public static uint GetModPakEntryCount(ulong handle)
            => _nativeAvailable && handle != 0 ? sdv_pak_entry_count(handle) : 0;

        // Audio helpers
        public static bool DecodeAudioBytes(byte[] rawData, out byte[]? pcmBytes, out int sampleRate, out int channels)
        {
            pcmBytes = null; sampleRate = 0; channels = 0;
            if (!_nativeAvailable || rawData == null || rawData.Length == 0) return false;
            IntPtr p = IntPtr.Zero; nuint len = 0; int sr = 0, ch = 0;
            int rc;
            fixed (byte* dp = rawData)
                rc = sdv_audio_decode_bytes(dp, (nuint)rawData.Length, &p, &len, &sr, &ch);
            if (rc != 0 || p == IntPtr.Zero || len == 0) return false;
            try
            {
                pcmBytes = new byte[(int)len];
                Marshal.Copy(p, pcmBytes, 0, (int)len);
                sampleRate = sr;
                channels = ch;
                return true;
            }
            finally
            {
                sdv_native_free_buffer(p, len);
            }
        }

        public static (uint entries, ulong bytes, ulong evictions) GetAudioCacheStats()
        {
            if (!_nativeAvailable) return (0, 0, 0);
            uint e = 0; ulong b = 0, ev = 0;
            sdv_audio_cache_stats(&e, &b, &ev);
            return (e, b, ev);
        }

        public static void ClearAudioCache()
        {
            if (_nativeAvailable) sdv_audio_cache_clear();
        }

        // XML & QuickSave binary helpers
        public static byte[]? SanitizeSaveXml(byte[] xmlBytes, out uint removedCount)
        {
            removedCount = 0;
            if (!_nativeAvailable || xmlBytes == null || xmlBytes.Length == 0) return null;
            IntPtr op = IntPtr.Zero; nuint olen = 0; uint rem = 0;
            int rc;
            fixed (byte* ip = xmlBytes)
                rc = sdv_xml_sanitize_monsters(ip, (nuint)xmlBytes.Length, &op, &olen, &rem);
            removedCount = rem;
            if (rc != 0 || op == IntPtr.Zero || olen == 0) return null;
            try
            {
                byte[] res = new byte[(int)olen];
                Marshal.Copy(op, res, 0, (int)olen);
                return res;
            }
            finally
            {
                sdv_native_free_buffer(op, olen);
            }
        }

        public static byte[]? EncodeQuickSaveBinary(byte[] jsonBytes)
        {
            if (!_nativeAvailable || jsonBytes == null || jsonBytes.Length == 0) return null;
            IntPtr op = IntPtr.Zero; nuint olen = 0;
            int rc;
            fixed (byte* ip = jsonBytes) rc = sdv_quicksave_encode(ip, (nuint)jsonBytes.Length, &op, &olen);
            if (rc != 0 || op == IntPtr.Zero || olen == 0) return null;
            try
            {
                byte[] res = new byte[(int)olen];
                Marshal.Copy(op, res, 0, (int)olen);
                return res;
            }
            finally
            {
                sdv_native_free_buffer(op, olen);
            }
        }

        public static byte[]? DecodeQuickSaveBinary(byte[] binBytes)
        {
            if (!_nativeAvailable || binBytes == null || binBytes.Length == 0) return null;
            IntPtr op = IntPtr.Zero; nuint olen = 0;
            int rc;
            fixed (byte* ip = binBytes) rc = sdv_quicksave_decode(ip, (nuint)binBytes.Length, &op, &olen);
            if (rc != 0 || op == IntPtr.Zero || olen == 0) return null;
            try
            {
                byte[] res = new byte[(int)olen];
                Marshal.Copy(op, res, 0, (int)olen);
                return res;
            }
            finally
            {
                sdv_native_free_buffer(op, olen);
            }
        }
    }
}
