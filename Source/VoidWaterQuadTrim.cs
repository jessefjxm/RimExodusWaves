using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimExodus;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// 把烘焙进"六边形裁切带"的水面 quad 从地形层里剔掉（2026-12-05 20:0x，诊断驱动）。
    ///
    /// 【为什么】`SeamDiagnostics` 在用户给的边界坐标（`5,0,109` 所在段 `0,102`）实测，地形层只有两个子网格：
    /// `MatLoader.LoadMat`（516 verts）和 **`TerrainWaterPolluted_WaterDeepRamp`（883 verts / 1608 tris，uvs=0）**。
    /// 后者就是用户说的"额外覆盖的海水贴图"——它铺在 `RimExodus_Void` 那一圈上、没有 UV，
    /// 靠 shader 的物体空间 UV 采样，于是每格一块、还把浪盖住。
    ///
    /// 【做法】`SectionLayer_Terrain.Regenerate` 之后，对**水面材质**的子网格做逐 quad 裁剪：
    /// 只保留四角中心格不是 `dontRender` 的 quad（同一段里的真实海水原样保留），然后重新 finalize。
    /// 裁切带因此露出后面的邻图海面/补画，不再是"方块水贴图"。
    ///
    /// 开关 `trimVoidWater`（**默认 true**；另有 retintVoidWater / fixVoidWaterAlpha 两个历史A/B开关）：
    /// 对 `SectionLayer_Terrain` / `SectionLayer_Watergen` 里材质名含 `TerrainWater` 的水面子网格，
    /// 把烘焙在本图 void 格上的水面 alpha 归零（保留几何；2026-12-05 实测 66 fps 不掉）。
    ///
    /// 【2026-12-15 bug213 修复：两层】
    /// 1) 根因修复（FadeVoidWaterAlpha 按 quad）：旧实现逐顶点用 `(int)v.x,(int)v.z` 判 void。原版
    ///    Terrain/Watergen 每格独立追加 4 顶点、6 索引/quad；最后一个真实水面格 quad 的外侧两顶点
    ///    坐标正好落在相邻 void 格 → 被归零，整行真实水面形成 1 格宽 alpha 渐变。native 下 REF 按
    ///    共享 seam footprint 裁掉邻图地形 + 用户旧配置的「隐藏空洞暗影」（已退役删除）去掉 ShadowMask → 淡出带背后
    ///    没有不透明内容，露出深棕/黑细带（bug213 北邻黑边；Lead A/B：仅 `trimVoidWater=False` 消失）。
    ///    现改为取每个 quad 顶点最小角所属格判定：只对**整格落在 void** 的 quad 归零 alpha，
    ///    真实格 quad（含横跨到 void 边界的外侧顶点）一律不碰；legacy/无 Borderless 回退也修掉误伤。
    /// 2) owner 让位（Postfix 入口）：native+Borderless 环境下整个 Postfix 直接 return；另外 Borderless
    ///    `Patch_SeamGapBake`（或 RE 主机 `Patch_SectionLayerTerrain_BakeSeamGap`）接管接缝垫底时也让位。
    ///    原因：Borderless Prefix 临时把 void 格写成垫底地形再烘焙、Postfix 还原 topGrid；Waves Postfix
    ///    在 Borderless 之后执行（加载顺序 RE → Borderless → Waves，同优先级按绑定顺序），会按还原后的
    ///    void 把垫底水面的 alpha 归零（本 bug 场景日志显示 bake skipped/baked=0 未触发，但这是潜在次生
    ///    冲突，必须一并消除）。无 Borderless / legacy（native 关闭且 Borderless 未接管）保留回退。
    /// 用户现网配置 trimVoidWater 默认 true，无需改配置（隐藏空洞暗影开关已退役删除，旧 Config 残留节点被 Scribe 忽略）。
    /// </summary>
    internal static class VoidWaterQuadTrim
    {
        private static readonly AccessTools.FieldRef<SectionLayer, Section> sectionRef =
            AccessTools.FieldRefAccess<SectionLayer, Section>("section");

        private static readonly AccessTools.FieldRef<SectionLayer, Map> mapRef =
            AccessTools.FieldRefAccess<MapDrawLayer, Map>("map");

        private static bool installed;
        private static bool broken;
        private static bool logged;
        private static bool yieldLogged;
        private static bool ownerLookupDone;
        private static bool hostBakeChecked;
        private static bool hostBakeExists;
        private static Type nativeType;
        private static PropertyInfo nativeEnabledProperty;
        private static FieldInfo nativeEnabledField;
        private static Type borderlessBakeType;
        private static Type borderlessSettingsType;
        private static Type borderlessModType;
        private static FieldInfo borderlessSettingsField;
        private static FieldInfo borderlessMasterField;
        private static FieldInfo borderlessBakeField;
        private static readonly List<int> keep = new List<int>();

        internal static bool Active
        {
            get
            {
                var settings = WavesCompatMod.Settings;
                if (settings == null) return true;
                return settings.trimVoidWater || settings.retintVoidWater || settings.fixVoidWaterAlpha;
            }
        }

        internal static void Install(Harmony harmony)
        {
            try
            {
                var postfix = new HarmonyMethod(AccessTools.Method(typeof(VoidWaterQuadTrim), nameof(Postfix)));
                var target = AccessTools.Method(typeof(SectionLayer_Terrain), nameof(SectionLayer_Terrain.Regenerate));
                if (target == null) return;
                harmony.Patch(target, postfix: postfix);
                installed = true;

                // 2016-12-05 22:4x：真正画海面的是 `SectionLayer_Watergen`；若它**重写**了 Regenerate，
                // 打在基类上的 postfix 不会跑，虚空格上的水面就一直在（WaterDepth 子摄像机又在邻图浪层之后
                // 出图 → 压住邻图波浪）。这里显式给 Watergen 自己挂一份。
                var watergenType = AccessTools.TypeByName("Verse.SectionLayer_Watergen")
                    ?? AccessTools.TypeByName("RimWorld.SectionLayer_Watergen");
                var watergen = watergenType != null ? AccessTools.Method(watergenType, "Regenerate") : null;
                if (watergen != null && watergen.DeclaringType == watergenType)
                {
                    harmony.Patch(watergen, postfix: postfix);
                    Log.Warning("[RimExodus.Compat] void water trim bound (Watergen override).");
                }
                else
                {
                    Log.Warning("[RimExodus.Compat] void water trim bound.");
                }
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] void water trim binding failed: " + error.Message);
            }
        }

        /// <summary>
        /// 是否让位给外部 owner：
        ///   - RE 主 mod 自带接缝烘焙（Patch_SectionLayerTerrain_BakeSeamGap）→ 让位；
        ///   - native 邻图渲染 + Borderless 已安装（检测 RimExodusBorderless 类型）→ 整个 Postfix 直接 return
        ///     （bug213 诊断首选最小修复：native 下 Waves 旧桥不参与，void 格水面只来自外部 bake，trim 只剩误伤真实边界水面的风险）；
        ///   - Borderless `Patch_SeamGapBake` 实际生效（总开关 + seamBakeEnabled）→ 让位（防垫底水被归零的次生冲突）。
        /// 类型/字段只解析一次，Borderless/native 设置值每次实时读取（游戏内开关可立即回退/让位）。
        /// </summary>
        internal static bool SeamBackdropOwnedElsewhere()
        {
            try
            {
                if (!hostBakeChecked)
                {
                    hostBakeChecked = true;
                    hostBakeExists = AccessTools.TypeByName("RimExodus.Patch_SectionLayerTerrain_BakeSeamGap") != null;
                }

                if (hostBakeExists) return true;

                if (!ownerLookupDone)
                {
                    ownerLookupDone = true;
                    const BindingFlags staticAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                    nativeType = AccessTools.TypeByName("RimExodus.SeamlessNativeRendering");
                    if (nativeType != null)
                    {
                        nativeEnabledProperty = nativeType.GetProperty("Enabled", staticAny);
                        if (nativeEnabledProperty == null) nativeEnabledField = nativeType.GetField("Enabled", staticAny);
                    }

                    borderlessBakeType = AccessTools.TypeByName("RimExodusBorderless.Patch_SeamGapBake");
                    borderlessSettingsType = AccessTools.TypeByName("RimExodusBorderless.BorderlessSettings");
                    borderlessModType = AccessTools.TypeByName("RimExodusBorderless.BorderlessMod");
                    if (borderlessModType != null) borderlessSettingsField = AccessTools.Field(borderlessModType, "Settings");
                    if (borderlessSettingsType != null)
                    {
                        borderlessMasterField = AccessTools.Field(borderlessSettingsType, "endlessWorldEnabled");
                        borderlessBakeField = AccessTools.Field(borderlessSettingsType, "seamBakeEnabled");
                    }
                }

                var nativeEnabled = false;
                if (nativeEnabledProperty != null) nativeEnabled = (bool)nativeEnabledProperty.GetValue(null, null);
                else if (nativeEnabledField != null) nativeEnabled = (bool)nativeEnabledField.GetValue(null);

                var borderlessPresent = borderlessBakeType != null || borderlessModType != null;
                if (nativeEnabled && borderlessPresent) return true;
                if (borderlessBakeType == null) return false;

                // Borderless 存在但设置对象/字段读不到（版本字段改动）：保守让位，避免再踩 bug213。
                if (borderlessModType == null || borderlessSettingsType == null || borderlessSettingsField == null)
                    return true;
                var settings = borderlessSettingsField.GetValue(null);
                if (settings == null) return true;
                var masterOn = borderlessMasterField == null || (bool)borderlessMasterField.GetValue(settings);
                var bakeOn = borderlessBakeField == null || (bool)borderlessBakeField.GetValue(settings);
                return masterOn && bakeOn;
            }
            catch
            {
                return borderlessBakeType != null || borderlessModType != null || hostBakeExists;
            }
        }

        /// <summary>Regenerate 先用真实地形烘焙，所以这里要在 Postfix 之后按 quad 位置 + `terrainGrid`
        /// 当前值判断（外部 bake 的 Postfix 先还原 topGrid，故外部 owner 生效时在入口让位，不再改顶点）。</summary>
        private static void Postfix(SectionLayer_Terrain __instance)
        {
            if (!installed || broken || !Active) return;
            if (SeamBackdropOwnedElsewhere())
            {
                if (!yieldLogged)
                {
                    yieldLogged = true;
                    Log.Message("[RimExodus.Compat] void water trim yields to seam-gap bake owner (Borderless/RE bake active).");
                }

                return;
            }

            try
            {
                var map = mapRef(__instance);
                if (map == null || !IsSeamlessMap(map)) return;

                var subs = __instance.subMeshes;
                if (subs == null || subs.Count == 0) return;

                var retint = WavesCompatMod.Settings != null && WavesCompatMod.Settings.retintVoidWater;
                var trimmed = 0;
                var retinted = 0;
                var alphaFixed = 0;
                for (var i = 0; i < subs.Count; i++)
                {
                    var sub = subs[i];
                    if (sub?.material == null || sub.disabled) continue;
                    if (sub.material.name == null || sub.material.name.IndexOf("TerrainWater", StringComparison.Ordinal) < 0) continue;
                    if (sub.verts == null || sub.tris == null || sub.tris.Count < 6) continue;

                    var didColours = false;
                    if (WavesCompatMod.Settings != null && WavesCompatMod.Settings.fixVoidWaterAlpha)
                    {
                        var fixedCount = FixAlpha(map, sub);
                        if (fixedCount > 0)
                        {
                            alphaFixed += fixedCount;
                            didColours = true;
                        }
                    }

                    if (retint)
                    {
                        // 不删几何，只把材质换成"宿主最近真实海水"的水面材质（配合上面的顶点颜色修复，
                        // 那圈才会和周围同一色调 + 同一 alpha 渐变）
                        var hostWater = HostWaterMaterial(map, sub);
                        if (hostWater != null && !ReferenceEquals(hostWater, sub.material))
                        {
                            sub.material = hostWater;
                            retinted++;
                            didColours = true;
                        }
                    }

                    if (didColours)
                    {
                        try { sub.finalized = false; sub.FinalizeMesh(MeshParts.All); } catch { }
                        continue;
                    }

                    var faded = FadeVoidWaterAlpha(map, sub);
                    if (faded > 0)
                    {
                        WaveCoverage.Clear();   // 同上：裁完必须让覆盖缓存失效
                        trimmed += faded;
                        try { sub.finalized = false; sub.FinalizeMesh(MeshParts.All); } catch { }
                    }
                }

                if (alphaFixed > 0 && !alphaLogged && WavesCompatMod.Settings != null && WavesCompatMod.Settings.debugLog)
                {
                    alphaLogged = true;
                    Log.Warning("[RimExodus.Compat] void water alpha fixed: verts=" + alphaFixed + " map=" + map.uniqueID);
                }

                if (retinted > 0 && !retintLogged && WavesCompatMod.Settings != null && WavesCompatMod.Settings.debugLog)
                {
                    retintLogged = true;
                    Log.Warning("[RimExodus.Compat] void water retint: subs=" + retinted + " map=" + map.uniqueID);
                }

                if (trimmed > 0 && !logged && WavesCompatMod.Settings != null && WavesCompatMod.Settings.debugLog)
                {
                    logged = true;
                    Log.Warning("[RimExodus.Compat] void water trim: removed quads=" + trimmed + " map=" + map.uniqueID);
                }
            }
            catch (Exception error)
            {
                broken = true;
                Log.Warning("[RimExodus.Compat] void water trim disabled: " + error.Message);
            }
        }

        /// <summary>
        /// 2026-12-15（bug213 根因修复）：按 **quad** 判定：取 quad 6 个索引对应顶点的最小角所属格，
        /// 只有整格落在 void 的烘焙水面 quad 才把它的顶点 alpha 归零；真实格 quad（哪怕外侧顶点坐标
        /// 落在相邻 void 格）一律不碰。原版 Terrain/Watergen 每格追加独立 4 顶点、6 索引/quad。
        /// 旧实现逐顶点用 (int)v.x/(int)v.z 查 void，误伤最后一个真实水面格行 → 1 格 alpha 渐变带。
        /// </summary>
        private static int FadeVoidWaterAlpha(Map map, LayerSubMesh sub)
        {
            var verts = sub.verts;
            var tris = sub.tris;
            var colors = sub.colors;
            if (verts == null || tris == null || colors == null || colors.Count < verts.Count) return 0;
            var changed = 0;
            for (var t = 0; t + 5 < tris.Count; t += 6)
            {
                var minX = float.MaxValue;
                var minZ = float.MaxValue;
                var valid = true;
                for (var k = 0; k < 6; k++)
                {
                    var index = tris[t + k];
                    if (index < 0 || index >= verts.Count)
                    {
                        valid = false;
                        break;
                    }

                    var v = verts[index];
                    if (v.x < minX) minX = v.x;
                    if (v.z < minZ) minZ = v.z;
                }

                if (!valid) continue;
                var cellX = Mathf.FloorToInt(minX + 0.001f);
                var cellZ = Mathf.FloorToInt(minZ + 0.001f);
                if (!IsVoidCell(map, cellX, cellZ)) continue;

                for (var k = 0; k < 6; k++)
                {
                    var index = tris[t + k];
                    var c = colors[index];
                    if (c.a == 0) continue;
                    colors[index] = new Color32(c.r, c.g, c.b, 0);
                    changed++;
                }
            }

            return changed;
        }

        /// <summary>这个 quad（6 个索引）的任意一个顶点是否落在本图虚空格上。</summary>
        private static bool AnyVoidCorner(Map map, List<UnityEngine.Vector3> verts, List<int> tris, int t)
        {
            for (var k = 0; k < 6; k++)
            {
                var index = tris[t + k];
                if (index < 0 || index >= verts.Count) continue;
                var v = verts[index];
                if (IsVoidCell(map, v.x, v.z)) return true;
            }

            return false;
        }

        private static int TrimQuads(Map map, LayerSubMesh sub)
        {
            var verts = sub.verts;
            var tris = sub.tris;
            keep.Clear();
            var removed = 0;
            for (var t = 0; t + 5 < tris.Count; t += 6)
            {
                var idx = tris[t];
                if (idx < 0 || idx >= verts.Count)
                {
                    removed += 6;
                    continue;
                }

                // 2026-12-05 22:4x：只看"第一个顶点"会漏掉**跨界**的 quad —— 六边形边缘那一圈水面 quad
                // 有 1~3 个角落在虚空格里，它仍会被整块画出来，越过六边形边界盖住邻图波浪，
                // 看起来就是一格一格的方块。改成：**只要 4 个角里有任何一个落在虚空格**就整块裁掉。
                // 2026-12-05 22:5x：整块删会露出虚空（用户原话"不能露 void"），所以**保留 quad、把落在
                // 虚空格一侧的顶点 alpha 归零** —— 水面在六边形边缘淡出，既不越界盖邻图浪，也不露 void。

                var p = verts[idx];
                // 2026-12-05 22:3x：用户实测"本地图海水盖住邻图波浪"。水面走 WaterDepth 子摄像机，
                // 那个通道**在邻图浪层之后**出图，所以只要本图在虚空格上还有水面几何，就必然压住邻浪。
                // 这里改成：虚空格上的水面几何**一律裁掉**（不再看邻图是否覆盖——邻图自己会画水）。
                if (!IsVoidCell(map, p.x, p.z))
                {
                    for (var k = 0; k < 6; k++) keep.Add(tris[t + k]);
                }
                else
                {
                    removed += 6;
                }
            }

            if (removed == 0) return 0;

            tris.Clear();
            for (var i = 0; i < keep.Count; i++) tris.Add(keep[i]);
            if (tris.Count == 0)
            {
                sub.disabled = true;
                return removed;
            }

            try
            {
                sub.FinalizeMesh(MeshParts.All);
            }
            catch
            {
                // finalize 失败就让调用方按旧数据画，不算致命
            }

            return removed;
        }

        /// <summary>
        /// 该世界位置是否被"某张已画邻图"自己的海水盖住：只有这种格子才敢把烘焙水裁掉——
        /// 邻图自己的水面会画上来（正常材质/正常 UV），裁掉不会露 void。
        /// 邻图没盖到的地方保留烘焙水，避免露出紫色 void（2026-12-05 20:0x 实测过）。
        /// </summary>
        private static bool CoveredByNeighbourWater(Map map, float worldX, float worldZ)
        {
            // ① 当前图（宿主）在该世界位置有水：邻图自己那圈烘焙水就是被它盖住的
            var host = Find.CurrentMap;
            if (host != null && !host.Disposed && host != map && HasWaterAt(host, new IntVec3((int)worldX, 0, (int)worldZ)))
            {
                return true;
            }

            var drawn = WaveClip.Drawn;
            for (var i = 0; i < drawn.Count; i++)
            {
                var nv = drawn[i];
                if (nv.Map == null || nv.Map.Disposed) continue;
                if (nv.Offset.x == 0 && nv.Offset.z == 0) continue;
                var local = new IntVec3((int)worldX - nv.Offset.x, 0, (int)worldZ - nv.Offset.z);
                if (HasWaterAt(nv.Map, local)) return true;
            }

            return false;
        }

        private static bool retintLogged;
        private static bool alphaLogged;

        /// <summary>
        /// 烘焙进裁切带的水面顶点颜色是坏的（实测 `255/255/255/0`，alpha=0 会让水面 shader 的法线/透明度退化）。
        /// 这里**不改几何**，只把落在 `dontRender` 格上的顶点颜色，换成"同一子网格里最近的、非裁切带顶点"的颜色
        /// —— 真实海水的深度 alpha 渐变因此能延伸进那圈，颜色/透明度都与旁边一致。
        /// </summary>
        private static int FixAlpha(Map map, LayerSubMesh sub)
        {
            var verts = sub.verts;
            var colors = sub.colors;
            if (verts == null || colors == null || verts.Count == 0 || colors.Count < verts.Count) return 0;

            // 先收集"真实水"顶点（非裁切带）+ 它们的位置，供最近邻查找
            var real = new List<(int x, int z, int index)>();
            for (var i = 0; i < verts.Count; i++)
            {
                var v = verts[i];
                var x = Mathf.RoundToInt(v.x);
                var z = Mathf.RoundToInt(v.z);
                if (IsVoidCell(map, v.x, v.z)) continue;
                real.Add((x, z, i));
            }

            if (real.Count == 0) return 0;

            var changed = 0;
            for (var i = 0; i < verts.Count; i++)
            {
                var v = verts[i];
                if (!IsVoidCell(map, v.x, v.z)) continue;

                var x = Mathf.RoundToInt(v.x);
                var z = Mathf.RoundToInt(v.z);
                var bestDistance = int.MaxValue;
                Color32 best = colors[i];
                for (var k = 0; k < real.Count; k++)
                {
                    var d = Math.Abs(real[k].x - x) + Math.Abs(real[k].z - z);
                    if (d >= bestDistance) continue;
                    bestDistance = d;
                    best = colors[real[k].index];
                }

                if (best.r == colors[i].r && best.g == colors[i].g && best.b == colors[i].b && best.a == colors[i].a) continue;
                colors[i] = best;
                changed++;
            }

            return changed;
        }

        /// <summary>宿主地图上最近的"真实海水"的深度水材质（换色模式用）。</summary>
        private static Material HostWaterMaterial(Map map, LayerSubMesh sub)
        {
            if (sub.verts == null || sub.verts.Count == 0) return null;
            var start = sub.verts[0];
            var cx = (int)start.x;
            var cz = (int)start.z;
            for (var r = 1; r <= 6; r++)
            {
                for (var dx = -r; dx <= r; dx++)
                for (var dz = -r; dz <= r; dz++)
                {
                    if (Math.Abs(dx) != r && Math.Abs(dz) != r) continue;
                    var probe = new IntVec3(cx + dx, 0, cz + dz);
                    if (!probe.InBounds(map)) continue;
                    TerrainDef def;
                    try { def = map.terrainGrid.TerrainAt(probe); }
                    catch { continue; }
                    if (def == null || def.dontRender || !def.IsWater || def.waterDepthMaterial == null) continue;
                    return def.waterDepthMaterial;
                }
            }

            return null;
        }

        private static bool HasWaterAt(Map map, IntVec3 cell)
        {
            if (!cell.InBounds(map)) return false;
            TerrainDef def;
            try { def = map.terrainGrid.TerrainAt(cell); }
            catch { return false; }
            return def != null && !def.dontRender && def.IsWater;
        }

        private static bool IsVoidCell(Map map, float x, float z)
        {
            return IsVoidCell(map, Mathf.FloorToInt(x), Mathf.FloorToInt(z));
        }

        private static bool IsVoidCell(Map map, int x, int z)
        {
            var cell = new IntVec3(x, 0, z);
            if (!cell.InBounds(map)) return true;
            TerrainDef def;
            try { def = map.terrainGrid.TerrainAt(cell); }
            catch { return false; }
            return def != null && def.dontRender;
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
