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
    /// 把邻图的 SectionLayer_Waves 交给 RimExodus 自己的邻图合成管线（SeamlessTileRenderer.CollectLayer）。
    ///
    /// 这样做而不是自己 Graphics.DrawMesh：
    ///   - 命令会进入主 mod 的 drawCommands 列表，和地形/物件/雾一起按 renderQueue 排序，
    ///     再由它现有的 MapDrawBackend（framework 后端 / 即时 / 命令缓冲）提交，
    ///     邻图平移矩阵、分组深度清理、pass 路由全部沿用主 mod 的实现；
    ///   - 不复制任何一份主 mod 的渲染状态机。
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

        private static int frame = -1;
        private static int rebuilds;

        private static bool errorLogged;
        private static int lastLogFrame = -100000;
        private static int neighborDraws;

        internal static bool Available => SectionsRef != null && CollectLayerMethod != null;

        static WaveLayerBridge()
        {
            try { SectionsRef = AccessTools.FieldRefAccess<MapDrawer, Section[,]>("sections"); }
            catch (Exception error) { Log.Error("[RimExodus.Waves] MapDrawer.sections not found: " + error.Message); }

            try
            {
                CollectLayerMethod = AccessTools.Method(typeof(SeamlessTileRenderer), "CollectLayer",
                    new[] { typeof(Section), typeof(Matrix4x4), typeof(Type), typeof(Material) });
            }
            catch (Exception error) { Log.Error("[RimExodus.Waves] CollectLayer lookup failed: " + error.Message); }

            try { FieldVersionRef = AccessTools.FieldRefAccess<SectionLayer_Waves, int>("fieldVersion"); }
            catch (Exception error) { Log.Warning("[RimExodus.Waves] SectionLayer_Waves.fieldVersion not found: " + error.Message); }

            try { GlowRef = AccessTools.FieldRefAccess<SectionLayer_Waves, List<LayerSubMesh>>("glow"); }
            catch (Exception error) { Log.Warning("[RimExodus.Waves] SectionLayer_Waves.glow not found: " + error.Message); }

            try
            {
                var waveMaterials = AccessTools.TypeByName("RimWorldWaves.WaveMaterials");
                if (waveMaterials != null)
                {
                    FrameUpdateMethod = AccessTools.Method(waveMaterials, "FrameUpdate", new[] { typeof(Map) });
                    GlowingProperty = AccessTools.Property(waveMaterials, "Glowing");
                }
            }
            catch (Exception error) { Log.Warning("[RimExodus.Waves] WaveMaterials lookup failed: " + error.Message); }

            try
            {
                var shoreField = AccessTools.TypeByName("RimWorldWaves.ShoreField");
                if (shoreField != null)
                    VersionOfMethod = AccessTools.Method(shoreField, "VersionOf", new[] { typeof(Map) });
            }
            catch (Exception error) { Log.Warning("[RimExodus.Waves] ShoreField.VersionOf lookup failed: " + error.Message); }

            if (!Available)
                Log.Error("[RimExodus.Waves] bridge unavailable (RimExodus internals moved?); neighbour waves are off.");
        }

        internal static void Collect(SeamlessTileRenderer renderer, Map neighbour, IntVec3 offsetInt,
            Vector3 offsetVec, CellRect hostViewRect)
        {
            if (!Available || renderer == null || neighbour == null || neighbour.Disposed) return;
            if (IncrementalMapGenerator.IsGenerating(neighbour)) return;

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

                    var layer = section.GetLayer(WavesLayerType) as SectionLayer_Waves;
                    if (layer == null || !layer.Visible) continue;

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

                    try
                    {
                        CollectLayerMethod.Invoke(renderer, new object[] { section, matrix, WavesLayerType, null });
                        drawn++;
                    }
                    catch (Exception error)
                    {
                        if (!errorLogged)
                        {
                            errorLogged = true;
                            Log.Error("[RimExodus.Waves] CollectLayer invoke failed: " + error);
                        }
                    }
                }
            }

            neighborDraws += drawn;
            LogStats(neighbour, drawn);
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
                    Log.ErrorOnce("[RimExodus.Waves] WaveMaterials.FrameUpdate failed: " + error, 0x5EA0BE03);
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
            Log.Message("[RimExodus.Waves] neighbour " + neighbour.uniqueID + " wave sections collected=" + drawn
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
            if (WavesCompatMod.Settings == null || !WavesCompatMod.Settings.drawNeighborWaves) return;
            try
            {
                WaveLayerBridge.Collect(__instance, neighborMap, offsetInt, offsetVec, hostViewRect);
            }
            catch (Exception error)
            {
                Log.ErrorOnce("[RimExodus.Waves] neighbour wave collection failed: " + error, 0x5EA0BE04);
            }
        }
    }
}
