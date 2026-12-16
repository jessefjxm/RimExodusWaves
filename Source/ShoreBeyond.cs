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
    /// 约定：宿主格 (x,z) 对应邻图格 (x - offset.x, z - offset.z)。
    /// task-33 H2：显示的邻图偏移在 native 邻图渲染下用 RE 的 `SeamlessViewProjection.TryProject`（tileOrigin 差
    /// 优先、与 link 差 >6 回退 link；见 NeighborViewOffset）；legacy（native off）仍用 NeighborInfo.offset /
    /// NeighborLink.offset。活邻居与休眠 link 邻居（host→neighbor 投影方向对休眠邻居也有效）在 native 下都走
    /// view offset；TryProject 失败回退原 link.offset；offset 按 (host, neighbor, link) 缓存，不在每格查询中投影。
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
                if (!TryMapCovering(map, x, z, out var neighbour, out var localX, out var localZ))
                    return AskNearestEdge(map, x, z, out cell);

                if (neighbour == null || neighbour.Disposed)
                    return AskNearestEdge(map, x, z, out cell);
                if (IncrementalMapGenerator.IsGenerating(neighbour))
                    return AskNearestEdge(map, x, z, out cell);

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

        /// <summary>
        /// 最后兜底：**没有任何地图覆盖**这一格时，按最近的地图边缘格回答。
        ///
        /// 返回 false 的语义是"图外是远离海的干燥陆地"——Waves 会据此在地图边缘收出海岸（浪线收掉、假泡沫），
        /// 而 RimExodus 的图外通常还是同一片连续的海（邻图方框之间的投影缝只有几格宽）。于是这里改成：
        /// 边缘格是水 → 报"更靠外的深水海面"，让浪面在图边自然延续；边缘格是陆地 → 维持原来的不回答。
        /// 只在"谁都没覆盖"时进入，正常接缝仍由 <see cref="TryMapCovering"/> 用邻图自己的距离场回答。
        /// </summary>
        private static bool AskNearestEdge(Map map, int x, int z, out ShoreCell cell)
        {
            cell = default;
            if (!TryNearestEdgeCell(map, x, z, out var edgeX, out var edgeZ, out var steps)) return false;

            var shore = WavesApi.Shore(map);
            if (!shore.IsValid) return false;

            var terrain = map.terrainGrid.TerrainAt(new IntVec3(edgeX, 0, edgeZ));
            if (terrain == null || !terrain.IsWater) return false;

            var distance = shore.Distance(new IntVec3(edgeX, 0, edgeZ)) + steps;
            cell = new ShoreCell(
                distance: distance,
                strength: shore.Strength(edgeX, edgeZ),
                reach: 1f,
                calmDistance: distance,
                covered: false,
                frozen: false,
                blocked: false,
                clearance: 64f);
            CountAsk(map, true);
            return true;
        }

        /// <summary>(x,z) 外面最近的、属于 map 的格子（切比雪夫环，半径 ≤8，够覆盖投影缝的宽度）。</summary>
        private static bool TryNearestEdgeCell(Map map, int x, int z, out int edgeX, out int edgeZ, out int steps)
        {
            edgeX = edgeZ = x;
            steps = 0;
            var size = map.Size;
            for (var r = 1; r <= 8; r++)
            {
                for (var dx = -r; dx <= r; dx++)
                for (var dz = -r; dz <= r; dz++)
                {
                    if (Math.Abs(dx) != r && Math.Abs(dz) != r) continue;
                    var cx = x + dx;
                    var cz = z + dz;
                    if (cx < 0 || cz < 0 || cx >= size.x || cz >= size.z) continue;
                    edgeX = cx;
                    edgeZ = cz;
                    steps = r;
                    return true;
                }
            }

            return false;
        }

        private static bool TryMapCovering(Map host, int x, int z, out Map neighbour, out int localX, out int localZ)
        {
            neighbour = null;
            localX = localZ = 0;
            // H2：native 用 RE view offset（tileOrigin 差优先、>6 回退 link；缓存）；legacy/native off 用 link.offset。
            var nativeActive = NeighborViewOffset.NativeActive();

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
                var offset = NeighborViewOffset.ResolveCached(host, info.map, info.offset, nativeActive);
                if (TryTake(info.map, x - offset.x, z - offset.z, out neighbour, out localX, out localZ))
                    return true;
            }

            // 2) 地图自己的邻居表（含休眠图）——避免边界被当成海岸画出白线；
            //    native 下休眠 link 邻居也用 view offset（host→neighbor 方向的 TryProject 对休眠邻居也有效）。
            var links = LinksOf(host);
            if (links == null) return false;
            for (var i = 0; i < links.Count; i++)
            {
                var link = links[i];
                var candidate = link?.neighbor?.Map;
                if (candidate == null) continue;
                var offset = NeighborViewOffset.ResolveCached(host, candidate, link.offset, nativeActive);
                if (TryTake(candidate, x - offset.x, z - offset.z, out neighbour, out localX, out localZ))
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
