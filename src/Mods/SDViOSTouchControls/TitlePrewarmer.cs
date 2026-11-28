using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Menus;

namespace SDViOSTouchControls
{
    /// <summary>
    /// Single-Thread Title Screen Pre-Warmer (Auditor-revised Rank 3).
    /// Runs at most ONE ThreadPriority.Lowest background thread while sitting on the root TitleMenu,
    /// issuing POSIX madvise(MADV_WILLNEED) hints on:
    ///   1. The most recently modified save file,
    ///   2. TextureVault startup entries (prewarm_index.txt) for FarmHouse / Farm / save-load assets,
    ///   3. Core vanilla Content XNBs.
    /// Enforces a strict 80 MB I/O budget and aborts immediately if available OS RAM drops below 350 MB
    /// or the user leaves the root Title Screen (e.g., clicks Load / New / Co-op) to avoid APFS contention.
    /// </summary>
    public static class TitlePrewarmer
    {
        private const int O_RDONLY = 0x0000;
        private const int PROT_READ = 0x01;
        private const int MAP_PRIVATE = 0x0002;
        private const int MADV_WILLNEED = 3; // Darwin/XNU MADV_WILLNEED
        private static readonly IntPtr MAP_FAILED = new IntPtr(-1);

        private const long MaxPrewarmBytes = 80L * 1024L * 1024L;
        private const long MinAvailableMemoryMb = 350L;

        [DllImport("libSystem.dylib", EntryPoint = "open")]
        private static extern int posix_open(string pathname, int flags, int mode);

        [DllImport("libSystem.dylib", EntryPoint = "close")]
        private static extern int posix_close(int fd);

        [DllImport("libSystem.dylib", EntryPoint = "mmap")]
        private static extern IntPtr posix_mmap(IntPtr addr, nuint length, int prot, int flags, int fd, long offset);

        [DllImport("libSystem.dylib", EntryPoint = "madvise")]
        private static extern int posix_madvise(IntPtr addr, nuint length, int advice);

        [DllImport("libSystem.dylib", EntryPoint = "munmap")]
        private static extern int posix_munmap(IntPtr addr, nuint length);

        private static volatile bool _startedThisTitleSession;
        private static volatile bool _cancelled;

        public static void Cancel()
        {
            _cancelled = true;
        }

        public static void OnUpdateTicked(IMonitor monitor)
        {
            bool onRootTitle = Game1.gameMode == 0 &&
                               Game1.activeClickableMenu is TitleMenu &&
                               TitleMenu.subMenu == null;

            if (!onRootTitle)
            {
                _cancelled = true;
                if (Game1.gameMode != 0)
                {
                    _startedThisTitleSession = false;
                }
                return;
            }

            if (_startedThisTitleSession || Game1.ticks < 10)
                return;

            _startedThisTitleSession = true;

            try
            {
                if (!OperatingSystem.IsIOS() && !OperatingSystem.IsMacOS())
                    return;

                string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                string killSwitch = Path.Combine(docs, "disable_title_prewarm.txt");
                if (!TouchOverlaySettings.Instance.EnableTitlePrewarm || File.Exists(killSwitch))
                    return;

                _cancelled = false;
                string contentRoot = Game1.content?.RootDirectory ?? string.Empty;

                var worker = new Thread(() => RunPrewarm(monitor, docs, contentRoot))
                {
                    Name = "SDViOS-TitlePrewarmer",
                    IsBackground = true,
                    Priority = ThreadPriority.Lowest
                };
                worker.Start();
            }
            catch { }
        }

        private static void RunPrewarm(IMonitor monitor, string docs, string contentRoot)
        {
            long totalWarmed = 0;
            int filesWarmed = 0;

            try
            {
                var candidates = BuildCandidateList(docs, contentRoot);
                foreach (string path in candidates)
                {
                    if (_cancelled || totalWarmed >= MaxPrewarmBytes)
                        break;

                    long availMb = MemoryWatchdog.Available() / (1024 * 1024);
                    if (availMb > 0 && availMb < MinAvailableMemoryMb)
                        break;

                    long warmed = PrewarmFile(path, MaxPrewarmBytes - totalWarmed);
                    if (warmed > 0)
                    {
                        totalWarmed += warmed;
                        filesWarmed++;
                    }
                }

                if (filesWarmed > 0)
                {
                    monitor.Log(
                        $"[TitlePrewarmer] Pre-warmed {filesWarmed} file(s) ({totalWarmed / (1024.0 * 1024.0):F1} MB) via MADV_WILLNEED (cancelled={_cancelled}).",
                        LogLevel.Info);
                }
            }
            catch { }
        }

        private static List<string> BuildCandidateList(string docs, string contentRoot)
        {
            var list = new List<string>(96);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddPath(string? p)
            {
                if (!string.IsNullOrEmpty(p) && seen.Add(p))
                    list.Add(p);
            }

            // 1. Most recently played save folder (main save XML + SaveGameInfo)
            try
            {
                string[] saveRoots =
                {
                    Path.Combine(docs, "Saves"),
                    Path.Combine(docs, ".config", "StardewValley", "Saves")
                };

                FileInfo? latestSaveFile = null;
                DirectoryInfo? latestSaveDir = null;
                foreach (string root in saveRoots)
                {
                    if (!Directory.Exists(root))
                        continue;

                    foreach (string dir in Directory.GetDirectories(root))
                    {
                        if (_cancelled) return list;
                        string folderName = Path.GetFileName(dir);
                        string mainSave = Path.Combine(dir, folderName);
                        if (!File.Exists(mainSave))
                            continue;

                        var fi = new FileInfo(mainSave);
                        if (latestSaveFile == null || fi.LastWriteTimeUtc > latestSaveFile.LastWriteTimeUtc)
                        {
                            latestSaveFile = fi;
                            latestSaveDir = new DirectoryInfo(dir);
                        }
                    }
                }

                if (latestSaveFile != null && latestSaveDir != null)
                {
                    AddPath(latestSaveFile.FullName);
                    AddPath(Path.Combine(latestSaveDir.FullName, "SaveGameInfo"));
                }
            }
            catch { }

            // 2. Recorded TextureVault startup entries (FarmHouse, Farm, save-load assets)
            try
            {
                string vaultDir = TextureVault.VaultDirectory;
                if (!string.IsNullOrEmpty(vaultDir) && Directory.Exists(vaultDir))
                {
                    string indexPath = Path.Combine(vaultDir, "prewarm_index.txt");
                    if (File.Exists(indexPath))
                    {
                        foreach (string line in File.ReadAllLines(indexPath))
                        {
                            string name = line.Trim();
                            if (!string.IsNullOrEmpty(name))
                                AddPath(Path.Combine(vaultDir, name));
                        }
                    }
                    else
                    {
                        foreach (var fi in new DirectoryInfo(vaultDir).GetFiles("*.rgba")
                            .OrderByDescending(f => f.LastWriteTimeUtc)
                            .Take(48))
                        {
                            AddPath(fi.FullName);
                        }
                    }
                }
            }
            catch { }

            // 3. Core vanilla Content XNBs needed on entry
            if (!string.IsNullOrEmpty(contentRoot) && Directory.Exists(contentRoot))
            {
                string[] coreXnbs =
                {
                    Path.Combine("Maps", "springobjects.xnb"),
                    Path.Combine("LooseSprites", "Cursors.xnb"),
                    Path.Combine("Maps", "FarmHouse.xnb"),
                    Path.Combine("Maps", "spring_outdoorsTileSheet.xnb"),
                    Path.Combine("Maps", "summer_outdoorsTileSheet.xnb"),
                    Path.Combine("Maps", "fall_outdoorsTileSheet.xnb"),
                    Path.Combine("Maps", "winter_outdoorsTileSheet.xnb")
                };

                foreach (string rel in coreXnbs)
                {
                    string full = Path.Combine(contentRoot, rel);
                    if (File.Exists(full))
                        AddPath(full);
                }
            }

            return list;
        }

        private static long PrewarmFile(string path, long remainingBudget)
        {
            if (_cancelled || remainingBudget <= 0 || !File.Exists(path))
                return 0;

            int fd = -1;
            IntPtr mapPtr = MAP_FAILED;
            long mapLen = 0;

            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists || fi.Length <= 0)
                    return 0;

                mapLen = Math.Min(fi.Length, remainingBudget);
                fd = posix_open(path, O_RDONLY, 0);
                if (fd < 0)
                    return 0;

                mapPtr = posix_mmap(IntPtr.Zero, (nuint)mapLen, PROT_READ, MAP_PRIVATE, fd, 0);
                if (mapPtr == MAP_FAILED || mapPtr == IntPtr.Zero)
                    return 0;

                posix_madvise(mapPtr, (nuint)mapLen, MADV_WILLNEED);
                return mapLen;
            }
            catch
            {
                return 0;
            }
            finally
            {
                if (mapPtr != MAP_FAILED && mapPtr != IntPtr.Zero && mapLen > 0)
                    posix_munmap(mapPtr, (nuint)mapLen);
                if (fd >= 0)
                    posix_close(fd);
            }
        }
    }
}
