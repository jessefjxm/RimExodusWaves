using System;
using System.Collections.Generic;
using RimExodus;
using RimWorldWaves;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// Waves 的 “the sea beyond the map edge” 提供者（WavesApi.AddShoreBeyondMap，API 4）。
    ///
    /// Waves 只在当前地图内建距离场；地图以外它默认当作“远离海的干燥陆地”，于是浪线在地图边界处
    /// 会按“岸边”收掉（在地图边缘画出一圈假海岸/假泡沫）。RimExodus 的邻图是真实地形，所以图外一格
    /// 可以直接落到某张邻图上，向那张图自己的 ShoreField 问距离/强度/遮挡等值。
    ///
    /// 邻居来源：
    ///   1) 主 mod 的 SeamlessTileGraph.PopulateNeighbors（活的直接邻居，带休眠过滤）；
    ///   2) 若 1 没覆盖到（例如外侧邻图正在休眠、被主 mod 从渲染/邻接里过滤掉），退回读地图自己的
    ///      NeighborLink 表（MapParent_SeamlessTile.neighbors / SeamlessTileManager.neighbors，都是公开字段），
    ///      休眠的图也照样回答——否则边界会被 Waves 当成海岸，画出那条白线。
    ///
    /// 约定：NeighborInfo.offset / NeighborLink.offset 是显示偏移（与 SeamlessTileRenderer 合成邻图时同一个矩阵），
    /// 因此宿主格 (x,z) 对应邻图格 (x - offset.x, z - offset.z)。
    /// </summary>
    public static class ShoreBeyond
    {
        /// <summary>递归保护：邻图的 ShoreField 在图边上也会回头问“图外”，一层就够，第二层直接按无海回答。</summary>
        [ThreadStatic]
        private static int depth;

        // 诊断：每个 map 被问了多少次 beyond、多少次没答上来（答案=false 会让 Waves 当成干燥陆地 → 岸边泡沫）。
        private static readonly Dictionary<int, int[]> counters = new Dictionary<int, int[]>();

        internal static void CountAsk(Map map, bool answered)
        {
            if (map == null) return;
            var id = map.uniqueID;
            if (!counters.TryGetValue(id, out var c)) { c = new int[2]; counters[id] = c; }
            c[0]++;
            if (!answered) c[1]++;
        }

        internal static string CountersText()
        {
            var sb = new System.Text.StringBuilder();
            foreach (var kv in counters)
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(kv.Key).Append(':').Append(kv.Value[0]).Append('/').Append(kv.Value[1]);
            }
            return sb.ToString();
        }

        [ThreadStatic]
        private static List<SeamlessTileGraph.NeighborInfo> scratch;

        public static bool Ask(Map map, int x, int z, out ShoreCell cell)
        {
            cell = default;
            if (map == null || map.Disposed) return false;
            // Waves 只会问图外的格；图内格由它自己的距离场回答。
            if (x >= 0 && z >= 0 && x < map.Size.x && z < map.Size.z) return false;
            if (WavesCompatMod.Settings != null && !WavesCompatMod.Settings.shoreBeyond) return false;
            if (depth > 0) return false;

            depth++;
            try
            {
                if (!TryMapCovering(map, x, z, out var neighbour, out var localX, out var localZ)) return false;
                if (neighbour == null || neighbour.Disposed) return false;
                if (IncrementalMapGenerator.IsGenerating(neighbour)) return false;

                var shore = WavesApi.Shore(neighbour);
                if (!shore.IsValid) return false;

                var at = new IntVec3(localX, 0, localZ);
                var distance = shore.Distance(at);
                cell = new ShoreCell(
                    distance: distance,
                    strength: shore.Strength(localX, localZ),
                    reach: shore.Reach(localX, localZ),
                    calmDistance: distance,
                    covered: shore.Covered(localX, localZ),
                    frozen: shore.Frozen(localX, localZ),
                    blocked: shore.Blocked(localX, localZ),
                    clearance: shore.Clearance(localX, localZ));
                CountAsk(map, true);
                return true;
            }
            catch (Exception error)
            {
                // 绝不能把异常抛回 Waves：它会把提供者永久摘掉。
                Log.ErrorOnce("[RimExodus.Compat] shore-beyond query failed: " + error, 0x5EA0BE01);
                CountAsk(map, false);
                return false;
            }
            finally
            {
                depth--;
            }
        }

        private static bool TryMapCovering(Map host, int x, int z, out Map neighbour, out int localX, out int localZ)
        {
            neighbour = null;
            localX = localZ = 0;

            // 1) 活着的直接邻居（主 mod 语义，带休眠过滤）
            var list = scratch ?? (scratch = new List<SeamlessTileGraph.NeighborInfo>());
            list.Clear();
            try { SeamlessTileGraph.PopulateNeighbors(host, list); }
            catch (Exception error)
            {
                Log.ErrorOnce("[RimExodus.Compat] neighbour lookup failed: " + error, 0x5EA0BE02);
            }

            for (var i = 0; i < list.Count; i++)
            {
                var info = list[i];
                if (TryTake(info.map, x - info.offset.x, z - info.offset.z, out neighbour, out localX, out localZ))
                    return true;
            }

            // 2) 地图自己的邻居表（含休眠图）——避免边界被当成海岸画出白线
            var links = LinksOf(host);
            if (links == null) return false;
            for (var i = 0; i < links.Count; i++)
            {
                var link = links[i];
                var candidate = link?.neighbor?.Map;
                if (candidate == null) continue;
                if (TryTake(candidate, x - link.offset.x, z - link.offset.z, out neighbour, out localX, out localZ))
                    return true;
            }

            return false;
        }

        private static bool TryTake(Map candidate, int lx, int lz, out Map neighbour, out int localX, out int localZ)
        {
            neighbour = null;
            localX = localZ = 0;
            if (candidate == null || candidate.Disposed) return false;
            if (lx < 0 || lz < 0 || lx >= candidate.Size.x || lz >= candidate.Size.z) return false;
            neighbour = candidate;
            localX = lx;
            localZ = lz;
            return true;
        }

        private static List<NeighborLink> LinksOf(Map map)
        {
            try
            {
                if (map.Parent is MapParent_SeamlessTile parent) return parent.neighbors;
                var manager = map.GetComponent<SeamlessTileManager>();
                return manager != null ? manager.neighbors : null;
            }
            catch (Exception error)
            {
                Log.ErrorOnce("[RimExodus.Compat] neighbour link table failed: " + error, 0x5EA0BE05);
                return null;
            }
        }
    }
}
