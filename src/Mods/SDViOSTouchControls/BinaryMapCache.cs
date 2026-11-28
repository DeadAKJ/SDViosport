using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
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

        public static int Hits { get; private set; }
        public static int Misses { get; private set; }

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

            string mapId = br.ReadString();
            var result = new Map(mapId)
            {
                Description = br.ReadString()
            };
            ReadPropertyCollection(br, result.Properties);

            // TileSheets
            int tsCount = br.ReadInt32();
            if (tsCount < 0 || tsCount > 1024)
                return false;

            var sheets = new TileSheet[tsCount];
            for (int i = 0; i < tsCount; i++)
            {
                string tsId = br.ReadString();
                string tsDesc = br.ReadString();
                string imgSrc = br.ReadString();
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
                ReadPropertyCollection(br, ts.Properties);
                result.AddTileSheet(ts);
                sheets[i] = ts;
            }

            // Layers
            int layerCount = br.ReadInt32();
            if (layerCount < 0 || layerCount > 256)
                return false;

            for (int l = 0; l < layerCount; l++)
            {
                string layerId = br.ReadString();
                string layerDesc = br.ReadString();
                bool visible = br.ReadBoolean();
                var layerSize = new Size(br.ReadInt32(), br.ReadInt32());
                var tileSize = new Size(br.ReadInt32(), br.ReadInt32());

                var layer = new Layer(layerId, result, layerSize, tileSize)
                {
                    Description = layerDesc,
                    Visible = visible
                };
                ReadPropertyCollection(br, layer.Properties);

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
                        ReadPropertyCollection(br, st.Properties);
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
                            ReadPropertyCollection(br, frame.Properties);
                            frames[f] = frame;
                        }
                        var at = new AnimatedTile(layer, frames, interval);
                        ReadPropertyCollection(br, at.Properties);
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

        private static void ReadPropertyCollection(BinaryReader br, IPropertyCollection props)
        {
            int count = br.ReadInt32();
            for (int i = 0; i < count; i++)
            {
                string key = br.ReadString();
                byte tag = br.ReadByte();
                PropertyValue pv = tag switch
                {
                    0 => new PropertyValue(br.ReadBoolean()),
                    1 => new PropertyValue(br.ReadInt32()),
                    2 => new PropertyValue(br.ReadSingle()),
                    _ => new PropertyValue(br.ReadString())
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
