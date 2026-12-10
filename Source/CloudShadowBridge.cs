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
    /// Dynamic Atmosphere 的地图云影在无缝视图里只按“当前图”画，导致焦点一换云就变（用户 2026-12-04 图3/图4：
    /// 焦点在出生点地图时邻图上方那片乌云，切到邻图后就没了）。
    ///
    /// 【DA 的做法】`Patch_WeatherManager_DrawAllWeather` 只对 `WeatherManager.map`（= 当前图）调
    /// `MapComponent_Atmosphere.Draw()`；云影是 `MeshPool.wholeMapPlane`（**2000×2000**）一张大 quad，
    /// 所以当前图的云会糊到邻图上，而邻图自己的 `state`（云量/明暗）只在它当过当前图时才被 `Resolve()` 算过。
    ///
    /// 【本桥】把 DA 的地图效果改成**按图各自的方框**绘制，并对每张可见邻图各跑一次它自己的 `Draw()`：
    ///   1) `DrawQuad` 由 2000×2000 改成“该图 Size 大小的平面”，云影/雾/降水都只落在本图方框内 → 不重叠、不糊到邻图；
    ///   2) 当前图画完后，对本包 `SeamlessTileGraph` 里的活邻图（跳过休眠图）各调一次 `Draw()`，
    ///      让每张图显示**自己**的云 → 切焦点时云不变。
    ///
    /// 全部软依赖注入：DA 不在/改了签名就什么都不做。
    /// </summary>
    internal static class CloudShadowBridge
    {
        private static Type compType;
        private static MethodInfo drawMethod;
        private static MethodInfo drawQuadMethod;
        private static FieldInfo mapField;
        private static int renderLayer;
        private static bool resolved;
        private static bool failed;

        private static Map drawingMap;
        private static int depth;
        private static bool preparePatched;
        private static int preparedFrame = -1;
        private static readonly List<SeamlessTileGraph.NeighborInfo> neighbours = new List<SeamlessTileGraph.NeighborInfo>();

        internal static bool Enabled =>
            WavesCompatMod.Settings == null || WavesCompatMod.Settings.drawNeighborClouds;

        internal static void Install(Harmony harmony)
        {
            try
            {
                compType = AccessTools.TypeByName("DynamicAtmosphere.MapComponent_Atmosphere");
                if (compType == null)
                {
                    Log.Message("[RimExodus.Compat] Dynamic Atmosphere not found; neighbour cloud shadows stay vanilla.");
                    return;
                }
                drawMethod = AccessTools.Method(compType, "Draw", Type.EmptyTypes);
                drawQuadMethod = AccessTools.Method(compType, "DrawQuad");
                mapField = AccessTools.Field(typeof(MapComponent), "map");
                renderLayer = LayerMask.NameToLayer("GravshipExclude");
                if (drawMethod == null || drawQuadMethod == null || mapField == null)
                {
                    Log.Warning("[RimExodus.Compat] Dynamic Atmosphere signatures changed; neighbour cloud shadows off.");
                    return;
                }

                harmony.Patch(drawMethod,
                    new HarmonyMethod(AccessTools.Method(typeof(CloudShadowBridge), nameof(DrawPrefix))),
                    new HarmonyMethod(AccessTools.Method(typeof(CloudShadowBridge), nameof(DrawPostfix))));
                harmony.Patch(drawQuadMethod,
                    new HarmonyMethod(AccessTools.Method(typeof(CloudShadowBridge), nameof(DrawQuadPrefix))));

                // 性能：DA 的云场是**全局 shader 纹理**，每张图 Draw() 都会重算一次（RT Blit）。
                // 一帧里只让第一次（= 当前图，因为我们的重放在它的 Postfix 之后）真正重算，
                // 邻图重放复用同一份场——既省掉 N-1 次 Blit，图案也变成「一整片云」，更符合预期。
                var prepare = AccessTools.Method(AccessTools.TypeByName("DynamicAtmosphere.DA_MapCloudField"), "Prepare");
                if (prepare != null)
                {
                    harmony.Patch(prepare, new HarmonyMethod(AccessTools.Method(typeof(CloudShadowBridge), nameof(PreparePrefix))));
                    preparePatched = true;
                }
                resolved = true;
                Log.Warning("[RimExodus.Compat] neighbour cloud-shadow bridge bound.");
            }
            catch (Exception error)
            {
                failed = true;
                Log.Warning("[RimExodus.Compat] cloud-shadow bridge failed: " + error.Message);
            }
        }

        /// <summary>一帧只让云场重算一次（见 Install 里的注释）。</summary>
        private static bool PreparePrefix()
        {
            if (!Enabled) return true;
            var frame = UnityEngine.Time.frameCount;
            if (preparedFrame == frame) return false;
            preparedFrame = frame;
            return true;
        }

        private static bool DrawPrefix(object __instance)
        {
            if (!resolved || failed || !Enabled) return true;
            try { drawingMap = (Map)mapField.GetValue(__instance); }
            catch { drawingMap = null; }
            return true;
        }

        private static void DrawPostfix(object __instance)
        {
            if (!resolved || failed || !Enabled || depth > 0) return;
            Map host;
            try { host = (Map)mapField.GetValue(__instance); }
            catch { return; }
            if (host == null || host != Find.CurrentMap) return;

            depth++;
            try
            {
                neighbours.Clear();
                SeamlessTileGraph.PopulateNeighbors(host, neighbours);
                // 性能（2026-12-04 用户报卡顿后加）：只重放在相机视区里的邻图。
                // 每张图重放一次 Draw() 都会重算云场（RT Blit），6 张全放 = 每帧 6 次 Blit。
                var view = Find.CameraDriver != null ? Find.CameraDriver.CurrentViewRect.ExpandedBy(8) : CellRect.WholeMap(host);
                for (var i = 0; i < neighbours.Count; i++)
                {
                    var neighbour = neighbours[i].map;
                    if (neighbour == null || neighbour.Disposed || neighbour == host) continue;
                    if (SeamlessDormancyManager.IsDormant(neighbour)) continue;
                    var offset = neighbours[i].offset;
                    var neighborView = view.MovedBy(-offset).ClipInsideMap(neighbour);
                    if (neighborView.Width <= 0 || neighborView.Height <= 0) continue;
                    var comp = neighbour.GetComponent(compType);
                    if (comp == null) continue;
                    try { drawMethod.Invoke(comp, null); }
                    catch { }
                }
            }
            catch (Exception error)
            {
                Log.WarningOnce("[RimExodus.Compat] neighbour cloud draw failed: " + error.Message, 0x5EA0C2A1);
            }
            finally
            {
                depth--;
            }
        }

        /// <summary>把 DA 的 2000×2000 大 quad 换成“该图方框大小”的平面，避免糊到邻图/重叠双画。</summary>
        private static bool DrawQuadPrefix(Material mat, Vector3 center, float altitude)
        {
            if (!resolved || failed || !Enabled) return true;
            var map = drawingMap;
            if (map == null) return true;
            try
            {
                var size = map.Size;
                var matrix = Matrix4x4.TRS(
                    new Vector3(center.x, altitude, center.z),
                    Quaternion.identity,
                    new Vector3(size.x, 1f, size.z));
                Graphics.DrawMesh(MeshPool.plane10, matrix, mat, renderLayer);
                return false;
            }
            catch
            {
                return true;
            }
        }
    }
}
