using System;
using System.Collections.Generic;
using UnityEngine;

namespace RimExodusWaves
{
    /// <summary>
    /// bug236：WR/vanilla Mote 类天气 overlay 的世界空间 alpha 渐变（纯几何/权重，无纹理/无第二
    /// sampler）。只引用 UnityEngine.Vector2，便于 work/bug236/impl/mathtest 离线编译测试。
    ///
    /// 规则：
    /// - 每张可见图（host + 可渲染直接邻图）有自己的 overlay 签名（非空 = 该图天气有真实 Mote overlay）；
    /// - 有签名图的 fade 边 = 邻图签名 != 本图签名的边（邻图缺省/空签名视为不同）；同签名邻图不淡出；
    /// - 每条 fade 边在其多边形本地坐标下存为 (nx, nz, c)：n 为单位外法线（由多边形质心定向），
    ///   c = n·a；点 p 到边线的内侧距离 f = c - (nx*x + nz*z)（多边形内为正、边线上 0、外为负）；
    /// - 多条 fade 边取 f 的最小值；weight = smoothstep(clamp01(f / Band))（无 fade 边 = 1）；
    /// - 邻图本地坐标 → host display 坐标 offset：p_disp = p_local + offset，
    ///   c_disp = c_local + nx*offsetX + nz*offsetZ（f 值不变）。
    /// </summary>
    internal static class DaWeatherFadeField
    {
        internal const float Band = DaHazeGeometry.Band;
        internal const int MaxEdges = 6;

        internal struct FadeEdge
        {
            internal float nx;
            internal float nz;
            internal float c;
        }

        /// <summary>fade 边集合：ownSig 为空（无 overlay）→ 0；邻图签名（null/缺边视为空）与 own 不同 → 该边。</summary>
        internal static int ComputeFadeMask(string ownSignature, string[] neighborSignatures, int edgeCount)
        {
            if (string.IsNullOrEmpty(ownSignature) || edgeCount <= 0) return 0;
            if (edgeCount > 30) edgeCount = 30;
            var mask = 0;
            for (var e = 0; e < edgeCount; e++)
            {
                var ns = neighborSignatures != null && e < neighborSignatures.Length
                    ? neighborSignatures[e]
                    : null;
                if (string.IsNullOrEmpty(ns) || !string.Equals(ns, ownSignature, StringComparison.Ordinal))
                    mask |= 1 << e;
            }
            return mask;
        }

        /// <summary>
        /// 求多边形第 edgeIndex 条边的外侧单位法线线：(nx, nz, c)，c = n·a；多边形顶点按环绕顺序，
        /// 法线按顶点均值质心定向为朝外（convex 多边形）。
        /// </summary>
        internal static bool TryLineForEdge(IList<Vector2> polygon, int edgeIndex, out FadeEdge line)
        {
            line = default(FadeEdge);
            if (polygon == null || polygon.Count < 3 || edgeIndex < 0 || edgeIndex >= polygon.Count)
                return false;
            var count = polygon.Count;
            var a = polygon[edgeIndex];
            var b = polygon[(edgeIndex + 1) % count];
            var dx = b.x - a.x;
            var dz = b.y - a.y;
            var len = Mathf.Sqrt(dx * dx + dz * dz);
            if (len < 1e-5f) return false;
            float cx = 0f, cz = 0f;
            for (var i = 0; i < count; i++)
            {
                cx += polygon[i].x;
                cz += polygon[i].y;
            }
            cx /= count;
            cz /= count;
            var nx = -dz / len;
            var nz = dx / len;
            // 指向外侧：法线与「质心 - 边起点」点积必须 < 0；若朝内则翻转。
            if (nx * (cx - a.x) + nz * (cz - a.y) > 0f)
            {
                nx = -nx;
                nz = -nz;
            }
            line = new FadeEdge
            {
                nx = nx,
                nz = nz,
                c = nx * a.x + nz * a.y
            };
            return true;
        }

        /// <summary>
        /// 按 fadeMask 位构建 fade 边数组（最多 MaxEdges 条；按边索引顺序写入 dst）；返回写入条数。
        /// 同一条边最多一条；dst 长度需 >= MaxEdges。
        /// </summary>
        internal static int BuildFadeEdges(IList<Vector2> polygon, int fadeMask, FadeEdge[] dst)
        {
            if (polygon == null || polygon.Count < 3 || fadeMask == 0 || dst == null) return 0;
            var max = dst.Length < MaxEdges ? dst.Length : MaxEdges;
            var count = 0;
            var n = polygon.Count;
            for (var e = 0; e < n && e < 30 && count < max; e++)
            {
                if ((fadeMask & (1 << e)) == 0) continue;
                if (!TryLineForEdge(polygon, e, out var line)) continue;
                dst[count++] = line;
            }
            return count;
        }

        /// <summary>本地边线 → host display 边线：平移 offset 后 c_disp = c_local + n·offset。</summary>
        internal static FadeEdge ShiftToDisplay(in FadeEdge local, float offsetX, float offsetZ)
        {
            return new FadeEdge
            {
                nx = local.nx,
                nz = local.nz,
                c = local.c + local.nx * offsetX + local.nz * offsetZ
            };
        }

        /// <summary>点 p 的 fade 权重：无 fade 边返回 1；否则 smoothstep(clamp01(min_e (c_e - n_e·p) / band))。</summary>
        internal static float FadeWeight(FadeEdge[] edges, int edgeCount, float x, float z, float band)
        {
            if (edgeCount <= 0 || edges == null) return 1f;
            if (edgeCount > edges.Length) edgeCount = edges.Length;
            var f = float.MaxValue;
            for (var i = 0; i < edgeCount; i++)
            {
                var e = edges[i];
                var d = e.c - (e.nx * x + e.nz * z);
                if (d < f) f = d;
            }
            if (f == float.MaxValue) return 1f;
            return DaHazeGeometry.HazeWeight(f, band);
        }
    }
}
