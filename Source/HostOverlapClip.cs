using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimExodus;
using UnityEngine;
using Verse;

// 2026-12-03：v1.6.0 的“重叠裁剪”实机导致大面积露原版水/黑缝，已从绘制路径回退。
// 代码保留、默认不编译；等定位到正确裁剪模型再启用。
#if RIMEXODUS_WAVES_CLIP
namespace RimExodusWaves
{
    /// <summary>
    /// 邻图互相重叠时，透明图层（浪面/河面/雪/雪檐）不要重复画。
    ///
    /// 背景（2026-12-02 实机定位）：RimExodus 的邻图偏移不是“边贴边”，六边形世界里相邻地图会
    /// **大面积重叠**（实测 offset=(-119,-178) 等，重叠 100+ 格）。主 mod 对地形/建筑无所谓（不透明，
    /// 后画的盖住先画的），但本包补的浪面/河面是**半透明**的：重叠区被画两遍 → 变深；重叠区边界处
    /// 突变 → 用户看到的“白色/黑色细线”。
    ///
    /// 做法：按“先画的地图优先”维护一组矩形（宿主图 + 已画过的邻图），每个邻图只画**不在这些矩形里**
    /// 的格子。网格是 1 格一个 quad、地图矩形边界都是整数坐标，所以 quad 级裁剪是精确的，不需要切三角形。
    ///
    /// 提交走主 mod 的 TerrainDrawCommand（drawCommands 列表）——framework 与非 framework 后端都会消费
    /// 这份列表，所以一条路通吃。
    /// </summary>
    internal static class HostOverlapClip
    {
        private sealed class Ctx
        {
            public readonly List<Rect> WorldRects = new List<Rect>();
            public int Frame = -1;
        }

        private static readonly Ctx Context = new Ctx();
        private static readonly List<Rect> LocalRects = new List<Rect>();

        private sealed class CachedMesh
        {
            public Mesh Mesh;
            public int Signature;
        }

        // 每帧重建几千个网格太重：按 submesh 对象缓存，只有“裁剪矩形集合”或子网格内容变了才重建。
        private static readonly Dictionary<long, CachedMesh> Cache = new Dictionary<long, CachedMesh>();
        private const int MaxCacheEntries = 6000;

        private static Type commandType;
        private static FieldInfo meshField;
        private static FieldInfo materialField;
        private static FieldInfo matrixField;
        private static FieldInfo renderQueueField;
        private static FieldInfo renderLayerField;
        private static FieldInfo sequenceField;
        private static FieldInfo drawCommandsField;
        private static FieldInfo nextSequenceField;
        private static bool initialized;
        private static bool initFailedLogged;

        internal static void BeginFrame(Map host)
        {
            initialized = true;
            if (Context.Frame != Time.frameCount)
            {
                Context.Frame = Time.frameCount;
                Context.WorldRects.Clear();
                if (host != null && !host.Disposed)
                    Context.WorldRects.Add(new Rect(0f, 0f, host.Size.x, host.Size.z));
            }

        }

        /// <summary>把当前优先级矩形换算到该邻图的本地坐标（邻图本地坐标 + offset = 宿主世界坐标）。</summary>
        internal static List<Rect> RectsFor(IntVec3 offset)
        {
            LocalRects.Clear();
            for (var i = 0; i < Context.WorldRects.Count; i++)
            {
                var r = Context.WorldRects[i];
                LocalRects.Add(new Rect(r.xMin - offset.x, r.yMin - offset.z, r.width, r.height));
            }
            return LocalRects;
        }

        internal static void AddDrawnNeighbour(Rect worldRect)
        {
            if (worldRect.width <= 0f || worldRect.height <= 0f) return;
            for (var i = 0; i < Context.WorldRects.Count; i++)
            {
                if (Context.WorldRects[i] == worldRect) return;
            }
            Context.WorldRects.Add(worldRect);
        }

        internal static Rect WorldRect(Map map, IntVec3 offset)
        {
            return new Rect(offset.x, offset.z, map.Size.x, map.Size.z);
        }

        /// <summary>section 与任一裁剪矩形是否相交。</summary>
        internal static bool SectionOverlaps(CellRect bounds, List<Rect> rects)
        {
            for (var i = 0; i < rects.Count; i++)
            {
                var r = rects[i];
                if (bounds.maxX + 1 <= r.xMin || bounds.minX >= r.xMax) continue;
                if (bounds.maxZ + 1 <= r.yMin || bounds.minZ >= r.yMax) continue;
                return true;
            }
            return false;
        }

        /// <summary>section 是否完全落在某个裁剪矩形里（宿主/先画的邻图已经完全覆盖）。</summary>
        internal static bool SectionFullyInside(CellRect bounds, List<Rect> rects)
        {
            for (var i = 0; i < rects.Count; i++)
            {
                var r = rects[i];
                if (bounds.minX >= r.xMin && bounds.maxX + 1 <= r.xMax
                    && bounds.minZ >= r.yMin && bounds.maxZ + 1 <= r.yMax)
                    return true;
            }
            return false;
        }

        /// <summary>画一个 SectionLayer：完全被覆盖就跳过，部分覆盖就按 quad 裁剪后提交。</summary>
        internal static bool DrawLayer(SeamlessTileRenderer renderer, Section section, SectionLayer layer,
            Matrix4x4 matrix, List<Rect> rects, bool lift)
        {
            if (layer == null) return false;
            var bounds = section.CellRect;
            if (!SectionOverlaps(bounds, rects)) return false;

            var drawn = false;
            var subs = layer.subMeshes;
            if (subs == null) return false;
            for (var i = 0; i < subs.Count; i++)
            {
                var sub = subs[i];
                if (sub == null || !sub.finalized || sub.disabled || sub.material == null) continue;
                if (sub.verts == null || sub.tris == null || sub.tris.Count < 6) continue;
                if (sub.verts.Count == 0) continue;

                var key = ((long)RuntimeHelpers.GetHashCode(sub) << 32) ^ (uint)RuntimeHelpers.GetHashCode(layer);
                var signature = Signature(rects, sub);
                if (Cache.TryGetValue(key, out var cached) && cached.Mesh != null && cached.Signature == signature)
                {
                    Submit(renderer, cached.Mesh, sub.material, matrix, sub.renderLayer, lift);
                    drawn = true;
                    continue;
                }

                var mesh = BuildClippedMesh(sub, rects);
                if (mesh == null)
                {
                    Cache.Remove(key);
                    continue;
                }
                if (cached != null) DestroyMesh(cached.Mesh);
                if (Cache.Count >= MaxCacheEntries) ClearCache();
                Cache[key] = new CachedMesh { Mesh = mesh, Signature = signature };
                Submit(renderer, mesh, sub.material, matrix, sub.renderLayer, lift);
                drawn = true;
            }
            return drawn;
        }

        /// <summary>
        /// 用 quad（每 6 个索引 = 1 格）重建网格，丢掉中心落在任一裁剪矩形里的 quad。
        /// 地图矩形边界是整数、网格也是 1 格一个 quad，所以这是精确裁剪。
        /// </summary>
        private static Mesh BuildClippedMesh(LayerSubMesh sub, List<Rect> rects)
        {
            var verts = sub.verts;
            var uvs = sub.uvs;
            var colors = sub.colors;
            var tris = sub.tris;
            var hasUv = uvs != null && uvs.Count == verts.Count;
            var hasColor = colors != null && colors.Count == verts.Count;

            var outVerts = new List<Vector3>(verts.Count);
            var outUvs = hasUv ? new List<Vector3>(verts.Count) : null;
            var outColors = hasColor ? new List<Color32>(verts.Count) : null;
            var outTris = new List<int>(tris.Count);

            for (var t = 0; t + 5 < tris.Count; t += 6)
            {
                var i0 = tris[t];
                var i1 = tris[t + 1];
                var i2 = tris[t + 2];
                var i3 = tris[t + 3];
                var i4 = tris[t + 4];
                var i5 = tris[t + 5];
                if (i0 < 0 || i1 < 0 || i2 < 0 || i3 < 0 || i4 < 0 || i5 < 0) continue;
                if (i0 >= verts.Count || i1 >= verts.Count || i2 >= verts.Count || i3 >= verts.Count
                    || i4 >= verts.Count || i5 >= verts.Count) continue;

                // 两个三角形共享 v0/v2（wave/river/snow 的 quad 都是 (0,1,2,0,2,3) 形状）；
                // 用 6 个索引去重得到 4 个角。
                var corners = new int[4];
                var n = 0;
                AddUnique(corners, ref n, i0);
                AddUnique(corners, ref n, i1);
                AddUnique(corners, ref n, i2);
                AddUnique(corners, ref n, i3);
                AddUnique(corners, ref n, i4);
                AddUnique(corners, ref n, i5);
                if (n != 4) continue;

                float minX = float.MaxValue, minZ = float.MaxValue, maxX = float.MinValue, maxZ = float.MinValue;
                for (var c = 0; c < 4; c++)
                {
                    var p = verts[corners[c]];
                    if (p.x < minX) minX = p.x;
                    if (p.x > maxX) maxX = p.x;
                    if (p.z < minZ) minZ = p.z;
                    if (p.z > maxZ) maxZ = p.z;
                }
                var cx = (minX + maxX) * 0.5f;
                var cz = (minZ + maxZ) * 0.5f;
                if (InsideAny(rects, cx, cz)) continue;

                var baseIndex = outVerts.Count;
                for (var c = 0; c < 4; c++)
                {
                    outVerts.Add(verts[corners[c]]);
                    if (hasUv) outUvs.Add(uvs[corners[c]]);
                    if (hasColor) outColors.Add(colors[corners[c]]);
                }
                outTris.Add(baseIndex);
                outTris.Add(baseIndex + 1);
                outTris.Add(baseIndex + 2);
                outTris.Add(baseIndex);
                outTris.Add(baseIndex + 2);
                outTris.Add(baseIndex + 3);
            }

            if (outTris.Count == 0) return null;
            var mesh = new Mesh();
            mesh.name = "RimExodusWaves.Clipped";
            mesh.hideFlags = HideFlags.HideAndDontSave;
            if (outVerts.Count > 65000) mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            mesh.SetVertices(outVerts);
            if (hasUv) mesh.SetUVs(0, outUvs);
            if (hasColor) mesh.SetColors(outColors);
            mesh.SetTriangles(outTris, 0);
            mesh.RecalculateBounds();
            return mesh;
        }

        private static int Signature(List<Rect> rects, LayerSubMesh sub)
        {
            unchecked
            {
                var h = 17;
                for (var i = 0; i < rects.Count; i++)
                {
                    var r = rects[i];
                    h = h * 31 + r.xMin.GetHashCode();
                    h = h * 31 + r.yMin.GetHashCode();
                    h = h * 31 + r.xMax.GetHashCode();
                    h = h * 31 + r.yMax.GetHashCode();
                }
                h = h * 31 + sub.verts.Count;
                h = h * 31 + sub.tris.Count;
                if (sub.verts.Count > 0)
                {
                    var a = sub.verts[0];
                    var b = sub.verts[sub.verts.Count - 1];
                    h = h * 31 + a.x.GetHashCode() + a.z.GetHashCode();
                    h = h * 31 + b.x.GetHashCode() + b.z.GetHashCode();
                }
                return h;
            }
        }

        private static void ClearCache()
        {
            foreach (var pair in Cache) DestroyMesh(pair.Value.Mesh);
            Cache.Clear();
        }

        private static void DestroyMesh(Mesh mesh)
        {
            if (mesh != null) UnityEngine.Object.Destroy(mesh);
        }

        private static void AddUnique(int[] arr, ref int n, int value)
        {
            for (var i = 0; i < n; i++) if (arr[i] == value) return;
            if (n < arr.Length) arr[n++] = value;
        }

        private static bool InsideAny(List<Rect> rects, float x, float z)
        {
            for (var i = 0; i < rects.Count; i++)
            {
                var r = rects[i];
                if (x >= r.xMin && x <= r.xMax && z >= r.yMin && z <= r.yMax) return true;
            }
            return false;
        }

        private static void Submit(SeamlessTileRenderer renderer, Mesh mesh, Material material, Matrix4x4 matrix,
            int renderLayer, bool lift)
        {
            if (!EnsureInit()) return;
            var drawMatrix = lift ? matrix * Matrix4x4.Translate(new Vector3(0f, 0.01f, 0f)) : matrix;
            try
            {
                var command = Activator.CreateInstance(commandType);
                meshField.SetValue(command, mesh);
                materialField.SetValue(command, material);
                matrixField.SetValue(command, drawMatrix);
                renderQueueField.SetValue(command, material.renderQueue);
                renderLayerField.SetValue(command, renderLayer);
                var list = drawCommandsField.GetValue(renderer) as IList;
                if (list == null) return;
                var next = (int)nextSequenceField.GetValue(renderer);
                sequenceField.SetValue(command, next);
                nextSequenceField.SetValue(renderer, next + 1);
                list.Add(command);
            }
            catch (Exception error)
            {
                if (!initFailedLogged)
                {
                    initFailedLogged = true;
                    Log.Warning("[RimExodus.Compat] clipped mesh submit failed: " + error.Message);
                }
            }
        }

        private static bool EnsureInit()
        {
            if (initialized && commandType != null) return true;
            if (commandType != null) return true;
            try
            {
                commandType = typeof(SeamlessTileRenderer).GetNestedType("TerrainDrawCommand", BindingFlags.NonPublic);
                if (commandType == null) return false;
                meshField = commandType.GetField("mesh");
                materialField = commandType.GetField("material");
                matrixField = commandType.GetField("matrix");
                renderQueueField = commandType.GetField("renderQueue");
                renderLayerField = commandType.GetField("renderLayer");
                sequenceField = commandType.GetField("sequence");
                var rendererType = typeof(SeamlessTileRenderer);
                drawCommandsField = rendererType.GetField("drawCommands", BindingFlags.Instance | BindingFlags.NonPublic);
                nextSequenceField = rendererType.GetField("nextSequence", BindingFlags.Instance | BindingFlags.NonPublic);
                if (drawCommandsField == null || nextSequenceField == null)
                {
                    Log.Warning("[RimExodus.Compat] TerrainDrawCommand plumbing missing (drawCommands/nextSequence).");
                    return false;
                }
                initialized = true;
                return true;
            }
            catch (Exception error)
            {
                if (!initFailedLogged) { initFailedLogged = true; Log.Warning("[RimExodus.Compat] clip init failed: " + error.Message); }
                return false;
            }
        }
    }
}
#endif
