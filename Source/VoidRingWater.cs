using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimExodus;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// 给"六边形裁切带"补**世界坐标**水面（2026-12-05 20:1x）。
    ///
    /// 【背景】诊断已定因：RE 的接缝烘焙会把**水面**写进 `RimExodus_Void` 那一圈，生成
    /// `TerrainWaterPolluted_WaterDeepRamp` 子网格；它 `uvs=0`，靠 shader 的**物体空间** UV 采样，
    /// 所以一格一块、还把浪盖住（用户截图 1/3）。直接裁掉会露出紫色 void（已实测），
    /// 因为原本正是它在遮 void。
    ///
    /// 【做法】本文件给这些格子补一份**世界坐标**水面（UV 用世界 x/z），材质取"最近的真实海水格"
    /// 的水面材质；裁切带因此有正常海水，再把烘焙出来的那层裁掉（`VoidWaterQuadTrim`）就不露馅。
    /// 每帧只重新 Add 已建好的命令，重建按「地图 + 目标材质集合」签名缓存。
    ///
    /// ⚠ 2026-12-05 20:0x 实测：直接用 `def.waterDepthMaterial` 当主通道材质画出来是**黑色三角块**
    /// （深度材质需要走 `SubcameraDefOf.WaterDepth` 那条通道，且需要配套的顶点属性/贴图）。
    /// 所以 `voidRingWater` **默认 false**；要接着做，必须照 `WaveBackdropOverlay` 的做法
    /// ——世界坐标几何 + 逐帧提交到 WaterDepth 子摄像机，而不是当普通地形水画。
    /// </summary>
    internal static class VoidRingWater
    {
        private sealed class RingCache
        {
            public readonly List<object> commands = new List<object>();
            public readonly List<Mesh> meshes = new List<Mesh>();
            public int mapId = int.MinValue;
            public int signature = int.MinValue;
        }

        private static readonly RingCache cache = new RingCache();
        private static bool installed;
        private static bool broken;

        internal static bool Active => WavesCompatMod.Settings != null && WavesCompatMod.Settings.voidRingWater;

        internal static void Install(Harmony harmony)
        {
            try
            {
                var target = AccessTools.Method(typeof(SeamlessTileRenderer), "CollectSkyTintRects");
                if (target == null)
                {
                    Log.Warning("[RimExodus.Compat] void ring water: CollectSkyTintRects not found.");
                    return;
                }

                harmony.Patch(target, postfix: new HarmonyMethod(AccessTools.Method(typeof(VoidRingWater), nameof(Postfix))));
                installed = true;
                Log.Warning("[RimExodus.Compat] void ring water bound.");
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] void ring water binding failed: " + error.Message);
            }
        }

        private static void Postfix(SeamlessTileRenderer __instance)
        {
            if (!installed || broken || !Active || __instance == null) return;
            try
            {
                var map = Find.CurrentMap;
                if (map == null || map.Disposed || !IsSeamlessMap(map)) return;

                var signature = Signature(map);
                if (cache.mapId != map.uniqueID || cache.signature != signature)
                {
                    Rebuild(__instance, map, signature);
                }

                for (var i = 0; i < cache.commands.Count; i++)
                {
                    WaveClip.AddCommand(__instance, cache.commands[i]);
                }
            }
            catch (Exception error)
            {
                broken = true;
                Log.Warning("[RimExodus.Compat] void ring water disabled: " + error.Message);
            }
        }

        /// <summary>只跟「裁切带格数 + 目标材质」有关，镜头移动不重建。</summary>
        private static int Signature(Map map)
        {
            unchecked
            {
                var h = 17 + map.uniqueID;
                var ring = RingCells(map);
                h = h * 31 + ring.Count;
                for (var i = 0; i < ring.Count; i += Math.Max(1, ring.Count / 32))
                {
                    h = h * 31 + ring[i].x;
                    h = h * 31 + ring[i].z;
                }

                return h;
            }
        }

        private static readonly Dictionary<int, List<IntVec3>> rings = new Dictionary<int, List<IntVec3>>();

        private static List<IntVec3> RingCells(Map map)
        {
            if (rings.TryGetValue(map.uniqueID, out var cached)) return cached;

            var list = new List<IntVec3>();
            var size = map.Size;
            for (var z = 0; z < size.z; z++)
            for (var x = 0; x < size.x; x++)
            {
                var cell = new IntVec3(x, 0, z);
                TerrainDef def;
                try { def = map.terrainGrid.TerrainAt(cell); }
                catch { continue; }
                if (def != null && def.dontRender) list.Add(cell);
            }

            rings[map.uniqueID] = list;
            return list;
        }

        private static void Rebuild(SeamlessTileRenderer renderer, Map map, int signature)
        {
            cache.mapId = map.uniqueID;
            cache.signature = signature;
            for (var i = 0; i < cache.meshes.Count; i++)
            {
                if (cache.meshes[i] != null) UnityEngine.Object.Destroy(cache.meshes[i]);
            }

            cache.meshes.Clear();
            cache.commands.Clear();

            var ring = RingCells(map);
            if (ring.Count == 0) return;

            // 按"取到的水面材质"分组
            // 水面要像 `SectionLayer_Watergen` 那样**画两遍**：基础水面（普通层）+ 深度水（WaterDepth 层），
            // 只画深度层会是一条发暗的带子（2026-12-05 20:0x 实测）。
            var groups = new Dictionary<Material, List<IntVec3>>();
            var layerOf = new Dictionary<Material, int>();
            for (var i = 0; i < ring.Count; i++)
            {
                var def = WaterDefNear(map, ring[i]);
                if (def == null) continue;
                var baseMat = def.DrawMatSingle;
                var depthMat = def.waterDepthMaterial;
                if (baseMat != null) AddGroup(groups, layerOf, baseMat, ring[i], 0);
                if (depthMat != null) AddGroup(groups, layerOf, depthMat, ring[i], WaterDepthLayerId);
            }

            var y = Altitudes.AltitudeFor((AltitudeLayer)3);
            foreach (var pair in groups)
            {
                var verts = new List<Vector3>(pair.Value.Count * 4);
                var uvs = new List<Vector3>(pair.Value.Count * 4);
                var colors = new List<Color32>(pair.Value.Count * 4);
                var tris = new List<int>(pair.Value.Count * 6);
                foreach (var cell in pair.Value)
                {
                    var n = verts.Count;
                    Add(verts, uvs, colors, cell.x, cell.z, y);
                    Add(verts, uvs, colors, cell.x, cell.z + 1, y);
                    Add(verts, uvs, colors, cell.x + 1, cell.z + 1, y);
                    Add(verts, uvs, colors, cell.x + 1, cell.z, y);
                    tris.Add(n); tris.Add(n + 2); tris.Add(n + 3);
                    tris.Add(n); tris.Add(n + 3); tris.Add(n + 1);
                }

                if (tris.Count == 0) continue;
                var mesh = new Mesh { name = "RimExodusWaves.VoidRingWater", hideFlags = HideFlags.HideAndDontSave };
                if (verts.Count > 65000) mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
                mesh.SetVertices(verts);
                mesh.SetUVs(0, uvs);
                mesh.SetColors(colors);
                mesh.SetTriangles(tris, 0);
                mesh.RecalculateBounds();
                cache.meshes.Add(mesh);

                layerOf.TryGetValue(pair.Key, out var renderLayer);
                var command = WaveClip.CreateCommand(mesh, pair.Key, pair.Key.renderQueue, renderLayer);
                if (command != null) cache.commands.Add(command);
            }
        }

        private static void Add(List<Vector3> verts, List<Vector3> uvs, List<Color32> colors, int x, int z, float y)
        {
            verts.Add(new Vector3(x, y, z));
            uvs.Add(new Vector3(x, z, 0f));          // 世界坐标 UV：与地形 shader 的口径一致
            colors.Add(new Color32(255, 255, 255, 255));
        }

        /// <summary>在裁切带格附近（≤4 格）找真实海水格，取它的水面材质。</summary>
        private static void AddGroup(Dictionary<Material, List<IntVec3>> groups,
            Dictionary<Material, int> layerOf, Material material, IntVec3 cell, int renderLayer)
        {
            if (!groups.TryGetValue(material, out var list))
            {
                list = new List<IntVec3>();
                groups[material] = list;
                layerOf[material] = renderLayer;
            }

            list.Add(cell);
        }

        private static TerrainDef WaterDefNear(Map map, IntVec3 cell)
        {
            for (var r = 1; r <= 4; r++)
            {
                for (var dx = -r; dx <= r; dx++)
                for (var dz = -r; dz <= r; dz++)
                {
                    if (Math.Abs(dx) != r && Math.Abs(dz) != r) continue;
                    var probe = new IntVec3(cell.x + dx, 0, cell.z + dz);
                    if (!probe.InBounds(map)) continue;
                    TerrainDef def;
                    try { def = map.terrainGrid.TerrainAt(probe); }
                    catch { continue; }
                    if (def == null || def.dontRender || !def.IsWater) continue;
                    return def;
                }
            }

            return null;
        }

        /// <summary>`SubcameraDefOf.WaterDepth.LayerId`——深度水必须画在这个渲染层里，否则就是黑的。</summary>
        private static int WaterDepthLayerId
        {
            get
            {
                try
                {
                    if (SubcameraDefOf.WaterDepth == null) return 0;
                    var layerField = AccessTools.Field(typeof(SubcameraDef), "layerId");
                    if (layerField != null) return (int)layerField.GetValue(SubcameraDefOf.WaterDepth);
                    return SubcameraDefOf.WaterDepth.LayerId;
                }
                catch
                {
                    return 0;
                }
            }
        }

        private static bool IsSeamlessMap(Map map)
        {
            if (map == null || map.Disposed) return false;
            if (map.Parent is MapParent_SeamlessTile) return true;
            try { return map.GetComponent<SeamlessTileManager>() != null; }
            catch { return false; }
        }
    }
}
