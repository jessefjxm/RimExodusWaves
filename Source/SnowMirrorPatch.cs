using System;
using System.Collections.Generic;
using HarmonyLib;
using RimExodus;
using Unity.Collections;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// 邻图雪层每次 <c>Regenerate</c> 时，临时把宿主图对应格的雪深写进邻图 <c>snowGrid</c>，Postfix 还原。
    ///
    /// 为什么需要：桥接里的“雪镜像”只在轮到它的时候写一次；之后邻图的天气/地形 tick 一旦触发
    /// `SectionLayer_Snow.Regenerate`，雪层就会按邻图自己的（0）雪深重建，视觉上白块消失——用户看到的
    /// “邻图雪一块一块闪烁/逐 chunk 更新”。把镜像挂到每次 Regenerate 上，重建出来的雪层就始终带雪。
    ///
    /// 只对 `Find.CurrentMap` 的邻图、且宿主有雪时生效；不改存档（Postfix 恢复原值）。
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
        private sealed class Counters { public int Calls, Linked, Mirrored, NoLink, HostLow, NoCells; }
        private static readonly Dictionary<int, Counters> counters = new Dictionary<int, Counters>();
        private static int flushFrame = -100000;

        private static void Flush()
        {
            try
            {
                var sb = new System.Text.StringBuilder();
                foreach (var kv in counters)
                    sb.Append(kv.Key).Append(":c").Append(kv.Value.Calls).Append("/l").Append(kv.Value.Linked)
                      .Append("/m").Append(kv.Value.Mirrored).Append("/nl").Append(kv.Value.NoLink)
                      .Append("/hl").Append(kv.Value.HostLow).Append("/nc").Append(kv.Value.NoCells).Append(' ');
                System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rex-snowmirror.log"),
                    DateTime.Now.ToString("HH:mm:ss ") + sb.ToString() + "\n");
                counters.Clear();
            }
            catch { }
        }
        private static readonly HashSet<int> loggedNoLink = new HashSet<int>();

        private static Map maxMap;
        private static int maxFrame = -100000;
        private static float maxValue;

        private static void Prefix(SectionLayer_Snow __instance)
        {
            active = false;
            mirrorMap = null;
            if (Time.frameCount - flushFrame > 300) { flushFrame = Time.frameCount; Flush(); }
            try
            {
                var c = GetCounter(sectionOf(__instance));
                if (c != null) c.Calls++;
            }
            catch { }
            try
            {
                var section = SectionRef(__instance);
                var map = section == null ? null : section.map;
                var host = Find.CurrentMap;
                if (map == null || host == null || map == host || map.Disposed || host.Disposed) return;
                if (DepthRef == null) return;

                var hostMax = MaxDepth(host);
                if (hostMax < 0.02f) { var c = GetCounter(section); if (c != null) c.HostLow++; return; }
                if (!SeamlessTileGraph.TryGetNeighborLink(host, map, out var info))
                {
                    { var c = GetCounter(section); if (c != null) c.NoLink++; }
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
                { var c = GetCounter(section); if (c != null) { c.Linked++; if (active) c.Mirrored++; else c.NoCells++; } }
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

        private static Section sectionOf(SectionLayer __instance) { try { return SectionRef(__instance); } catch { return null; } }

        private static Counters GetCounter(Section section)
        {
            var map = section == null ? null : section.map;
            if (map == null) return null;
            if (!counters.TryGetValue(map.uniqueID, out var c)) { c = new Counters(); counters[map.uniqueID] = c; }
            return c;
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
