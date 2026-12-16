using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using StardewModdingAPI;
using xTile;
using xTile.Dimensions;
using xTile.Layers;
using xTile.ObjectModel;
using xTile.Tiles;

namespace SDViOSTouchControls
{
    /// <summary>
    /// Full-Fidelity Binary .xmap Cache (Rank 4).
    /// Intercepts FormatManager.LoadMap(string) strictly BEFORE Content Patcher EditMap patches
    /// and BEFORE SMAPI FixTilesheetPaths run, serializing the complete xTile.Map object graph
    /// (Map.Properties, TileSheets with Margin/Spacing/Properties/TileIndexProperties, Layers with Visible/Properties,
    /// StaticTile, AnimatedTile frames/intervals, BlendMode, and per-tile Properties).
    /// Keyed on .tmx size/mtime PLUS all referenced external .tsx sizes/mtimes.
    /// </summary>
    public static class BinaryMapCache
    {
        private const int MapMagic = 0x4D564453; // "SDVM"
        private const int MapVersion = 1;
        private const long MaxCacheBytes = 256L * 1024L * 1024L;
        private const long PruneTargetBytes = 192L * 1024L * 1024L;

        private static readonly Regex TilesetSourceRegex = new Regex(
            @"source\s*=\s*[""']([^""']+\.tsx)[""']",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static bool _initialized;
        private static bool _enabled;
        private static string _cacheDir = string.Empty;
        private static IMonitor? _monitor;

        private const int MaxInternEntries = 16384;
        private static readonly ConcurrentDictionary<string, string> _stringPool = new(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, PropertyValue> _stringPropPool = new(StringComparer.Ordinal);
        private static readonly PropertyValue BoolTrueProp = new(true);
        private static readonly PropertyValue BoolFalseProp = new(false);
        private static readonly FieldInfo? _componentPropField = typeof(Component).GetField(
            "m_propertyCollection",
            BindingFlags.Instance | BindingFlags.NonPublic);
        private static int _internedMapsCount;
        private static long _internedEntriesCount;

        public static int Hits { get; private set; }
        public static int Misses { get; private set; }

        private static string InternString(string s)
        {
            if (string.IsNullOrEmpty(s))
                return string.Empty;
            if (!TouchOverlaySettings.Instance.EnableMapStringInterning || s.Length > 128)
                return s;
            if (_stringPool.TryGetValue(s, out string? existing))
                return existing;
            if (_stringPool.Count < MaxInternEntries)
                return _stringPool.GetOrAdd(s, s);
            return s;
        }

        private static PropertyValue InternStringProperty(string s)
        {
            string interned = InternString(s);
            if (!TouchOverlaySettings.Instance.EnableMapStringInterning || interned.Length > 64)
                return new PropertyValue(interned);
            if (_stringPropPool.TryGetValue(interned, out PropertyValue? existing))
                return existing;
            if (_stringPropPool.Count < MaxInternEntries)
                return _stringPropPool.GetOrAdd(interned, static k => new PropertyValue(k));
            return new PropertyValue(interned);
        }

        public static void ClearInternPool()
        {
            _stringPool.Clear();
            _stringPropPool.Clear();
            Interlocked.Exchange(ref _internedMapsCount, 0);
            Interlocked.Exchange(ref _internedEntriesCount, 0);
        }

        /// <summary>
        /// Walks an xTile.Map loaded by SMAPI / Content Patcher and interns duplicate property keys,
        /// string PropertyValues, and booleans without forcing lazy allocation of empty PropertyCollections.
        /// </summary>
        public static void InternMapInPlace(Map? map)
        {
            if (map == null || !TouchOverlaySettings.Instance.EnableMapStringInterning)
                return;

            try
            {
                var keyBuf = new List<string>(8);
                int internedLocal = 0;

                void InternComponentProperties(Component? comp)
                {
                    if (comp == null)
                        return;

                    IPropertyCollection? props = _componentPropField != null
                        ? _componentPropField.GetValue(comp) as IPropertyCollection
                        : comp.Properties;
                    if (props == null || props.Count == 0)
                        return;

                    keyBuf.Clear();
                    foreach (var kvp in props)
                        keyBuf.Add(kvp.Key);

                    for (int k = 0; k < keyBuf.Count; k++)
                    {
                        string rawKey = keyBuf[k];
                        PropertyValue pv = props[rawKey];
                        string internedKey = InternString(rawKey);
                        PropertyValue internedVal = pv.Type == typeof(bool)
                            ? ((bool)pv ? BoolTrueProp : BoolFalseProp)
                            : (pv.Type == typeof(string) ? InternStringProperty(pv.ToString() ?? string.Empty) : pv);

                        if (!ReferenceEquals(internedKey, rawKey))
                        {
                            props.Remove(rawKey);
                            props[internedKey] = internedVal;
                            internedLocal++;
                        }
                        else if (!ReferenceEquals(internedVal, pv))
                        {
                            props[internedKey] = internedVal;
                            internedLocal++;
                        }
                    }
                }

                InternComponentProperties(map);

                var sheets = map.TileSheets;
                for (int s = 0; s < sheets.Count; s++)
                    InternComponentProperties(sheets[s]);

                var layers = map.Layers;
                for (int l = 0; l < layers.Count; l++)
                {
                    var layer = layers[l];
                    if (layer == null)
                        continue;
                    InternComponentProperties(layer);

                    int w = layer.LayerSize.Width;
                    int h = layer.LayerSize.Height;
                    for (int y = 0; y < h; y++)
                    {
                        for (int x = 0; x < w; x++)
                        {
                            var tile = layer.Tiles[x, y];
                            if (tile == null)
                                continue;

                            InternComponentProperties(tile);
                            if (tile is AnimatedTile at && at.TileFrames != null)
                            {
                                var frames = at.TileFrames;
                                for (int f = 0; f < frames.Length; f++)
                                    InternComponentProperties(frames[f]);
                            }
                        }
                    }
                }

                int mapsCount = Interlocked.Increment(ref _internedMapsCount);
                long totalEntries = Interlocked.Add(ref _internedEntriesCount, internedLocal);
                if (mapsCount == 1 || mapsCount % 50 == 0)
                {
                    _monitor?.Log(
                        $"[MapIntern] Interned {mapsCount} map(s) ({totalEntries} property entries; stringPool={_stringPool.Count}, propPool={_stringPropPool.Count}).",
                        LogLevel.Info);
                }
            }
            catch (Exception ex)
            {
                _monitor?.Log($"[MapIntern] Note interning map '{map.Id}': {ex.Message}", LogLevel.Trace);
            }
        }

        public static void Initialize(IMonitor monitor)
        {
            if (_initialized)
                return;
            _initialized = true;
            _monitor = monitor;

            try
            {
                string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                string killSwitch = Path.Combine(docs, "disable_xmap_cache.txt");
                if (!TouchOverlaySettings.Instance.EnableBinaryMapCache || File.Exists(killSwitch))
                {
                    _enabled = false;
                    monitor.Log("[BinaryMapCache] Disabled via config or disable_xmap_cache.txt.", LogLevel.Info);
                    return;
                }

                _cacheDir = ResolveCacheDirectory(docs);
                _enabled = true;
                monitor.Log($"[BinaryMapCache] Initialized full-fidelity .xmap cache (dir='{_cacheDir}').", LogLevel.Info);

                string dirSnapshot = _cacheDir;
                Task.Run(() => EnforceQuota(dirSnapshot));
            }
            catch (Exception ex)
            {
                _enabled = false;
                monitor.Log($"[BinaryMapCache] Initialization failed: {ex.Message}", LogLevel.Warn);
            }
        }

        private static string ResolveCacheDirectory(string docs)
        {
            try
            {
                string iosCaches = Path.GetFullPath(Path.Combine(docs, "..", "Library", "Caches", "SDViOS", "MapVault"));
                Directory.CreateDirectory(iosCaches);
                return iosCaches;
            }
            catch
            {
                string fallback = Path.Combine(docs, ".sdvios_cache", "MapVault");
                Directory.CreateDirectory(fallback);
                return fallback;
            }
        }

        public static bool TryLoadCachedMap(string? filePath, out Map? map, out string? cacheKey)
        {
            map = null;
            cacheKey = null;

            if (!_enabled || string.IsNullOrEmpty(filePath) ||
                !filePath.EndsWith(".tmx", StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(filePath))
            {
                return false;
            }

            try
            {
                cacheKey = ComputeCacheKey(filePath);
                if (string.IsNullOrEmpty(cacheKey))
                    return false;

                string xmapPath = Path.Combine(_cacheDir, cacheKey + ".xmap");
                if (!File.Exists(xmapPath))
                    return false;

                using var fs = new FileStream(xmapPath, FileMode.Open, FileAccess.Read, FileShare.Read, 16384);
                using var bs = new BufferedStream(fs, 16384);
                using var br = new BinaryReader(bs, Encoding.UTF8);

                if (TryDeserializeMap(br, out map) && map != null)
                {
                    Hits++;
                    if (Hits <= 3 || Hits % 25 == 0)
                    {
                        _monitor?.Log($"[BinaryMapCache] HIT ({Hits} hits, {Misses} misses): {Path.GetFileName(filePath)}", LogLevel.Trace);
                    }
                    return true;
                }

                try { File.Delete(xmapPath); } catch { }
                map = null;
                return false;
            }
            catch (Exception ex)
            {
                _monitor?.Log($"[BinaryMapCache] Cache read fallback for '{Path.GetFileName(filePath)}': {ex.Message}", LogLevel.Trace);
                map = null;
                return false;
            }
        }

        public static void SaveCachedMap(string? cacheKey, Map? map)
        {
            if (!_enabled || string.IsNullOrEmpty(cacheKey) || map == null)
                return;

            string xmapPath = Path.Combine(_cacheDir, cacheKey + ".xmap");
            string tmpPath = $"{xmapPath}.{Environment.CurrentManagedThreadId}.tmp";

            try
            {
                bool ok;
                using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 16384))
                using (var bs = new BufferedStream(fs, 16384))
                using (var bw = new BinaryWriter(bs, Encoding.UTF8))
                {
                    ok = TrySerializeMap(bw, map);
                    bw.Flush();
                }

                if (ok)
                {
                    File.Move(tmpPath, xmapPath, overwrite: true);
                    Misses++;
                    if (Misses <= 3 || Misses % 25 == 0)
                    {
                        _monitor?.Log($"[BinaryMapCache] CACHED ({Hits} hits, {Misses} misses): {map.Id}", LogLevel.Trace);
                    }
                }
                else
                {
                    try { File.Delete(tmpPath); } catch { }
                }
            }
            catch
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }

        private static string ComputeCacheKey(string tmxPath)
        {
            var tmxInfo = new FileInfo(tmxPath);
            if (!tmxInfo.Exists)
                return string.Empty;

            var tsxRefs = ExtractExternalTsxPaths(tmxPath);
            string baseDir = Path.GetDirectoryName(tmxPath) ?? string.Empty;

            var sb = new StringBuilder(256);
            sb.Append("SDVXMAP_v").Append(MapVersion).Append('|');
            sb.Append(tmxInfo.FullName.ToLowerInvariant()).Append('|');
            sb.Append(tmxInfo.Length).Append('|');
            sb.Append(tmxInfo.LastWriteTimeUtc.Ticks);

            if (tsxRefs.Count > 0)
            {
                tsxRefs.Sort(StringComparer.OrdinalIgnoreCase);
                foreach (string relTsx in tsxRefs)
                {
                    string normalized = relTsx.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                    string fullTsx = Path.GetFullPath(Path.Combine(baseDir, normalized));
                    sb.Append('|').Append(relTsx.Replace('\\', '/').ToLowerInvariant()).Append('|');
                    var tsxInfo = new FileInfo(fullTsx);
                    if (tsxInfo.Exists)
                        sb.Append(tsxInfo.Length).Append(':').Append(tsxInfo.LastWriteTimeUtc.Ticks);
                    else
                        sb.Append("missing");
                }
            }

            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
            return Convert.ToHexString(hash).ToLowerInvariant()[..32];
        }

        private static List<string> ExtractExternalTsxPaths(string tmxPath)
        {
            var refs = new List<string>();
            int charsRead = 0;

            using var sr = new StreamReader(tmxPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096);
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                charsRead += line.Length;
                if (line.IndexOf("<layer", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    line.IndexOf("<objectgroup", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    line.IndexOf("<imagelayer", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    break;
                }

                if (line.IndexOf("<tileset", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    foreach (Match m in TilesetSourceRegex.Matches(line))
                    {
                        if (m.Success && m.Groups.Count > 1)
                            refs.Add(m.Groups[1].Value);
                    }
                }

                if (charsRead > 65536)
                    break;
            }

            return refs;
        }

        public static bool TrySerializeMap(BinaryWriter bw, Map map)
        {
            bw.Write(MapMagic);
            bw.Write(MapVersion);

            bw.Write(map.Id ?? string.Empty);
            bw.Write(map.Description ?? string.Empty);
            WritePropertyCollection(bw, map.Properties);

            // TileSheets (Note: TileIndexProperties in xTile stores entries directly inside TileSheet.Properties)
            var sheetIndexByRef = new Dictionary<TileSheet, short>(map.TileSheets.Count);
            bw.Write(map.TileSheets.Count);
            for (int i = 0; i < map.TileSheets.Count; i++)
            {
                var ts = map.TileSheets[i];
                sheetIndexByRef[ts] = (short)i;

                bw.Write(ts.Id ?? string.Empty);
                bw.Write(ts.Description ?? string.Empty);
                bw.Write(ts.ImageSource ?? string.Empty);
                bw.Write(ts.SheetSize.Width);
                bw.Write(ts.SheetSize.Height);
                bw.Write(ts.TileSize.Width);
                bw.Write(ts.TileSize.Height);
                bw.Write(ts.Margin.Width);
                bw.Write(ts.Margin.Height);
                bw.Write(ts.Spacing.Width);
                bw.Write(ts.Spacing.Height);
                WritePropertyCollection(bw, ts.Properties);
            }

            // Layers
            bw.Write(map.Layers.Count);
            var nonNullTiles = new List<(int X, int Y, Tile Tile)>(1024);

            for (int l = 0; l < map.Layers.Count; l++)
            {
                var layer = map.Layers[l];
                bw.Write(layer.Id ?? string.Empty);
                bw.Write(layer.Description ?? string.Empty);
                bw.Write(layer.Visible);
                bw.Write(layer.LayerSize.Width);
                bw.Write(layer.LayerSize.Height);
                bw.Write(layer.TileSize.Width);
                bw.Write(layer.TileSize.Height);
                WritePropertyCollection(bw, layer.Properties);

                nonNullTiles.Clear();
                int w = layer.LayerSize.Width;
                int h = layer.LayerSize.Height;
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        var tile = layer.Tiles[x, y];
                        if (tile != null)
                        {
                            if (tile is not StaticTile && tile is not AnimatedTile)
                                return false;
                            nonNullTiles.Add((x, y, tile));
                        }
                    }
                }

                bw.Write(nonNullTiles.Count);
                for (int i = 0; i < nonNullTiles.Count; i++)
                {
                    var (tx, ty, tile) = nonNullTiles[i];
                    bw.Write(tx);
                    bw.Write(ty);

                    if (tile is StaticTile st)
                    {
                        if (st.TileSheet == null || !sheetIndexByRef.TryGetValue(st.TileSheet, out short sheetIdx))
                            return false;

                        bw.Write((byte)1);
                        bw.Write(sheetIdx);
                        bw.Write((byte)st.BlendMode);
                        bw.Write(st.TileIndex);
                        WritePropertyCollection(bw, st.Properties);
                    }
                    else if (tile is AnimatedTile at)
                    {
                        bw.Write((byte)2);
                        bw.Write(at.FrameInterval);
                        var frames = at.TileFrames ?? Array.Empty<StaticTile>();
                        bw.Write((short)frames.Length);
                        for (int f = 0; f < frames.Length; f++)
                        {
                            var frame = frames[f];
                            if (frame?.TileSheet == null || !sheetIndexByRef.TryGetValue(frame.TileSheet, out short sheetIdx))
                                return false;

                            bw.Write(sheetIdx);
                            bw.Write((byte)frame.BlendMode);
                            bw.Write(frame.TileIndex);
                            WritePropertyCollection(bw, frame.Properties);
                        }
                        WritePropertyCollection(bw, at.Properties);
                    }
                }
            }

            return true;
        }

        public static bool TryDeserializeMap(BinaryReader br, out Map? map)
        {
            map = null;
            int magic = br.ReadInt32();
            int version = br.ReadInt32();
            if (magic != MapMagic || version != MapVersion)
                return false;

            string mapId = InternString(br.ReadString());
            var result = new Map(mapId)
            {
                Description = InternString(br.ReadString())
            };
            int mapPropCount = br.ReadInt32();
            if (mapPropCount > 0)
                ReadPropertyCollection(br, result.Properties, mapPropCount);

            // TileSheets
            int tsCount = br.ReadInt32();
            if (tsCount < 0 || tsCount > 1024)
                return false;

            var sheets = new TileSheet[tsCount];
            for (int i = 0; i < tsCount; i++)
            {
                string tsId = InternString(br.ReadString());
                string tsDesc = InternString(br.ReadString());
                string imgSrc = InternString(br.ReadString());
                var sheetSize = new Size(br.ReadInt32(), br.ReadInt32());
                var tileSize = new Size(br.ReadInt32(), br.ReadInt32());
                var margin = new Size(br.ReadInt32(), br.ReadInt32());
                var spacing = new Size(br.ReadInt32(), br.ReadInt32());

                var ts = new TileSheet(tsId, result, imgSrc, sheetSize, tileSize)
                {
                    Description = tsDesc,
                    Margin = margin,
                    Spacing = spacing
                };
                int tsPropCount = br.ReadInt32();
                if (tsPropCount > 0)
                    ReadPropertyCollection(br, ts.Properties, tsPropCount);
                result.AddTileSheet(ts);
                sheets[i] = ts;
            }

            // Layers
            int layerCount = br.ReadInt32();
            if (layerCount < 0 || layerCount > 256)
                return false;

            for (int l = 0; l < layerCount; l++)
            {
                string layerId = InternString(br.ReadString());
                string layerDesc = InternString(br.ReadString());
                bool visible = br.ReadBoolean();
                var layerSize = new Size(br.ReadInt32(), br.ReadInt32());
                var tileSize = new Size(br.ReadInt32(), br.ReadInt32());

                var layer = new Layer(layerId, result, layerSize, tileSize)
                {
                    Description = layerDesc,
                    Visible = visible
                };
                int layerPropCount = br.ReadInt32();
                if (layerPropCount > 0)
                    ReadPropertyCollection(br, layer.Properties, layerPropCount);

                int tileCount = br.ReadInt32();
                for (int i = 0; i < tileCount; i++)
                {
                    int tx = br.ReadInt32();
                    int ty = br.ReadInt32();
                    byte kind = br.ReadByte();

                    if (kind == 1)
                    {
                        short sheetIdx = br.ReadInt16();
                        var blend = (BlendMode)br.ReadByte();
                        int tileIdx = br.ReadInt32();
                        var st = new StaticTile(layer, sheets[sheetIdx], blend, tileIdx);
                        int stPropCount = br.ReadInt32();
                        if (stPropCount > 0)
                            ReadPropertyCollection(br, st.Properties, stPropCount);
                        layer.Tiles[tx, ty] = st;
                    }
                    else if (kind == 2)
                    {
                        long interval = br.ReadInt64();
                        short frameCount = br.ReadInt16();
                        var frames = new StaticTile[frameCount];
                        for (int f = 0; f < frameCount; f++)
                        {
                            short sheetIdx = br.ReadInt16();
                            var blend = (BlendMode)br.ReadByte();
                            int tileIdx = br.ReadInt32();
                            var frame = new StaticTile(layer, sheets[sheetIdx], blend, tileIdx);
                            int framePropCount = br.ReadInt32();
                            if (framePropCount > 0)
                                ReadPropertyCollection(br, frame.Properties, framePropCount);
                            frames[f] = frame;
                        }
                        var at = new AnimatedTile(layer, frames, interval);
                        int atPropCount = br.ReadInt32();
                        if (atPropCount > 0)
                            ReadPropertyCollection(br, at.Properties, atPropCount);
                        layer.Tiles[tx, ty] = at;
                    }
                    else
                    {
                        return false;
                    }
                }

                result.AddLayer(layer);
            }

            map = result;
            return true;
        }

        private static void WritePropertyCollection(BinaryWriter bw, IPropertyCollection props)
        {
            bw.Write(props.Count);
            foreach (var kvp in props)
            {
                bw.Write(kvp.Key ?? string.Empty);
                var pv = kvp.Value;
                if (pv.Type == typeof(bool))
                {
                    bw.Write((byte)0);
                    bw.Write((bool)pv);
                }
                else if (pv.Type == typeof(int))
                {
                    bw.Write((byte)1);
                    bw.Write((int)pv);
                }
                else if (pv.Type == typeof(float))
                {
                    bw.Write((byte)2);
                    bw.Write((float)pv);
                }
                else
                {
                    bw.Write((byte)3);
                    bw.Write(pv.ToString() ?? string.Empty);
                }
            }
        }

        private static void ReadPropertyCollection(BinaryReader br, IPropertyCollection props, int count)
        {
            for (int i = 0; i < count; i++)
            {
                string key = InternString(br.ReadString());
                byte tag = br.ReadByte();
                PropertyValue pv = tag switch
                {
                    0 => br.ReadBoolean() ? BoolTrueProp : BoolFalseProp,
                    1 => new PropertyValue(br.ReadInt32()),
                    2 => new PropertyValue(br.ReadSingle()),
                    _ => InternStringProperty(br.ReadString())
                };
                props[key] = pv;
            }
        }

        private static void EnforceQuota(string cacheDir)
        {
            try
            {
                if (!Directory.Exists(cacheDir))
                    return;

                foreach (string tmp in Directory.GetFiles(cacheDir, "*.tmp"))
                {
                    try { File.Delete(tmp); } catch { }
                }

                var files = new DirectoryInfo(cacheDir).GetFiles("*.xmap");
                long total = 0;
                foreach (var f in files)
                    total += f.Length;

                if (total <= MaxCacheBytes)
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
                    _monitor?.Log($"[BinaryMapCache] Pruned {deleted} old .xmap file(s) to keep disk cache under quota.", LogLevel.Trace);
                }
            }
            catch { }
        }
    }
}
