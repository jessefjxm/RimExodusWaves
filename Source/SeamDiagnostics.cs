#if RIMEXODUS_DEV_PROBES
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using HarmonyLib;
using RimExodus;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// **dev-only** 接缝诊断：`%TEMP%\rex-diag-on` 存在时，每 10 秒往 `%TEMP%\rex-seam.txt`
    /// 写一份"当前视角下接缝到底有什么"的快照：
    ///
    /// - 当前图：尺寸、全图 `dontRender`（六边形裁切带）格数、视区内格数；
    /// - 视区内那些格的地形 def 名字（前 8 个，用来确认到底是不是 `RimExodus_Void`）；
    /// - 本帧已经画过的邻图（`WaveClip.Drawn`）及其偏移；
    /// - 每张邻图的 `dontRender` 格数（整图）。
    ///
    /// 用途：判断"锯齿皮浪/方块海水"到底是补画层没抓到格子，还是别的东西画的。
    /// 文件不存在时零行为。
    /// </summary>
    internal static class SeamDiagnostics
    {
        private static bool installed;
        private static bool enabled;
        private static bool checkedFlag;
        private static float lastWrite = -999f;

        private static readonly AccessTools.FieldRef<SectionLayer, Section> sectionField =
            AccessTools.FieldRefAccess<SectionLayer, Section>("section");

        internal static void Install(Harmony harmony)
        {
            try
            {
                var target = AccessTools.Method(typeof(CameraDriver), nameof(CameraDriver.Update));
                if (target == null) return;
                harmony.Patch(target, postfix: new HarmonyMethod(AccessTools.Method(typeof(SeamDiagnostics), nameof(Postfix))));

                var terrain = AccessTools.Method(typeof(SectionLayer_Terrain), nameof(SectionLayer_Terrain.Regenerate));
                if (terrain != null)
                {
                    harmony.Patch(terrain, postfix: new HarmonyMethod(AccessTools.Method(typeof(SeamDiagnostics), nameof(TerrainPostfix))));
                    var watergenType = AccessTools.TypeByName("Verse.SectionLayer_Watergen");
                    var watergenRegen = watergenType != null ? AccessTools.Method(watergenType, "Regenerate") : null;
                    if (watergenRegen != null && watergenRegen.DeclaringType == watergenType)
                    {
                        harmony.Patch(watergenRegen, postfix: new HarmonyMethod(AccessTools.Method(typeof(SeamDiagnostics), nameof(WatergenPostfix))));
                    }
                    else if (watergenType != null)
                    {
                        harmony.Patch(terrain, postfix: new HarmonyMethod(AccessTools.Method(typeof(SeamDiagnostics), nameof(WatergenPostfix))));
                    }
                }

                installed = true;
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] dev seam diagnostics not installed: " + error.Message);
            }
        }

        private static string FlagPath => Path.Combine(Path.GetTempPath(), "rex-diag-on");
        private static string OutPath => Path.Combine(Path.GetTempPath(), "rex-seam.txt");

        private static void Postfix()
        {
            if (!installed) return;
            try
            {
                if (!checkedFlag)
                {
                    checkedFlag = true;
                    enabled = File.Exists(FlagPath);
                    if (enabled) Log.Warning("[RimExodus.Compat] dev seam diagnostics armed -> " + OutPath);
                }

                if (!enabled) return;
                // 2026-12-15（bug213）：RECT PROBE 必须在 `rex-diag-on` 门控之后执行，
                // 否则无门控也会每帧写 %TEMP%\rex-seam.txt.rectprobe；常规 Release 构建整文件不编入。
                DumpRectProbe();
                var now = Time.realtimeSinceStartup;
                if (now - lastWrite < 10f) return;
                lastWrite = now;

                var map = Find.CurrentMap;
                if (map == null) return;

                var view = Find.CameraDriver != null ? Find.CameraDriver.CurrentViewRect : CellRect.WholeMap(map);
                var text = new StringBuilder();
                text.Append("# seam dump t=").Append(now.ToString("F1", CultureInfo.InvariantCulture)).Append('\n');
                DumpMap(text, map, view, "current");


                var drawn = WaveClip.Drawn;
                for (var i = 0; i < drawn.Count; i++)
                {
                    var nv = drawn[i];
                    if (nv.Map == null || nv.Map.Disposed) continue;
                    text.Append("  drawn neighbour ").Append(nv.Map.uniqueID)
                        .Append(" offset=").Append(nv.Offset.x).Append(',').Append(nv.Offset.z)
                        .Append(" dontRenderAll=").Append(CountVoid(nv.Map, CellRect.WholeMap(nv.Map)))
                        .Append('\n');
                }

                File.WriteAllText(OutPath, text.ToString());
            }
            catch
            {
                // dev 工具，失败静默
            }
        }

        private static bool terrainLogged;

        /// <summary>RECT PROBE：把用户报的那一小片（8..11 / 98..104）逐格打出来。</summary>
        internal static void DumpRectProbe()
        {
            try
            {
                var host = Find.CurrentMap;
                if (host == null) return;
                var text = new StringBuilder();
                text.Append("# RECT PROBE on ").Append(host.uniqueID).Append('\n');
                var neighbours = WorldComponent_SeamlessTileGraph(host);
                for (var z = 98; z <= 104; z++)
                {
                    for (var x = 8; x <= 11; x++)
                    {
                        var cell = new IntVec3(x, 0, z);
                        text.Append("cell ").Append(x).Append(',').Append(z);
                        TerrainDef hostDef = null;
                        try { hostDef = host.terrainGrid.TerrainAt(cell); } catch { }
                        text.Append(" host=").Append(hostDef != null ? hostDef.defName : "?");
                        if (hostDef != null && hostDef.dontRender) text.Append("(void)");
                        text.Append(" hostWave=").Append(WaveCoverage.Covered(host, cell) ? 1 : 0);
                        for (var i = 0; i < neighbours.Count; i++)
                        {
                            var nv = neighbours[i];
                            var local = new IntVec3(x - nv.Offset.x, 0, z - nv.Offset.z);
                            if (!local.InBounds(nv.Map)) continue;
                            TerrainDef def = null;
                            try { def = nv.Map.terrainGrid.TerrainAt(local); } catch { }
                            text.Append(" | nv").Append(i).Append('=').Append(def != null ? def.defName : "?")
                                .Append(def != null && def.dontRender ? "(void)" : string.Empty)
                                .Append(" wave=").Append(WaveCoverage.Covered(nv.Map, local) ? 1 : 0);
                        }

                        text.Append('\n');
                    }
                }

                File.WriteAllText(Path.Combine(Path.GetTempPath(), "rex-seam.txt.rectprobe"), text.ToString());
            }
            catch
            {
            }
        }

        private static List<WaveClip.DrawnNeighbour> WorldComponent_SeamlessTileGraph(Map host)
        {
            var list = new List<WaveClip.DrawnNeighbour>();
            try
            {
                var drawn = WaveClip.Drawn;
                for (var i = 0; i < drawn.Count; i++) list.Add(drawn[i]);
            }
            catch
            {
            }

            return list;
        }

        // dev：%TEMP%\rex-no-host-water 存在时，把本图水面层整层禁用（验证"水面是否覆盖者"）
        private static readonly bool noHostWater =
            System.IO.File.Exists(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rex-no-host-water"));

        private static void WatergenPostfix(object __instance)
        {
            if (!noHostWater) return;
            try
            {
                var layer = __instance as SectionLayer;
                if (layer?.subMeshes == null) return;
                for (var i = 0; i < layer.subMeshes.Count; i++)
                {
                    var sub = layer.subMeshes[i];
                    if (sub != null) sub.disabled = true;
                }
            }
            catch
            {
            }
        }

        private static void TerrainPostfix(SectionLayer_Terrain __instance)
        {
            if (!installed || terrainLogged || !enabled) return;
            try
            {
                var section = sectionField(__instance);
                if (section == null) return;
                var corners = section.CellRect;
                var center = Find.CameraDriver != null
                    ? Find.CameraDriver.CurrentViewRect.CenterCell
                    : IntVec3.Invalid;
                if (!center.IsValid || !corners.Contains(center)) return;   // 只 dump 镜头中心所在段
                terrainLogged = true;

                var text = new StringBuilder();
                text.Append("# section ").Append(corners.minX).Append(',').Append(corners.minZ)
                    .Append(" cam=").Append(center.x).Append(',').Append(center.z).Append('\n');
                var subs = __instance.subMeshes;
                if (subs != null)
                {
                    foreach (var sub in subs)
                    {
                        if (sub == null) continue;
                        text.Append("  sub mat=").Append(sub.material != null ? sub.material.name : "(null)")
                            .Append(" verts=").Append(sub.verts != null ? sub.verts.Count : -1)
                            .Append(" uvs=").Append(sub.uvs != null ? sub.uvs.Count : -1)
                            .Append(" tris=").Append(sub.tris != null ? sub.tris.Count : -1)
                            .Append(" disabled=").Append(sub.disabled)
                            .Append('\n');
                        // 关键诊断：水面子网格的顶点位置是世界坐标还是局部坐标？顶点颜色/alpha 是什么？
                        if (sub.verts != null && sub.verts.Count >= 4)
                        {
                            for (var i = 0; i < 4; i++)
                            {
                                var v = sub.verts[i];
                                text.Append("    v").Append(i)
                                    .Append(" pos=").Append(v.x.ToString("F1")).Append(',').Append(v.z.ToString("F1"));
                                if (sub.colors != null && sub.colors.Count > i)
                                {
                                    var c = sub.colors[i];
                                    text.Append(" color=").Append(c.r).Append('/').Append(c.g).Append('/')
                                        .Append(c.b).Append('/').Append(c.a);
                                }

                                if (sub.uvs != null && sub.uvs.Count > i)
                                {
                                    var uv = sub.uvs[i];
                                    text.Append(" uv=").Append(uv.x.ToString("F2")).Append(',').Append(uv.y.ToString("F2"));
                                }

                                text.Append('\n');
                            }
                        }
                    }
                }

                // ALL LAYERS：段内每一层 × 每个子网格的材质/顶点数，用来定位"发亮方块"到底是谁画的
                var layersText = new StringBuilder();
                layersText.Append("# ALL LAYERS section ").Append(corners.minX).Append(',').Append(corners.minZ)
                    .Append(" cam=").Append(center.x).Append(',').Append(center.z).Append('\n');
                try
                {
                    var layersField = AccessTools.FieldRefAccess<Section, List<SectionLayer>>("layers");
                    var layers = layersField(section);
                    if (layers != null)
                    {
                        for (var li = 0; li < layers.Count; li++)
                        {
                            var layer = layers[li];
                            if (layer == null) continue;
                            var subMeshes = layer.subMeshes;
                            if (subMeshes == null) continue;
                            for (var si = 0; si < subMeshes.Count; si++)
                            {
                                var sm = subMeshes[si];
                                if (sm == null || sm.material == null) continue;
                                layersText.Append("  L").Append(li).Append(' ').Append(layer.GetType().Name)
                                    .Append(" mat=").Append(sm.material.name)
                                    .Append(" verts=").Append(sm.verts != null ? sm.verts.Count : -1)
                                    .Append(" disabled=").Append(sm.disabled).Append('\n');
                            }
                        }
                    }
                }
                catch (System.Exception error)
                {
                    layersText.Append("  (layers dump failed: ").Append(error.Message).Append(")\\n");
                }

                File.WriteAllText(OutPath + ".layers", layersText.ToString());
                File.WriteAllText(OutPath + ".terrain", text.ToString());
            }
            catch
            {
                // dev 工具，失败静默
            }
        }

        private static void DumpMap(StringBuilder text, Map map, CellRect view, string label)
        {
            var whole = CellRect.WholeMap(map);
            var viewVoid = CountVoid(map, view, 8, out var samples);
            text.Append(label).Append(" map=").Append(map.uniqueID)
                .Append(" size=").Append(map.Size.x).Append('x').Append(map.Size.z)
                .Append(" view=").Append(view.minX).Append(',').Append(view.minZ).Append('-')
                .Append(view.maxX).Append(',').Append(view.maxZ)
                .Append(" dontRenderAll=").Append(CountVoid(map, whole))
                .Append(" dontRenderInView=").Append(viewVoid)
                .Append('\n');
            for (var i = 0; i < samples.Count; i++)
            {
                text.Append("    void cell ").Append(samples[i]).Append('\n');
            }
        }

        private static int CountVoid(Map map, CellRect rect)
        {
            return CountVoid(map, rect, 0, out _);
        }

        private static int CountVoid(Map map, CellRect rect, int maxSamples, out List<string> samples)
        {
            samples = new List<string>();
            var count = 0;
            var clipped = rect.ClipInsideMap(map);
            for (var z = clipped.minZ; z <= clipped.maxZ; z++)
            for (var x = clipped.minX; x <= clipped.maxX; x++)
            {
                var cell = new IntVec3(x, 0, z);
                TerrainDef def;
                try { def = map.terrainGrid.TerrainAt(cell); }
                catch { continue; }
                if (def == null || !def.dontRender) continue;
                count++;
                if (samples.Count < maxSamples)
                {
                    samples.Add(x + "," + z + " " + (def.defName ?? "?"));
                }
            }

            return count;
        }
    }
}
#endif
