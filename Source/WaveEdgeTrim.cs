using System;
using System.Collections.Generic;
using HarmonyLib;
using RimExodus;
using RimWorldWaves;
using Verse;
using UnityEngine;

namespace RimExodusWaves
{
    /// <summary>
    /// 地图方框边界上那条「白线」的修法（用户 2026-12-04 图1/图2，实测就是波浪贴图）。
    ///
    /// 【实测】同一会话、同一机位 `(8,170)`，只切开关：
    ///   waves ON  → 边界处亮度对比 **14.5**（一条 1–2px 亮线）
    ///   waves OFF → 对比 **2.0**（线没了）
    ///   `neighbors=0`（关掉本包的邻图合成）→ 对比 15.0（**线还在**）→ 是当前图自己的浪层画的。
    ///   钳制 `ShoreField.Corner` 的图外取值 → 反而更亮（23.4），方向不对，别再用。
    ///
    /// 【成因】`SectionLayer_Waves.Build` 会多算一圈 `+1` 顶点，最外那一列顶点落在**地图方框之外**；
    /// 那一格的 quad 一边在图内、一边在图外，图外的顶点拿不到本图的距离场/UV，画出来就是压扁的浪纹。
    ///
    /// 【做法】浪层重建后，把「三角形重心落在图外」的三角剔掉（只重建 tris，顶点/颜色/UV 不动）。
    /// 图外本来也没有本图的浪可画，剔掉之后边界就是干净的硬边。
    /// </summary>
    internal static class WaveEdgeTrim
    {
        private static bool broken;
        private static readonly List<int> keepTris = new List<int>();
        private static readonly AccessTools.FieldRef<MapDrawLayer, Map> mapRef =
            AccessTools.FieldRefAccess<MapDrawLayer, Map>("map");
        [ThreadStatic] private static List<SeamlessTileGraph.NeighborInfo> neighborsScratch;

        internal static void Install(Harmony harmony)
        {
            try
            {
                var target = AccessTools.Method(typeof(SectionLayer_Waves), nameof(SectionLayer_Waves.Regenerate));
                if (target == null) { Log.Warning("[RimExodus.Compat] SectionLayer_Waves.Regenerate not found; edge trim off."); return; }
                harmony.Patch(target, postfix: new HarmonyMethod(AccessTools.Method(typeof(WaveEdgeTrim), nameof(Postfix))));
                Log.Warning("[RimExodus.Compat] wave edge trim bound.");
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] wave edge trim binding failed: " + error.Message);
            }
        }

        private static bool IsVoidTerrain(TerrainDef def)
        {
            return def != null && def.dontRender;
        }

        /// <summary>真实海水：只认 vanilla 的 ocean deep/shallow（与 Waves ShoreField / VoidSeaField 同口径；
        /// 不把陆地或沼泽等其他 IsWater 地形当海水）。</summary>
        private static bool IsSeamSea(TerrainDef def)
        {
            if (def == null || def.dontRender) return false;
            return def.defName == "WaterOceanDeep" || def.defName == "WaterOceanShallow";
        }

        private static bool HasOwnSeaWithin3(TerrainGrid grid, Map map, int x, int z)
        {
            var minX = Math.Max(0, x - 3);
            var maxX = Math.Min(map.Size.x - 1, x + 3);
            var minZ = Math.Max(0, z - 3);
            var maxZ = Math.Min(map.Size.z - 1, z + 3);
            for (var cz = minZ; cz <= maxZ; cz++)
            {
                for (var cx = minX; cx <= maxX; cx++)
                {
                    try
                    {
                        if (IsSeamSea(grid.TerrainAt(new IntVec3(cx, 0, cz)))) return true;
                    }
                    catch { }
                }
            }
            return false;
        }

        private static bool CoveredByNeighborSea(int x, int z, List<SeamlessTileGraph.NeighborInfo> neighbors)
        {
            if (neighbors == null || neighbors.Count == 0) return false;
            for (var i = 0; i < neighbors.Count; i++)
            {
                var n = neighbors[i];
                var nm = n.map;
                if (nm == null || nm.Disposed) continue;
                try { if (IncrementalMapGenerator.IsGenerating(nm)) continue; }
                catch { }
                var ngrid = nm.terrainGrid;
                if (ngrid == null) continue;
                var lx = x - n.offset.x;
                var lz = z - n.offset.z;
                if (lx < 0 || lz < 0 || lx >= nm.Size.x || lz >= nm.Size.z) continue;
                try
                {
                    if (IsSeamSea(ngrid.TerrainAt(new IntVec3(lx, 0, lz)))) return true;
                }
                catch { }
            }
            return false;
        }

        /// <summary>纯判定（离线单测 A–F）：非 void 顶点不动；void 顶点仅 native+voidAsSea 且“近本图海水 + 邻图海水覆盖”时保留（不 trim）。</summary>
        internal static bool ShouldTrimVoidCell(bool isVoid, bool nativeActive, bool voidAsSea, bool nearOwnSea, bool coveredByNeighborSea)
        {
            if (!isVoid) return false;
            if (!nativeActive || !voidAsSea) return true;
            return !(nearOwnSea && coveredByNeighborSea);
        }

        /// <summary>顶点级纯判定：方框边 onEdge 始终 trim；其余交给 ShouldTrimVoidCell。</summary>
        internal static bool ShouldTrimVertex(bool onEdge, bool isVoid, bool nativeActive, bool voidAsSea, bool nearOwnSea, bool coveredByNeighborSea)
        {
            if (onEdge) return true;
            return ShouldTrimVoidCell(isVoid, nativeActive, voidAsSea, nearOwnSea, coveredByNeighborSea);
        }

        private static bool CellNeedsTrim(Map map, TerrainGrid grid, int x, int z, bool nativeActive, bool voidAsSea,
            bool seamVoidEligible, List<SeamlessTileGraph.NeighborInfo> neighbors, Dictionary<int, bool> trimByCell)
        {
            var key = map.cellIndices.CellToIndex(x, z);
            if (trimByCell.TryGetValue(key, out var trim)) return trim;
            try
            {
                var cell = new IntVec3(x, 0, z);
                var def = grid.TerrainAt(cell);
                if (!IsVoidTerrain(def))
                {
                    trim = false;
                }
                else if (!seamVoidEligible)
                {
                    trim = ShouldTrimVoidCell(true, nativeActive, voidAsSea, false, false);
                }
                else
                {
                    // 条件 A：本图 Chebyshev≤3 内有真实海水；条件 B：被直接邻居真实海水覆盖（仅 A 命中才查邻居）。
                    var nearOwnSea = HasOwnSeaWithin3(grid, map, x, z);
                    var coveredByNeighborSea = nearOwnSea && CoveredByNeighborSea(x, z, neighbors);
                    trim = ShouldTrimVoidCell(true, nativeActive, voidAsSea, nearOwnSea, coveredByNeighborSea);
                }
            }
            catch
            {
                trim = false;
            }
            trimByCell[key] = trim;
            return trim;
        }

        private static void Postfix(SectionLayer_Waves __instance)
        {
            if (broken) return;
            var settings = WavesCompatMod.Settings;
            if (settings != null && !settings.trimWaveAtMapEdge) return;
            try
            {
                var map = mapRef(__instance);
                if (map == null) return;
                var subs = __instance.subMeshes;
                if (subs == null) return;
                var grid = map.terrainGrid;
                if (grid == null) return;
                var size = map.Size;

                // 2026-12-16 bug224：native + voidAsSea 下，接缝带海水 void 格（近本图海水且被直接邻居海水覆盖）
                // 的浪顶点**保留原 alpha**（否则 hex 边最后 1 格海水/接缝带浪被抹掉、露出原始海面紫灰带）；
                // 方框边 onEdge 白线、陆 void、未覆盖 void、legacy/native off、voidAsSea off 仍归零。
                var voidAsSea = settings == null || settings.voidAsSea;
                var nativeActive = false;
                if (voidAsSea)
                {
                    try { nativeActive = RimExodus.SeamlessNativeRendering.Enabled; }
                    catch { nativeActive = false; }
                }
                var seamVoidEligible = nativeActive && voidAsSea;
                List<SeamlessTileGraph.NeighborInfo> neighbors = null;
                if (seamVoidEligible)
                {
                    neighbors = neighborsScratch ?? (neighborsScratch = new List<SeamlessTileGraph.NeighborInfo>());
                    neighbors.Clear();
                    try { SeamlessTileGraph.PopulateNeighbors(map, neighbors); }
                    catch { neighbors.Clear(); }
                    if (neighbors.Count == 0) seamVoidEligible = false;
                }
                var trimByCell = new Dictionary<int, bool>();

                // 实测（wavemesh 探针）：地图左边界 x=0 那一列浪层顶点的顶点色 alpha = 255，
                // 紧邻的 x=1 列 alpha = 0 —— 也就是边界上有一条 1 格宽的**全不透明**浪带，
                // 在画面里就是那条白线。这里把「紧贴地图方框」的那一圈顶点 alpha 归零，
                // 让浪从地图边沿淡出，而不是硬切出一条带。
                for (var s = 0; s < subs.Count; s++)
                {
                    var sub = subs[s];
                    if (sub?.verts == null || sub.colors == null) continue;
                    if (sub.verts.Count == 0 || sub.colors.Count != sub.verts.Count || sub.disabled) continue;

                    var touched = 0;
                    for (var i = 0; i < sub.verts.Count; i++)
                    {
                        var v = sub.verts[i];
                        var onEdge = v.x <= 0.01f || v.z <= 0.01f || v.x >= size.x - 0.01f || v.z >= size.z - 0.01f;
                        bool trim;
                        if (onEdge)
                        {
                            trim = true;
                        }
                        else
                        {
                            var cx = (int)v.x;
                            var cz = (int)v.z;
                            if (cx < 0 || cz < 0 || cx >= size.x || cz >= size.z) continue; // 非方框边的越界顶点：旧行为不动
                            trim = CellNeedsTrim(map, grid, cx, cz, nativeActive, voidAsSea, seamVoidEligible, neighbors, trimByCell);
                        }
                        if (!trim) continue;
                        var c = sub.colors[i];
                        if (c.a == 0) continue;
                        sub.colors[i] = new Color32(c.r, c.g, c.b, 0);
                        touched++;
                    }

                    if (touched == 0) continue;
                    WaveCoverage.Clear();   // 顶点 alpha 变了 → 覆盖缓存必须失效（否则 WaveClip 仍以为本图画了浪）
                    sub.finalized = false;
                    sub.FinalizeMesh(MeshParts.Colors);
                }
            }
            catch (Exception error)
            {
                broken = true;
                Log.Warning("[RimExodus.Compat] wave edge trim disabled: " + error.Message);
            }
        }
    }
}
