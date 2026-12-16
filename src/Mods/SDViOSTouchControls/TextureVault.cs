using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using SkiaSharp;
using StardewModdingAPI;
using StardewValley;

namespace SDViOSTouchControls
{
    /// <summary>
    /// Zero-Copy mmap RGBA8888 Texture Vault (No ASTC).
    /// Decodes mod PNGs natively once via SkiaSharp SKCodec into flat, file-backed RGBA8888
    /// cache entries (.rgba) and uploads subsequent loads directly to OpenGL ES via mmap(),
    /// avoiding C# LOH allocations and interpreted PNG decoding while preserving full
    /// Texture2D.GetData/SetData and Content Patcher EditImage compatibility.
    /// </summary>
    public static unsafe class TextureVault
    {
        private const int VaultMagic = 0x54564453; // "SDVT" little-endian
        private const int VaultVersion = 1;
        private const int HeaderSize = 16;
        private const int MinDiskCacheFileBytes = 4096;
        private const int MaxTextureDimension = 8192;
        private const long MaxVaultBytes = 512L * 1024L * 1024L;
        private const long PruneTargetBytes = 384L * 1024L * 1024L;

        // Darwin / iOS POSIX open() flags & prot/map constants
        private const int O_RDONLY = 0x0000;
        private const int O_RDWR = 0x0002;
        private const int O_CREAT = 0x0200;
        private const int O_TRUNC = 0x0400;
        private const int PROT_READ = 0x01;
        private const int PROT_WRITE = 0x02;
        private const int MAP_SHARED = 0x0001;
        private const int MAP_PRIVATE = 0x0002;
        private static readonly IntPtr MAP_FAILED = new IntPtr(-1);

        // OpenGL ES constants
        private const int GL_TEXTURE_2D = 0x0DE1;
        private const int GL_TEXTURE_BINDING_2D = 0x8069;
        private const int GL_UNPACK_ALIGNMENT = 0x0CF5;
        private const int GL_RGBA = 0x1908;
        private const int GL_UNSIGNED_BYTE = 0x1401;

        [DllImport("libSystem.dylib", EntryPoint = "open", SetLastError = true)]
        private static extern int posix_open(string pathname, int flags, int mode);

        [DllImport("libSystem.dylib", EntryPoint = "close")]
        private static extern int posix_close(int fd);

        [DllImport("libSystem.dylib", EntryPoint = "ftruncate")]
        private static extern int posix_ftruncate(int fd, long length);

        [DllImport("libSystem.dylib", EntryPoint = "mmap")]
        private static extern IntPtr posix_mmap(IntPtr addr, nuint length, int prot, int flags, int fd, long offset);

        [DllImport("libSystem.dylib", EntryPoint = "munmap")]
        private static extern int posix_munmap(IntPtr addr, nuint length);

        [DllImport("/System/Library/Frameworks/OpenGLES.framework/OpenGLES", EntryPoint = "glGetIntegerv")]
        private static extern void glGetIntegerv(int pname, out int data);

        [DllImport("/System/Library/Frameworks/OpenGLES.framework/OpenGLES", EntryPoint = "glBindTexture")]
        private static extern void glBindTexture(int target, int texture);

        [DllImport("/System/Library/Frameworks/OpenGLES.framework/OpenGLES", EntryPoint = "glPixelStorei")]
        private static extern void glPixelStorei(int pname, int param);

        [DllImport("/System/Library/Frameworks/OpenGLES.framework/OpenGLES", EntryPoint = "glTexImage2D")]
        private static extern void glTexImage2D(int target, int level, int internalFormat, int width, int height, int border, int format, int type, IntPtr pixels);

        [DllImport("/System/Library/Frameworks/OpenGLES.framework/OpenGLES", EntryPoint = "glFinish")]
        private static extern void glFinish();

        [DllImport("/System/Library/Frameworks/OpenGLES.framework/OpenGLES", EntryPoint = "glFlush")]
        private static extern void glFlush();

        private static bool _initialized;
        private static bool _enabled;
        private static string _vaultDir = string.Empty;
        private static IMonitor? _monitor;

        private static Action<Texture2D>? _generateGLTextureIfRequired;
        private static FieldInfo? _glTextureField;
        private static Action<Action>? _blockOnUIThread;
        private static ConstructorInfo? _rawTextureDataCtor;

        private static readonly object _prewarmIndexLock = new object();
        private static readonly HashSet<string> _sessionStartVaultFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public static string VaultDirectory => _vaultDir;
        public static int Hits { get; private set; }
        public static int Misses { get; private set; }
        public static int RawFastLoads { get; private set; }

        public static void Initialize(IMonitor monitor)
        {
            if (_initialized)
                return;
            _initialized = true;
            _monitor = monitor;

            try
            {
                if (!OperatingSystem.IsIOS() && !OperatingSystem.IsMacOS())
                {
                    _enabled = false;
                    return;
                }

                string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                string killSwitch = Path.Combine(docs, "disable_texture_vault.txt");
                if (!TouchOverlaySettings.Instance.EnableTextureVault || File.Exists(killSwitch))
                {
                    _enabled = false;
                    monitor.Log("[TextureVault] Disabled via config or disable_texture_vault.txt.", LogLevel.Info);
                    return;
                }

                _vaultDir = ResolveVaultDirectory(docs);

                var mGen = typeof(Texture2D).GetMethod("GenerateGLTextureIfRequired", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (mGen != null)
                    _generateGLTextureIfRequired = (Action<Texture2D>)Delegate.CreateDelegate(typeof(Action<Texture2D>), mGen);

                _glTextureField = typeof(Texture).GetField("glTexture", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

                var threadingType = typeof(Game).Assembly.GetType("Microsoft.Xna.Framework.Threading");
                var mBlock = threadingType?.GetMethod("BlockOnUIThread", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public, null, new[] { typeof(Action) }, null);
                if (mBlock != null)
                    _blockOnUIThread = (Action<Action>)Delegate.CreateDelegate(typeof(Action<Action>), mBlock);

                var smapiAsm = typeof(Mod).Assembly;
                var rawType = smapiAsm.GetType("StardewModdingAPI.Framework.Content.RawTextureData");
                _rawTextureDataCtor = rawType?.GetConstructor(
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null,
                    new[] { typeof(int), typeof(int), typeof(Color[]) },
                    null);

                if (_generateGLTextureIfRequired == null || _glTextureField == null || _blockOnUIThread == null)
                {
                    monitor.Log("[TextureVault] Required MonoGame GL/Threading internals missing; TextureVault inactive.", LogLevel.Warn);
                    _enabled = false;
                    return;
                }

                _enabled = true;
                monitor.Log($"[TextureVault] Initialized mmap RGBA8888 vault (dir='{_vaultDir}').", LogLevel.Info);

                string dirSnapshot = _vaultDir;
                Task.Run(() => EnforceVaultQuota(dirSnapshot));
            }
            catch (Exception ex)
            {
                _enabled = false;
                monitor.Log($"[TextureVault] Initialization failed: {ex.Message}", LogLevel.Warn);
            }
        }

        private static string ResolveVaultDirectory(string docs)
        {
            try
            {
                string iosCaches = Path.GetFullPath(Path.Combine(docs, "..", "Library", "Caches", "SDViOS", "TextureVault"));
                Directory.CreateDirectory(iosCaches);
                return iosCaches;
            }
            catch
            {
                string fallback = Path.Combine(docs, ".sdvios_cache", "TextureVault");
                Directory.CreateDirectory(fallback);
                return fallback;
            }
        }

        private static string ComputeVaultKey(FileInfo file)
        {
            string sig = $"{file.FullName.ToLowerInvariant()}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sig));
            return Convert.ToHexString(hash).ToLowerInvariant()[..32];
        }

        private static void RecordStartupVaultFile(string vaultPath)
        {
            try
            {
                if (Game1.gameMode != 6)
                {
                    string? locName = Game1.currentLocation?.Name;
                    if (!string.Equals(locName, "FarmHouse", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(locName, "Farm", StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                }

                string fileName = Path.GetFileName(vaultPath);
                if (string.IsNullOrEmpty(fileName))
                    return;

                lock (_prewarmIndexLock)
                {
                    if (_sessionStartVaultFiles.Count < 128)
                    {
                        _sessionStartVaultFiles.Add(fileName);
                    }
                }
            }
            catch { }
        }

        public static void SavePrewarmIndex()
        {
            try
            {
                if (!_enabled || string.IsNullOrEmpty(_vaultDir))
                    return;

                string[] snapshot;
                lock (_prewarmIndexLock)
                {
                    if (_sessionStartVaultFiles.Count == 0)
                        return;
                    snapshot = _sessionStartVaultFiles.ToArray();
                }

                string indexPath = Path.Combine(_vaultDir, "prewarm_index.txt");
                string tmpPath = indexPath + ".tmp";
                File.WriteAllLines(tmpPath, snapshot);
                File.Move(tmpPath, indexPath, overwrite: true);
            }
            catch { }
        }

        public static bool TryLoadTexture2D(FileInfo? file, string assetName, out Texture2D? result)
        {
            result = null;
            if (!_enabled || file == null || !file.Exists)
                return false;

            var gd = Game1.graphics?.GraphicsDevice;
            if (gd == null || gd.IsDisposed)
                return false;

            try
            {
                string key = ComputeVaultKey(file);
                string vaultPathV2 = Path.Combine(_vaultDir, key + ".v2.rgba");
                string vaultPath = Path.Combine(_vaultDir, key + ".rgba");

                // 0. Vault v2 HIT (16 KB page-aligned + deferred 3-frame unmap ring -> zero glFinish stall)
                if (HostNativeInterop.IsNativeAvailable &&
                    File.Exists(vaultPathV2) &&
                    HostNativeInterop.MapVaultV2(vaultPathV2, out ulong v2Handle, out int v2W, out int v2H, out IntPtr v2Ptr, out int v2Len))
                {
                    if (TouchOverlaySettings.Instance.EnableMetalTextureVault && HostNativeInterop.IsMetalAvailable)
                    {
                        HostNativeInterop.CreateMetalNoCopyTexture(v2Ptr, v2Len, v2W, v2H);
                    }
                    result = UploadRgbaPointerToTexture2D(gd, v2W, v2H, assetName, v2Ptr, useDeferredFlush: true);
                    if (result != null)
                    {
                        HostNativeInterop.DeferUnmapVault(v2Handle);
                        Hits++;
                        RecordStartupVaultFile(vaultPathV2);
                        return true;
                    }
                    HostNativeInterop.UnmapVaultNow(v2Handle);
                }

                // 1. Vault v1 HIT: mmap directly into glTexImage2D (0 ms PNG decode, 0 LOH allocation)
                if (File.Exists(vaultPath) && TryUploadFromVaultFile(gd, vaultPath, assetName, out result))
                {
                    Hits++;
                    RecordStartupVaultFile(vaultPath);
                    if (Hits <= 3 || Hits % 50 == 0)
                        _monitor?.Log($"[TextureVault] HIT ({Hits} hits, {Misses} misses): {file.Name}", LogLevel.Trace);
                    return true;
                }

                // 2. Vault MISS: Native SKCodec decode directly into mmap'd .rgba file (or HGlobal for tiny files)
                using var codec = SKCodec.Create(file.FullName);
                if (codec == null)
                    return false;

                int width = codec.Info.Width;
                int height = codec.Info.Height;
                if (width <= 0 || height <= 0 || width > MaxTextureDimension || height > MaxTextureDimension)
                    return false;

                long pixelBytes = (long)width * height * 4L;
                var targetInfo = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);

                if (file.Length >= MinDiskCacheFileBytes)
                {
                    if (HostNativeInterop.IsNativeAvailable)
                    {
                        IntPtr buf = Marshal.AllocHGlobal((int)pixelBytes);
                        try
                        {
                            var decodeRes = codec.GetPixels(targetInfo, buf);
                            if (decodeRes != SKCodecResult.Success && decodeRes != SKCodecResult.IncompleteInput)
                                return false;

                            HostNativeInterop.WriteVaultV2(vaultPathV2, width, height, buf, (int)pixelBytes);
                            result = UploadRgbaPointerToTexture2D(gd, width, height, assetName, buf, useDeferredFlush: false);
                            if (result != null)
                            {
                                Misses++;
                                RecordStartupVaultFile(vaultPathV2);
                                return true;
                            }
                            return false;
                        }
                        finally
                        {
                            Marshal.FreeHGlobal(buf);
                        }
                    }

                    long totalBytes = HeaderSize + pixelBytes;
                    string tmpPath = $"{vaultPath}.{Environment.CurrentManagedThreadId}.tmp";
                    int fd = -1;
                    IntPtr mapPtr = MAP_FAILED;
                    bool uploaded = false;

                    try
                    {
                        fd = posix_open(tmpPath, O_RDWR | O_CREAT | O_TRUNC, 0x1A4 /* 0644 */);
                        if (fd < 0 || posix_ftruncate(fd, totalBytes) != 0)
                            return false;

                        mapPtr = posix_mmap(IntPtr.Zero, (nuint)totalBytes, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
                        if (mapPtr == MAP_FAILED || mapPtr == IntPtr.Zero)
                            return false;

                        int* header = (int*)mapPtr;
                        header[0] = VaultMagic;
                        header[1] = VaultVersion;
                        header[2] = width;
                        header[3] = height;

                        IntPtr pixelsPtr = IntPtr.Add(mapPtr, HeaderSize);
                        var decodeRes = codec.GetPixels(targetInfo, pixelsPtr);
                        if (decodeRes != SKCodecResult.Success && decodeRes != SKCodecResult.IncompleteInput)
                            return false;

                        result = UploadRgbaPointerToTexture2D(gd, width, height, assetName, pixelsPtr);
                        uploaded = result != null;
                    }
                    finally
                    {
                        if (mapPtr != MAP_FAILED && mapPtr != IntPtr.Zero)
                            posix_munmap(mapPtr, (nuint)totalBytes);
                        if (fd >= 0)
                            posix_close(fd);

                        if (uploaded)
                        {
                            try { File.Move(tmpPath, vaultPath, overwrite: true); } catch { try { File.Delete(tmpPath); } catch { } }
                        }
                        else
                        {
                            try { File.Delete(tmpPath); } catch { }
                        }
                    }

                    if (uploaded)
                    {
                        Misses++;
                        RecordStartupVaultFile(vaultPath);
                        return true;
                    }
                    return false;
                }
                else
                {
                    // Small textures (<4 KB PNG): decode natively via HGlobal to avoid APFS small-file churn
                    IntPtr buf = Marshal.AllocHGlobal((int)pixelBytes);
                    try
                    {
                        var decodeRes = codec.GetPixels(targetInfo, buf);
                        if (decodeRes != SKCodecResult.Success && decodeRes != SKCodecResult.IncompleteInput)
                            return false;

                        result = UploadRgbaPointerToTexture2D(gd, width, height, assetName, buf);
                        if (result != null)
                        {
                            Misses++;
                            return true;
                        }
                        return false;
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(buf);
                    }
                }
            }
            catch (Exception ex)
            {
                _monitor?.Log($"[TextureVault] Fallback to SMAPI for '{file.Name}': {ex.Message}", LogLevel.Trace);
                result = null;
                return false;
            }
        }

        public static bool TryLoadRawImageData(FileInfo? file, out IRawTextureData? result)
        {
            result = null;
            if (!_enabled || _rawTextureDataCtor == null || file == null || !file.Exists)
                return false;

            try
            {
                string key = ComputeVaultKey(file);
                string vaultPath = Path.Combine(_vaultDir, key + ".rgba");

                // 1. Vault HIT: mmap and copy straight into uninitialized Color[] (0 PNG decode, 0 SKBitmap/SKPMColor arrays)
                if (File.Exists(vaultPath) && TryLoadRawFromVaultFile(vaultPath, out result))
                {
                    RawFastLoads++;
                    RecordStartupVaultFile(vaultPath);
                    return true;
                }

                // 2. Vault MISS: Native SKCodec decode directly into Color[] (eliminates SKBitmap + SKColor[] + SKPMColor[] LOH allocations)
                using var codec = SKCodec.Create(file.FullName);
                if (codec == null)
                    return false;

                int width = codec.Info.Width;
                int height = codec.Info.Height;
                if (width <= 0 || height <= 0 || width > MaxTextureDimension || height > MaxTextureDimension)
                    return false;

                long pixelBytes = (long)width * height * 4L;
                var targetInfo = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
                Color[] data = GC.AllocateUninitializedArray<Color>(width * height);

                fixed (Color* dstPtr = data)
                {
                    var decodeRes = codec.GetPixels(targetInfo, (IntPtr)dstPtr);
                    if (decodeRes != SKCodecResult.Success && decodeRes != SKCodecResult.IncompleteInput)
                        return false;

                    if (file.Length >= MinDiskCacheFileBytes)
                    {
                        WriteVaultFileFromPointer(vaultPath, width, height, (IntPtr)dstPtr, pixelBytes);
                        RecordStartupVaultFile(vaultPath);
                    }
                }

                result = (IRawTextureData)_rawTextureDataCtor.Invoke(new object[] { width, height, data });
                RawFastLoads++;
                return true;
            }
            catch
            {
                result = null;
                return false;
            }
        }

        private static bool TryUploadFromVaultFile(GraphicsDevice gd, string vaultPath, string assetName, out Texture2D? texture)
        {
            texture = null;
            int fd = -1;
            IntPtr mapPtr = MAP_FAILED;
            long mapSize = 0;

            try
            {
                var fi = new FileInfo(vaultPath);
                if (!fi.Exists || fi.Length <= HeaderSize)
                    return false;

                mapSize = fi.Length;
                fd = posix_open(vaultPath, O_RDONLY, 0);
                if (fd < 0)
                    return false;

                mapPtr = posix_mmap(IntPtr.Zero, (nuint)mapSize, PROT_READ, MAP_PRIVATE, fd, 0);
                if (mapPtr == MAP_FAILED || mapPtr == IntPtr.Zero)
                    return false;

                int* header = (int*)mapPtr;
                int magic = header[0];
                int version = header[1];
                int width = header[2];
                int height = header[3];

                if (magic != VaultMagic || version != VaultVersion ||
                    width <= 0 || height <= 0 || width > MaxTextureDimension || height > MaxTextureDimension)
                {
                    return false;
                }

                long expectedSize = HeaderSize + ((long)width * height * 4L);
                if (expectedSize != mapSize)
                    return false;

                IntPtr pixelsPtr = IntPtr.Add(mapPtr, HeaderSize);
                texture = UploadRgbaPointerToTexture2D(gd, width, height, assetName, pixelsPtr);
                return texture != null;
            }
            finally
            {
                if (mapPtr != MAP_FAILED && mapPtr != IntPtr.Zero && mapSize > 0)
                    posix_munmap(mapPtr, (nuint)mapSize);
                if (fd >= 0)
                    posix_close(fd);
            }
        }

        private static bool TryLoadRawFromVaultFile(string vaultPath, out IRawTextureData? raw)
        {
            raw = null;
            int fd = -1;
            IntPtr mapPtr = MAP_FAILED;
            long mapSize = 0;

            try
            {
                var fi = new FileInfo(vaultPath);
                if (!fi.Exists || fi.Length <= HeaderSize)
                    return false;

                mapSize = fi.Length;
                fd = posix_open(vaultPath, O_RDONLY, 0);
                if (fd < 0)
                    return false;

                mapPtr = posix_mmap(IntPtr.Zero, (nuint)mapSize, PROT_READ, MAP_PRIVATE, fd, 0);
                if (mapPtr == MAP_FAILED || mapPtr == IntPtr.Zero)
                    return false;

                int* header = (int*)mapPtr;
                int magic = header[0];
                int version = header[1];
                int width = header[2];
                int height = header[3];

                if (magic != VaultMagic || version != VaultVersion ||
                    width <= 0 || height <= 0 || width > MaxTextureDimension || height > MaxTextureDimension)
                {
                    return false;
                }

                long pixelBytes = (long)width * height * 4L;
                if (HeaderSize + pixelBytes != mapSize)
                    return false;

                Color[] data = GC.AllocateUninitializedArray<Color>(width * height);
                fixed (Color* dstPtr = data)
                {
                    Buffer.MemoryCopy((void*)IntPtr.Add(mapPtr, HeaderSize), dstPtr, pixelBytes, pixelBytes);
                }

                raw = (IRawTextureData)_rawTextureDataCtor!.Invoke(new object[] { width, height, data });
                return true;
            }
            finally
            {
                if (mapPtr != MAP_FAILED && mapPtr != IntPtr.Zero && mapSize > 0)
                    posix_munmap(mapPtr, (nuint)mapSize);
                if (fd >= 0)
                    posix_close(fd);
            }
        }

        private static void WriteVaultFileFromPointer(string vaultPath, int width, int height, IntPtr pixelsPtr, long pixelBytes)
        {
            string tmpPath = $"{vaultPath}.{Environment.CurrentManagedThreadId}.tmp";
            long totalBytes = HeaderSize + pixelBytes;
            int fd = -1;
            IntPtr mapPtr = MAP_FAILED;
            bool ok = false;

            try
            {
                fd = posix_open(tmpPath, O_RDWR | O_CREAT | O_TRUNC, 0x1A4 /* 0644 */);
                if (fd < 0 || posix_ftruncate(fd, totalBytes) != 0)
                    return;

                mapPtr = posix_mmap(IntPtr.Zero, (nuint)totalBytes, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
                if (mapPtr == MAP_FAILED || mapPtr == IntPtr.Zero)
                    return;

                int* header = (int*)mapPtr;
                header[0] = VaultMagic;
                header[1] = VaultVersion;
                header[2] = width;
                header[3] = height;

                Buffer.MemoryCopy((void*)pixelsPtr, (void*)IntPtr.Add(mapPtr, HeaderSize), pixelBytes, pixelBytes);
                ok = true;
            }
            catch { }
            finally
            {
                if (mapPtr != MAP_FAILED && mapPtr != IntPtr.Zero)
                    posix_munmap(mapPtr, (nuint)totalBytes);
                if (fd >= 0)
                    posix_close(fd);

                if (ok)
                {
                    try { File.Move(tmpPath, vaultPath, overwrite: true); } catch { try { File.Delete(tmpPath); } catch { } }
                }
                else
                {
                    try { File.Delete(tmpPath); } catch { }
                }
            }
        }

        private static Texture2D? UploadRgbaPointerToTexture2D(GraphicsDevice gd, int width, int height, string assetName, IntPtr pixelsPtr, bool useDeferredFlush = false)
        {
            var tex = new Texture2D(gd, width, height) { Name = assetName };
            _blockOnUIThread!(() =>
            {
                glGetIntegerv(GL_TEXTURE_BINDING_2D, out int prevTex);
                _generateGLTextureIfRequired!(tex);
                int texId = (int)(_glTextureField!.GetValue(tex) ?? 0);
                if (texId != prevTex)
                    glBindTexture(GL_TEXTURE_2D, texId);

                glPixelStorei(GL_UNPACK_ALIGNMENT, 4);
                glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, width, height, 0, GL_RGBA, GL_UNSIGNED_BYTE, pixelsPtr);
                if (useDeferredFlush)
                    glFlush();
                else
                    glFinish();

                if (texId != prevTex)
                    glBindTexture(GL_TEXTURE_2D, prevTex);
            });
            return tex;
        }

        private static void EnforceVaultQuota(string vaultDir)
        {
            try
            {
                if (!Directory.Exists(vaultDir))
                    return;

                // Clean up any leftover .tmp files from previous interrupted sessions
                foreach (string tmp in Directory.GetFiles(vaultDir, "*.tmp"))
                {
                    try { File.Delete(tmp); } catch { }
                }

                var files = new DirectoryInfo(vaultDir).GetFiles("*.rgba");
                long total = 0;
                foreach (var f in files)
                    total += f.Length;

                if (total <= MaxVaultBytes)
                    return;

                int deleted = 0;
                foreach (var f in files.OrderBy(f => f.LastWriteTimeUtc))
                {
                    if (total <= PruneTargetBytes)
                        break;
                    try
                    {
                        long len = f.Length;
                        f.Delete();
                        total -= len;
                        deleted++;
                    }
                    catch { }
                }

                if (deleted > 0)
                {
                    _monitor?.Log($"[TextureVault] Pruned {deleted} old vault file(s) to keep disk cache under quota.", LogLevel.Trace);
                }
            }
            catch { }
        }
    }
}
