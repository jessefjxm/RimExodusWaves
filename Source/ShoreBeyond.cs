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
    /// 会按“岸边”收掉。RimExodus 的邻图是真实地形（与当前图同一套世界噪声，content 对齐），
    /// 所以图外一格的世界位置可以直接落到某张活的邻图上，向那张邻图自己的 ShoreField 问
    /// 距离/强度/遮挡等值，Waves 就能把“这片海连着那片海”当成一个整体来画。
    ///
    /// 约定：NeighborInfo.offset 是显示偏移（与 SeamlessTileRenderer 合成邻图时同一个矩阵），
    /// 因此宿主格 (x,z) 对应邻图格 (x - offset.x, z - offset.z)。
    /// </summary>
    public static class ShoreBeyond
    {
        /// <summary>递归保护：邻图的 ShoreField 在图边上也会回头问“图外”，一层就够，第二层直接按无海回答。</summary>
        [ThreadStatic]
        private static int depth;

        [ThreadStatic]
        private static List<SeamlessTileGraph.NeighborInfo> scratch;

        public static bool Ask(Map map, int x, int z, out ShoreCell cell)
        {
            cell = default;
            if (WavesCompatMod.Settings != null && !WavesCompatMod.Settings.shoreBeyond) return false;
            if (map == null || map.Disposed) return false;
            // Waves 只会问图外的格；图内格由它自己的距离场回答。
            if (x >= 0 && z >= 0 && x < map.Size.x && z < map.Size.z) return false;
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
                return true;
            }
            catch (Exception error)
            {
                // 绝不能把异常抛回 Waves：它会把提供者永久摘掉。
                Log.ErrorOnce("[RimExodus.Waves] shore-beyond query failed: " + error, 0x5EA0BE01);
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

            var list = scratch ?? (scratch = new List<SeamlessTileGraph.NeighborInfo>());
            list.Clear();
            try { SeamlessTileGraph.PopulateNeighbors(host, list); }
            catch (Exception error)
            {
                Log.ErrorOnce("[RimExodus.Waves] neighbour lookup failed: " + error, 0x5EA0BE02);
                return false;
            }

            for (var i = 0; i < list.Count; i++)
            {
                var info = list[i];
                var candidate = info.map;
                if (candidate == null || candidate.Disposed) continue;
                var lx = x - info.offset.x;
                var lz = z - info.offset.z;
                if (lx < 0 || lz < 0 || lx >= candidate.Size.x || lz >= candidate.Size.z) continue;
                neighbour = candidate;
                localX = lx;
                localZ = lz;
                return true;
            }

            return false;
        }
    }
}
