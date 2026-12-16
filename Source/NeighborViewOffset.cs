using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using RimExodus;
using Verse;

namespace RimExodusWaves
{
    /// <summary>预解析后的接缝邻接目标：Map + 显示偏移（邻居本地 → host 本地）+ TerrainGrid。</summary>
    internal struct NeighborTarget
    {
        public Map Map;
        public IntVec3 Offset;
        public TerrainGrid Grid;
    }

    /// <summary>
    /// task-33 H2：native 邻图偏移统一使用 RE 的 `SeamlessViewProjection` 规则。
    ///
    /// 背景：RE native 渲染对邻图使用 tileOrigin 差作为视口偏移（`TryGetViewOffset`：tileOrigin 差优先，
    /// 与 link.offset 相差 >6 格才回退 link.offset）；legacy 渲染（SeamlessTileRenderer）使用 link.offset。
    /// Waves 之前三处（WaveEdgeTrim 海水覆盖、SmoothTerrainSeamCompat.FindBackdrop、ShoreBeyond.TryMapCovering）
    /// 都直接用 `NeighborInfo.offset` / `link.offset`，而 bug224 存档有 12 对邻图 link 与 tileOrigin 差 1 格，
    /// 导致非 home 焦点下接缝带海 void 的保留/裁剪与预烘类别翻转。
    ///
    /// 做法：native 下调用 public `SeamlessViewProjection.TryProject(host, IntVec3.Zero, neighbor, out projected)`：
    /// 该方向把 host 原点投影到邻居坐标（= -(邻居相对 host 的偏移)）；取负得到 host 坐标系下邻居原点偏移
    /// （与 NeighborInfo.offset / link.offset 同向：host cell → 邻图 cell = host cell - offset）。
    /// 选 host→neighbor 方向而不是 neighbor→host：`TryGetNeighborLink` 的休眠检查在被指向的 map 上，
    /// host 是活跃地图，因此对休眠 link 邻居也能成功投影（ShoreBeyond 第 2 路需要）。
    /// TryProject 失败/异常 → 回退原 link.offset；legacy/native off → 始终 link.offset。
    /// 按 (host, neighbor, linkOffset) 缓存成功结果（ConditionalWeakTable + 邻居弱引用），失败不缓存。
    /// </summary>
    internal static class NeighborViewOffset
    {
        private const int Tolerance = 6;
        private const float EdgeEpsilon = 0.01f;

        private sealed class CacheEntry
        {
            public System.WeakReference<Map> Neighbor;
            public IntVec3 Link;
            public IntVec3 Offset;
        }

        private static readonly ConditionalWeakTable<Map, List<CacheEntry>> cache =
            new ConditionalWeakTable<Map, List<CacheEntry>>();

        internal static bool NativeActive()
        {
            try { return RimExodus.SeamlessNativeRendering.Enabled; }
            catch { return false; }
        }

        /// <summary>纯判定（离线单测 H2 真值表）：legacy/TryProject 失败 → link；native 成功且与 link 差 ≤6 → view；>6 → link。</summary>
        internal static IntVec3 ResolveDecision(bool nativeActive, IntVec3 linkOffset, bool tryProjectOk, IntVec3 projectedOffset)
        {
            if (!nativeActive || !tryProjectOk) return linkOffset;
            if (Math.Abs(projectedOffset.x - linkOffset.x) > Tolerance
                || Math.Abs(projectedOffset.z - linkOffset.z) > Tolerance) return linkOffset;
            return projectedOffset;
        }

        /// <summary>native 下解析一次邻图偏移（host 坐标系下邻居原点）；失败/legacy 返回 linkOffset。</summary>
        internal static IntVec3 Resolve(Map host, Map neighbor, IntVec3 linkOffset, bool nativeActive)
        {
            return TryResolve(host, neighbor, linkOffset, nativeActive, out var offset) ? offset : linkOffset;
        }

        private static bool TryResolve(Map host, Map neighbor, IntVec3 linkOffset, bool nativeActive, out IntVec3 offset)
        {
            offset = linkOffset;
            if (!nativeActive || host == null || neighbor == null) return false;
            try
            {
                if (!SeamlessViewProjection.TryProject(host, IntVec3.Zero, neighbor, out var hostInNeighbor)) return false;
                var viewOffset = new IntVec3(-hostInNeighbor.x, 0, -hostInNeighbor.z);
                offset = ResolveDecision(true, linkOffset, true, viewOffset);
                return true;
            }
            catch
            {
                offset = linkOffset;
                return false;
            }
        }

        /// <summary>带缓存解析（仅缓存 TryProject 成功的结果；失败每次回退 linkOffset，避免把瞬态失败缓存住）。</summary>
        internal static IntVec3 ResolveCached(Map host, Map neighbor, IntVec3 linkOffset, bool nativeActive)
        {
            if (!nativeActive || host == null || neighbor == null) return linkOffset;
            List<CacheEntry> list;
            try { list = cache.GetValue(host, _ => new List<CacheEntry>()); }
            catch { return Resolve(host, neighbor, linkOffset, nativeActive); }
            lock (list)
            {
                for (var i = list.Count - 1; i >= 0; i--)
                {
                    var e = list[i];
                    if (e.Neighbor == null || !e.Neighbor.TryGetTarget(out var m))
                    {
                        list.RemoveAt(i);
                        continue;
                    }
                    if (!ReferenceEquals(m, neighbor)) continue;
                    if (e.Link == linkOffset) return e.Offset;
                    list.RemoveAt(i); // link 变化 → 重算
                }
            }
            if (!TryResolve(host, neighbor, linkOffset, true, out var offset)) return linkOffset;
            lock (list)
            {
                list.Add(new CacheEntry { Neighbor = new System.WeakReference<Map>(neighbor), Link = linkOffset, Offset = offset });
            }
            return offset;
        }

        /// <summary>从 PopulateNeighbors 结果构建预解析目标（每 Postfix / 每候选收集只解析一次 offset）。</summary>
        internal static void BuildTargets(Map host, List<SeamlessTileGraph.NeighborInfo> neighbors, bool nativeActive,
            bool skipGenerating, List<NeighborTarget> result)
        {
            result.Clear();
            if (host == null || neighbors == null) return;
            for (var i = 0; i < neighbors.Count; i++)
            {
                var n = neighbors[i];
                var nm = n.map;
                if (nm == null || nm.Disposed) continue;
                if (skipGenerating)
                {
                    try { if (IncrementalMapGenerator.IsGenerating(nm)) continue; }
                    catch { }
                }
                var grid = nm.terrainGrid;
                if (grid == null) continue;
                var offset = ResolveCached(host, nm, n.offset, nativeActive);
                result.Add(new NeighborTarget { Map = nm, Offset = offset, Grid = grid });
            }
        }

        /// <summary>H1: onEdge 顶点映射到 in-bounds 格（左/上 → 0，右/下 → size-1，其余 floor）。</summary>
        internal static void MapEdgeVertexCell(float vx, float vz, int sizeX, int sizeZ, out int cx, out int cz)
        {
            cx = vx <= EdgeEpsilon ? 0 : (vx >= sizeX - EdgeEpsilon ? sizeX - 1 : (int)vx);
            cz = vz <= EdgeEpsilon ? 0 : (vz >= sizeZ - EdgeEpsilon ? sizeZ - 1 : (int)vz);
        }
    }
}
