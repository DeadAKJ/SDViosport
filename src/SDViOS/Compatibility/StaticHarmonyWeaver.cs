using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SDViOS.Diagnostics;
using SDViOS.Loader;

namespace SDViOS.Compatibility
{
    /// <summary>
    /// Static Cecil IL Harmony Weaver (Optimization #6).
    /// Scans enabled SMAPI mods for [HarmonyPatch] attributes and statically weaves
    /// clean static Prefix/Postfix calls into a cached Stardew Valley.dll so patches
    /// execute natively without runtime ARM64 detours or W^X violations.
    ///
    /// Safety guards:
    /// 1. Opt-in via Documents/enable_static_harmony_weaver.txt (or AOT core mode), with kill-switch Documents/disable_static_harmony_weaver.txt.
    /// 2. Crash-recovery sentinel (weave_in_progress.lock): if previous woven boot died before TitleMenu, auto-purges cache and boots clean.
    /// 3. Composite SHA-256 cache key over Stardew Valley.dll + sorted mod DLLs.
    /// </summary>
    public static class StaticHarmonyWeaver
    {
        private const int SchemaVersion = 1;
        private static string _lockFilePath = string.Empty;
        private static string _cacheDir = string.Empty;

        public static bool IsActive { get; private set; }
        public static int WovenPatchCount { get; private set; }

        private sealed class StaticPatchSpec
        {
            public string TargetType { get; set; } = string.Empty;
            public string TargetMethod { get; set; } = string.Empty;
            public string PatchAsmPath { get; set; } = string.Empty;
            public string PatchType { get; set; } = string.Empty;
            public string PatchMethod { get; set; } = string.Empty;
            public bool IsPrefix { get; set; }
        }

        public static void MarkBootHealthy()
        {
            try
            {
                if (!string.IsNullOrEmpty(_lockFilePath) && File.Exists(_lockFilePath))
                {
                    File.Delete(_lockFilePath);
                    EngineLogger.Log("[StaticHarmonyWeaver] Boot reached TitleMenu; cleared crash sentinel.");
                }
            }
            catch { }
        }

        public static string TryWeaveOrUseCached(string sdvPath, string modsDir)
        {
            if (string.IsNullOrEmpty(sdvPath) || !File.Exists(sdvPath))
                return sdvPath;

            try
            {
                string docs = GameHost.DocumentsDir;
                if (File.Exists(Path.Combine(docs, "disable_static_harmony_weaver.txt")))
                {
                    EngineLogger.Log("[StaticHarmonyWeaver] Disabled via Documents/disable_static_harmony_weaver.txt.");
                    return sdvPath;
                }

                bool optIn = File.Exists(Path.Combine(docs, "enable_static_harmony_weaver.txt")) ||
                             RuntimeJitDetector.IsAotCoreBundled;
                if (!optIn)
                {
                    return sdvPath;
                }

                _cacheDir = ResolveCacheDir(docs);
                _lockFilePath = Path.Combine(_cacheDir, "weave_in_progress.lock");

                // Crash recovery: if previous woven launch crashed before MarkBootHealthy(), purge & bypass
                if (File.Exists(_lockFilePath))
                {
                    EngineLogger.LogWarning("[StaticHarmonyWeaver] Previous woven boot did not reach TitleMenu! Purging woven cache and falling back cleanly.");
                    try
                    {
                        foreach (var f in Directory.GetFiles(_cacheDir, "*.dll"))
                            File.Delete(f);
                        File.Delete(_lockFilePath);
                    }
                    catch { }
                    return sdvPath;
                }

                if (string.IsNullOrEmpty(modsDir) || !Directory.Exists(modsDir))
                    return sdvPath;

                var modDlls = CollectEnabledModDlls(modsDir);
                if (modDlls.Count == 0)
                    return sdvPath;

                string compositeKey = ComputeCompositeKey(sdvPath, modDlls);
                string wovenPath = Path.Combine(_cacheDir, $"sdv_woven_{compositeKey}.dll");

                if (File.Exists(wovenPath))
                {
                    File.WriteAllText(_lockFilePath, DateTime.UtcNow.ToString("O"));
                    IsActive = true;
                    EngineLogger.Log($"[StaticHarmonyWeaver] Cache HIT -> '{wovenPath}'.");
                    return wovenPath;
                }

                var specs = DiscoverStaticPatches(modDlls);
                if (specs.Count == 0)
                    return sdvPath;

                int woven = WeaveIntoCopy(sdvPath, wovenPath, specs, modsDir);
                if (woven > 0 && File.Exists(wovenPath))
                {
                    WovenPatchCount = woven;
                    IsActive = true;
                    File.WriteAllText(_lockFilePath, DateTime.UtcNow.ToString("O"));
                    EngineLogger.Log($"[StaticHarmonyWeaver] Statically wove {woven} Harmony prefix/postfix hook(s) into '{wovenPath}'.");
                    return wovenPath;
                }
            }
            catch (Exception ex)
            {
                EngineLogger.LogWarning($"[StaticHarmonyWeaver] Fallback to unwoven binary: {ex.Message}");
            }

            return sdvPath;
        }

        private static string ResolveCacheDir(string docs)
        {
            try
            {
                string iosCaches = Path.GetFullPath(Path.Combine(docs, "..", "Library", "Caches", "SDViOS", "WovenCore"));
                Directory.CreateDirectory(iosCaches);
                return iosCaches;
            }
            catch
            {
                string fb = Path.Combine(docs, ".sdvios_cache", "WovenCore");
                Directory.CreateDirectory(fb);
                return fb;
            }
        }

        private static List<string> CollectEnabledModDlls(string modsDir)
        {
            var list = new List<string>();
            foreach (var dir in Directory.GetDirectories(modsDir))
            {
                string name = Path.GetFileName(dir);
                if (name.StartsWith(".", StringComparison.Ordinal) ||
                    string.Equals(name, "SDViOSTouchControls", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                foreach (var dll in Directory.GetFiles(dir, "*.dll", SearchOption.AllDirectories))
                {
                    list.Add(dll);
                }
            }
            list.Sort(StringComparer.OrdinalIgnoreCase);
            return list;
        }

        private static string ComputeCompositeKey(string sdvPath, List<string> modDlls)
        {
            var sb = new StringBuilder(512);
            sb.Append("WEAVE_v").Append(SchemaVersion).Append('|');
            sb.Append(new FileInfo(sdvPath).Length).Append(':').Append(File.GetLastWriteTimeUtc(sdvPath).Ticks);
            foreach (var dll in modDlls)
            {
                var fi = new FileInfo(dll);
                sb.Append('|').Append(fi.Name).Append(':').Append(fi.Length).Append(':').Append(fi.LastWriteTimeUtc.Ticks);
            }
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
            return Convert.ToHexString(hash).ToLowerInvariant()[..24];
        }

        private static List<StaticPatchSpec> DiscoverStaticPatches(List<string> modDlls)
        {
            var specs = new List<StaticPatchSpec>();
            foreach (var dll in modDlls)
            {
                try
                {
                    using var modAsm = AssemblyDefinition.ReadAssembly(dll, new ReaderParameters { ReadingMode = ReadingMode.Deferred });
                    foreach (var type in modAsm.MainModule.Types)
                    {
                        var patchAttr = type.CustomAttributes.FirstOrDefault(a => a.AttributeType.Name == "HarmonyPatchAttribute");
                        if (patchAttr == null) continue;

                        string? targetType = null;
                        string? targetMethod = null;
                        foreach (var arg in patchAttr.ConstructorArguments)
                        {
                            if (arg.Value is TypeReference tr) targetType = tr.FullName;
                            else if (arg.Value is string s)
                            {
                                if (targetType == null) targetType = s;
                                else targetMethod = s;
                            }
                        }
                        if (string.IsNullOrEmpty(targetType) || string.IsNullOrEmpty(targetMethod))
                            continue;

                        foreach (var m in type.Methods)
                        {
                            if (!m.IsStatic || !m.IsPublic || m.HasParameters || m.ReturnType.FullName != "System.Void")
                                continue;

                            bool isPrefix = m.Name == "Prefix" || m.CustomAttributes.Any(a => a.AttributeType.Name == "HarmonyPrefixAttribute");
                            bool isPostfix = m.Name == "Postfix" || m.CustomAttributes.Any(a => a.AttributeType.Name == "HarmonyPostfixAttribute");
                            if (!isPrefix && !isPostfix) continue;

                            specs.Add(new StaticPatchSpec
                            {
                                TargetType = targetType,
                                TargetMethod = targetMethod,
                                PatchAsmPath = dll,
                                PatchType = type.FullName,
                                PatchMethod = m.Name,
                                IsPrefix = isPrefix
                            });
                        }
                    }
                }
                catch { }
            }
            return specs;
        }

        private static int WeaveIntoCopy(string sdvPath, string wovenPath, List<StaticPatchSpec> specs, string modsDir)
        {
            var resolver = new DefaultAssemblyResolver();
            string? sdvDir = Path.GetDirectoryName(sdvPath);
            if (!string.IsNullOrEmpty(sdvDir)) resolver.AddSearchDirectory(sdvDir);
            if (!string.IsNullOrEmpty(GameHost.BundleDir)) resolver.AddSearchDirectory(GameHost.BundleDir);
            foreach (var dir in Directory.GetDirectories(modsDir))
                resolver.AddSearchDirectory(dir);

            using var sdvAsm = AssemblyDefinition.ReadAssembly(sdvPath, new ReaderParameters { AssemblyResolver = resolver });
            var mod = sdvAsm.MainModule;
            int count = 0;

            var openedPatchAsms = new Dictionary<string, AssemblyDefinition>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var spec in specs)
                {
                    var tDef = mod.GetType(spec.TargetType);
                    var mDef = tDef?.Methods.FirstOrDefault(m => m.Name == spec.TargetMethod && m.HasBody);
                    if (mDef == null) continue;

                    if (!openedPatchAsms.TryGetValue(spec.PatchAsmPath, out var patchAsm))
                    {
                        patchAsm = AssemblyDefinition.ReadAssembly(spec.PatchAsmPath, new ReaderParameters { AssemblyResolver = resolver });
                        openedPatchAsms[spec.PatchAsmPath] = patchAsm;
                    }

                    var patchMethodDef = patchAsm.MainModule.GetType(spec.PatchType)?.Methods.FirstOrDefault(m => m.Name == spec.PatchMethod);
                    if (patchMethodDef == null) continue;

                    var importedPatch = mod.ImportReference(patchMethodDef);
                    var il = mDef.Body.GetILProcessor();

                    if (spec.IsPrefix)
                    {
                        var first = mDef.Body.Instructions[0];
                        il.InsertBefore(first, il.Create(OpCodes.Call, importedPatch));
                        count++;
                    }
                    else
                    {
                        var rets = mDef.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList();
                        foreach (var retInst in rets)
                        {
                            il.InsertBefore(retInst, il.Create(OpCodes.Call, importedPatch));
                        }
                        if (rets.Count > 0) count++;
                    }
                }

                if (count > 0)
                {
                    string tmp = wovenPath + ".tmp";
                    sdvAsm.Write(tmp);
                    File.Move(tmp, wovenPath, overwrite: true);
                }
            }
            finally
            {
                foreach (var a in openedPatchAsms.Values)
                    a.Dispose();
            }

            return count;
        }
    }
}
