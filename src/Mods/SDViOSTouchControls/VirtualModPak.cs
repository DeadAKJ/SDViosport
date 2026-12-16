using System;
using System.IO;
using StardewModdingAPI;

namespace SDViOSTouchControls
{
    /// <summary>
    /// Optimization #4: Single-File mmap Virtual Mod Archive (.sdvpak).
    /// Eliminates 30,000+ APFS open/stat syscalls and kernel vnode pressure for large mod packs
    /// while preserving live loose-file overrides (config.json, manifest.json, and newer Files-app edits).
    /// </summary>
    public static unsafe class VirtualModPak
    {
        private static readonly object _lock = new();
        private static IMonitor? _monitor;
        private static string _modsDir = string.Empty;
        private static string _pakPath = string.Empty;
        private static ulong _pakHandle;
        private static DateTime _pakMtimeUtc;
        private static bool _initialized;
        private static bool _enabled;

        public static long PakHits { get; private set; }
        public static long LooseOverrides { get; private set; }
        public static uint EntryCount => _pakHandle != 0 ? HostNativeInterop.GetModPakEntryCount(_pakHandle) : 0;
        public static bool IsActive => _enabled && _pakHandle != 0;

        public static void Initialize(IMonitor monitor)
        {
            if (_initialized) return;
            _initialized = true;
            _monitor = monitor;

            try
            {
                string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                string killSwitch = Path.Combine(docs, "disable_sdvpak.txt");
                if (!TouchOverlaySettings.Instance.EnableVirtualModPak || File.Exists(killSwitch) || !HostNativeInterop.IsNativeAvailable)
                {
                    _enabled = false;
                    return;
                }

                _modsDir = Path.Combine(docs, "Mods");
                _pakPath = Path.Combine(_modsDir, "mods.sdvpak");
                _enabled = true;

                TryOpenExistingPak();
            }
            catch (Exception ex)
            {
                _enabled = false;
                monitor.Log($"[VirtualModPak] Init warning: {ex.Message}", LogLevel.Trace);
            }
        }

        private static void TryOpenExistingPak()
        {
            lock (_lock)
            {
                if (_pakHandle != 0)
                {
                    HostNativeInterop.CloseModPak(_pakHandle);
                    _pakHandle = 0;
                }

                if (!string.IsNullOrEmpty(_pakPath) && File.Exists(_pakPath))
                {
                    _pakMtimeUtc = File.GetLastWriteTimeUtc(_pakPath);
                    _pakHandle = HostNativeInterop.OpenModPak(_pakPath);
                    if (_pakHandle != 0)
                    {
                        _monitor?.Log($"[VirtualModPak] Mounted '{_pakPath}' ({EntryCount} packed mod assets via single mmap).", LogLevel.Info);
                    }
                }
            }
        }

        public static bool TryOpenStream(string? path, out Stream? stream)
        {
            stream = null;
            if (!IsActive || string.IsNullOrEmpty(path) || string.IsNullOrEmpty(_modsDir))
                return false;

            try
            {
                string normalized = path.Replace('\\', '/');
                string modsNorm = _modsDir.Replace('\\', '/').TrimEnd('/');
                if (!normalized.StartsWith(modsNorm + "/", StringComparison.OrdinalIgnoreCase))
                    return false;

                string rel = normalized.Substring(modsNorm.Length + 1);
                string fileName = Path.GetFileName(rel);
                if (string.Equals(fileName, "config.json", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(fileName, "manifest.json", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                // Respect newer loose-file edits in the iOS Files app
                string sysPath = path.Replace('\\', Path.DirectorySeparatorChar);
                if (File.Exists(sysPath) && File.GetLastWriteTimeUtc(sysPath) > _pakMtimeUtc)
                {
                    LooseOverrides++;
                    return false;
                }

                ulong handle = _pakHandle;
                if (handle != 0 && HostNativeInterop.LookupModPak(handle, rel, out IntPtr ptr, out long len) && ptr != IntPtr.Zero && len >= 0)
                {
                    PakHits++;
                    stream = new UnmanagedMemoryStream((byte*)ptr, len, len, FileAccess.Read);
                    return true;
                }
            }
            catch { }

            return false;
        }

        public static bool BuildPakNow(out uint fileCount, out ulong totalBytes)
        {
            fileCount = 0;
            totalBytes = 0;
            if (!HostNativeInterop.IsNativeAvailable || string.IsNullOrEmpty(_modsDir) || string.IsNullOrEmpty(_pakPath))
                return false;

            lock (_lock)
            {
                if (_pakHandle != 0)
                {
                    HostNativeInterop.CloseModPak(_pakHandle);
                    _pakHandle = 0;
                }

                bool ok = HostNativeInterop.BuildModPak(_modsDir, _pakPath, out fileCount, out totalBytes);
                if (ok)
                {
                    TryOpenExistingPak();
                }
                return ok;
            }
        }

        public static void Shutdown()
        {
            lock (_lock)
            {
                if (_pakHandle != 0)
                {
                    HostNativeInterop.CloseModPak(_pakHandle);
                    _pakHandle = 0;
                }
            }
        }
    }
}
