using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using StardewModdingAPI;
using StardewValley;
using xTile;
using xTile.ObjectModel;
using xTile.Tiles;

namespace SDViOSTouchControls
{
    /// <summary>
    /// Optimization #1: Rust mmap Packed xTile Store + CoW Dirty Overlay.
    /// Compiles xTile.Map instances into compact 8-byte-per-tile .sdvx files backed by read-only OS mmap
    /// inside Rust, eliminating managed StaticTile/PropertyCollection GC roots for hollowed/cold locations
    /// while preserving full runtime mutability via a Copy-on-Write overlay.
    /// </summary>
    public static class NativeTileStore
    {
        private const byte PropTypeBool = 0;
        private const byte PropTypeInt = 1;
        private const byte PropTypeFloat = 2;
        private const byte PropTypeString = 3;

        private static readonly object _lock = new();
        private static readonly Dictionary<GameLocation, ulong> _locationHandles = new(ReferenceEqualityComparer.Instance);
        private static readonly Dictionary<string, ulong> _pathHandles = new(StringComparer.OrdinalIgnoreCase);
        private static readonly FieldInfo? _componentPropField = typeof(Component).GetField(
            "m_propertyCollection",
            BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly object _propFallthroughSentinel = new();
        private static IMonitor? _monitor;
        private static string _cacheDir = string.Empty;
        private static bool _initialized;
        private static bool _enabled;
        private static long _nativeQueryHits;

        public static long NativeQueryHits => _nativeQueryHits;

        public static bool IsEnabled
        {
            get
            {
                if (!_enabled || !HostNativeInterop.IsNativeAvailable || !TouchOverlaySettings.Instance.EnableNativeTileStore)
                    return false;
                return true;
            }
        }

        public static void Initialize(IMonitor monitor)
        {
            if (_initialized) return;
            _initialized = true;
            _monitor = monitor;

            try
            {
                string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                string killSwitch = Path.Combine(docs, "disable_native_tiles.txt");
                if (!TouchOverlaySettings.Instance.EnableNativeTileStore || File.Exists(killSwitch) || !HostNativeInterop.IsNativeAvailable)
                {
                    _enabled = false;
                    monitor.Log("[NativeTileStore] Inactive (disabled or libsdv_native unavailable).", LogLevel.Info);
                    return;
                }

                _cacheDir = ResolveCacheDir(docs);
                _enabled = true;
                AttachGameLocationHooks(monitor);
                monitor.Log($"[NativeTileStore] Initialized Rust mmap tile store (dir='{_cacheDir}').", LogLevel.Info);
            }
            catch (Exception ex)
            {
                _enabled = false;
                monitor.Log($"[NativeTileStore] Init warning: {ex.Message}", LogLevel.Warn);
            }
        }

        private static void AttachGameLocationHooks(IMonitor monitor)
        {
            try
            {
                var glType = typeof(GameLocation);
                var fIdx = glType.GetField("SDViOS_TileIndexHook", BindingFlags.Public | BindingFlags.Static);
                var fProp = glType.GetField("SDViOS_TilePropHook", BindingFlags.Public | BindingFlags.Static);
                var fFall = glType.GetField("SDViOS_TilePropFallthrough", BindingFlags.Public | BindingFlags.Static);

                if (fIdx != null)
                {
                    Func<object, int, int, string, string, int> idxHook = HookGetTileIndexAt;
                    fIdx.SetValue(null, idxHook);
                }
                if (fProp != null && fFall != null)
                {
                    fFall.SetValue(null, _propFallthroughSentinel);
                    Func<object, int, int, string, string, bool, object> propHook = HookDoesTileHaveProperty;
                    fProp.SetValue(null, propHook);
                }

                if (fIdx != null || fProp != null)
                {
                    monitor.Log("[NativeTileStore] Attached Cecil IL hooks on GameLocation (getTileIndexAt & doesTileHaveProperty).", LogLevel.Info);
                }
            }
            catch (Exception ex)
            {
                monitor.Log($"[NativeTileStore] Note attaching GameLocation hooks: {ex.Message}", LogLevel.Trace);
            }
        }

        private static int HookGetTileIndexAt(object locObj, int x, int y, string layer, string tilesheetId)
        {
            if (locObj is GameLocation loc &&
                string.IsNullOrEmpty(tilesheetId) &&
                VirtualMapPager.IsHollowed(loc) &&
                TryGetTileIndex(loc, layer, x, y, out int idx))
            {
                return idx;
            }
            return int.MinValue;
        }

        private static object HookDoesTileHaveProperty(object locObj, int x, int y, string propertyName, string layerName, bool ignoreTileSheetProperties)
        {
            if (locObj is GameLocation loc &&
                VirtualMapPager.IsHollowed(loc) &&
                TryDoesTileHaveProperty(loc, x, y, propertyName, layerName, ignoreTileSheetProperties, out string? val))
            {
                return val!;
            }
            return _propFallthroughSentinel;
        }

        private static string ResolveCacheDir(string docs)
        {
            try
            {
                string iosCaches = Path.GetFullPath(Path.Combine(docs, "..", "Library", "Caches", "SDViOS", "NativeMaps"));
                Directory.CreateDirectory(iosCaches);
                return iosCaches;
            }
            catch
            {
                string fb = Path.Combine(docs, ".sdvios_cache", "NativeMaps");
                Directory.CreateDirectory(fb);
                return fb;
            }
        }

        private static string BuildLocationKey(GameLocation loc, Map map)
        {
            string raw = $"{loc.NameOrUniqueName}|{map.Id}|{map.Layers.Count}|{map.TileSheets.Count}";
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
            return Convert.ToHexString(hash).ToLowerInvariant()[..24];
        }

        public static bool RegisterLocationMap(GameLocation? loc, Map? map)
        {
            if (!IsEnabled || loc == null || map == null)
                return false;

            lock (_lock)
            {
                if (_locationHandles.ContainsKey(loc))
                    return true;
            }

            try
            {
                string key = BuildLocationKey(loc, map);
                string sdvxPath = Path.Combine(_cacheDir, key + ".sdvx");

                lock (_lock)
                {
                    if (_pathHandles.TryGetValue(sdvxPath, out ulong existingHandle) && existingHandle != 0)
                    {
                        _locationHandles[loc] = existingHandle;
                        return true;
                    }
                }

                if (!File.Exists(sdvxPath))
                {
                    if (!BuildSdvxFromMap(map, sdvxPath))
                        return false;
                }

                ulong handle = HostNativeInterop.OpenMap(sdvxPath);
                if (handle == 0)
                    return false;

                lock (_lock)
                {
                    _pathHandles[sdvxPath] = handle;
                    _locationHandles[loc] = handle;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool BuildSdvxFromMap(Map map, string outPath)
        {
            ulong builder = HostNativeInterop.MapBuilderNew();
            if (builder == 0) return false;

            try
            {
                var sheetIndexMap = new Dictionary<TileSheet, byte>(ReferenceEqualityComparer.Instance);
                for (int i = 0; i < map.TileSheets.Count && i < 255; i++)
                {
                    var ts = map.TileSheets[i];
                    if (ts == null) continue;
                    int idx = HostNativeInterop.MapBuilderAddSheet(builder, ts.Id ?? $"sheet_{i}");
                    if (idx >= 0) sheetIndexMap[ts] = (byte)idx;
                }

                for (int l = 0; l < map.Layers.Count; l++)
                {
                    var layer = map.Layers[l];
                    if (layer == null) continue;

                    int w = Math.Clamp(layer.LayerWidth, 0, ushort.MaxValue);
                    int h = Math.Clamp(layer.LayerHeight, 0, ushort.MaxValue);
                    int layerIdx = HostNativeInterop.MapBuilderAddLayer(builder, layer.Id ?? $"layer_{l}", (ushort)w, (ushort)h);
                    if (layerIdx < 0) continue;

                    for (int y = 0; y < h; y++)
                    {
                        for (int x = 0; x < w; x++)
                        {
                            Tile? t = null;
                            try { t = layer.Tiles[x, y]; } catch { }
                            if (t == null) continue;

                            byte sheetIdx = 0;
                            if (t.TileSheet != null && sheetIndexMap.TryGetValue(t.TileSheet, out byte mappedSheet))
                                sheetIdx = mappedSheet;

                            if (t is AnimatedTile at && at.TileFrames != null && at.TileFrames.Length > 0)
                            {
                                ushort firstIdx = (ushort)Math.Clamp(at.TileFrames[0].TileIndex, 0, ushort.MaxValue);
                                ushort frameCount = (ushort)Math.Clamp(at.TileFrames.Length, 1, ushort.MaxValue);
                                HostNativeInterop.MapBuilderSetAnimatedTile(
                                    builder, (ushort)layerIdx, (ushort)x, (ushort)y,
                                    sheetIdx, firstIdx, frameCount, (int)at.FrameInterval, 0);
                            }
                            else
                            {
                                ushort tileIdx = (ushort)Math.Clamp(t.TileIndex, 0, ushort.MaxValue);
                                HostNativeInterop.MapBuilderSetTile(
                                    builder, (ushort)layerIdx, (ushort)x, (ushort)y,
                                    sheetIdx, tileIdx, 0);
                            }

                            IPropertyCollection? props = _componentPropField != null
                                ? _componentPropField.GetValue(t) as IPropertyCollection
                                : null;
                            if (props != null && props.Count > 0)
                            {
                                foreach (var kvp in props)
                                {
                                    AddPropToBuilder(builder, (ushort)layerIdx, (ushort)x, (ushort)y, kvp.Key, kvp.Value);
                                }
                            }
                        }
                    }
                }

                bool ok = HostNativeInterop.MapBuilderFinishToFile(builder, outPath);
                builder = 0;
                return ok;
            }
            finally
            {
                if (builder != 0)
                    HostNativeInterop.MapBuilderFree(builder);
            }
        }

        private static void AddPropToBuilder(ulong builder, ushort layerIdx, ushort x, ushort y, string key, PropertyValue pv)
        {
            if (pv == null || string.IsNullOrEmpty(key)) return;
            if (pv.Type == typeof(bool))
            {
                byte[] b = new[] { (bool)pv ? (byte)1 : (byte)0 };
                HostNativeInterop.MapBuilderAddTileProp(builder, layerIdx, x, y, key, PropTypeBool, b);
            }
            else if (pv.Type == typeof(int))
            {
                byte[] b = BitConverter.GetBytes((int)pv);
                HostNativeInterop.MapBuilderAddTileProp(builder, layerIdx, x, y, key, PropTypeInt, b);
            }
            else if (pv.Type == typeof(float))
            {
                byte[] b = BitConverter.GetBytes((float)pv);
                HostNativeInterop.MapBuilderAddTileProp(builder, layerIdx, x, y, key, PropTypeFloat, b);
            }
            else
            {
                byte[] b = Encoding.UTF8.GetBytes(pv.ToString() ?? string.Empty);
                HostNativeInterop.MapBuilderAddTileProp(builder, layerIdx, x, y, key, PropTypeString, b);
            }
        }

        public static bool TryGetTileIndex(GameLocation? loc, string? layerName, int x, int y, out int tileIndex)
        {
            tileIndex = -1;
            if (!IsEnabled || loc == null || string.IsNullOrEmpty(layerName) || x < 0 || y < 0)
                return false;

            ulong handle;
            lock (_lock)
            {
                if (!_locationHandles.TryGetValue(loc, out handle) || handle == 0)
                    return false;
            }

            int layerIdx = HostNativeInterop.GetMapLayerIndex(handle, layerName);
            if (layerIdx < 0) return false;

            if (!HostNativeInterop.GetMapTile(handle, (ushort)layerIdx, (ushort)x, (ushort)y, out var tile))
                return false;

            _nativeQueryHits++;
            tileIndex = tile.Present == 0 ? -1 : tile.TileIdx;
            return true;
        }

        public static bool TryDoesTileHaveProperty(GameLocation? loc, int x, int y, string? propertyName, string? layerName, bool ignoreTileSheetProperties, out string? value)
        {
            value = null;
            if (!IsEnabled || loc == null || string.IsNullOrEmpty(propertyName) || string.IsNullOrEmpty(layerName) || x < 0 || y < 0)
                return false;

            ulong handle;
            lock (_lock)
            {
                if (!_locationHandles.TryGetValue(loc, out handle) || handle == 0)
                    return false;
            }

            int layerIdx = HostNativeInterop.GetMapLayerIndex(handle, layerName);
            if (layerIdx < 0) return false;

            byte[] buf = new byte[512];
            int len = HostNativeInterop.GetMapProp(handle, (ushort)layerIdx, (ushort)x, (ushort)y, propertyName, buf, out byte valType);
            _nativeQueryHits++;
            if (len >= 0)
            {
                value = valType switch
                {
                    PropTypeBool => buf[0] != 0 ? "True" : "False",
                    PropTypeInt => BitConverter.ToInt32(buf, 0).ToString(),
                    PropTypeFloat => BitConverter.ToSingle(buf, 0).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    _ => Encoding.UTF8.GetString(buf, 0, Math.Min(len, buf.Length))
                };
                return true;
            }

            if (!ignoreTileSheetProperties &&
                HostNativeInterop.GetMapTile(handle, (ushort)layerIdx, (ushort)x, (ushort)y, out var tile) &&
                tile.Present != 0 &&
                loc.map?.TileSheets != null &&
                tile.SheetIdx < loc.map.TileSheets.Count)
            {
                var ts = loc.map.TileSheets[tile.SheetIdx];
                if (ts != null)
                {
                    try
                    {
                        var sheetProps = ts.TileIndexProperties[tile.TileIdx];
                        if (sheetProps != null && sheetProps.TryGetValue(propertyName, out var pv) && pv != null)
                        {
                            value = pv.ToString();
                            return true;
                        }
                    }
                    catch { }
                }
            }

            value = null;
            return true;
        }

        public static void RecordTileMutation(GameLocation? loc, string layerName, int x, int y, byte sheetIdx, ushort tileIdx, bool present)
        {
            if (!IsEnabled || loc == null || x < 0 || y < 0) return;
            ulong handle;
            lock (_lock)
            {
                if (!_locationHandles.TryGetValue(loc, out handle) || handle == 0)
                    return;
            }
            int layerIdx = HostNativeInterop.GetMapLayerIndex(handle, layerName);
            if (layerIdx >= 0)
            {
                HostNativeInterop.SetMapTileCow(handle, (ushort)layerIdx, (ushort)x, (ushort)y, sheetIdx, tileIdx, present ? (byte)1 : (byte)0);
            }
        }

        public static void InvalidateLocation(GameLocation? loc)
        {
            if (loc == null) return;
            lock (_lock)
            {
                _locationHandles.Remove(loc);
            }
        }

        public static void ClearAll()
        {
            lock (_lock)
            {
                foreach (ulong h in _pathHandles.Values)
                {
                    HostNativeInterop.CloseMap(h);
                }
                _pathHandles.Clear();
                _locationHandles.Clear();
            }
        }
    }
}
