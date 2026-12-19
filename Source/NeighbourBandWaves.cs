using System;
using System.Collections.Generic;
using HarmonyLib;
using RimExodus;
using UnityEngine;
using RimWorld;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// 邻图的六边形裁切带补浪（2026-12-05 19:4x，诊断驱动；2026-12-15 起保留为 legacy 回退）。
    ///
    /// 【适用范围】只在 legacy 邻图桥（WaveLayerBridge → WaveClip.DrawSection）里被调用/挂钩；
    /// native 邻图渲染（nativeNeighborRendering=true）下 REF 逐图原生绘制所有 SectionLayer，本类不可达。
    /// （当前图那一圈自绘补浪的 WaveBackdropOverlay / SeamGapSea 已归档移除，接缝视觉由 Borderless/RE 接缝栈负责。）
    ///
    /// 【为什么要它（legacy）】诊断在【海边2】实测：当前图 20 498 个 `dontRender` 格，邻图各 20 480 个——
    /// 每条六边形边外侧都有 1–2 格不属于任何图的浪面，邻图那一圈没人补，缝的一侧是完全没有浪的平水。
    ///
    /// 【做法】挂在 `WaveClip.DrawSection` 的 postfix（它本来就按「邻图 × 段 × 层」被逐次调用）：
    /// 只处理浪层，取该邻图**本段**的裁切带格子，逐角点从**同一段的浪层顶点**抄 alpha/颜色
    /// （与邻居自己的海完全连续），世界坐标 = 本图局部 + 邻图偏移，UV 用局部坐标，
    /// 通过 `WaveClip.Submit` 走和裁切网格同一条提交路径。
    ///
    /// 【性能】格子列表按图缓存；网格按「段 + 层几何签名」缓存（签名不变就只重复 Submit，不重建）。
    /// </summary>
    internal static class NeighbourBandWaves
    {
        private sealed class BandCache
        {
            public readonly List<Mesh> meshes = new List<Mesh>();
            public readonly List<Material> materials = new List<Material>();
            public readonly List<int> layers = new List<int>();
            public readonly List<object> commands = new List<object>();
            public int builtSignature = int.MinValue;
            public bool builtIsWater;
        }

        /// <summary>
        /// 2026-12-06：缓存粒度改成**每个 Section**。原来是每个邻图一份，`builtSection != section` 就重建，
        /// 于是同一张邻图有 N 个补浪段时，每帧 N 次「销毁网格→重建」；远景下 6 邻图能到 20+ 段/帧，
        /// 这是 collect 段 38ms/帧的一大块。按段缓存后，浪层不重建就不重建。
        /// </summary>
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Section, BandCache> caches =
            new System.Runtime.CompilerServices.ConditionalWeakTable<Section, BandCache>();

        private static readonly Dictionary<int, Dictionary<Section, List<IntVec3>>> mapCells =
            new Dictionary<int, Dictionary<Section, List<IntVec3>>>();

        // dev 诊断（`%TEMP%\rex-waveprobe` 门控）：邻图浪层到底有没有几何、可见不可见。
#if RIMEXODUS_DEV_PROBES
        private static readonly AccessTools.FieldRef<Section, List<SectionLayer>> probeLayersRef =
            AccessTools.FieldRefAccess<Section, List<SectionLayer>>("layers");

        private static bool ProbeOn =>
            System.IO.File.Exists(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rex-waveprobe"));

        private static int probeFrame = -9999;

        private static void ProbeWavesLayer(Map neighbour, Section section, IntVec3 offset, SectionLayer layer)
        {
            if (neighbour == null || section == null || layer == null) return;
            if (layer.GetType() != typeof(SectionLayer_Terrain)) return;
            if (UnityEngine.Time.frameCount - probeFrame < 60) return;
            if (!ProbeOn) return;
            probeFrame = UnityEngine.Time.frameCount;
            try
            {
                var layers = probeLayersRef(section);
                SectionLayer waves = null;
                if (layers != null)
                    for (var i = 0; i < layers.Count; i++)
                        if (WavesCompatPresence.IsWavesLayer(layers[i])) { waves = layers[i]; break; }

                var text = "map=" + neighbour.uniqueID + " sec=" + section.CellRect.minX + "," + section.CellRect.minZ
                           + " off=" + offset.x + "," + offset.z
                           + " waves=" + (waves != null)
                           + " visible=" + (waves != null && waves.Visible)
                           + " subs=" + (waves != null ? waves.subMeshes.Count : -1);
                if (waves != null)
                {
                    var fin = 0;
                    for (var i = 0; i < waves.subMeshes.Count; i++)
                        if (waves.subMeshes[i].finalized && !waves.subMeshes[i].disabled) fin++;
                    text += " finalized=" + fin;
                }

                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rex-waveprobe.txt"),
                    DateTime.Now.ToString("HH:mm:ss") + " " + text + "\n");
            }
            catch
            {
            }
        }
#endif

        internal static void Install(Harmony harmony)
        {
            try
            {
                var target = AccessTools.Method(typeof(WaveClip), nameof(WaveClip.DrawSection),
                    new[] { typeof(SeamlessTileRenderer), typeof(Map), typeof(IntVec3), typeof(Section), typeof(SectionLayer), typeof(Matrix4x4) });
                if (target == null)
                {
                    Log.Warning("[RimExodus.Compat] neighbour band: WaveClip.DrawSection not found.");
                    return;
                }

                harmony.Patch(target, postfix: new HarmonyMethod(AccessTools.Method(typeof(NeighbourBandWaves), nameof(Postfix))));
                Log.Warning("[RimExodus.Compat] neighbour band bound.");
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] neighbour band binding failed: " + error.Message);
            }
        }

        /// <summary>
        /// 开关 `neighbourBandWaves`（**默认 true**；旧注释误写"默认关"，2026-12-15 修正）。
        /// 仅 legacy 邻图桥内生效（native 邻图渲染下不调用本类）。2026-12-05 19:4x 实测它会把静止帧率拉到
        /// 27 fps、横扫 14 fps（每帧对每个邻图/段/层都重建并 Submit 网格）；后改成命令实例缓存 + 只提交一次。
        /// 若 legacy 下再遇性能问题优先关它。
        /// </summary>
        private static bool Active => WavesCompatMod.Settings != null && WavesCompatMod.Settings.neighbourBandWaves;

        /// <summary>是否把邻图的水面层也复制进缝里（2026-12-06 实测会起暗斑，默认关）。</summary>
        private const bool CopyWaterLayer = false;

        private static void Postfix(SeamlessTileRenderer renderer, Map neighbour, IntVec3 offset, Section section,
            SectionLayer layer, Matrix4x4 matrix)
        {
#if RIMEXODUS_DEV_PROBES
            ProbeWavesLayer(neighbour, section, offset, layer);
#endif
            if (!Active || renderer == null || neighbour == null || section == null || layer == null) return;
            // 2026-12-06：浪层**和**水面层（Watergen）都复制 —— 缝里要的是"邻图自己的水+浪"，
            // 而不是 Borderless 平铺的那层没有涟漪的水。
            var isWave = WavesCompatPresence.IsWavesLayer(layer);
            // 2026-12-06：水面层那一路会引入暗色斑点（深度通道与补画的平水面混叠），
            // 实测不如只要浪层干净，先关掉；要再试就把 CopyWaterLayer 改 true 并重测。
            var isWater = CopyWaterLayer && !isWave && layer.GetType().Name == "SectionLayer_Watergen";
            if (!isWave && !isWater) return;

            long tBand = 0L;
            try
            {
                tBand = PerfProbe.Stamp();
                var cells = CellsOf(neighbour);
                if (!cells.TryGetValue(section, out var list) || list == null || list.Count == 0) return;

                var subs = layer.subMeshes;
                if (subs == null || subs.Count == 0) return;

                var cache = CacheOf(section);
                var signature = Signature(subs, list, offset) * 31 + (isWater ? 7 : 13);
                if (cache.builtSignature != signature || cache.builtIsWater != isWater)
                {
                    var tBuild = PerfProbe.Stamp();
                    Build(cache, subs, list, offset, signature, isWater);
                    PerfProbe.Add("bandBuild", tBuild);
                }

                // 2026-12-06：每帧 `Submit` 会反射重建 command（实测 27 fps）。改成建网格时一并建 command，
                // 每帧只 Add。矩阵对这些命令恒为单位阵（顶点已是世界坐标），与 Submit 的行为等价。
                for (var i = 0; i < cache.commands.Count; i++)
                {
                    WaveClip.AddCommand(renderer, cache.commands[i]);
                }
            }
            catch (Exception error)
            {
                Log.WarningOnce("[RimExodus.Compat] neighbour band failed: " + error.Message, 0x5EA21C);
            }
            finally
            {
                PerfProbe.Add("bandAll", tBand);
            }
        }

        private static BandCache CacheOf(Section section)
        {
            if (!caches.TryGetValue(section, out var cache))
            {
                cache = new BandCache();
                caches.Add(section, cache);
            }

            return cache;
        }

        /// <summary>这个 void 格 2 格内是否有**水**地形（只给海缝补浪，避免几何量失控）。</summary>
        private static bool NearWaterTerrain(Map map, int x, int z, int radius)
        {
            for (var dz = -radius; dz <= radius; dz++)
            for (var dx = -radius; dx <= radius; dx++)
            {
                var nx = x + dx;
                var nz = z + dz;
                if (nx < 0 || nz < 0 || nx >= map.Size.x || nz >= map.Size.z) continue;
                TerrainDef def;
                try { def = map.terrainGrid.TerrainAt(new IntVec3(nx, 0, nz)); }
                catch { continue; }
                if (def != null && !def.dontRender && def.IsWater) return true;
            }

            return false;
        }

        private static bool NearRealTerrain(Map map, int x, int z, int radius)
        {
            for (var dz = -radius; dz <= radius; dz++)
            for (var dx = -radius; dx <= radius; dx++)
            {
                var nx = x + dx;
                var nz = z + dz;
                if (nx < 0 || nz < 0 || nx >= map.Size.x || nz >= map.Size.z) continue;
                TerrainDef def;
                try { def = map.terrainGrid.TerrainAt(new IntVec3(nx, 0, nz)); }
                catch { continue; }
                if (def != null && !def.dontRender) return true;
            }

            return false;
        }

        private static Dictionary<Section, List<IntVec3>> CellsOf(Map map)
        {
            if (mapCells.TryGetValue(map.uniqueID, out var cached)) return cached;

            var tCells = PerfProbe.Stamp();
            var bySection = new Dictionary<Section, List<IntVec3>>();
            var size = map.Size;
            for (var z = 0; z < size.z; z++)
            for (var x = 0; x < size.x; x++)
            {
                var cell = new IntVec3(x, 0, z);
                TerrainDef def;
                try { def = map.terrainGrid.TerrainAt(cell); }
                catch { continue; }
                if (def == null || !def.dontRender) continue;
                // 2026-12-06：只取**贴边一圈**（2 格内有真实地形的 void 格）。
                // 之前把 2 万多个 void 格全量复制，draw 段被压到 87ms（静止 10.7 fps）。
                if (!NearWaterTerrain(map, x, z, 2)) continue;

                var section = map.mapDrawer?.SectionAt(cell);
                if (section == null) continue;
                if (!bySection.TryGetValue(section, out var cellList))
                {
                    cellList = new List<IntVec3>();
                    bySection[section] = cellList;
                }

                cellList.Add(cell);
            }

            mapCells[map.uniqueID] = bySection;
            PerfProbe.Add("cellsOf", tCells);
            return bySection;
        }

        private static int Signature(List<LayerSubMesh> subs, List<IntVec3> cells, IntVec3 offset)
        {
            unchecked
            {
                var h = 17 + cells.Count * 31 + offset.x * 397 + offset.z * 7919;
                for (var i = 0; i < subs.Count; i++)
                {
                    var sub = subs[i];
                    if (sub == null) continue;
                    h = h * 31 + (sub.finalized ? 1 : 0);
                    h = h * 31 + (sub.disabled ? 2 : 0);
                    h = h * 31 + (sub.material != null ? sub.material.GetInstanceID() : 0);
                    // 2026-12-06：几何/颜色也进签名。按段缓存后不能只看材质——浪层 Regenerate 会换顶点色
                    // （alpha 编码浪强），签名不变就会一直显示旧补浪。
                    if (sub.verts != null)
                    {
                        h = h * 31 + sub.verts.Count;
                        if (sub.tris != null) h = h * 31 + sub.tris.Count;
                    }
                    var colors = sub.colors;
                    if (colors != null && colors.Count > 0)
                    {
                        h = h * 31 + colors[0].a;
                        h = h * 31 + colors[colors.Count / 2].a * 7;
                        h = h * 31 + colors[colors.Count - 1].a * 13;
                    }
                }

                return h;
            }
        }

        private static void Build(BandCache cache, List<LayerSubMesh> subs, List<IntVec3> cells, IntVec3 offset,
            int signature, bool isWater)
        {
            cache.builtSignature = signature;
            cache.builtIsWater = isWater;
            for (var i = 0; i < cache.meshes.Count; i++)
            {
                if (cache.meshes[i] != null) UnityEngine.Object.Destroy(cache.meshes[i]);
            }

            cache.meshes.Clear();
            cache.materials.Clear();
            cache.layers.Clear();
            cache.commands.Clear();

            for (var si = 0; si < subs.Count; si++)
            {
                var sub = subs[si];
                if (sub == null || !sub.finalized || sub.disabled || sub.material == null) continue;
                if (sub.verts == null || sub.colors == null || sub.verts.Count == 0) continue;

                var verts = new List<Vector3>();
                var colors = new List<Color32>();
                var uvs = new List<Vector3>();
                var tris = new List<int>();
                var index = BuildCornerIndex(sub);

                foreach (var cell in cells)
                {
                    AppendQuad(sub, index, cell, offset, verts, colors, uvs, tris);
                }

                if (tris.Count == 0) continue;
                var mesh = new Mesh { name = "RimExodusWaves.NeighbourBand", hideFlags = HideFlags.HideAndDontSave };
                if (verts.Count > 65000) mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
                mesh.SetVertices(verts);
                mesh.SetColors(colors);
                if (uvs.Count == verts.Count) mesh.SetUVs(0, uvs);
                mesh.SetTriangles(tris, 0);
                mesh.RecalculateBounds();
                cache.meshes.Add(mesh);
                cache.materials.Add(sub.material);
                var renderLayer = isWater
                    ? (SubcameraDefOf.WaterDepth != null ? SubcameraDefOf.WaterDepth.LayerId : sub.renderLayer)
                    : 3;
                var command = WaveClip.CreateCommand(mesh, sub.material, sub.material.renderQueue, renderLayer);
                if (command != null) cache.commands.Add(command);
                cache.layers.Add(sub.renderLayer);
            }
        }

        /// <summary>角点 → 该点 alpha 最大的颜色（每个 sub 建一次，避免逐格线性扫顶点）。</summary>
        private static Dictionary<long, Color32> BuildCornerIndex(LayerSubMesh sub)
        {
            var index = new Dictionary<long, Color32>(sub.verts.Count);
            var verts = sub.verts;
            var colors = sub.colors;
            for (var vi = 0; vi < verts.Count && vi < colors.Count; vi++)
            {
                var v = verts[vi];
                var key = ((long)Mathf.RoundToInt(v.x) << 32) ^ (uint)Mathf.RoundToInt(v.z);
                var c = colors[vi];
                if (index.TryGetValue(key, out var existing) && existing.a >= c.a) continue;
                index[key] = c;
            }

            return index;
        }

        private static void AppendQuad(LayerSubMesh sub, Dictionary<long, Color32> index, IntVec3 cell, IntVec3 offset,
            List<Vector3> verts, List<Color32> colors, List<Vector3> uvs, List<int> tris)
        {
            var c0 = SampleCorner(index, cell.x, cell.z);
            var c1 = SampleCorner(index, cell.x, cell.z + 1);
            var c2 = SampleCorner(index, cell.x + 1, cell.z + 1);
            var c3 = SampleCorner(index, cell.x + 1, cell.z);
            if (c0.a == 0 && c1.a == 0 && c2.a == 0 && c3.a == 0) return;

            var n = verts.Count;
            Add(verts, colors, uvs, cell.x + offset.x, cell.z + offset.z, cell.x, cell.z, c0);
            Add(verts, colors, uvs, cell.x + offset.x, cell.z + offset.z + 1, cell.x, cell.z + 1, c1);
            Add(verts, colors, uvs, cell.x + offset.x + 1, cell.z + offset.z + 1, cell.x + 1, cell.z + 1, c2);
            Add(verts, colors, uvs, cell.x + offset.x + 1, cell.z + offset.z, cell.x + 1, cell.z, c3);
            tris.Add(n);
            tris.Add(n + 2);
            tris.Add(n + 3);
            tris.Add(n);
            tris.Add(n + 3);
            tris.Add(n + 1);
        }

        private static void Add(List<Vector3> verts, List<Color32> colors, List<Vector3> uvs,
            int worldX, int worldZ, int uvX, int uvZ, Color32 color)
        {
            verts.Add(new Vector3(worldX, Altitudes.AltitudeFor((AltitudeLayer)3), worldZ));
            colors.Add(color);
            uvs.Add(new Vector3(uvX, uvZ, 0f));
        }

        /// <summary>在角点索引里找 (x,z) 附近（≤4 格）alpha 最大的颜色。</summary>
        private static Color32 SampleCorner(Dictionary<long, Color32> index, int x, int z)
        {
            Color32 best = default;
            var bestAlpha = 0;
            for (var r = 0; r <= 4; r++)
            {
                for (var dx = -r; dx <= r; dx++)
                for (var dz = -r; dz <= r; dz++)
                {
                    if (r > 0 && Math.Abs(dx) != r && Math.Abs(dz) != r) continue;
                    var key = ((long)(x + dx) << 32) ^ (uint)(z + dz);
                    if (!index.TryGetValue(key, out var c)) continue;
                    if (c.a <= bestAlpha) continue;
                    bestAlpha = c.a;
                    best = c;
                }

                if (bestAlpha > 0) break;
            }

            return best;
        }
    }
}
