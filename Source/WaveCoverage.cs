using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// 按“浪面网格实际画出来的格子”判断覆盖，而不是按整张地图矩形。
    ///
    /// 服务 legacy 邻图桥的 WaveClip/NeighbourBandWaves（native 邻图渲染下不参与；Clear 仍被
    /// WaveEdgeTrim / VoidWaterQuadTrim 调用来让旧缓存失效）。
    ///
    /// v1.6.0 用宿主/邻图的**地图矩形**当遮罩，实机大面积露原版水、接缝黑底——因为地图矩形里
    /// 并不是每格都有浪（宿主不一定画、邻图自己的浪也可能被裁掉）。这里改成读
    /// <c>SectionLayer_Waves</c> 的子网格：某个 quad 的 4 个顶点颜色 alpha 里有任何一个 &gt; 3/255，
    /// 这个格子才算“被浪面覆盖”。只有一格真的被更高优先级的浪面画过，才丢弃邻图在该格的 quad。
    /// </summary>
    internal static class WaveCoverage
    {
        private sealed class Entry
        {
            public int Signature;
            public bool[] Cells;
        }

        private static readonly Dictionary<SectionLayer, Entry> Cache = new Dictionary<SectionLayer, Entry>();
        // Waves 是可选依赖：类型/字段全部运行时按名字解析，不能有静态字段在类型加载期引用 Waves 类型。
        private static readonly Type WavesLayerType = WavesCompatPresence.SectionLayerWavesType;
        private static readonly FieldInfo GlowField = ResolveGlowField();

        private static FieldInfo ResolveGlowField()
        {
            try
            {
                var type = WavesLayerType;
                return type != null ? AccessTools.Field(type, "glow") : null;
            }
            catch
            {
                return null;
            }
        }

        private static List<LayerSubMesh> GlowOf(SectionLayer layer)
        {
            var field = GlowField;
            if (field == null || !WavesCompatPresence.IsWavesLayer(layer)) return null;
            try { return field.GetValue(layer) as List<LayerSubMesh>; }
            catch { return null; }
        }

        /// <summary>section → 它自己的浪层。原来每格都 `section.GetLayer(...)` 线性扫一遍图层列表，
        /// 6 邻图 × 每段 289 格 × 每帧要扫几十万次；层对象在 section 生命周期内不变，缓存即可。</summary>
        private static readonly ConditionalWeakTable<Section, StrongBox<SectionLayer>> LayerCache =
            new ConditionalWeakTable<Section, StrongBox<SectionLayer>>();

        private static SectionLayer LayerOf(Section section)
        {
            if (section == null) return null;
            var wavesType = WavesLayerType;
            if (wavesType == null) return null;
            if (LayerCache.TryGetValue(section, out var box)) return box.Value;
            var layer = section.GetLayer(wavesType);
            if (layer != null) LayerCache.Add(section, new StrongBox<SectionLayer>(layer));
            return layer;
        }

        private const int CellsPerSide = Section.Size;

        internal static bool Covered(Map map, IntVec3 cell)
        {
            if (map == null || map.Disposed) return false;
            if (cell.x < 0 || cell.z < 0 || cell.x >= map.Size.x || cell.z >= map.Size.z) return false;

            Section section = null;
            try { section = map.mapDrawer.SectionAt(cell); }
            catch { return false; }
            if (section == null) return false;

            var layer = LayerOf(section);
            if (layer == null || !layer.Visible) return false;

            var entry = GetEntry(layer, section);
            var rect = section.CellRect;
            var lx = cell.x - rect.minX;
            var lz = cell.z - rect.minZ;
            if (lx < 0 || lz < 0 || lx >= CellsPerSide || lz >= CellsPerSide) return false;
            return entry.Cells[lz * CellsPerSide + lx];
        }

        private static Entry GetEntry(SectionLayer layer, Section section)
        {
            var signature = Signature(layer);
            if (Cache.TryGetValue(layer, out var entry) && entry.Signature == signature) return entry;

            entry = new Entry { Signature = signature, Cells = Build(layer, section) };
            Cache[layer] = entry;
            return entry;
        }

        private static int Signature(SectionLayer layer)
        {
            unchecked
            {
                var h = 17;
                var glow = GlowOf(layer);
                var subs = layer.subMeshes;
                if (subs == null) return h;
                for (var i = 0; i < subs.Count; i++)
                {
                    var sub = subs[i];
                    if (sub == null || (glow != null && glow.Contains(sub))) continue;
                    h = h * 31 + sub.verts.Count;
                    h = h * 31 + sub.tris.Count;
                    h = h * 31 + (sub.disabled ? 1 : 0);
                    h = h * 31 + (sub.finalized ? 2 : 0);
                }
                return h;
            }
        }

        private static bool[] Build(SectionLayer layer, Section section)
        {
            var cells = new bool[CellsPerSide * CellsPerSide];
            var glow = GlowOf(layer);
            var minX = section.CellRect.minX;
            var minZ = section.CellRect.minZ;
            var subs = layer.subMeshes;
            if (subs == null) return cells;

            for (var s = 0; s < subs.Count; s++)
            {
                var sub = subs[s];
                if (sub == null || !sub.finalized || sub.disabled || sub.material == null) continue;
                if (glow != null && glow.Contains(sub)) continue;   // 发光层每帧变化，不参与覆盖判定
                var verts = sub.verts;
                var tris = sub.tris;
                if (verts == null || tris == null) continue;
                for (var t = 0; t + 5 < tris.Count; t += 6)
                {
                    var i0 = tris[t]; var i1 = tris[t + 1]; var i2 = tris[t + 2];
                    var i3 = tris[t + 3]; var i4 = tris[t + 4]; var i5 = tris[t + 5];
                    if (i0 < 0 || i1 < 0 || i2 < 0 || i3 < 0 || i4 < 0 || i5 < 0) continue;
                    if (i0 >= verts.Count || i1 >= verts.Count || i2 >= verts.Count
                        || i3 >= verts.Count || i4 >= verts.Count || i5 >= verts.Count) continue;

                    var alpha = Alpha(sub, i0, i1, i2, i3, i4, i5);
                    if (alpha <= 3) continue;

                    var minCellX = float.MaxValue;
                    var minCellZ = float.MaxValue;
                    MinCell(verts, i0, ref minCellX, ref minCellZ);
                    MinCell(verts, i1, ref minCellX, ref minCellZ);
                    MinCell(verts, i2, ref minCellX, ref minCellZ);
                    MinCell(verts, i3, ref minCellX, ref minCellZ);
                    MinCell(verts, i4, ref minCellX, ref minCellZ);
                    MinCell(verts, i5, ref minCellX, ref minCellZ);

                    var cx = (int)minCellX - minX;
                    var cz = (int)minCellZ - minZ;
                    if (cx < 0 || cz < 0 || cx >= CellsPerSide || cz >= CellsPerSide) continue;
                    cells[cz * CellsPerSide + cx] = true;
                }
            }
            return cells;
        }

        private static byte Alpha(LayerSubMesh sub, int i0, int i1, int i2, int i3, int i4, int i5)
        {
            var colors = sub.colors;
            if (colors == null || colors.Count == 0) return 255;   // 没有颜色数组：保守当作已覆盖
            var max = (byte)0;
            MaxAlpha(colors, i0, ref max);
            MaxAlpha(colors, i1, ref max);
            MaxAlpha(colors, i2, ref max);
            MaxAlpha(colors, i3, ref max);
            MaxAlpha(colors, i4, ref max);
            MaxAlpha(colors, i5, ref max);
            return max;
        }

        private static void MaxAlpha(List<UnityEngine.Color32> colors, int index, ref byte max)
        {
            if (index < 0 || index >= colors.Count) return;
            var a = colors[index].a;
            if (a > max) max = a;
        }

        private static void MinCell(List<UnityEngine.Vector3> verts, int index, ref float x, ref float z)
        {
            if (index < 0 || index >= verts.Count) return;
            var v = verts[index];
            if (v.x < x) x = v.x;
            if (v.z < z) z = v.z;
        }

        /// <summary>
        /// 把「世界矩形(17×17，worldMinX/Z 起)里哪些格被这张图的浪面画过」一次性填进 <paramref name="mask"/>。
        ///
        /// 2026-12-06 性能：<see cref="Covered"/> 是逐格接口（每格一次 SectionAt + 层查找 + 签名），
        /// 6 邻图可见时单帧要调用几万次。这里改成按 section 批量填：每段只做 1–4 次 section/层查找，
        /// 剩下全是数组下标，把每段 289 格的覆盖计算从 ~0.3ms 压到微秒级。
        ///
        /// mask 的布局与 <c>SectionLayer_Waves</c> 段的 CellRect 对齐：
        /// index = (worldX - worldMinX) + (worldZ - worldMinZ) * Section.Size。
        /// </summary>
        internal static void FillCoverage(Map map, IntVec3 offset, int worldMinX, int worldMinZ, bool[] mask)
        {
            if (map == null || map.Disposed || mask == null) return;
            var localMinX = worldMinX - offset.x;
            var localMinZ = worldMinZ - offset.z;
            var localMaxX = localMinX + Section.Size - 1;
            var localMaxZ = localMinZ + Section.Size - 1;
            if (localMaxX < 0 || localMaxZ < 0 || localMinX >= map.Size.x || localMinZ >= map.Size.z) return;

            var x0 = Math.Max(0, localMinX);
            var x1 = Math.Min(map.Size.x - 1, localMaxX);
            var z0 = Math.Max(0, localMinZ);
            var z1 = Math.Min(map.Size.z - 1, localMaxZ);
            var secSize = Section.Size;
            var sx0 = x0 / secSize;
            var sx1 = x1 / secSize;
            var sz0 = z0 / secSize;
            var sz1 = z1 / secSize;

            for (var sz = sz0; sz <= sz1; sz++)
            {
                for (var sx = sx0; sx <= sx1; sx++)
                {
                    Section section;
                    try { section = map.mapDrawer.SectionAt(new IntVec3(sx * secSize, 0, sz * secSize)); }
                    catch { continue; }
                    if (section == null) continue;

                    var layer = LayerOf(section);
                    if (layer == null || !layer.Visible) continue;

                    var cells = GetEntry(layer, section).Cells;
                    var rect = section.CellRect;
                    var cx0 = Math.Max(x0, rect.minX);
                    var cx1 = Math.Min(x1, rect.maxX);
                    var cz0 = Math.Max(z0, rect.minZ);
                    var cz1 = Math.Min(z1, rect.maxZ);
                    for (var z = cz0; z <= cz1; z++)
                    {
                        var cellRow = (z - rect.minZ) * secSize - rect.minX;
                        var maskRow = (z + offset.z - worldMinZ) * Section.Size + (offset.x - worldMinX);
                        for (var x = cx0; x <= cx1; x++)
                        {
                            var mi = maskRow + x;
                            if (mask[mi]) continue;
                            if (cells[cellRow + x]) mask[mi] = true;
                        }
                    }
                }
            }
        }

        internal static void Clear()
        {
            Cache.Clear();
        }
    }
}
