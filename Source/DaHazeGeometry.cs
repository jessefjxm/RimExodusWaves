using System;
using System.Collections.Generic;
using UnityEngine;

namespace RimExodusWaves
{
    /// <summary>
    /// bug235：世界空间 DA haze 边界渐变带的纯几何/数学（不引用 Verse/Harmony/反射，
    /// 便于 work/bug235/impl/mathtest 用最小 UnityEngine.Vector2/Mathf stub 离线编译测试）。
    ///
    /// 约定：
    /// - 多边形顶点与 pixel/cell 局部坐标一致（x=东，y=北/世界 z），凸多边形，来自
    ///   SeamlessPolygonGeometry.BuildPolygonVertices(tileId, mapSize)。
    /// - 每条边的内法线 n 指向多边形内部，d_e(p) = n·(p - a) 为到边 e 的有向内距离（正数向内）。
    /// - 渐变带只在本图 own haze 高于邻图 own haze 的边（fadeEdges）上生效：
    ///   f(p) = min_{e in fadeEdges} d_e(p)；
    ///   B = min_{e in fadeEdges} neighborHaze(e)；
    ///   hazeValue(p) = B + (ownHaze - B) * smoothstep(clamp01(f(p) / Band))。
    /// - 几何按精确 Voronoi 分区 + 等距条带拆分（不是逐格采样），所以带内/内部/延伸区
    ///   严格覆盖、互不重叠：
    ///     * bucket BUCKET_INTERIOR（-1）：f >= Band，权重 1（ownHaze）；
    ///     * bucket BUCKET_BASE（-2）：f <= 0（多边形外侧的延伸余量，供 REF footprint 裁切），权重 0（B）；
    ///     * bucket 0..Levels-1（Levels=96，step=Band/96=0.25 格）：k*step <= f <= (k+1)*step，
    ///       权重 smoothstep((k+0.5)/Levels)。
    /// - 所有几何向外扩 ExtensionMargin 格，让 REF 共享接缝 footprint（+1.2 格外推）能裁切到
    ///   同一缝线；超出的部分由 REF 的 MapOverlayClipper 自动裁掉（大跨度平面网格触发）。
    /// </summary>
    internal static class DaHazeGeometry
    {
        internal const float Band = 24f;
        // bug237：16 → 96 级（6 倍；Band=24f 不变 → 0.25 格/层，15 格渐变带约 60 层 > 用户要求 50 层）。
        // haze（DaHazeWorld）、DA precip/ripple（DaHazeWorldPrecip）共用；WR overlay 解析式 fade 不分级。
        internal const int Levels = 96;
        internal const float ExtensionMargin = 4f;
        internal const int BucketBase = -2;
        internal const int BucketInterior = -1;

        internal struct InwardEdge
        {
            internal Vector2 A;
            internal Vector2 N;
        }

        internal struct Piece
        {
            internal int bucket;
            internal List<Vector2> vertices;
        }

        /// <summary>smoothstep(clamp01(f / Band))。</summary>
        internal static float HazeWeight(float f, float band)
        {
            if (band <= 0f) return f <= 0f ? 0f : 1f;
            var x = f / band;
            if (x <= 0f) return 0f;
            if (x >= 1f) return 1f;
            return x * x * (3f - 2f * x);
        }

        /// <summary>第 k 级（0..levels-1）在条带中点的权重 smoothstep(clamp01((k+0.5)/levels))。</summary>
        internal static float LevelWeight(int level, int levels)
        {
            if (levels <= 0) return 1f;
            if (level < 0) level = 0;
            if (level >= levels) return 1f;
            var x = (level + 0.5f) / levels;
            return x * x * (3f - 2f * x);
        }

        internal static float LevelHaze(float ownHaze, float baseHaze, int level, int levels)
        {
            var w = LevelWeight(level, levels);
            return baseHaze + (ownHaze - baseHaze) * w;
        }

        /// <summary>
        /// fade 边集合：仅当 neighborHaze &lt; ownHaze - 0.01 时该边才向本图内部淡出。
        /// 邻图同值/更高不淡出；无邻居（0）在 ownHaze &gt; 0.01 时淡出到 0。
        /// 边数最多 30（int 掩码；多边形只会有 5/6 边）。
        /// </summary>
        internal static int ComputeFadeMask(float ownHaze, float[] neighborHaze, int edgeCount)
        {
            if (edgeCount <= 0 || neighborHaze == null || float.IsNaN(ownHaze) || float.IsInfinity(ownHaze))
                return 0;
            if (edgeCount > neighborHaze.Length) edgeCount = neighborHaze.Length;
            if (edgeCount > 30) edgeCount = 30;
            var mask = 0;
            var threshold = ownHaze - 0.01f;
            for (var e = 0; e < edgeCount; e++)
            {
                var nh = SanitizeHaze(neighborHaze[e]);
                if (nh < threshold) mask |= 1 << e;
            }
            return mask;
        }

        /// <summary>邻居 haze 清洗：NaN/负/负无穷 → 0，正无穷/超 1 → 1。</summary>
        internal static float SanitizeHaze(float value)
        {
            if (float.IsNaN(value) || value <= 0f) return 0f;
            if (float.IsInfinity(value) || value > 1f) return 1f;
            return value;
        }

        /// <summary>B = min_{e in fadeEdges} neighborHaze(e)，夹在 [0, ownHaze]；无 fade 边返回 0。</summary>
        internal static float BaseHazeFromMask(int mask, float[] neighborHaze, int edgeCount, float ownHaze)
        {
            if (edgeCount <= 0 || neighborHaze == null) return 0f;
            if (edgeCount > neighborHaze.Length) edgeCount = neighborHaze.Length;
            if (edgeCount > 30) edgeCount = 30;
            var any = false;
            var min = float.MaxValue;
            for (var e = 0; e < edgeCount; e++)
            {
                if ((mask & (1 << e)) == 0) continue;
                var nh = SanitizeHaze(neighborHaze[e]);
                if (nh < min) min = nh;
                any = true;
            }
            if (!any) return 0f;
            if (float.IsNaN(ownHaze) || float.IsInfinity(ownHaze) || ownHaze < 0f) ownHaze = 0f;
            if (min > ownHaze) min = ownHaze;
            return min < 0f ? 0f : min;
        }

        internal static float SignedDistance(Vector2 p, InwardEdge edge)
        {
            return (p.x - edge.A.x) * edge.N.x + (p.y - edge.A.y) * edge.N.y;
        }

        /// <summary>每条多边形边 → 指向内部（朝顶点均值中心）的单位法线；顺序与多边形边索引一一对应。</summary>
        internal static List<InwardEdge> BuildInwardEdges(IList<Vector2> polygon)
        {
            var result = new List<InwardEdge>();
            if (polygon == null || polygon.Count < 3) return result;
            var count = polygon.Count;
            float cx = 0f, cz = 0f;
            for (var i = 0; i < count; i++)
            {
                cx += polygon[i].x;
                cz += polygon[i].y;
            }
            cx /= count;
            cz /= count;
            var prevNx = 0f;
            var prevNz = 1f;
            for (var i = 0; i < count; i++)
            {
                var a = polygon[i];
                var b = polygon[(i + 1) % count];
                var dx = b.x - a.x;
                var dz = b.y - a.y;
                var len = Mathf.Sqrt(dx * dx + dz * dz);
                float nx, nz;
                if (len < 1e-5f)
                {
                    // 退化边：用指向中心的向量兜底，保持边索引对齐。
                    var cdx = cx - a.x;
                    var cdz = cz - a.y;
                    var clen = Mathf.Sqrt(cdx * cdx + cdz * cdz);
                    if (clen > 1e-5f) { nx = cdx / clen; nz = cdz / clen; }
                    else { nx = prevNx; nz = prevNz; }
                }
                else
                {
                    nx = -dz / len;
                    nz = dx / len;
                    if (nx * (cx - a.x) + nz * (cz - a.y) < 0f)
                    {
                        nx = -nx;
                        nz = -nz;
                    }
                }
                prevNx = nx;
                prevNz = nz;
                result.Add(new InwardEdge { A = a, N = new Vector2(nx, nz) });
            }
            return result;
        }

        /// <summary>Sutherland-Hodgman：保留 nx*x + nz*y &gt;= offset 的半平面部分（凸多边形 → 凸多边形）。</summary>
        internal static List<Vector2> ClipHalfPlane(IList<Vector2> poly, float nx, float nz, float offset)
        {
            var result = new List<Vector2>();
            if (poly == null || poly.Count == 0) return result;
            var prev = poly[poly.Count - 1];
            var prevD = nx * prev.x + nz * prev.y - offset;
            for (var i = 0; i < poly.Count; i++)
            {
                var cur = poly[i];
                var curD = nx * cur.x + nz * cur.y - offset;
                var prevIn = prevD >= 0f;
                var curIn = curD >= 0f;
                if (prevIn != curIn)
                {
                    var denom = prevD - curD;
                    if (Mathf.Abs(denom) > 1e-9f)
                    {
                        var t = prevD / denom;
                        if (t < 0f) t = 0f;
                        else if (t > 1f) t = 1f;
                        result.Add(new Vector2(prev.x + (cur.x - prev.x) * t, prev.y + (cur.y - prev.y) * t));
                    }
                }
                if (curIn) result.Add(cur);
                prev = cur;
                prevD = curD;
            }
            return result;
        }

        /// <summary>保留 minD &lt;= d_e &lt;= maxD 的条带（d_e 为到该边内法线的有向距离）。</summary>
        internal static List<Vector2> ClipEdgeDistance(IList<Vector2> poly, InwardEdge edge, float minD, float maxD)
        {
            var dot = edge.N.x * edge.A.x + edge.N.y * edge.A.y;
            var result = ClipHalfPlane(poly, edge.N.x, edge.N.y, dot + minD);
            if (result.Count < 3) return new List<Vector2>();
            result = ClipHalfPlane(result, -edge.N.x, -edge.N.y, -(dot + maxD));
            return result;
        }

        /// <summary>
        /// 把凸多边形沿各边内法线向外扩 margin 格：新顶点 = 相邻两条偏移边线的交点。
        /// 边 e 的偏移线：N_e·p = N_e·A_e - margin。
        /// </summary>
        internal static List<Vector2> ExpandOutward(IList<Vector2> polygon, IList<InwardEdge> edges, float margin)
        {
            var result = new List<Vector2>();
            if (polygon == null || edges == null || polygon.Count < 3 || edges.Count != polygon.Count) return result;
            var count = polygon.Count;
            for (var i = 0; i < count; i++)
            {
                var e0 = edges[(i + count - 1) % count];
                var e1 = edges[i];
                var a1 = e0.N.x;
                var b1 = e0.N.y;
                var c1 = e0.N.x * e0.A.x + e0.N.y * e0.A.y - margin;
                var a2 = e1.N.x;
                var b2 = e1.N.y;
                var c2 = e1.N.x * e1.A.x + e1.N.y * e1.A.y - margin;
                var det = a1 * b2 - a2 * b1;
                if (Mathf.Abs(det) < 1e-6f)
                {
                    result.Add(polygon[i]);
                    continue;
                }
                var x = (c1 * b2 - c2 * b1) / det;
                var y = (a1 * c2 - a2 * c1) / det;
                result.Add(new Vector2(x, y));
            }
            return result;
        }

        internal static float PolygonArea(IList<Vector2> poly)
        {
            if (poly == null || poly.Count < 3) return 0f;
            float sum = 0f;
            for (var i = 0; i < poly.Count; i++)
            {
                var p = poly[i];
                var q = poly[(i + 1) % poly.Count];
                sum += p.x * q.y - q.x * p.y;
            }
            return Mathf.Abs(sum) * 0.5f;
        }

        internal static bool IsUsablePolygon(IList<Vector2> poly)
        {
            return poly != null && poly.Count >= 3 && PolygonArea(poly) > 1e-4f;
        }

        /// <summary>
        /// 构建 fade 带几何分区（fadeMask != 0 时）：
        /// 先按 fade 边做 Voronoi 分区（d_e &lt;= d_e' for all e'），再在各自分区内按 d_e 切条带；
        /// interior = 扩大多边形 ∩ {d_e &gt;= Band for all fade e}。
        /// 所有返回多边形均为凸多边形，且位于扩大多边形内。
        /// </summary>
        internal static List<Piece> BuildPieces(IList<Vector2> polygon, int fadeMask, int levels, float band, float margin)
        {
            var pieces = new List<Piece>();
            if (polygon == null || polygon.Count < 3 || fadeMask == 0 || levels <= 0 || band <= 0f) return pieces;
            var edges = BuildInwardEdges(polygon);
            var count = polygon.Count;
            if (edges.Count != count) return pieces;
            var fadeEdges = new List<int>(count);
            for (var e = 0; e < count && e < 30; e++)
            {
                if ((fadeMask & (1 << e)) != 0) fadeEdges.Add(e);
            }
            if (fadeEdges.Count == 0) return pieces;

            var expanded = ExpandOutward(polygon, edges, margin);
            if (!IsUsablePolygon(expanded))
                expanded = new List<Vector2>(polygon);
            var step = band / levels;

            // interior: expanded ∩ {d_e >= band}
            var interior = expanded;
            for (var fi = 0; fi < fadeEdges.Count && interior.Count >= 3; fi++)
            {
                var e = edges[fadeEdges[fi]];
                var dot = e.N.x * e.A.x + e.N.y * e.A.y;
                interior = ClipHalfPlane(interior, e.N.x, e.N.y, dot + band);
            }
            if (IsUsablePolygon(interior))
            {
                pieces.Add(new Piece { bucket = BucketInterior, vertices = interior });
            }

            for (var fi = 0; fi < fadeEdges.Count; fi++)
            {
                var ei = fadeEdges[fi];
                var ee = edges[ei];
                var region = expanded;
                for (var fj = 0; fj < fadeEdges.Count && region.Count >= 3; fj++)
                {
                    if (fj == fi) continue;
                    var ej = edges[fadeEdges[fj]];
                    // d_ei <= d_ej  <=>  (N_ej - N_ei)·p >= N_ej·A_ej - N_ei·A_ei
                    var nx = ej.N.x - ee.N.x;
                    var ny = ej.N.y - ee.N.y;
                    var off = (ej.N.x * ej.A.x + ej.N.y * ej.A.y)
                              - (ee.N.x * ee.A.x + ee.N.y * ee.A.y);
                    if (Mathf.Abs(nx) < 1e-7f && Mathf.Abs(ny) < 1e-7f)
                    {
                        if (off > 1e-5f) { region = new List<Vector2>(); break; }
                        continue;
                    }
                    region = ClipHalfPlane(region, nx, ny, off);
                }
                if (region.Count < 3) continue;

                var dotE = ee.N.x * ee.A.x + ee.N.y * ee.A.y;
                // base: d_e <= 0（原始多边形外侧的延伸余量），权重 0 → B
                var baseRegion = ClipHalfPlane(region, -ee.N.x, -ee.N.y, -dotE);
                if (IsUsablePolygon(baseRegion))
                {
                    pieces.Add(new Piece { bucket = BucketBase, vertices = baseRegion });
                }
                for (var k = 0; k < levels; k++)
                {
                    var lo = k * step;
                    var hi = (k + 1) * step;
                    var strip = ClipHalfPlane(region, ee.N.x, ee.N.y, dotE + lo);
                    if (strip.Count < 3) continue;
                    strip = ClipHalfPlane(strip, -ee.N.x, -ee.N.y, -(dotE + hi));
                    if (IsUsablePolygon(strip))
                    {
                        pieces.Add(new Piece { bucket = k, vertices = strip });
                    }
                }
            }
            return pieces;
        }

        /// <summary>三角形 XZ 平面叉积的 Y 分量（&gt;0 = 法线朝上，与 MeshPool.wholeMapPlane 一致）。</summary>
        internal static float CrossY(Vector2 a, Vector2 b, Vector2 c)
        {
            return (b.y - a.y) * (c.x - a.x) - (b.x - a.x) * (c.y - a.y);
        }

        /// <summary>把凸多边形追加为 +Y 朝向的扇形三角面（顶点追加到 vertices，索引为局部索引）。</summary>
        internal static void AppendFan(IList<Vector2> poly, List<Vector2> vertices, List<int> indices)
        {
            if (poly == null || poly.Count < 3) return;
            var start = vertices.Count;
            for (var i = 0; i < poly.Count; i++) vertices.Add(poly[i]);
            for (var i = 1; i + 1 < poly.Count; i++)
            {
                var a = start;
                var b = start + i;
                var c = start + i + 1;
                if (CrossY(vertices[a], vertices[b], vertices[c]) < 0f)
                {
                    var tmp = b;
                    b = c;
                    c = tmp;
                }
                indices.Add(a);
                indices.Add(b);
                indices.Add(c);
            }
        }

        /// <summary>与 REF MapOverlayGeometry.HasLargeSpan 同口径（检查自动 footprint 裁切是否触发）。</summary>
        internal static bool TriggersAutoClip(float minX, float maxX, float minZ, float maxZ, int mapWidth, int mapHeight)
        {
            var width = maxX - minX;
            var height = maxZ - minZ;
            return (width >= 17f && height >= 17f)
                || width > mapWidth * 0.5f
                || height > mapHeight * 0.5f;
        }
    }
}
