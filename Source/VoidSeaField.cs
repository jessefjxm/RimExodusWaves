using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// 2026-12-06：让 Waves 的岸线场把「本图多边形外的 void 格」当成**海**（仅当最近的实例地形是海）。
    ///
    /// 【问题】Waves 的 `ShoreField.Classify` 只认 `WaterOceanDeep` / `WaterOceanShallow` 两个 defName，
    /// 其它一切地形都是陆地（`kind = 0`）。RimExodus 的六边形图在方框里留下一圈 `RimExodus_Void`
    /// （dontRender），于是每一张图的海岸线都会在**六边形边**上收口：浪层在那里画出一圈亮色浪花/海沫。
    /// 用户看到的就是「六边形的边界格子一半是水面、一半是波浪」——那圈浪花由本图/邻图各自的浪层画出，
    /// 补水、补浪、切换补画模块都去不掉。
    ///
    /// 【做法】不写地形（写水会变成 Impassable，可能影响接缝传送/寻路），而是**只修岸线场的分类**：
    /// 给每张图算一张 `nearestKind[]`（多源 BFS：每个 void 格最近的实例地形是海还是陆），
    /// 在 `ShoreField.Look` 的 postfix 里，把「void 格 + 最近实例地形是海」的 `value` 从 0（陆地）
    /// 改成 2（Ocean）。岸线场于是看到海一直延伸到方框边，假海岸消失，浪面自然铺过接缝。
    ///
    /// 最近地形是陆的 void 格保持陆地——陆图的海岸线语义不变。
    ///
    /// 关掉：设置项 `voidAsSea`（默认开）。
    /// </summary>
    internal static class VoidSeaField
    {
        private static bool installed;
        private static Type fieldType;
        private static FieldInfo mapField;
        private static FieldInfo sizeXField;
        private static FieldInfo minZField;

        /// <summary>每个 `ShoreField` 实例（= 一张图）一张覆盖表，按实例缓存，热路径只做一次查表。</summary>
        private static readonly ConditionalWeakTable<object, StrongBox<byte[]>> overrides =
            new ConditionalWeakTable<object, StrongBox<byte[]>>();

        internal static void Install(Harmony harmony)
        {
            if (installed) return;
            if (!WavesCompatPresence.Present) return;
            try
            {
                fieldType = AccessTools.TypeByName("RimWorldWaves.ShoreField");
                if (fieldType == null)
                {
                    Log.Warning("[RimExodus.Compat] void-as-sea: RimWorldWaves.ShoreField not found.");
                    return;
                }

                mapField = AccessTools.Field(fieldType, "map");
                sizeXField = AccessTools.Field(fieldType, "sizeX");
                minZField = AccessTools.Field(fieldType, "minZ");
                if (mapField == null || sizeXField == null || minZField == null)
                {
                    Log.Warning("[RimExodus.Compat] void-as-sea: ShoreField fields map/sizeX/minZ not found.");
                    return;
                }

                var look = AccessTools.Method(fieldType, "Look", new[]
                {
                    typeof(int),
                    typeof(byte).MakeByRefType(),
                    typeof(bool).MakeByRefType(),
                    typeof(bool).MakeByRefType(),
                    typeof(bool).MakeByRefType(),
                    typeof(bool).MakeByRefType()
                });
                if (look == null)
                {
                    Log.Warning("[RimExodus.Compat] void-as-sea: ShoreField.Look(int, out byte, ...) not found.");
                    return;
                }

                harmony.Patch(look, postfix: new HarmonyMethod(AccessTools.Method(typeof(VoidSeaField), nameof(Postfix))));
                installed = true;
                Log.Warning("[RimExodus.Compat] void-as-sea shore field bound.");
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] void-as-sea binding failed: " + error.Message);
            }
        }

        private static void Postfix(object __instance, int i, ref byte value)
        {
            if (!installed || value != 0) return;
            try
            {
                var settings = WavesCompatMod.Settings;
                if (settings != null && !settings.voidAsSea) return;
                var arr = overrides.GetValue(__instance, CreateOverride).Value;
                if (arr != null && i >= 0 && i < arr.Length && arr[i] == 2) value = 2;
            }
            catch
            {
                // 热路径（每格一次），失败就保持原语义
            }
        }

        private static StrongBox<byte[]> CreateOverride(object instance)
        {
            try
            {
                var map = mapField != null ? mapField.GetValue(instance) as Map : null;
                if (map == null || map.Disposed) return new StrongBox<byte[]>(null);
                var sizeX = (int)sizeXField.GetValue(instance);
                var minZ = (int)minZField.GetValue(instance);
                return new StrongBox<byte[]>(Build(map, sizeX, minZ));
            }
            catch
            {
                return new StrongBox<byte[]>(null);
            }
        }

        /// <summary>field 布局下（index = (z-minZ)*sizeX + x）扫一遍地形，多源 BFS 求最近实例地形的海/陆。</summary>
        private static byte[] Build(Map map, int sizeX, int minZ)
        {
            var grid = map.terrainGrid;
            if (grid == null || grid.topGrid == null) return null;
            var need = grid.topGrid.Length;
            var sizeZ = need / sizeX;
            var kind = new byte[need];
            for (var i = 0; i < need; i++) kind[i] = 255;   // 255 = 未知（void）

            var queue = new Queue<int>();
            var indices = map.cellIndices;
            for (var i = 0; i < need; i++)
            {
                var cell = new IntVec3(i % sizeX, 0, i / sizeX + minZ);
                TerrainDef def;
                try { def = grid.TerrainAt(cell); }
                catch { continue; }
                if (def == null || def.dontRender) continue;
                kind[i] = (byte)(IsWaveOcean(def) ? 2 : 0);
                queue.Enqueue(i);
            }

            while (queue.Count > 0)
            {
                var i = queue.Dequeue();
                var v = kind[i];
                var x = i % sizeX;
                var z = i / sizeX;
                for (var dz = -1; dz <= 1; dz++)
                for (var dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dz == 0) continue;
                    var nx = x + dx;
                    var nz = z + dz;
                    if (nx < 0 || nz < 0 || nx >= sizeX || nz >= sizeZ) continue;
                    var ni = nz * sizeX + nx;
                    if (kind[ni] != 255) continue;
                    kind[ni] = v;
                    queue.Enqueue(ni);
                }
            }

            for (var i = 0; i < need; i++) if (kind[i] != 2) kind[i] = 0;
            return kind;
        }

        private static bool IsWaveOcean(TerrainDef def)
        {
            return def != null && !def.dontRender
                   && (def.defName == "WaterOceanDeep" || def.defName == "WaterOceanShallow");
        }
    }
}
