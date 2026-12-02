using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimExodus;
using RimWorldWaves;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// 把邻图上“按地图各自维护的 SectionLayer”交给 RimExodus 自己的邻图合成管线
    /// （SeamlessTileRenderer.CollectLayer），让只在当前地图渲染的视觉模组也能出现在邻图上。
    ///
    /// 为什么借用主 mod 的收集器而不是自己 Graphics.DrawMesh：
    ///   - 命令进它自己的 drawCommands，和地形/物件/雾一起按 renderQueue 排序，
    ///     再走它现有的 MapDrawBackend（framework / 即时 / 命令缓冲），平移矩阵、分组深度清理由它负责；
    ///   - 不复制任何一份主 mod 的渲染状态机。
    ///
    /// 收集名单（按类型名，存在才收；拿不到就跳过）：
    ///   - Waves:           RimWorldWaves.SectionLayer_Waves（有专属的 fieldVersion / glow 处理）
    ///   - Living Waters:   RimWorldRivers.SectionLayer_Rivers
    ///   - 原版积雪:        Verse.SectionLayer_Snow（冬季邻图没雪就是它没被收）
    ///   - Weather Reimagined: SnowOnTrees.TraufenSchicht
    ///     （SchattenSchicht / LiveSchatten 自己重写了 DrawLayer，走 Graphics.DrawMesh，不在子网格里，收不了）
    /// </summary>
    internal static class WaveLayerBridge
    {
        private static AccessTools.FieldRef<MapDrawer, Section[,]> SectionsRef;
        private static MethodInfo CollectLayerMethod;
        private static AccessTools.FieldRef<SectionLayer_Waves, int> FieldVersionRef;
        private static AccessTools.FieldRef<SectionLayer_Waves, List<LayerSubMesh>> GlowRef;
        private static MethodInfo FrameUpdateMethod;
        private static PropertyInfo GlowingProperty;
        private static MethodInfo VersionOfMethod;

        private static readonly Type WavesLayerType = typeof(SectionLayer_Waves);

        /// <summary>额外收集的 SectionLayer 类型（外部模组可选，存在才收）。</summary>
        private static readonly List<Type> ExtraLayerTypes = new List<Type>();

        private static int frame = -1;
        private static int rebuilds;

        private static bool errorLogged;
        private static int lastLogFrame = -100000;
        private static int neighborDraws;

        internal static bool Available => SectionsRef != null && CollectLayerMethod != null;

        static WaveLayerBridge()
        {
            try { SectionsRef = AccessTools.FieldRefAccess<MapDrawer, Section[,]>("sections"); }
            catch (Exception error) { Log.Error("[RimExodus.Compat] MapDrawer.sections not found: " + error.Message); }

            try
            {
                CollectLayerMethod = AccessTools.Method(typeof(SeamlessTileRenderer), "CollectLayer",
                    new[] { typeof(Section), typeof(Matrix4x4), typeof(Type), typeof(Material) });
            }
            catch (Exception error) { Log.Error("[RimExodus.Compat] CollectLayer lookup failed: " + error.Message); }

            try { FieldVersionRef = AccessTools.FieldRefAccess<SectionLayer_Waves, int>("fieldVersion"); }
            catch (Exception error) { Log.Warning("[RimExodus.Compat] SectionLayer_Waves.fieldVersion not found: " + error.Message); }

            try { GlowRef = AccessTools.FieldRefAccess<SectionLayer_Waves, List<LayerSubMesh>>("glow"); }
            catch (Exception error) { Log.Warning("[RimExodus.Compat] SectionLayer_Waves.glow not found: " + error.Message); }

            try
            {
                var waveMaterials = AccessTools.TypeByName("RimWorldWaves.WaveMaterials");
                if (waveMaterials != null)
                {
                    FrameUpdateMethod = AccessTools.Method(waveMaterials, "FrameUpdate", new[] { typeof(Map) });
                    GlowingProperty = AccessTools.Property(waveMaterials, "Glowing");
                }
            }
            catch (Exception error) { Log.Warning("[RimExodus.Compat] WaveMaterials lookup failed: " + error.Message); }

            try
            {
                var shoreField = AccessTools.TypeByName("RimWorldWaves.ShoreField");
                if (shoreField != null)
                    VersionOfMethod = AccessTools.Method(shoreField, "VersionOf", new[] { typeof(Map) });
            }
            catch (Exception error) { Log.Warning("[RimExodus.Compat] ShoreField.VersionOf lookup failed: " + error.Message); }

            AddExtra(typeof(SectionLayer_Snow), "Verse.SectionLayer_Snow");
            AddExtra(null, "RimWorldRivers.SectionLayer_Rivers");
            AddExtra(null, "SnowOnTrees.TraufenSchicht");

            if (!Available)
                Log.Error("[RimExodus.Compat] bridge unavailable (RimExodus internals moved?); neighbour layers are off.");
            else
                Log.Message("[RimExodus.Compat] extra neighbour layers: "
                    + (ExtraLayerTypes.Count == 0 ? "(none)" : string.Join(", ", ExtraLayerTypes.ConvertAll(t => t.Name).ToArray())));
        }

        private static void AddExtra(Type known, string typeName)
        {
            try
            {
                var type = known ?? AccessTools.TypeByName(typeName);
                if (type != null && type != WavesLayerType && !ExtraLayerTypes.Contains(type) && typeof(SectionLayer).IsAssignableFrom(type))
                    ExtraLayerTypes.Add(type);
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] optional layer " + typeName + " not found: " + error.Message);
            }
        }

        internal static void Collect(SeamlessTileRenderer renderer, Map neighbour, IntVec3 offsetInt,
            Vector3 offsetVec, CellRect hostViewRect)
        {
            if (!Available || renderer == null || neighbour == null || neighbour.Disposed) return;
            if (IncrementalMapGenerator.IsGenerating(neighbour)) return;

            var settings = WavesCompatMod.Settings;
            var wantWaves = settings == null || settings.drawNeighborWaves;
            var wantExtras = settings == null || settings.drawNeighborLayers;
            if (!wantWaves && !wantExtras) return;

            FrameUpdate();

            var sections = SectionsRef(neighbour.mapDrawer);
            if (sections == null) return;

            // 与主 mod CollectNeighborLayers 完全相同的视区换算：宿主视区平移到邻图坐标系。
            var view = hostViewRect.MovedBy(-offsetInt).ClipInsideMap(neighbour);
            var matrix = Matrix4x4.TRS(offsetVec, Quaternion.identity, Vector3.one);

            var shoreVersion = VersionOf(neighbour);
            var glowing = Glowing;

            var drawn = 0;
            for (var sx = 0; sx < sections.GetLength(0); sx++)
            {
                for (var sz = 0; sz < sections.GetLength(1); sz++)
                {
                    var section = sections[sx, sz];
                    if (section == null) continue;
                    if (!view.Overlaps(section.Bounds)) continue;

                    if (wantWaves) drawn += CollectWaves(renderer, section, matrix, shoreVersion, glowing);

                    if (wantExtras)
                    {
                        for (var i = 0; i < ExtraLayerTypes.Count; i++)
                        {
                            var layer = section.GetLayer(ExtraLayerTypes[i]) as SectionLayer;
                            if (layer == null || !layer.Visible) continue;
                            if (layer.Dirty && TakeRebuild()) layer.Regenerate();
                            if (CollectLayer(renderer, section, layer, matrix)) drawn++;
                        }
                    }
                }
            }

            neighborDraws += drawn;
            LogStats(neighbour, drawn);
        }

        private static int CollectWaves(SeamlessTileRenderer renderer, Section section, Matrix4x4 matrix,
            int shoreVersion, bool glowing)
        {
            var layer = section.GetLayer(WavesLayerType) as SectionLayer_Waves;
            if (layer == null || !layer.Visible) return 0;

            if (layer.Dirty || (shoreVersion >= 0 && FieldVersionRef != null && FieldVersionRef(layer) != shoreVersion))
            {
                // 与 Waves 自己的 DrawLayer 同款节流：每帧最多重建 3 个 section 的浪面。
                if (TakeRebuild()) layer.Regenerate();
            }

            var glow = GlowRef == null ? null : GlowRef(layer);
            if (glow != null)
            {
                for (var i = 0; i < glow.Count; i++)
                    if (glow[i] != null) glow[i].disabled = !glowing;
            }

            return CollectLayer(renderer, section, layer, matrix) ? 1 : 0;
        }

        /// <summary>调用主 mod 的 private void CollectLayer(Section, Matrix4x4, Type, Material)。</summary>
        private static bool CollectLayer(SeamlessTileRenderer renderer, Section section, SectionLayer layer, Matrix4x4 matrix)
        {
            try
            {
                CollectLayerMethod.Invoke(renderer, new object[] { section, matrix, layer.GetType(), null });
                return true;
            }
            catch (Exception error)
            {
                if (!errorLogged)
                {
                    errorLogged = true;
                    Log.Error("[RimExodus.Compat] CollectLayer invoke failed: " + error);
                }
                return false;
            }
        }

        private static bool TakeRebuild()
        {
            if (frame != Time.frameCount)
            {
                frame = Time.frameCount;
                rebuilds = 0;
            }
            return rebuilds++ < 3;
        }

        private static void FrameUpdate()
        {
            if (FrameUpdateMethod == null) return;
            var host = Find.CurrentMap;
            if (host == null) return;
            try { FrameUpdateMethod.Invoke(null, new object[] { host }); }
            catch (Exception error)
            {
                if (!errorLogged)
                {
                    errorLogged = true;
                    Log.ErrorOnce("[RimExodus.Compat] WaveMaterials.FrameUpdate failed: " + error, 0x5EA0BE03);
                }
            }
        }

        private static bool Glowing
        {
            get
            {
                if (GlowingProperty == null) return false;
                try { return (bool)GlowingProperty.GetValue(null); }
                catch { return false; }
            }
        }

        private static int VersionOf(Map map)
        {
            if (VersionOfMethod == null) return -1;
            try { return (int)VersionOfMethod.Invoke(null, new object[] { map }); }
            catch { return -1; }
        }

        private static void LogStats(Map neighbour, int drawn)
        {
            if (WavesCompatMod.Settings == null || !WavesCompatMod.Settings.debugLog) return;
            if (Time.frameCount - lastLogFrame < 300) return;
            lastLogFrame = Time.frameCount;
            Log.Message("[RimExodus.Compat] neighbour " + neighbour.uniqueID + " layers collected=" + drawn
                + " total=" + neighborDraws + " frame=" + Time.frameCount);
        }
    }

    [HarmonyPatch(typeof(SeamlessTileRenderer), "CollectNeighborLayers")]
    internal static class Patch_SeamlessTileRenderer_CollectNeighborLayers
    {
        // 与主 mod 原方法同签名（private void CollectNeighborLayers(Map, IntVec3, Vector3, CellRect)）。
        private static void Postfix(SeamlessTileRenderer __instance, Map neighborMap, IntVec3 offsetInt,
            Vector3 offsetVec, CellRect hostViewRect)
        {
            try
            {
                WaveLayerBridge.Collect(__instance, neighborMap, offsetInt, offsetVec, hostViewRect);
            }
            catch (Exception error)
            {
                Log.ErrorOnce("[RimExodus.Compat] neighbour layer collection failed: " + error, 0x5EA0BE04);
            }
        }
    }
}
