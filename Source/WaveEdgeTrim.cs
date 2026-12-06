using System;
using System.Collections.Generic;
using HarmonyLib;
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

        /// <summary>该顶点所在格是否为本图的 void（dontRender）格。</summary>
        private static bool IsVoid(Map map, float x, float z)
        {
            var cell = new IntVec3((int)x, 0, (int)z);
            if (!cell.InBounds(map)) return false;
            TerrainDef def;
            try { def = map.terrainGrid.TerrainAt(cell); }
            catch { return false; }
            return def != null && def.dontRender;
        }

        private static void Postfix(SectionLayer_Waves __instance)
        {
            if (broken) return;
            if (WavesCompatMod.Settings != null && !WavesCompatMod.Settings.trimWaveAtMapEdge) return;
            try
            {
                var map = mapRef(__instance);
                if (map == null) return;
                var subs = __instance.subMeshes;
                if (subs == null) return;
                var size = map.Size;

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
                        var c = sub.colors[i];
                        if (c.a == 0) continue;

                        // 2026-12-05（用户实测定位）：本图六边形外的 void 格（`dontRender`）上，本图浪层**仍有几何**，
                        // 那几格本图什么都不画 → 浪画在空处、随后被邻图的水面地形盖住，看起来就是"没有浪的纯水块"；
                        // 而且 `hostWave=1` 还会让 WaveClip 把**邻图那几格的浪丢掉**。这里一并裁掉。
                        if (IsVoid(map, v.x, v.z))
                        {
                            sub.colors[i] = new Color32(c.r, c.g, c.b, 0);
                            touched++;
                            continue;
                        }

                        // 2026-12-06：方形边界不再硬切，改成 4 格宽的 alpha 羽化。
                        // 硬切会在接缝处留下一条"浪到这里就断"的边；羽化后宿主浪逐渐淡出，
                        // 邻图浪从另一侧接上，过渡带里两层都半透明，视觉上是渐变而不是刀口。
                        var dist = Mathf.Min(Mathf.Min(v.x, v.z), Mathf.Min(size.x - v.x, size.z - v.z));
                        // dev A/B：`%TEMP%\rex-no-feather` 存在时退回旧的硬切（只削最外一圈）。
                        var feather = (WavesCompatMod.Settings == null || WavesCompatMod.Settings.featherWaveEdge)
                                      && !System.IO.File.Exists(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rex-no-feather"));
                        var fade = feather ? Mathf.Clamp01(dist / 4f) : Mathf.Clamp01(dist * 100f);
                        if (fade >= 0.999f) continue;
                        sub.colors[i] = new Color32(c.r, c.g, c.b, (byte)Mathf.RoundToInt(c.a * fade));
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
