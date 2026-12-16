using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using Microsoft.Xna.Framework.Content;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using xTile;
using xTile.Layers;
using xTile.Tiles;

namespace SDViOSTouchControls
{
    /// <summary>
    /// Phase B (Option 3B): Hardened Interior Hollow-Stub Virtual Map Paging.
    /// During heavy megapack save loads (and LRU overflow during gameplay), clears Layer tile
    /// grids on eligible non-essential indoor locations while keeping Map, Layers, Properties,
    /// and TileSheets non-null. Re-hydrates synchronously via SMAPI/loc.reloadMap() on entry,
    /// pending warp, or NPC arrival so Content Patcher patches remain 100% intact.
    /// </summary>
    public static class VirtualMapPager
    {
        private const int MaxResidentInteriors = 10;

        private static readonly object _lock = new();
        private static readonly HashSet<GameLocation> _hollowedLocations = new(ReferenceEqualityComparer.Instance);
        private static readonly LinkedList<GameLocation> _residentLru = new();

        private static readonly HashSet<string> CoreVanillaInteriors = new(StringComparer.OrdinalIgnoreCase)
        {
            "Mine", "SkullCave", "VolcanoDungeon",
            "FarmHouse", "Cellar", "Greenhouse", "FarmCave"
        };

        private static readonly FieldInfo? _layerTilesField = typeof(Layer).GetField(
            "m_tiles",
            BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo? _cmLoadedAssetsField = typeof(ContentManager).GetField(
            "loadedAssets",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly string _killSwitchPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "disable_map_paging.txt");

        private static IMonitor? _monitor;
        private static bool _killSwitchChecked;
        private static bool _killSwitchActive;
        private static int _totalHollowed;
        private static int _totalHydrated;
        private static long _totalTilesCleared;

        public static bool IsEnabled
        {
            get
            {
                if (!TouchOverlaySettings.Instance.EnableVirtualMapPaging)
                    return false;
                if (!_killSwitchChecked)
                {
                    _killSwitchChecked = true;
                    try { _killSwitchActive = File.Exists(_killSwitchPath); } catch { _killSwitchActive = false; }
                }
                return !_killSwitchActive;
            }
        }

        public static void Initialize(IMonitor monitor)
        {
            _monitor = monitor;
            _killSwitchChecked = false;
            Reset();
            monitor.Log(
                IsEnabled
                    ? "[MapPager] Initialized Phase B hollow-stub interior map paging (enabled)."
                    : "[MapPager] Disabled via config or disable_map_paging.txt.",
                LogLevel.Info);
        }

        public static void Reset()
        {
            lock (_lock)
            {
                _hollowedLocations.Clear();
                _residentLru.Clear();
                _totalHollowed = 0;
                _totalHydrated = 0;
                _totalTilesCleared = 0;
                NativeTileStore.ClearAll();
                _totalTilesCleared = 0;
            }
        }

        public static bool IsHollowed(GameLocation? loc)
        {
            if (loc == null) return false;
            lock (_lock)
            {
                return _hollowedLocations.Contains(loc);
            }
        }

        public static bool IsEligibleToHollow(GameLocation? loc)
        {
            if (loc == null || loc.map == null)
                return false;

            string? mapPath = null;
            try { mapPath = loc.mapPath?.Value; } catch { }
            if (string.IsNullOrEmpty(mapPath))
                return false;

            if (loc.IsOutdoors)
                return false;

            if (loc is DecoratableLocation)
                return false;

            if (DeferredMapLoader.IsEssentialLocation(loc))
                return false;

            if (ReferenceEquals(loc, DeferredMapLoader.CurrentLoadingLocation))
                return false;

            string? name = loc.NameOrUniqueName;
            if (!string.IsNullOrEmpty(name) && CoreVanillaInteriors.Contains(name))
                return false;

            if (!string.IsNullOrEmpty(loc.Name) && CoreVanillaInteriors.Contains(loc.Name))
                return false;

            try
            {
                if (loc.characters != null && loc.characters.Count > 0)
                    return false;
            }
            catch { return false; }

            try
            {
                var req = Game1.locationRequest;
                if (req != null)
                {
                    if (ReferenceEquals(req.Location, loc))
                        return false;
                    if (!string.IsNullOrEmpty(req.Name) &&
                        (string.Equals(req.Name, loc.NameOrUniqueName, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(req.Name, loc.Name, StringComparison.OrdinalIgnoreCase)))
                    {
                        return false;
                    }
                }
            }
            catch { }

            return true;
        }

        public static bool HollowLocation(GameLocation? loc)
        {
            if (!IsEnabled || loc == null)
                return false;

            lock (_lock)
            {
                if (_hollowedLocations.Contains(loc) || !IsEligibleToHollow(loc))
                    return false;

                var map = loc.map;
                if (map?.Layers == null)
                    return false;

                // Index into Rust mmap packed tile store before clearing managed Tile[,] grids
                NativeTileStore.RegisterLocationMap(loc, map);

                long clearedHere = 0;
                for (int l = 0; l < map.Layers.Count; l++)
                {
                    var layer = map.Layers[l];
                    if (layer == null)
                        continue;

                    if (_layerTilesField?.GetValue(layer) is Tile[,] tiles)
                    {
                        Array.Clear(tiles, 0, tiles.Length);
                        clearedHere += tiles.Length;
                    }
                    else
                    {
                        int w = layer.LayerSize.Width;
                        int h = layer.LayerSize.Height;
                        for (int y = 0; y < h; y++)
                        {
                            for (int x = 0; x < w; x++)
                            {
                                layer.Tiles[x, y] = null;
                            }
                        }
                        clearedHere += (long)w * h;
                    }
                }

                _hollowedLocations.Add(loc);
                _totalHollowed++;
                _totalTilesCleared += clearedHere;
                return true;
            }
        }

        public static int SweepAndHollowEligibleInteriors(string reason)
        {
            if (!IsEnabled)
                return 0;

            int newlyHollowed = 0;
            try
            {
                var locs = Game1.locations;
                if (locs == null)
                    return 0;

                for (int i = 0; i < locs.Count; i++)
                {
                    GameLocation? loc = null;
                    try { loc = locs[i]; } catch { continue; }
                    if (loc == null) continue;

                    // Never hollow a location currently pinned in the recent-visit LRU unless explicitly evicted
                    lock (_lock)
                    {
                        if (_residentLru.Contains(loc))
                            continue;
                    }

                    if (HollowLocation(loc))
                        newlyHollowed++;
                }

                if (newlyHollowed > 0)
                {
                    int totalCount;
                    long tilesCleared;
                    lock (_lock)
                    {
                        totalCount = _hollowedLocations.Count;
                        tilesCleared = _totalTilesCleared;
                    }
                    _monitor?.Log(
                        $"[MapPager] ({reason}) Hollowed {newlyHollowed} interior(s) (activeHollowed={totalCount}, totalTilesCleared={tilesCleared:N0}).",
                        LogLevel.Info);
                }
            }
            catch (Exception ex)
            {
                _monitor?.Log($"[MapPager] Error sweeping interiors ({reason}): {ex.Message}", LogLevel.Trace);
            }

            return newlyHollowed;
        }

        public static void EnsureHydrated(GameLocation? loc, string reason = "Access")
        {
            if (loc == null)
                return;

            bool needsHydration;
            lock (_lock)
            {
                needsHydration = _hollowedLocations.Remove(loc);
            }

            if (!needsHydration)
            {
                TouchLruIfTrackedInterior(loc);
                return;
            }

            var sw = Stopwatch.StartNew();
            string locName = loc.NameOrUniqueName ?? loc.Name ?? "Unknown";

            try
            {
                // Remove stale hollowed map from ContentManager caches before reloadMap()
                // so SMAPI/GameLocation loads a fresh patched Map through Content Patcher + BinaryMapCache.
                string? mapPath = null;
                try { mapPath = loc.mapPath?.Value; } catch { }
                if (!string.IsNullOrEmpty(mapPath))
                {
                    EvictMapPathFromContentCaches(mapPath);
                }

                loc.reloadMap();
                NativeTileStore.InvalidateLocation(loc);
                if (loc.map != null)
                {
                    loc.updateSeasonalTileSheets(loc.map);
                    loc.loadLights();
                    LazyIosDisplayDevice.Instance?.PrewarmMapTileSheets(loc.map);
                }

                TouchLruAndMaybeTrim(loc);
                sw.Stop();

                int hydratedCount;
                lock (_lock)
                {
                    _totalHydrated++;
                    hydratedCount = _totalHydrated;
                }
                _monitor?.Log(
                    $"[MapPager] Hydrated interior '{locName}' ({reason}) in {sw.ElapsedMilliseconds} ms (totalHydrated={hydratedCount}).",
                    LogLevel.Info);
            }
            catch (Exception ex)
            {
                _monitor?.Log($"[MapPager] Warning hydrating '{locName}' ({reason}): {ex.Message}", LogLevel.Warn);
            }
        }

        public static void HydratePendingWarpOrOccupiedInteriors(bool checkOccupied)
        {
            if (!IsEnabled)
                return;

            try
            {
                var req = Game1.locationRequest;
                if (req != null)
                {
                    var target = req.Location;
                    if (target == null && !string.IsNullOrEmpty(req.Name))
                    {
                        target = Game1.getLocationFromName(req.Name);
                    }
                    if (target != null && IsHollowed(target))
                    {
                        EnsureHydrated(target, "WarpRequest");
                    }
                }

                var curr = Game1.currentLocation;
                if (curr != null && IsHollowed(curr))
                {
                    EnsureHydrated(curr, "CurrentLocation");
                }

                var playerLoc = Game1.player?.currentLocation;
                if (playerLoc != null && !ReferenceEquals(playerLoc, curr) && IsHollowed(playerLoc))
                {
                    EnsureHydrated(playerLoc, "PlayerLocation");
                }

                if (checkOccupied)
                {
                    List<GameLocation>? toHydrate = null;
                    lock (_lock)
                    {
                        if (_hollowedLocations.Count == 0)
                            return;

                        foreach (var loc in _hollowedLocations)
                        {
                            try
                            {
                                if (loc?.characters != null && loc.characters.Count > 0)
                                {
                                    toHydrate ??= new List<GameLocation>(4);
                                    toHydrate.Add(loc);
                                }
                            }
                            catch { }
                        }
                    }

                    if (toHydrate != null)
                    {
                        for (int i = 0; i < toHydrate.Count; i++)
                        {
                            EnsureHydrated(toHydrate[i], "NpcEntered");
                        }
                    }
                }
            }
            catch { }
        }

        private static void TouchLruIfTrackedInterior(GameLocation loc)
        {
            if (!IsEnabled || loc.IsOutdoors)
                return;

            if (!ReferenceEquals(loc, Game1.currentLocation) && !ReferenceEquals(loc, Game1.player?.currentLocation))
                return;

            TouchLruAndMaybeTrim(loc);
        }

        private static void TouchLruAndMaybeTrim(GameLocation loc)
        {
            GameLocation? oldestCandidate = null;
            lock (_lock)
            {
                if (!loc.IsOutdoors && !(loc is DecoratableLocation))
                {
                    var existing = _residentLru.Find(loc);
                    if (existing != null)
                        _residentLru.Remove(existing);
                    _residentLru.AddFirst(loc);

                    if (_residentLru.Count > MaxResidentInteriors)
                    {
                        long availBytes = MemoryWatchdog.Available();
                        if (availBytes >= 0 && availBytes < 400L * 1024 * 1024)
                        {
                            oldestCandidate = _residentLru.Last?.Value;
                            if (oldestCandidate != null && !ReferenceEquals(oldestCandidate, loc))
                                _residentLru.RemoveLast();
                            else
                                oldestCandidate = null;
                        }
                    }
                }
            }

            if (oldestCandidate != null)
            {
                HollowLocation(oldestCandidate);
            }
        }

        private static void EvictMapPathFromContentCaches(string mapPath)
        {
            if (_cmLoadedAssetsField == null || string.IsNullOrEmpty(mapPath))
                return;

            string normTarget = mapPath.Replace('\\', '/');
            void EvictFromManager(ContentManager? cm)
            {
                if (cm == null) return;
                try
                {
                    if (_cmLoadedAssetsField?.GetValue(cm) is not System.Collections.IDictionary dict)
                        return;

                    lock (cm)
                    {
                        List<object>? toRemove = null;
                        foreach (var key in dict.Keys)
                        {
                            if (key is string ks && string.Equals(ks.Replace('\\', '/'), normTarget, StringComparison.OrdinalIgnoreCase))
                            {
                                toRemove ??= new List<object>(2);
                                toRemove.Add(key);
                            }
                        }
                        if (toRemove != null)
                        {
                            for (int i = 0; i < toRemove.Count; i++)
                                dict.Remove(toRemove[i]);
                        }
                    }
                }
                catch { }
            }

            EvictFromManager(Game1.game1?.xTileContent);
            EvictFromManager(Game1.content);
            EvictFromManager(Game1.game1?.Content);
        }
    }
}
