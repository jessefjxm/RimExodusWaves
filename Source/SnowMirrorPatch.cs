using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimExodus;
using Unity.Collections;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// legacy 邻图雪镜像回退：邻图雪层每次 <c>Regenerate</c> 时，临时把宿主图对应格的雪深写进邻图
    /// <c>snowGrid</c>，Postfix 还原。
    ///
    /// 2026-12-15（bug213）：RE 的 native 邻图渲染 / 全局雪 owner 接管时本类直接让位：
    ///   - native（<c>SeamlessNativeRendering.Enabled</c>）且存在 <c>SeamSnowOwnerFill</c> /
    ///     <c>WorldSnowField</c> 时，雪层数据权威归 RE 的世界雪场 + owner fill（渲染由 REF 的
    ///     SnowPhaseAnchor 烘焙），Waves 再按宿主镜像覆盖会与 RE 在同一 SectionLayer_Snow.Regenerate
    ///     上争夺雪深，属于重复 owner；
    ///   - <c>WorldSnowField.Active</c> 为 true 时同样让位；
    ///   - 无 RE native（legacy 邻图合成）或没有全局雪实现时保留本回退：
    ///     邻图不被天气 tick / 雪层重建后雪消失时，用宿主雪深临时镜像出雪面（不改存档，Postfix 恢复）。
    ///
    /// 日志：不再写 %TEMP%\rex-snowmirror.log（原每 300 帧无条件 AppendAllText 已删除）；
    /// 只保留每张图一次性的 Log.Warning 诊断，不再有文件写入/无门控 IO。
    /// </summary>
    [HarmonyPatch(typeof(SectionLayer_Snow), nameof(SectionLayer_Snow.Regenerate))]
    internal static class Patch_Snow_Regenerate_Mirror
    {
        private static readonly AccessTools.FieldRef<SectionLayer, Section> SectionRef =
            AccessTools.FieldRefAccess<SectionLayer, Section>("section");
        private static readonly AccessTools.FieldRef<SnowGrid, NativeArray<float>> DepthRef =
            AccessTools.FieldRefAccess<SnowGrid, NativeArray<float>>("depthGrid");

        [ThreadStatic] private static List<int> savedCells;
        [ThreadStatic] private static List<float> savedValues;
        [ThreadStatic] private static Map mirrorMap;
        [ThreadStatic] private static bool active;

        private static readonly HashSet<int> loggedMirror = new HashSet<int>();
        private static readonly HashSet<int> loggedNoLink = new HashSet<int>();

        private static Type nativeType;
        private static PropertyInfo nativeEnabledProperty;
        private static FieldInfo nativeEnabledField;
        private static Type worldSnowType;
        private static PropertyInfo worldSnowActiveProperty;
        private static FieldInfo worldSnowActiveField;
        private static bool snowOwnerTypeExists;
        private static bool ownerLookupDone;

        /// <summary>
        /// RE native / 全局雪 owner 是否接管 SectionLayer_Snow 的雪深数据。
        /// 用反射探测，避免编译期强依赖具体 RE 版本（旧 RE 无这些类型时保持 legacy 回退）。
        /// </summary>
        private static bool ExternalSnowOwnerActive()
        {
            try
            {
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

                    worldSnowType = AccessTools.TypeByName("RimExodus.WorldSnowField");
                    if (worldSnowType != null)
                    {
                        worldSnowActiveProperty = worldSnowType.GetProperty("Active", staticAny);
                        if (worldSnowActiveProperty == null) worldSnowActiveField = worldSnowType.GetField("Active", staticAny);
                    }

                    snowOwnerTypeExists = AccessTools.TypeByName("RimExodus.SeamSnowOwnerFill") != null
                                          || worldSnowType != null;
                }

                var nativeEnabled = false;
                if (nativeEnabledProperty != null) nativeEnabled = (bool)nativeEnabledProperty.GetValue(null, null);
                else if (nativeEnabledField != null) nativeEnabled = (bool)nativeEnabledField.GetValue(null);
                if (nativeEnabled && snowOwnerTypeExists) return true;

                if (worldSnowActiveProperty != null) return (bool)worldSnowActiveProperty.GetValue(null, null);
                if (worldSnowActiveField != null) return (bool)worldSnowActiveField.GetValue(null);
            }
            catch
            {
                // 反射失败无法确认外部 owner：保持 legacy 行为（不误伤无全局雪的旧环境）。
            }

            return false;
        }

        private static Map maxMap;
        private static int maxFrame = -100000;
        private static float maxValue;

        private static void Prefix(SectionLayer_Snow __instance)
        {
            active = false;
            mirrorMap = null;
            if (ExternalSnowOwnerActive()) return;
            try
            {
                var section = SectionRef(__instance);
                var map = section == null ? null : section.map;
                var host = Find.CurrentMap;
                if (map == null || host == null || map == host || map.Disposed || host.Disposed) return;
                if (DepthRef == null) return;

                var hostMax = MaxDepth(host);
                if (hostMax < 0.02f) return;
                if (!SeamlessTileGraph.TryGetNeighborLink(host, map, out var info))
                {
                    if (loggedNoLink.Add(map.uniqueID))
                    {
                        var are = SeamlessTileGraph.AreNeighbors(host, map);
                        Log.Warning("[RimExodus.Compat] snow mirror: no link host=" + host.uniqueID + " map=" + map.uniqueID
                            + " areNeighbors=" + are + " generating=" + IncrementalMapGenerator.IsGenerating(map));
                    }

                    return;
                }

                ref var hostGrid = ref DepthRef(host.snowGrid);
                ref var nbGrid = ref DepthRef(map.snowGrid);
                if (!hostGrid.IsCreated || !nbGrid.IsCreated) return;

                var offset = info.offset;
                var rect = section.CellRect;
                if (savedCells == null) savedCells = new List<int>();
                if (savedValues == null) savedValues = new List<float>();
                savedCells.Clear();
                savedValues.Clear();

                var nbIndices = map.cellIndices;
                var hostIndices = host.cellIndices;
                for (var z = rect.minZ - 1; z <= rect.maxZ + 1; z++)
                {
                    for (var x = rect.minX - 1; x <= rect.maxX + 1; x++)
                    {
                        if (x < 0 || z < 0 || x >= map.Size.x || z >= map.Size.z) continue;
                        var hx = x + offset.x;
                        var hz = z + offset.z;
                        if (hx < 0 || hz < 0 || hx >= host.Size.x || hz >= host.Size.z) continue;

                        var ni = nbIndices.CellToIndex(x, z);
                        var hi = hostIndices.CellToIndex(hx, hz);
                        savedCells.Add(ni);
                        savedValues.Add(nbGrid[ni]);
                        nbGrid[ni] = hostGrid[hi];
                    }
                }

                mirrorMap = map;
                active = savedCells.Count > 0;
                if (active && loggedMirror.Add(map.uniqueID))
                    Log.Warning("[RimExodus.Compat] snow mirror active: map=" + map.uniqueID + " offset=" + offset
                        + " cells=" + savedCells.Count + " hostMax=" + hostMax);
            }
            catch
            {
                active = false;
            }
        }

        private static void Postfix()
        {
            if (!active || mirrorMap == null || savedCells == null || savedValues == null) return;
            active = false;
            try
            {
                ref var nbGrid = ref DepthRef(mirrorMap.snowGrid);
                if (!nbGrid.IsCreated) return;
                for (var i = 0; i < savedCells.Count; i++) nbGrid[savedCells[i]] = savedValues[i];
            }
            catch
            {
            }
        }

        private static float MaxDepth(Map map)
        {
            if (map == null) return 0f;
            if (map != maxMap || Time.frameCount - maxFrame > 60)
            {
                maxMap = map;
                maxFrame = Time.frameCount;
                maxValue = 0f;
                try
                {
                    ref var grid = ref DepthRef(map.snowGrid);
                    if (grid.IsCreated)
                    {
                        for (var i = 0; i < grid.Length; i++)
                        {
                            var d = grid[i];
                            if (d > maxValue) maxValue = d;
                        }
                    }
                }
                catch
                {
                    maxValue = 0f;
                }
            }

            return maxValue;
        }
    }
}
