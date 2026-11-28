using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Newtonsoft.Json;
using SDViOS.Diagnostics;
using SDViOS.Loader;

namespace SDViOS.Compatibility
{
    /// <summary>
    /// Persistent cache for SMAPI's Mono.Cecil-rewritten mod assemblies.
    /// Converts repeated cold-boot IL rewriting and Assembly.Load(byte[]) anonymous RAM
    /// into fast cache hits backed by Assembly.UnsafeLoadFrom (clean mmap pages) where safe.
    ///
    /// Safety guards:
    /// 1. Composite cache key hashing SDViOS version + Stardew Valley.dll + SMAPI + assumeCompatible + entry DLL + sibling DLLs.
    /// 2. Persisted ModWarnings / BrokenCode / per-assembly metadata sidecar (manifest.json).
    /// 3. Assembly.get_Location / get_CodeBase IL inspection to preserve byte[] loading for path-inspecting mods.
    /// </summary>
    public static class ModAssemblyCache
    {
        private const int CurrentSchemaVersion = 1;

        [ThreadStatic]
        private static PendingCacheContext? _activeContext;

        private static bool _initialized;
        private static bool _enabled;
        private static string _cacheRoot = string.Empty;
        private static string _globalEnvHash = string.Empty;

        private static FieldInfo? _resolverField;
        private static MethodInfo? _tryAddSearchDirMethod;
        private static PropertyInfo? _modWarningsProp;
        private static MethodInfo? _setWarningMethod;
        private static Type? _modWarningEnumType;
        private static FieldInfo? _parseResultFileField;
        private static FieldInfo? _parseResultDefField;

        private static int _cacheHits;
        private static int _cacheMisses;

        private sealed class PendingCacheContext
        {
            public string CompositeKey { get; set; } = string.Empty;
            public FileInfo EntryFile { get; set; } = null!;
            public bool AssumeCompatible { get; set; }
            public List<PendingEntry> Entries { get; } = new();
        }

        private sealed class PendingEntry
        {
            public string OriginalFileName { get; set; } = string.Empty;
            public string OriginalFullPath { get; set; } = string.Empty;
            public string AssemblyName { get; set; } = string.Empty;
            public bool WasRewritten { get; set; }
            public bool UsesAssemblyLocation { get; set; }
            public byte[]? DllBytes { get; set; }
            public byte[]? PdbBytes { get; set; }
        }

        private sealed class CacheManifest
        {
            public int SchemaVersion { get; set; }
            public string GlobalEnvHash { get; set; } = string.Empty;
            public string EntryFileName { get; set; } = string.Empty;
            public bool AssumeCompatible { get; set; }
            public int ModWarnings { get; set; }
            public bool HasBrokenCode { get; set; }
            public List<CacheManifestEntry> Entries { get; set; } = new();
        }

        private sealed class CacheManifestEntry
        {
            public int Index { get; set; }
            public string OriginalFileName { get; set; } = string.Empty;
            public string OriginalFullPath { get; set; } = string.Empty;
            public string AssemblyName { get; set; } = string.Empty;
            public string CachedSubDir { get; set; } = string.Empty;
            public bool WasRewritten { get; set; }
            public bool UsesAssemblyLocation { get; set; }
            public bool HasPdb { get; set; }
        }

        public static void Initialize(Assembly smapiAsm, string sdvDllPath, string smapiDllPath)
        {
            if (_initialized)
                return;
            _initialized = true;

            try
            {
                string killSwitch = Path.Combine(GameHost.DocumentsDir, "disable_dll_cache.txt");
                if (File.Exists(killSwitch))
                {
                    _enabled = false;
                    EngineLogger.Log("[ModAssemblyCache] Disabled via Documents/disable_dll_cache.txt.");
                    return;
                }

                _cacheRoot = ResolveCacheDirectory();
                _globalEnvHash = ComputeGlobalEnvHash(sdvDllPath, smapiDllPath);

                var loaderType = smapiAsm.GetType("StardewModdingAPI.Framework.ModLoading.AssemblyLoader");
                var modMetaType = smapiAsm.GetType("StardewModdingAPI.Framework.IModMetadata");
                var parseResultType = smapiAsm.GetType("StardewModdingAPI.Framework.ModLoading.AssemblyParseResult");
                var resolverType = smapiAsm.GetType("StardewModdingAPI.Framework.ModLoading.AssemblyDefinitionResolver");

                if (loaderType == null || modMetaType == null || parseResultType == null)
                {
                    EngineLogger.LogWarning("[ModAssemblyCache] Required SMAPI types not found; cache inactive.");
                    return;
                }

                var fLoadHook = loaderType.GetField("SDViOS_LoadHook", BindingFlags.Public | BindingFlags.Static);
                var fRewrittenHook = loaderType.GetField("SDViOS_RewrittenHook", BindingFlags.Public | BindingFlags.Static);
                var fUnchangedHook = loaderType.GetField("SDViOS_UnchangedHook", BindingFlags.Public | BindingFlags.Static);
                var fCompleteHook = loaderType.GetField("SDViOS_LoadCompleteHook", BindingFlags.Public | BindingFlags.Static);

                if (fLoadHook == null || fRewrittenHook == null || fUnchangedHook == null || fCompleteHook == null)
                {
                    EngineLogger.LogWarning("[ModAssemblyCache] SMAPI AssemblyLoader cache hook fields not found (likely unpatched Bundle SMAPI); cache inactive.");
                    return;
                }

                _resolverField = loaderType.GetField("AssemblyDefinitionResolver", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                _tryAddSearchDirMethod = resolverType?.GetMethod("TryAddSearchDirectory", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(string) }, null);

                _modWarningsProp = modMetaType.GetProperty("Warnings", BindingFlags.Public | BindingFlags.Instance);
                _modWarningEnumType = _modWarningsProp?.PropertyType;
                _setWarningMethod = modMetaType.GetMethod("SetWarning", BindingFlags.Public | BindingFlags.Instance);

                _parseResultFileField = parseResultType.GetField("File", BindingFlags.Public | BindingFlags.Instance);
                _parseResultDefField = parseResultType.GetField("Definition", BindingFlags.Public | BindingFlags.Instance);

                fLoadHook.SetValue(null, (Func<object, object, FileInfo, bool, Assembly?>)TryLoadCached);
                fRewrittenHook.SetValue(null, (Func<byte[], byte[]?, object, Assembly>)OnRewrittenAndLoad);
                fUnchangedHook.SetValue(null, (Func<string, object, Assembly>)OnUnchangedAndLoad);
                fCompleteHook.SetValue(null, (Func<object, Assembly?, Assembly?>)OnLoadComplete);

                _enabled = true;
                EngineLogger.Log($"[ModAssemblyCache] Initialized (root='{_cacheRoot}', env='{_globalEnvHash[..12]}').");

                // Prune stale cache entries from previous game/SMAPI/SDViOS builds asynchronously
                string rootSnapshot = _cacheRoot;
                string envSnapshot = _globalEnvHash;
                Task.Run(() => PruneStaleEntries(rootSnapshot, envSnapshot));
            }
            catch (Exception ex)
            {
                _enabled = false;
                EngineLogger.LogWarning($"[ModAssemblyCache] Initialization failed (cache inactive): {ex.Message}");
            }
        }

        private static string ResolveCacheDirectory()
        {
            try
            {
                string iosCaches = Path.GetFullPath(Path.Combine(GameHost.DocumentsDir, "..", "Library", "Caches", "SDViOS", "RewrittenMods"));
                Directory.CreateDirectory(iosCaches);
                return iosCaches;
            }
            catch
            {
                string fallback = Path.Combine(GameHost.DocumentsDir, ".sdvios_cache", "RewrittenMods");
                Directory.CreateDirectory(fallback);
                return fallback;
            }
        }

        private static string ComputeGlobalEnvHash(string sdvDllPath, string smapiDllPath)
        {
            using var sha = SHA256.Create();
            void HashString(string s)
            {
                byte[] b = Encoding.UTF8.GetBytes(s);
                sha.TransformBlock(b, 0, b.Length, null, 0);
            }
            void HashFile(string path)
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    HashString($"file:{Path.GetFileName(path)}:");
                    byte[] data = File.ReadAllBytes(path);
                    sha.TransformBlock(data, 0, data.Length, null, 0);
                }
                else
                {
                    HashString($"missing:{path}");
                }
            }

            HashString($"SDViOS_ModAsmCache_v{CurrentSchemaVersion}|");

            var selfAsm = typeof(ModAssemblyCache).Assembly;
            HashString($"ver:{selfAsm.GetName().Version}|");
            if (!string.IsNullOrEmpty(selfAsm.Location) && File.Exists(selfAsm.Location))
            {
                var fi = new FileInfo(selfAsm.Location);
                HashString($"self:{fi.Length}:{fi.LastWriteTimeUtc.Ticks}|");
            }

            HashFile(sdvDllPath);
            HashFile(smapiDllPath);
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
        }

        private static string ComputeCompositeKey(FileInfo assemblyFile, bool assumeCompatible)
        {
            using var sha = SHA256.Create();
            void AddStr(string s)
            {
                byte[] b = Encoding.UTF8.GetBytes(s);
                sha.TransformBlock(b, 0, b.Length, null, 0);
            }

            AddStr($"{_globalEnvHash}|{assumeCompatible}|{assemblyFile.Name}|");

            if (assemblyFile.Exists)
            {
                byte[] entryBytes = File.ReadAllBytes(assemblyFile.FullName);
                sha.TransformBlock(entryBytes, 0, entryBytes.Length, null, 0);
            }

            string? dir = assemblyFile.DirectoryName;
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                var siblings = Directory.GetFiles(dir, "*.dll", SearchOption.AllDirectories)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);

                foreach (string siblingPath in siblings)
                {
                    string rel = Path.GetRelativePath(dir, siblingPath).Replace('\\', '/').ToLowerInvariant();
                    AddStr($"|{rel}|");
                    try
                    {
                        byte[] sibBytes = File.ReadAllBytes(siblingPath);
                        sha.TransformBlock(sibBytes, 0, sibBytes.Length, null, 0);
                    }
                    catch
                    {
                        var fi = new FileInfo(siblingPath);
                        AddStr($"err:{fi.Length}:{fi.LastWriteTimeUtc.Ticks}");
                    }
                }
            }

            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return Convert.ToHexString(sha.Hash!).ToLowerInvariant()[..32];
        }

        private static Assembly? TryLoadCached(object loader, object mod, FileInfo? assemblyFile, bool assumeCompatible)
        {
            if (!_enabled || assemblyFile == null || !assemblyFile.Exists)
            {
                _activeContext = null;
                return null;
            }

            try
            {
                _activeContext = null;
                string key = ComputeCompositeKey(assemblyFile, assumeCompatible);
                string entryDir = Path.Combine(_cacheRoot, key);
                string manifestPath = Path.Combine(entryDir, "manifest.json");

                if (!File.Exists(manifestPath))
                {
                    StartMissCapture(key, assemblyFile, assumeCompatible);
                    return null;
                }

                var manifest = JsonConvert.DeserializeObject<CacheManifest>(File.ReadAllText(manifestPath));
                if (manifest == null ||
                    manifest.SchemaVersion != CurrentSchemaVersion ||
                    !string.Equals(manifest.GlobalEnvHash, _globalEnvHash, StringComparison.OrdinalIgnoreCase) ||
                    manifest.AssumeCompatible != assumeCompatible ||
                    manifest.Entries == null ||
                    manifest.Entries.Count == 0)
                {
                    StartMissCapture(key, assemblyFile, assumeCompatible);
                    return null;
                }

                // If broken code was recorded and assumeCompatible is false, let SMAPI run its full pipeline to emit standard diagnostics
                if (!assumeCompatible && manifest.HasBrokenCode)
                {
                    return null;
                }

                // Validate all referenced files exist on disk before loading anything
                foreach (var entry in manifest.Entries)
                {
                    if (entry.WasRewritten)
                    {
                        string cachedDll = Path.Combine(entryDir, entry.CachedSubDir, entry.OriginalFileName);
                        if (!File.Exists(cachedDll))
                        {
                            StartMissCapture(key, assemblyFile, assumeCompatible);
                            return null;
                        }
                    }
                    else
                    {
                        if (string.IsNullOrEmpty(entry.OriginalFullPath) || !File.Exists(entry.OriginalFullPath))
                        {
                            StartMissCapture(key, assemblyFile, assumeCompatible);
                            return null;
                        }
                    }
                }

                // Snapshot currently loaded assemblies for duplicate-mod check and shared-dependency skipping
                var loadedBySimpleName = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    string? name = asm.GetName().Name;
                    if (!string.IsNullOrEmpty(name) && !loadedBySimpleName.ContainsKey(name))
                    {
                        loadedBySimpleName[name] = asm;
                    }
                }

                // Duplicate mod guard: match SMAPI's "already loaded" SAssemblyLoadFailedException behavior
                var lastEntry = manifest.Entries[^1];
                if (!string.IsNullOrEmpty(lastEntry.AssemblyName) && loadedBySimpleName.ContainsKey(lastEntry.AssemblyName))
                {
                    return null;
                }

                // Restore SMAPI's ModWarnings flags onto IModMetadata
                if (manifest.ModWarnings != 0 && _setWarningMethod != null && _modWarningEnumType != null)
                {
                    object enumVal = Enum.ToObject(_modWarningEnumType, manifest.ModWarnings);
                    _setWarningMethod.Invoke(mod, new[] { enumVal });
                }

                // Register search directories so subsequent uncached mods can still resolve this mod in Cecil
                RegisterResolverSearchDirs(loader, assemblyFile.DirectoryName, entryDir, manifest.Entries);

                Assembly? lastLoaded = null;
                foreach (var entry in manifest.Entries)
                {
                    if (!string.IsNullOrEmpty(entry.AssemblyName) && loadedBySimpleName.TryGetValue(entry.AssemblyName, out var existingAsm))
                    {
                        lastLoaded = existingAsm;
                        continue;
                    }

                    if (!entry.WasRewritten)
                    {
                        lastLoaded = Assembly.UnsafeLoadFrom(entry.OriginalFullPath);
                    }
                    else
                    {
                        string cachedDll = Path.Combine(entryDir, entry.CachedSubDir, entry.OriginalFileName);
                        string cachedPdb = Path.ChangeExtension(cachedDll, ".pdb");

                        if (!entry.UsesAssemblyLocation)
                        {
                            // Clean file-backed mmap pages instead of dirty anonymous byte[] RAM
                            lastLoaded = Assembly.UnsafeLoadFrom(cachedDll);
                        }
                        else
                        {
                            byte[] dllBytes = File.ReadAllBytes(cachedDll);
                            byte[]? pdbBytes = entry.HasPdb && File.Exists(cachedPdb) ? File.ReadAllBytes(cachedPdb) : null;
                            lastLoaded = pdbBytes != null ? Assembly.Load(dllBytes, pdbBytes) : Assembly.Load(dllBytes);
                        }
                    }

                    if (lastLoaded != null)
                    {
                        string? loadedName = lastLoaded.GetName().Name;
                        if (!string.IsNullOrEmpty(loadedName))
                            loadedBySimpleName[loadedName] = lastLoaded;
                    }
                }

                if (lastLoaded != null)
                {
                    _cacheHits++;
                    if (_cacheHits <= 3 || _cacheHits % 10 == 0)
                    {
                        EngineLogger.Log($"[ModAssemblyCache] HIT ({_cacheHits} hits, {_cacheMisses} misses): {assemblyFile.Name}");
                    }
                    return lastLoaded;
                }

                StartMissCapture(key, assemblyFile, assumeCompatible);
                return null;
            }
            catch (Exception ex)
            {
                EngineLogger.LogWarning($"[ModAssemblyCache] Cache hit load failed for '{assemblyFile.Name}' ({ex.Message}); falling back to Cecil.");
                _activeContext = null;
                return null;
            }
        }

        private static void StartMissCapture(string compositeKey, FileInfo entryFile, bool assumeCompatible)
        {
            _activeContext = new PendingCacheContext
            {
                CompositeKey = compositeKey,
                EntryFile = entryFile,
                AssumeCompatible = assumeCompatible
            };
        }

        private static void RegisterResolverSearchDirs(object loader, string? modDir, string entryDir, List<CacheManifestEntry> entries)
        {
            try
            {
                if (_resolverField == null || _tryAddSearchDirMethod == null)
                    return;

                object? resolver = _resolverField.GetValue(loader);
                if (resolver == null)
                    return;

                if (!string.IsNullOrEmpty(modDir))
                    _tryAddSearchDirMethod.Invoke(resolver, new object[] { modDir });

                foreach (var entry in entries)
                {
                    if (entry.WasRewritten && !string.IsNullOrEmpty(entry.CachedSubDir))
                    {
                        string subDir = Path.Combine(entryDir, entry.CachedSubDir);
                        if (Directory.Exists(subDir))
                            _tryAddSearchDirMethod.Invoke(resolver, new object[] { subDir });
                    }
                }
            }
            catch { }
        }

        private static Assembly OnRewrittenAndLoad(byte[] rawAssembly, byte[]? rawSymbols, object? parseResult)
        {
            try
            {
                if (_activeContext != null && parseResult != null)
                {
                    var fileInfo = _parseResultFileField?.GetValue(parseResult) as FileInfo;
                    var asmDef = _parseResultDefField?.GetValue(parseResult) as AssemblyDefinition;
                    string origName = fileInfo?.Name ?? $"{asmDef?.Name?.Name ?? "unknown"}.dll";
                    string origFull = fileInfo?.FullName ?? string.Empty;
                    string asmName = asmDef?.Name?.Name ?? Path.GetFileNameWithoutExtension(origName);
                    bool usesLoc = asmDef != null && CheckUsesAssemblyLocation(asmDef);

                    _activeContext.Entries.Add(new PendingEntry
                    {
                        OriginalFileName = origName,
                        OriginalFullPath = origFull,
                        AssemblyName = asmName,
                        WasRewritten = true,
                        UsesAssemblyLocation = usesLoc,
                        DllBytes = rawAssembly,
                        PdbBytes = rawSymbols
                    });
                }
            }
            catch { }

            return rawSymbols != null && rawSymbols.Length > 0
                ? Assembly.Load(rawAssembly, rawSymbols)
                : Assembly.Load(rawAssembly);
        }

        private static Assembly OnUnchangedAndLoad(string path, object? parseResult)
        {
            try
            {
                if (_activeContext != null)
                {
                    var fileInfo = parseResult != null ? _parseResultFileField?.GetValue(parseResult) as FileInfo : null;
                    var asmDef = parseResult != null ? _parseResultDefField?.GetValue(parseResult) as AssemblyDefinition : null;
                    string origName = fileInfo?.Name ?? Path.GetFileName(path);
                    string asmName = asmDef?.Name?.Name ?? Path.GetFileNameWithoutExtension(path);

                    _activeContext.Entries.Add(new PendingEntry
                    {
                        OriginalFileName = origName,
                        OriginalFullPath = path,
                        AssemblyName = asmName,
                        WasRewritten = false,
                        UsesAssemblyLocation = false
                    });
                }
            }
            catch { }

            return Assembly.UnsafeLoadFrom(path);
        }

        private static Assembly? OnLoadComplete(object? mod, Assembly? loadedAssembly)
        {
            var ctx = _activeContext;
            _activeContext = null;

            if (ctx == null || loadedAssembly == null || ctx.Entries.Count == 0)
                return loadedAssembly;

            try
            {
                int warningsInt = 0;
                if (mod != null && _modWarningsProp != null)
                {
                    object? wVal = _modWarningsProp.GetValue(mod);
                    if (wVal != null)
                        warningsInt = Convert.ToInt32(wVal);
                }

                // ModWarning.BrokenCode == 1 in SMAPI
                bool hasBrokenCode = (warningsInt & 1) != 0;

                string entryDir = Path.Combine(_cacheRoot, ctx.CompositeKey);
                Directory.CreateDirectory(entryDir);

                var manifest = new CacheManifest
                {
                    SchemaVersion = CurrentSchemaVersion,
                    GlobalEnvHash = _globalEnvHash,
                    EntryFileName = ctx.EntryFile.Name,
                    AssumeCompatible = ctx.AssumeCompatible,
                    ModWarnings = warningsInt,
                    HasBrokenCode = hasBrokenCode
                };

                for (int i = 0; i < ctx.Entries.Count; i++)
                {
                    var pe = ctx.Entries[i];
                    string subDir = pe.WasRewritten ? $"a{i}" : string.Empty;
                    bool hasPdb = false;

                    if (pe.WasRewritten && pe.DllBytes != null)
                    {
                        string targetSubDir = Path.Combine(entryDir, subDir);
                        Directory.CreateDirectory(targetSubDir);

                        string dllOut = Path.Combine(targetSubDir, pe.OriginalFileName);
                        string dllTmp = dllOut + ".tmp";
                        File.WriteAllBytes(dllTmp, pe.DllBytes);
                        File.Move(dllTmp, dllOut, true);

                        if (pe.PdbBytes != null && pe.PdbBytes.Length > 0)
                        {
                            string pdbOut = Path.ChangeExtension(dllOut, ".pdb");
                            string pdbTmp = pdbOut + ".tmp";
                            File.WriteAllBytes(pdbTmp, pe.PdbBytes);
                            File.Move(pdbTmp, pdbOut, true);
                            hasPdb = true;
                        }
                    }

                    manifest.Entries.Add(new CacheManifestEntry
                    {
                        Index = i,
                        OriginalFileName = pe.OriginalFileName,
                        OriginalFullPath = pe.OriginalFullPath,
                        AssemblyName = pe.AssemblyName,
                        CachedSubDir = subDir,
                        WasRewritten = pe.WasRewritten,
                        UsesAssemblyLocation = pe.UsesAssemblyLocation,
                        HasPdb = hasPdb
                    });
                }

                string manifestPath = Path.Combine(entryDir, "manifest.json");
                string manifestTmp = manifestPath + ".tmp";
                File.WriteAllText(manifestTmp, JsonConvert.SerializeObject(manifest));
                File.Move(manifestTmp, manifestPath, true);

                _cacheMisses++;
                EngineLogger.Log($"[ModAssemblyCache] CACHED ({_cacheMisses} misses): {ctx.EntryFile.Name} ({manifest.Entries.Count} asm, warnings={warningsInt})");
            }
            catch (Exception ex)
            {
                EngineLogger.LogWarning($"[ModAssemblyCache] Failed writing cache for '{ctx.EntryFile.Name}': {ex.Message}");
            }

            return loadedAssembly;
        }

        private static bool CheckUsesAssemblyLocation(AssemblyDefinition asmDef)
        {
            try
            {
                foreach (var mod in asmDef.Modules)
                {
                    foreach (var type in mod.Types)
                    {
                        if (TypeUsesAssemblyLocation(type))
                            return true;
                    }
                }
            }
            catch
            {
                // Conservative fallback: keep byte[] semantics if scan fails
                return true;
            }
            return false;
        }

        private static bool TypeUsesAssemblyLocation(TypeDefinition type)
        {
            foreach (var method in type.Methods)
            {
                if (!method.HasBody)
                    continue;

                foreach (var ins in method.Body.Instructions)
                {
                    if (ins.Operand is MethodReference mr &&
                        mr.DeclaringType != null &&
                        string.Equals(mr.DeclaringType.FullName, "System.Reflection.Assembly", StringComparison.Ordinal) &&
                        (mr.Name == "get_Location" || mr.Name == "get_CodeBase" || mr.Name == "get_EscapedCodeBase"))
                    {
                        return true;
                    }
                }
            }

            foreach (var nested in type.NestedTypes)
            {
                if (TypeUsesAssemblyLocation(nested))
                    return true;
            }

            return false;
        }

        private static void PruneStaleEntries(string cacheRoot, string currentEnvHash)
        {
            try
            {
                if (!Directory.Exists(cacheRoot))
                    return;

                int deleted = 0;
                foreach (string dir in Directory.GetDirectories(cacheRoot))
                {
                    try
                    {
                        string mfPath = Path.Combine(dir, "manifest.json");
                        if (!File.Exists(mfPath))
                        {
                            Directory.Delete(dir, recursive: true);
                            deleted++;
                            continue;
                        }

                        var mf = JsonConvert.DeserializeObject<CacheManifest>(File.ReadAllText(mfPath));
                        if (mf == null ||
                            mf.SchemaVersion != CurrentSchemaVersion ||
                            !string.Equals(mf.GlobalEnvHash, currentEnvHash, StringComparison.OrdinalIgnoreCase))
                        {
                            Directory.Delete(dir, recursive: true);
                            deleted++;
                        }
                    }
                    catch { }
                }

                if (deleted > 0)
                {
                    EngineLogger.Log($"[ModAssemblyCache] Pruned {deleted} stale cache folder(s).");
                }
            }
            catch { }
        }
    }
}
