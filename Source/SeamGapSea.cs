using System;
using System.Collections.Generic;
using HarmonyLib;
using RimExodus;
using RimWorld;
using RimWorldWaves;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// 接缝「无主海面」补浪（2026-12-05 23:1x，独立模块，绕开 WaveBackdropOverlay 的 band 路径）。
    ///
    /// 【背景】用户实测【海边4】六边形边界那 1–2 格是"没有浪的纯水 tile"。逐格探针与"关掉本图水面层"
    /// 实验证明：这些格**本图是 void（不画任何东西）、邻图在那里虽有地形但不出像素**，
    /// 垫底的是 Borderless 的接缝烘焙（用本图最近地形＝水），所以看起来就是一块块纯水。
    ///
    /// 【做法】只在本图 void 格上生成一份**世界坐标浪面网格**（顶点/三角/颜色自建，材质直接借本图浪层），
    /// 网格与命令实例按图缓存，每帧只把命令 Add 回绘制队列 → 无反射重建开销。
    /// 开关：`seamGapSea`（默认 true）。
    /// </summary>
    internal static class SeamGapSea
    {
        private sealed class Cache
        {
            internal int cellCount;
            internal int quadCount;
            internal bool tried;
            internal int cursor;
            internal List<Vector3> verts;
            internal List<Color32> colors;
            internal List<int> tris;
            internal List<IntVec3> pending;
            internal Color32[] colorGrid;
            internal Material material;
            internal int gridW;
            internal int gridH;
            internal List<Mesh> waterMeshes = new List<Mesh>();
            internal List<object> waterCommands = new List<object>();
            internal readonly List<Mesh> meshes = new List<Mesh>();
            internal readonly List<object> commands = new List<object>();
        }

        private static readonly Dictionary<int, Cache> caches = new Dictionary<int, Cache>();
        private static readonly Dictionary<int, List<IntVec3>> cellsByMap = new Dictionary<int, List<IntVec3>>();
        private static bool reported;

        // 2026-12-06：邻图 ↔ 偏移注册表（由 `NeighbourBandWaves` 的补丁无条件登记）。
        // 缝格要投影进**邻图**坐标系取浪场数值，才能拿到真正的浪纹/强度（宿主侧在那一带是海岸线，采出来偏暗）。
        private static readonly System.Collections.Generic.List<NeighbourRef> neighbourRefs =
            new System.Collections.Generic.List<NeighbourRef>();
        private static readonly System.Collections.Generic.Dictionary<Section, System.Collections.Generic.Dictionary<long, Color32>>
            neighbourSamples = new System.Collections.Generic.Dictionary<Section, System.Collections.Generic.Dictionary<long, Color32>>();

        private struct NeighbourRef
        {
            internal Map map;
            internal IntVec3 offset;
        }

        internal static void RegisterNeighbour(Map map, IntVec3 offset)
        {
            if (map == null) return;
            for (var i = 0; i < neighbourRefs.Count; i++)
            {
                if (neighbourRefs[i].map != map) continue;
                if (neighbourRefs[i].offset == offset) return;
                neighbourRefs[i] = new NeighbourRef { map = map, offset = offset };
                return;
            }

            neighbourRefs.Add(new NeighbourRef { map = map, offset = offset });
        }
        private static bool invokedLogged;
        private static Vector3 lastRootPos = new Vector3(-99999f, 0f, -99999f);
        private static int cameraStillFrames;

        internal static bool Active => WavesCompatMod.Settings == null || WavesCompatMod.Settings.seamGapSea;

        internal static void Install(Harmony harmony)
        {
            try
            {
                var type = AccessTools.TypeByName("RimExodus.SeamlessTileRenderer");
                var target = type != null ? AccessTools.Method(type, "CollectSkyTintRects") : null;
                if (target == null)
                {
                    Log.Warning("[RimExodus.Compat] seam gap sea: hook not found.");
                    return;
                }

                harmony.Patch(target, postfix: new HarmonyMethod(AccessTools.Method(typeof(SeamGapSea), nameof(Postfix))));
                Log.Warning("[RimExodus.Compat] seam gap sea bound.");
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] seam gap sea binding failed: " + error.Message);
            }
        }

        private static void Postfix(object __instance)
        {
            if (!Active) return;
            var renderer = __instance as SeamlessTileRenderer;
            var map = Find.CurrentMap;
            if (renderer == null || map == null || map.Disposed) return;
            if (!invokedLogged)
            {
                invokedLogged = true;
                Log.Warning("[RimExodus.Compat] seam gap sea invoked: map=" + map.uniqueID
                    + " parent=" + (map.Parent != null ? map.Parent.GetType().Name : "null"));
            }

            try
            {
                var cache = CacheOf(map);
                // 只在镜头静止时建网格：建一次要遍历两万格，放在镜头移动帧里会吃掉 300ms（实测横扫 5 fps）
                var root = Find.CameraDriver != null
                    ? new Vector3(Find.CameraDriver.CurrentViewRect.minX, 0f, Find.CameraDriver.CurrentViewRect.minZ)
                    : Vector3.zero;
                if (root == lastRootPos)
                {
                    cameraStillFrames++;
                }
                else
                {
                    lastRootPos = root;
                    cameraStillFrames = 0;
                }

                // pending != null 表示分帧构建进行中；tried 只在「完成/失败」时才置真，否则会永远停在第一帧
                if (cache.pending != null || !cache.tried)
                {
                    BuildIncremental(map, cache, 4000);
                }

                for (var i = 0; i < cache.commands.Count; i++)
                {
                    WaveClip.AddCommand(renderer, cache.commands[i]);
                }

                for (var i = 0; i < cache.waterCommands.Count; i++)
                {
                    WaveClip.AddCommand(renderer, cache.waterCommands[i]);
                }

                if (!reported && cache.quadCount > 0)
                {
                    reported = true;
                    Log.Warning("[RimExodus.Compat] seam gap sea: cells=" + cache.cellCount + " quads=" + cache.quadCount);
                }
            }
            catch (Exception error)
            {
                Log.WarningOnce("[RimExodus.Compat] seam gap sea failed: " + error.Message, 0x5EA31A);
            }
        }

        private static Cache CacheOf(Map map)
        {
            if (!caches.TryGetValue(map.uniqueID, out var cache))
            {
                cache = new Cache();
                caches[map.uniqueID] = cache;
            }

            return cache;
        }

        /// <summary>本图所有「自己画不到」的格子：`dontRender`（六边形外的裁切带）。</summary>
        private static List<IntVec3> GapCells(Map map)
        {
            if (cellsByMap.TryGetValue(map.uniqueID, out var cached)) return cached;

            var list = new List<IntVec3>();
            var size = map.Size;
            for (var z = 0; z < size.z; z++)
            {
                for (var x = 0; x < size.x; x++)
                {
                    TerrainDef def;
                    try { def = map.terrainGrid.TerrainAt(new IntVec3(x, 0, z)); }
                    catch { continue; }
                    if (def != null && def.dontRender) list.Add(new IntVec3(x, 0, z));
                }
            }

            cellsByMap[map.uniqueID] = list;
            return list;
        }

        private static void BuildIncremental(Map map, Cache cache, int budget)
        {
            // 阶段 0：准备（一次性）
            if (cache.pending == null && !cache.tried)
            {
                var cells = GapCells(map);
                cache.cellCount = cells?.Count ?? 0;
                if (cells == null || cells.Count == 0)
                {
                    cache.tried = true;
                    Log.Warning("[RimExodus.Compat] seam gap sea: no gap cells (" + cache.cellCount + ").");
                    return;
                }

                if (!BuildColorGrid(map, cells, cache))
                {
                    cache.tried = true;
                    Log.Warning("[RimExodus.Compat] seam gap sea: no host wave material (cells=" + cache.cellCount + ").");
                    return;
                }

                cache.pending = cells;
                cache.verts = new List<Vector3>();
                cache.colors = new List<Color32>();
                cache.tris = new List<int>();
                cache.cursor = 0;
            }

            // 阶段 1：分帧累积顶点
            var y = Altitudes.AltitudeFor((AltitudeLayer)3) + 0.02f;
            var stop = Math.Min(cache.pending.Count, cache.cursor + budget);
            for (var i = cache.cursor; i < stop; i++)
            {
                var cell = cache.pending[i];
                // 逐角取色：每格 4 个角各自采样，跨格插值 → 消除"一格一块"的阶梯断层
                var c0 = ColorAt(cache, new IntVec3(cell.x, 0, cell.z));
                var c1 = ColorAt(cache, new IntVec3(cell.x, 0, cell.z + 1));
                var c2 = ColorAt(cache, new IntVec3(cell.x + 1, 0, cell.z + 1));
                var c3 = ColorAt(cache, new IntVec3(cell.x + 1, 0, cell.z));
                if (c0.a == 0 && c1.a == 0 && c2.a == 0 && c3.a == 0) continue;

                var fx = (float)cell.x;
                var fz = (float)cell.z;
                var b = cache.verts.Count;
                cache.verts.Add(new Vector3(fx, y, fz));
                cache.verts.Add(new Vector3(fx, y, fz + 1f));
                cache.verts.Add(new Vector3(fx + 1f, y, fz + 1f));
                cache.verts.Add(new Vector3(fx + 1f, y, fz));
                cache.colors.Add(c0);
                cache.colors.Add(c1);
                cache.colors.Add(c2);
                cache.colors.Add(c3);
                cache.tris.Add(b);
                cache.tris.Add(b + 1);
                cache.tris.Add(b + 2);
                cache.tris.Add(b);
                cache.tris.Add(b + 2);
                cache.tris.Add(b + 3);
            }

            cache.cursor = stop;
            if (cache.cursor < cache.pending.Count) return;      // 还没走完，下一帧继续

            // 阶段 2：收尾（建网格 + 命令）
            if (cache.verts.Count == 0)
            {
                cache.tried = true;
                Log.Warning("[RimExodus.Compat] seam gap sea: nothing to paint (cells=" + cache.cellCount + ").");
                return;
            }

            var mesh = new Mesh { name = "RimExodusWaves_SeamGapSea" };
            mesh.SetVertices(cache.verts);
            mesh.SetColors(cache.colors);
            mesh.SetTriangles(cache.tris, 0);
            mesh.RecalculateBounds();

            var material = cache.material;
            var command = material != null
                ? WaveClip.CreateCommand(mesh, material, material.renderQueue, 3)
                : null;
            if (command == null)
            {
                cache.tried = true;
                Log.Warning("[RimExodus.Compat] seam gap sea: command create failed.");
                UnityEngine.Object.Destroy(mesh);
                return;
            }

            cache.meshes.Add(mesh);
            cache.commands.Add(command);
            cache.quadCount = cache.verts.Count / 4;
            cache.tried = true;
            cache.pending = null;
            cache.verts = null;
            cache.colors = null;
            cache.tris = null;
            // 2026-12-05 23:5x 实测：用 waterDepthMaterial 单独画水在缝里是**暗红阶梯块**（比不画更糟），
            // 所以水层默认关闭，等找到与 vanilla 水面一致的提交方式再打开。
            if (WavesCompatMod.Settings != null && WavesCompatMod.Settings.seamGapWater)
            {
                BuildWater(map, cache, y);
            }

            if (!reported)
            {
                reported = true;
                Log.Warning("[RimExodus.Compat] seam gap sea: cells=" + cache.cellCount + " quads=" + cache.quadCount);
            }
        }

        /// <summary>
        /// 缝格的「水」：用最近水地形的 `waterDepthMaterial` 提交到 `SubcameraDefOf.WaterDepth` 通道。
        /// 关掉本图水面实验证明缝里没人画水（露黑），所以这里必须由我们补上，
        /// 否则只有浪没有水 → 还是断层。
        /// </summary>
        private static void BuildWater(Map map, Cache cache, float y)
        {
            var def = NearestWaterTerrain(map);
            if (def == null || def.waterDepthMaterial == null) return;

            var cells = cache.pending;
            if (cells == null) return;

            var verts = new List<Vector3>();
            var colors = new List<Color32>();
            var tris = new List<int>();
            for (var i = 0; i < cells.Count; i++)
            {
                var cell = cells[i];
                var b = verts.Count;
                var fx = (float)cell.x;
                var fz = (float)cell.z;
                verts.Add(new Vector3(fx, y - 0.01f, fz));
                verts.Add(new Vector3(fx, y - 0.01f, fz + 1f));
                verts.Add(new Vector3(fx + 1f, y - 0.01f, fz + 1f));
                verts.Add(new Vector3(fx + 1f, y - 0.01f, fz));
                for (var k = 0; k < 4; k++) colors.Add(new Color32(255, 255, 255, 255));
                tris.Add(b);
                tris.Add(b + 1);
                tris.Add(b + 2);
                tris.Add(b);
                tris.Add(b + 2);
                tris.Add(b + 3);
            }

            if (verts.Count == 0) return;
            var mesh = new Mesh { name = "RimExodusWaves_SeamGapWater" };
            mesh.SetVertices(verts);
            mesh.SetColors(colors);
            mesh.SetTriangles(tris, 0);
            mesh.RecalculateBounds();

            var command = WaveClip.CreateCommand(mesh, def.waterDepthMaterial, def.waterDepthMaterial.renderQueue, WaterLayerId());
            if (command == null)
            {
                cache.tried = true;
                Log.Warning("[RimExodus.Compat] seam gap sea: command create failed.");
                UnityEngine.Object.Destroy(mesh);
                return;
            }

            cache.waterMeshes.Add(mesh);
            cache.waterCommands.Add(command);
        }

        private static TerrainDef NearestWaterTerrain(Map map)
        {
            try
            {
                var size = map.Size;
                for (var r = 0; r < 12; r++)
                {
                    for (var z = size.z / 2 - r; z <= size.z / 2 + r; z++)
                    {
                        for (var x = size.x / 2 - r; x <= size.x / 2 + r; x++)
                        {
                            if (x < 0 || z < 0 || x >= size.x || z >= size.z) continue;
                            var def = map.terrainGrid.TerrainAt(new IntVec3(x, 0, z));
                            if (def != null && !def.dontRender && def.IsWater && def.waterDepthMaterial != null) return def;
                        }
                    }
                }
            }
            catch
            {
            }

            return null;
        }

        private static int WaterLayerId()
        {
            try
            {
                if (SubcameraDefOf.WaterDepth == null) return 0;
                return SubcameraDefOf.WaterDepth.LayerId;
            }
            catch
            {
                return 0;
            }
        }

        private static void Destroy(Cache cache)
        {
            for (var i = 0; i < cache.meshes.Count; i++)
            {
                if (cache.meshes[i] != null) UnityEngine.Object.Destroy(cache.meshes[i]);
            }

            cache.meshes.Clear();
            cache.commands.Clear();
            cache.quadCount = 0;
        }

        // ---------------------------------------------------------------- 采样（O(1) 颜色网格）

        /// <summary>
        /// 一次性把「浪层颜色」写进一张覆盖整图的数组：之后每格只需一次数组下标访问。
        /// 之前每格调 `ColorAt` 做半径 0..6 的字典查找（≈169 次 × 2 万格 = 340 万次）直接把帧吃掉。
        /// </summary>
        private static bool BuildColorGrid(Map map, List<IntVec3> cells, Cache cache)
        {
            var size = map.Size;
            cache.gridW = size.x;
            cache.gridH = size.z;
            var grid = new Color32[size.x * size.z];
            var seen = new HashSet<long>();
            var sections = 0;

            for (var i = 0; i < cells.Count; i++)
            {
                var cell = cells[i];
                var section = map.mapDrawer?.SectionAt(cell);
                if (section == null) continue;
                var rect = section.CellRect;
                var key = ((long)rect.minX << 32) ^ (uint)rect.minZ;
                if (!seen.Add(key)) continue;
                sections++;

                var layer = section.GetLayer(typeof(SectionLayer_Waves));
                if (layer?.subMeshes == null) continue;
                for (var s = 0; s < layer.subMeshes.Count; s++)
                {
                    var sub = layer.subMeshes[s];
                    if (sub?.verts == null || sub.colors == null || sub.disabled) continue;
                    if (cache.material == null) cache.material = sub.material;
                    var count = Math.Min(sub.verts.Count, sub.colors.Count);
                    for (var k = 0; k < count; k++)
                    {
                        var v = sub.verts[k];
                        var x = (int)v.x;
                        var z = (int)v.z;
                        if (x < 0 || z < 0 || x >= cache.gridW || z >= cache.gridH) continue;
                        var index = z * cache.gridW + x;
                        if (grid[index].a < sub.colors[k].a) grid[index] = sub.colors[k];
                    }
                }
            }

            // 邻图取样：把缝格投影进邻图局部坐标，抄它的浪层顶点色（真正的浪场数值）。
            for (var n = 0; n < neighbourRefs.Count; n++)
            {
                var reference = neighbourRefs[n];
                var nmap = reference.map;
                if (nmap == null || nmap.Disposed) continue;
                for (var i = 0; i < cells.Count; i++)
                {
                    var world = cells[i];
                    // 钳制到邻图边界：缝格在邻图外 1~2 格，直接越界会拿到 0（于是退回宿主侧的暗样本）。
                    // 贴边取值与真实浪场最接近，正是"把补画格当成地图边缘的一部分"的效果。
                    var local = new IntVec3(
                        Math.Max(0, Math.Min(nmap.Size.x - 1, world.x - reference.offset.x)),
                        0,
                        Math.Max(0, Math.Min(nmap.Size.z - 1, world.z - reference.offset.z)));
                    var colour = SampleNeighbour(nmap, local);
                    if (colour.a == 0) continue;
                    var index = world.z * cache.gridW + world.x;
                    if (grid[index].a < colour.a) grid[index] = colour;
                }
            }

            cache.colorGrid = grid;
            if (cache.material == null) return false;
            Log.Warning("[RimExodus.Compat] seam gap sea: grid built, sections=" + sections);
            return true;
        }

        /// <summary>邻图某格（局部坐标）的浪层顶点色；按段缓存，避免重复扫子网格。</summary>
        private static Color32 SampleNeighbour(Map map, IntVec3 local)
        {
            if (local.x < 0 || local.z < 0 || local.x >= map.Size.x || local.z >= map.Size.z) return default;
            Section section;
            try { section = map.mapDrawer?.SectionAt(local); }
            catch { return default; }
            if (section == null) return default;

            if (!neighbourSamples.TryGetValue(section, out var index))
            {
                index = new System.Collections.Generic.Dictionary<long, Color32>();
                var layer = section.GetLayer(typeof(SectionLayer_Waves));
                if (layer?.subMeshes != null)
                {
                    for (var s = 0; s < layer.subMeshes.Count; s++)
                    {
                        var sub = layer.subMeshes[s];
                        if (sub?.verts == null || sub.colors == null || sub.disabled) continue;
                        var count = Math.Min(sub.verts.Count, sub.colors.Count);
                        for (var k = 0; k < count; k++)
                        {
                            var v = sub.verts[k];
                            var key = ((long)(int)v.x << 32) ^ (uint)(int)v.z;
                            if (!index.TryGetValue(key, out var old) || old.a < sub.colors[k].a)
                            {
                                index[key] = sub.colors[k];
                            }
                        }
                    }
                }

                neighbourSamples[section] = index;
            }

            return index.TryGetValue(((long)local.x << 32) ^ (uint)local.z, out var colour) ? colour : default;
        }

        /// <summary>O(1)：自身格 → 一圈邻居（最多 8 次）取 alpha 最大的非零色。</summary>
        private static Color32 ColorAt(Cache cache, IntVec3 cell)
        {
            var grid = cache.colorGrid;
            if (grid == null) return default;
            var w = cache.gridW;
            var h = cache.gridH;
            var x = cell.x;
            var z = cell.z;
            if (x >= 0 && z >= 0 && x < w && z < h)
            {
                var own = grid[z * w + x];
                if (own.a != 0) return own;
            }

            // 回退半径放到 3：缝格大多离"有浪"的格子 1~3 格远，只查 1 圈会漏掉一大片（实测只有 607 quad）。
            Color32 best = default;
            for (var dz = -3; dz <= 3; dz++)
            {
                for (var dx = -3; dx <= 3; dx++)
                {
                    if (dx == 0 && dz == 0) continue;
                    var nx = x + dx;
                    var nz = z + dz;
                    if (nx < 0 || nz < 0 || nx >= w || nz >= h) continue;
                    var c = grid[nz * w + nx];
                    if (c.a > best.a) best = c;
                }
            }

            return best;
        }
    }
}
