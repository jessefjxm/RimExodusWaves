using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimExodus;
using RimWorldWaves;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// 浪面重叠裁剪（v1.7.0；2026-12-15 注：仅 legacy 邻图桥路径使用）。
    ///
    /// 只由 WaveLayerBridge.Collect 调用；native 邻图渲染（1.7 默认）下 REF 逐图原生绘制所有 SectionLayer，
    /// 不会走本类。保留以支持 nativeNeighborRendering=false 的旧环境。
    ///
    /// 与 v1.6.0 的区别：不再把“整张地图矩形”当作已覆盖，而是**逐格**检查更高优先级的浪面
    /// （宿主 + 本帧已画过的邻图）在该世界格是否真的画了浪（alpha &gt; 3/255，见 <see cref="WaveCoverage"/>）。
    /// 只有真的会被重复画的 quad 才丢，因此不会出现“把唯一一层浪也裁掉 → 露原版水 / 黑缝”。
    ///
    /// 每个 quad（每 6 个索引）按最小角的格子判定；地图矩形和网格都是整数，quad 与格子一一对应。
    /// 裁剪后的网格走主 mod 的 TerrainDrawCommand；网格按 (submesh, 覆盖掩码) 缓存，掩码不变就不重建。
    /// </summary>
    internal static class WaveClip
    {
        internal sealed class DrawnNeighbour
        {
            public Map Map;
            public IntVec3 Offset;
        }

        private sealed class CachedMesh
        {
            public Mesh Mesh;
            public int SubSignature;
            public int MaskHash;
            /// <summary>2026-12-06：建网格时一并建好的绘制命令（mesh/材质/矩阵都不变，只有 sequence 每帧更新）。</summary>
            public object Command;
        }

        private static readonly List<DrawnNeighbour> Earlier = new List<DrawnNeighbour>();
        private static readonly Dictionary<long, CachedMesh> Cache = new Dictionary<long, CachedMesh>();

        private static readonly bool[] Mask = new bool[Section.Size * Section.Size];
        private static int frame = -1;
        private static Map host;
        private static int droppedQuads;
        private static int drawnSections;
        private static int builtFrame = -1;
        /// <summary>当前裁切中的邻图边长（格）：用于裁掉邻图**方框最外一圈**的浪。</summary>
        private static int clippedMapSize;
        private static int builtCount;
        private const int BuildBudgetPerFrame = 6;
        private static bool logged;

        internal static bool Enabled
        {
            get
            {
                var settings = WavesCompatMod.Settings;
                return settings == null || settings.clipWaveOverlap;
            }
        }

        internal static void BeginFrame(Map currentMap)
        {
            if (frame == Time.frameCount) return;
            frame = Time.frameCount;
            host = currentMap;
            Earlier.Clear();
            droppedQuads = 0;
            drawnSections = 0;
        }

        /// <summary>返回 true 表示这一层已经处理（画了或按覆盖跳过），false 让调用方走普通 CollectLayer。</summary>
        internal static bool DrawSection(SeamlessTileRenderer renderer, Map neighbour, IntVec3 offset,
            Section section, SectionLayer layer, Matrix4x4 matrix)
        {
            if (!Enabled || host == null || renderer == null || layer == null || !layer.Visible) return false;

            var subs = layer.subMeshes;
            if (subs == null || subs.Count == 0) return false;

            var hasVisible = false;
            for (var i = 0; i < subs.Count; i++)
            {
                var sub = subs[i];
                if (sub != null && sub.finalized && !sub.disabled && sub.material != null && sub.tris.Count >= 6)
                {
                    hasVisible = true;
                    break;
                }
            }
            if (!hasVisible) return false;

            // 只要这层浪面确实会被画（哪怕本段没有重叠），后面画的邻图就要以它为准做覆盖判断；
            // 否则邻图与邻图之间的重叠永远裁不掉（v1.6.0 的另一个漏洞）。
            MarkDrawn(neighbour, offset);

            // 算覆盖掩码（2026-12-06 性能：按段批量填，不再逐格做 SectionAt/GetLayer/签名）。
            // 原实现 6 邻图 × 每个可见段 × 289 格 = 单帧两万多次反射式查询，远景下 collect 段 38ms/帧。
            var rect = section.CellRect;
            clippedMapSize = neighbour.Size.x;
            var worldMinX = rect.minX + offset.x;
            var worldMinZ = rect.minZ + offset.z;
            var tMask = PerfProbe.Stamp();
            for (var i = 0; i < Mask.Length; i++) Mask[i] = false;
            WaveCoverage.FillCoverage(host, IntVec3.Zero, worldMinX, worldMinZ, Mask);
            for (var i = 0; i < Earlier.Count; i++)
            {
                var prev = Earlier[i];
                if (prev.Map == neighbour && prev.Offset == offset) continue;   // 自己不能当自己的遮罩
                WaveCoverage.FillCoverage(prev.Map, prev.Offset, worldMinX, worldMinZ, Mask);
            }

            var width = rect.maxX - rect.minX + 1;
            var height = rect.maxZ - rect.minZ + 1;
            var cells = width * height;
            var coveredCount = 0;
            for (var z = 0; z < height; z++)
            for (var x = 0; x < width; x++)
            {
                if (Mask[z * Section.Size + x]) coveredCount++;
            }
            PerfProbe.Add("clipMask", tMask);

            if (coveredCount == 0) return false;            // 没有任何重叠：交给普通路径
            if (coveredCount >= cells) return true;         // 整段都被覆盖：不用画

            var maskHash = MaskHash(rect);

            // 2026-12-05：首次进入视野时，几十个 section 会在**同一帧**建裁剪网格，造成一次 60→40 的掉帧
            // （用户实测"只卡一次，之后就正常"）。这里限流：本帧超出预算就先走普通路径（这一帧多画一点），
            // 下一帧继续建，把尖峰摊平。
            if (Time.frameCount != builtFrame)
            {
                builtFrame = Time.frameCount;
                builtCount = 0;
            }

            for (var i = 0; i < subs.Count; i++)
            {
                var sub = subs[i];
                if (sub == null || !sub.finalized || sub.disabled || sub.material == null) continue;
                if (sub.verts == null || sub.tris == null || sub.tris.Count < 6) continue;

                var key = ((long)RuntimeHelpers.GetHashCode(sub) << 32) ^ (uint)maskHash;
                var subSig = SubSignature(sub);
                CachedMesh entry;
                var hit = Cache.TryGetValue(key, out entry) && entry.SubSignature == subSig;
                if (hit)
                {
                    // 2026-12-06：整段都被裁掉（mesh 为空）的结果也要缓存。原来空结果不写缓存，
                    // 于是这些段**每帧重建一次**（远景 100+ 段/帧、clipBuild 10ms/s 的空转），
                    // 而且不占预算时会把 section 反复拉回普通路径。
                    if (entry.Mesh == null) continue;
                }
                else
                {
                    if (builtCount >= BuildBudgetPerFrame) return false;   // 本帧预算用完：交给普通路径，下帧再建
                    var tBuild = PerfProbe.Stamp();
                    var mesh = BuildClippedMesh(sub, rect);
                    PerfProbe.Add("clipBuild", tBuild);
                    builtCount++;
                    if (mesh == null)
                    {
                        if (entry != null) DestroyMesh(entry.Mesh);
                        Cache[key] = new CachedMesh { Mesh = null, SubSignature = subSig, MaskHash = maskHash };
                        continue;
                    }
                    if (entry != null) DestroyMesh(entry.Mesh);
                    if (Cache.Count > 3000) { ClearCache(); Cache.Clear(); }
                    entry = new CachedMesh { Mesh = mesh, SubSignature = subSig, MaskHash = maskHash };
                    Cache[key] = entry;
                }

                // 2026-12-06：命令实例随网格缓存。原实现每帧每段每个子网格都 Activator.CreateInstance +
                // 5 次反射写字段，远景 60+ 段时是 collect 段里仅次于覆盖计算的固定开销。
                var tSubmit = PerfProbe.Stamp();
                if (entry.Command == null)
                    entry.Command = CreateCommand(entry.Mesh, sub.material, sub.material.renderQueue, sub.renderLayer, matrix);
                AddCommand(renderer, entry.Command);
                PerfProbe.Add("clipSubmit", tSubmit);
                drawnSections++;
            }

            if (!logged)
            {
                logged = true;
                Log.Message("[RimExodus.Compat] wave clip active: first section covered=" + coveredCount + "/" + cells);
            }
            return true;
        }

        private static bool WorldIn(Map map, IntVec3 world)
        {
            return world.x >= 0 && world.z >= 0 && world.x < map.Size.x && world.z < map.Size.z;
        }

        /// <summary>本帧已经画过的（邻图, 偏移）——补画层用它给邻图的六边形边缘补浪。</summary>
        internal static IReadOnlyList<DrawnNeighbour> Drawn => Earlier;

        private static void MarkDrawn(Map map, IntVec3 offset)
        {
            for (var i = 0; i < Earlier.Count; i++)
            {
                if (Earlier[i].Map == map && Earlier[i].Offset == offset) return;
            }
            Earlier.Add(new DrawnNeighbour { Map = map, Offset = offset });
        }

        private static int MaskHash(CellRect rect)
        {
            unchecked
            {
                var h = 17;
                for (var i = 0; i < Section.Size * Section.Size; i++)
                {
                    h = h * 31 + (Mask[i] ? 1 : 0);
                }
                h = h * 31 + rect.minX;
                h = h * 31 + rect.minZ;
                return h;
            }
        }

        private static int SubSignature(LayerSubMesh sub)
        {
            unchecked
            {
                var h = 17;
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

        private static Mesh BuildClippedMesh(LayerSubMesh sub, CellRect rect)
        {
            var verts = sub.verts;
            var uvs = sub.uvs;
            var colors = sub.colors;
            var tris = sub.tris;
            var hasUv = uvs != null && uvs.Count == verts.Count;
            var hasColor = colors != null && colors.Count == verts.Count;

            var outVerts = new List<Vector3>(verts.Count / 2 + 4);
            var outUvs = hasUv ? new List<Vector3>(verts.Count / 2 + 4) : null;
            var outColors = hasColor ? new List<Color32>(verts.Count / 2 + 4) : null;
            var outTris = new List<int>(tris.Count / 2 + 4);

            for (var t = 0; t + 5 < tris.Count; t += 6)
            {
                var indices = new int[6];
                indices[0] = tris[t]; indices[1] = tris[t + 1]; indices[2] = tris[t + 2];
                indices[3] = tris[t + 3]; indices[4] = tris[t + 4]; indices[5] = tris[t + 5];
                if (!ValidIndices(indices, verts.Count)) continue;

                var corners = new int[4];
                var n = 0;
                for (var i = 0; i < 6; i++) AddUnique(corners, ref n, indices[i]);
                if (n != 4) continue;

                var minX = float.MaxValue;
                var minZ = float.MaxValue;
                for (var i = 0; i < 4; i++)
                {
                    var p = verts[corners[i]];
                    if (p.x < minX) minX = p.x;
                    if (p.z < minZ) minZ = p.z;
                }
                var cx = (int)minX - rect.minX;
                var cz = (int)minZ - rect.minZ;
                if (cx < 0 || cz < 0 || cx >= Section.Size || cz >= Section.Size) continue;

                // 2026-12-06：邻图**方框最外一圈**的浪不要画 —— 方框边不是真实海岸线，
                // 邻图自己的 ShoreField 会把方框外当作陆地，沿边画一圈亮色海沫；
                // 这圈在本图视角里就是接缝外那条"白线"（1080p 实测 ~1 格宽）。
                // 与宿主层的 WaveEdgeTrim 同理，只是邻图这层走桥、没被 trim 到。
                var cellX = Mathf.RoundToInt(minX);
                var cellZ = Mathf.RoundToInt(minZ);
                if (clippedMapSize > 2
                    && (cellX <= 0 || cellZ <= 0 || cellX >= clippedMapSize - 1 || cellZ >= clippedMapSize - 1))
                {
                    droppedQuads++;
                    continue;
                }

                // 2026-12-05：丢 quad 的地方改成**按到遮罩的距离淡出**。硬丢会在地图重叠处留下
                // 一条"浪突然断掉"的直边（用户报的"两张图波浪诡异互相覆盖"）；渐变把这段过渡摊到
                // FadeCells 格上，视觉上连续。
                var fade = FadeAt(cx, cz);
                if (fade <= 0f) { droppedQuads++; continue; }
                if (fade < 1f && !hasColor) { droppedQuads++; continue; }

                var baseIndex = outVerts.Count;
                for (var i = 0; i < 4; i++)
                {
                    outVerts.Add(verts[corners[i]]);
                    if (hasUv) outUvs.Add(uvs[corners[i]]);
                    if (hasColor)
                    {
                        var c = colors[corners[i]];
                        if (fade < 1f)
                        {
                            c.a = (byte)Mathf.Clamp(Mathf.RoundToInt(c.a * fade), 0, 255);
                        }
                        outColors.Add(c);
                    }
                }
                outTris.Add(baseIndex); outTris.Add(baseIndex + 1); outTris.Add(baseIndex + 2);
                outTris.Add(baseIndex); outTris.Add(baseIndex + 2); outTris.Add(baseIndex + 3);
            }

            if (outTris.Count == 0) return null;
            var mesh = new Mesh();
            mesh.name = "RimExodusWaves.WaveClip";
            mesh.hideFlags = HideFlags.HideAndDontSave;
            if (outVerts.Count > 65000) mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            mesh.SetVertices(outVerts);
            if (hasUv) mesh.SetUVs(0, outUvs);
            if (hasColor) mesh.SetColors(outColors);
            mesh.SetTriangles(outTris, 0);
            mesh.RecalculateBounds();
            return mesh;
        }

        /// <summary>渐变格数（0 = 关，退回硬丢）。</summary>
        private static int FadeCells => WavesCompatMod.Settings == null ? 4 : WavesCompatMod.Settings.clipFadeCells;

        /// <summary>该格到"已被更高优先级浪层覆盖"区域的距离 → alpha 系数（1=全画，0=完全丢掉）。</summary>
        private static float FadeAt(int cx, int cz)
        {
            var fadeCells = FadeCells;
            if (fadeCells <= 0) return Mask[cz * Section.Size + cx] ? 0f : 1f;
            if (Mask[cz * Section.Size + cx]) return 0f;

            var best = fadeCells + 1;
            var minX = Math.Max(0, cx - fadeCells);
            var maxX = Math.Min(Section.Size - 1, cx + fadeCells);
            var minZ = Math.Max(0, cz - fadeCells);
            var maxZ = Math.Min(Section.Size - 1, cz + fadeCells);
            for (var z = minZ; z <= maxZ; z++)
            for (var x = minX; x <= maxX; x++)
            {
                if (!Mask[z * Section.Size + x]) continue;
                var d = Math.Max(Math.Abs(x - cx), Math.Abs(z - cz));
                if (d < best) best = d;
            }

            if (best > fadeCells) return 1f;
            return best / (float)(fadeCells + 1);
        }

        private static bool ValidIndices(int[] indices, int count)
        {
            for (var i = 0; i < indices.Length; i++)
            {
                if (indices[i] < 0 || indices[i] >= count) return false;
            }
            return true;
        }

        private static void AddUnique(int[] arr, ref int n, int value)
        {
            for (var i = 0; i < n; i++) if (arr[i] == value) return;
            if (n < arr.Length) arr[n++] = value;
        }

        private static void DestroyMesh(Mesh mesh)
        {
            if (mesh != null) UnityEngine.Object.Destroy(mesh);
        }

        private static void ClearCache()
        {
            foreach (var pair in Cache) DestroyMesh(pair.Value.Mesh);
            Cache.Clear();
        }

        // ---- 提交：主 mod 的私有 TerrainDrawCommand ----

        private static Type commandType;
        private static FieldInfo meshField;
        private static FieldInfo materialField;
        private static FieldInfo matrixField;
        private static FieldInfo renderQueueField;
        private static FieldInfo renderLayerField;
        private static FieldInfo sequenceField;
        private static FieldInfo drawCommandsField;
        private static FieldInfo nextSequenceField;
        private static bool initTried;
        private static bool initFailedLogged;


        /// <summary>建一个绘制命令实例（世界坐标几何，矩阵用单位阵）。</summary>
        internal static object CreateCommand(Mesh mesh, Material material, int renderQueue, int renderLayer)
        {
            return CreateCommand(mesh, material, renderQueue, renderLayer, Matrix4x4.identity);
        }

        /// <summary>同上，矩阵可指定（裁切网格按邻图平移矩阵绘制）。</summary>
        internal static object CreateCommand(Mesh mesh, Material material, int renderQueue, int renderLayer, Matrix4x4 matrix)
        {
            if (!EnsureInit()) return null;
            try
            {
                var command = Activator.CreateInstance(commandType);
                meshField.SetValue(command, mesh);
                materialField.SetValue(command, material);
                matrixField.SetValue(command, matrix);
                renderQueueField.SetValue(command, renderQueue);
                renderLayerField.SetValue(command, renderLayer);
                return command;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>把已建好的命令加进本帧的绘制队列（每帧重新 Add 一次，避免反射重建）。</summary>
        internal static void AddCommand(SeamlessTileRenderer renderer, object command)
        {
            if (!EnsureInit() || renderer == null || command == null) return;
            try
            {
                var list = drawCommandsField.GetValue(renderer) as IList;
                if (list == null) return;
                var next = (int)nextSequenceField.GetValue(renderer);
                sequenceField.SetValue(command, next);
                nextSequenceField.SetValue(renderer, next + 1);
                list.Add(command);
            }
            catch
            {
                // 尽力而为
            }
        }

        internal static void Submit(SeamlessTileRenderer renderer, Mesh mesh, Material material, Matrix4x4 matrix, int renderLayer)
        {
            if (!EnsureInit()) return;
            try
            {
                var command = Activator.CreateInstance(commandType);
                meshField.SetValue(command, mesh);
                materialField.SetValue(command, material);
                matrixField.SetValue(command, matrix);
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
                if (!initFailedLogged) { initFailedLogged = true; Log.Warning("[RimExodus.Compat] wave clip submit failed: " + error.Message); }
            }
        }

        private static bool EnsureInit()
        {
            if (commandType != null) return true;
            if (initTried) return commandType != null;
            initTried = true;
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
                drawCommandsField = typeof(SeamlessTileRenderer).GetField("drawCommands", BindingFlags.Instance | BindingFlags.NonPublic);
                nextSequenceField = typeof(SeamlessTileRenderer).GetField("nextSequence", BindingFlags.Instance | BindingFlags.NonPublic);
                if (drawCommandsField == null || nextSequenceField == null)
                {
                    Log.Warning("[RimExodus.Compat] wave clip: drawCommands/nextSequence not found.");
                    return false;
                }
                return true;
            }
            catch (Exception error)
            {
                if (!initFailedLogged) { initFailedLogged = true; Log.Warning("[RimExodus.Compat] wave clip init failed: " + error.Message); }
                return false;
            }
        }

        internal static string DebugText()
        {
            return "waveClip dropped=" + droppedQuads + " sections=" + drawnSections + " earlier=" + Earlier.Count;
        }
    }
}
