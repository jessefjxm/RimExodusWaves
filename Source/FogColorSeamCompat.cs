using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimExodus;
using RimExodus.Maps;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// FogColorChanger 自动岩石雾色的跨图世界空间混合（bug222 → task-51 bug233 → task-59 A 世界空间混合）。
    ///
    /// 根因：FogColorChanger 的自动岩石雾色按“每图本地坐标 + 该图自己的 LocalRockFog palette”给
    /// SectionLayer_FogOfWar 顶点上色；RE native 多图把相邻图的矩形 fog 层重叠渲染/共享雾格，同一世界格在
    /// 不同图上按各自 palette 上色，地图矩形/六边形边缘出现硬色带；换聚焦图时旧实现还会改变采样权威。
    ///
    /// 修复（task-59，用户选 A，完全不依赖 focus）：
    ///   - 每个可见地图的 fog 顶点世界坐标 `(v.x+O(map).x, v.z+O(map).y)`（O = RE 稳定原点）；
    ///   - 对 target 图 + 其所有直接邻图（`SeamlessTileGraph.PopulateNeighbors`）的 palette 按同一世界坐标
    ///     采样；每图权重 = `FootprintWeight(local, size)`：点在图片矩形外 0，矩形内到边缘距离 d 经
    ///     `smoothstep(clamp01(d / 24))`，中心 1（地图矩形重叠区 30–156 格，24 格渐变带覆盖边界）；
    ///   - 所有覆盖该格（weight>0）的 palette 做 RGB 加权平均，保留原 alpha；无覆盖/权重全 0 时回退
    ///     **本图 palette**（map 本地坐标 clamp 到本图边缘；绝不回落到 focus 边缘黑）；本图 palette 缺失则
    ///     不修改该顶点（保留原色），绝不写黑；
    ///   - 重点：**不特殊对待 focus**。target 的候选集固定为目标图 + 直接邻图（只由几何/地图关系决定），
    ///     同一世界点无论从哪张图画出、无论 focus 在哪，只要覆盖它的图集合相同就得到同一颜色；换 focus
    ///     不重着色已 blend 过的 clean 图，只对进入可见集且尚未 blend 的图按当前 world blend 补一次；
    ///   - palette 缓存：`Prepare(map, settings)` 结果按 Map 缓存（cells/Width/Height/Origin/Size）；
    ///     只对**可见 target 图及其直接邻图**按需 prepare（不遍历 Find.Maps 全量 26 图）；`LocalRockFog.Changed`
    ///     失效对应 map、`Prepare` 自身触发 Changed 时延迟到下一帧整体重算；settings 数值变化用轻量签名检测
    ///     并清缓存；`Find.Maps`/game 变化清缓存；可见集变化保留缓存；
    ///   - 刷新触发：初始/首次启用、任一 palette Changed、settings 变化、地图列表/覆盖变化、fogColorSeamFix 从关到开，
    ///     以及进入可见集且未 clean 的图；**不在换 focus 时全图重着色**；不改 dirtyFlags、不调用 MarkDirty、
    ///     不重建 section（后续 section 重建由 RecolorPrefix 直接走 world blend，不标脏）；
    ///   - 仅 FogOfWar 子网格、保留原 alpha；仅 `fogColorSeamFix=true` + native + FogColorChanger 自动模式生效；
    ///     legacy/FogColorChanger 缺失/设置关零行为；不改 FogColorChanger 源码/存档/模拟。
    ///
    /// 绑定延迟到 WeatherCompatBootstrap 首次 Game.UpdatePlay（构造期不解析 FogColorChanger 类型）。
    /// </summary>
    internal static class FogColorSeamCompat
    {
        private const int WarnTypeId = 8341720;
        private const int WarnBindId = 8341721;
        private const int WarnFailedId = 8341722;
        // 世界空间混合带（格）：地图矩形边缘权重 0，向内 24 格 smoothstep 到 1。
        internal const float WorldBlendBand = 24f;
        private const int MaxBlendMaps = 16;
        private const int MaxVisibleMaps = 16;
        private const float WeightEpsilon = 1e-6f;

        internal static bool Installed { get; private set; }
        internal static bool Bound { get; private set; }

        internal static int PreparedPaletteCount => paletteCache.Count;
        internal static int VisibleMapCount => visibleCount;
        internal static int CleanMapCount => cleanMaps.Count;

        private static Type localRockFogType;
        private static Type fogMeshUpdateType;
        private static Type fogModType;
        private static Type settingsType;
        private static Type paletteType;
        private static MethodInfo recolorMethod;
        private static MethodInfo prepareMethod;
        private static FieldInfo drawerSectionsField;
        private static FieldInfo settingsField;
        private static FieldInfo isActiveField;
        private static FieldInfo automaticRockField;
        private static FieldInfo changedField;
        private static FieldInfo paletteCellsField;
        private static FieldInfo paletteWidthField;
        private static FieldInfo paletteHeightField;
        private static Action<Map> changedHandler;
        private static Func<Map, object, object> prepareDelegate;
        private static Func<object, Color[]> paletteCellsGetter;
        private static Func<object, int> paletteWidthGetter;
        private static Func<object, int> paletteHeightGetter;

        // 可选 settings 访问器（缓存签名/自动模式；缺失时回退 FieldInfo/Changed 驱动）。
        private static Func<object> settingsGetter;
        private static Func<object, bool> settingsIsActiveGetter;
        private static Func<object, bool> settingsAutoRockGetter;
        private static Func<object, float> settingsAutoSatGetter;
        private static Func<object, float> settingsAutoValueGetter;
        private static Func<object, int> settingsAutoBlurGetter;
        private static Func<object, bool> settingsAutoMultiGetter;
        private static Func<object, bool> settingsRevealedOnlyGetter;
        private static Func<object, bool> settingsRockOnlyGetter;
        private static Func<object, Color> settingsBaseColorGetter;
        private static Func<bool> localRockSingleColorGetter;

        private static readonly AccessTools.FieldRef<SectionLayer, Section> SectionRef =
            AccessTools.FieldRefAccess<SectionLayer, Section>("section");

        private sealed class PaletteEntry
        {
            internal Map Map;
            internal Color[] Cells;
            internal int Width;
            internal int Height;
            internal Vector2 Origin;
            internal float SizeX;
            internal float SizeZ;
        }

        internal struct BlendCandidate
        {
            internal Color[] Cells;
            internal int Width;
            internal int Height;
            internal float OriginX;
            internal float OriginY;
            internal float SizeX;
            internal float SizeZ;
        }

        private static readonly Dictionary<Map, PaletteEntry> paletteCache = new Dictionary<Map, PaletteEntry>(16);
        private static readonly HashSet<Map> cleanMaps = new HashSet<Map>();
        private static readonly Map[] visibleMaps = new Map[MaxVisibleMaps];
        private static readonly Map[] scratchVisibleMaps = new Map[MaxVisibleMaps];
        private static readonly List<SeamlessTileGraph.NeighborInfo> neighborInfos =
            new List<SeamlessTileGraph.NeighborInfo>(8);
        private static readonly BlendCandidate[] candidates = new BlendCandidate[MaxBlendMaps];
        private static int candidateCount;
        private static int ownIndex;
        private static int visibleCount;
        private static bool visibleSetValid;
        private static Game lastGame;
        private static int lastMapListSignature;
        private static bool mapListInitialized;
        private static Map lastFocus;
        private static bool lastFixOn;
        private static bool initialDirtyPending;
        private static bool inPrepare;
        private static bool recoloring;
        private static bool pendingRecolor;
        private static int lastSettingsSignature;
        private static bool settingsSignatureInitialized;

        internal static string StatusSummary()
        {
            return "fogSeamInstalled=" + Installed + " fogSeamBound=" + Bound
                + " fogSeamSetting=" + SettingText() + " fogSeamFocus=" + (lastFocus != null ? lastFocus.uniqueID : -1)
                + " fogSeamWorld=1 fogSeamVisible=" + visibleCount + " fogSeamPalettes=" + paletteCache.Count;
        }

        internal static void Install(Harmony harmony)
        {
            if (Installed) return;
            Installed = true;
            try
            {
                if (harmony == null)
                {
                    Bound = false;
                    Log.WarningOnce("[RimExodus.Compat] fog color seam compat: inactive (no Harmony instance).", WarnFailedId);
                    return;
                }
                var fcc = FindFogColorChanger();
                if (fcc == null)
                {
                    Bound = false;
                    Log.Message("[RimExodus.Compat] fog color seam compat: inactive (FogColorChanger assembly not loaded); setting="
                        + SettingText() + " native=" + NativeActive());
                    return;
                }
                localRockFogType = fcc.GetType("FogColorChanger.LocalRockFog");
                fogMeshUpdateType = fcc.GetType("FogColorChanger.FogMeshUpdate");
                fogModType = fcc.GetType("FogColorChanger.FogColorChangerMod");
                settingsType = fcc.GetType("FogColorChanger.FogColorChangerSettings");
                paletteType = localRockFogType?.GetNestedType("Palette", BindingFlags.Public | BindingFlags.NonPublic);
                if (localRockFogType == null || fogMeshUpdateType == null || fogModType == null || settingsType == null
                    || paletteType == null)
                {
                    Bound = false;
                    Log.WarningOnce("[RimExodus.Compat] fog color seam compat: absent (FogColorChanger types missing: "
                        + "LocalRockFog=" + (localRockFogType != null) + " FogMeshUpdate=" + (fogMeshUpdateType != null)
                        + " FogColorChangerMod=" + (fogModType != null) + " FogColorChangerSettings=" + (settingsType != null)
                        + " Palette=" + (paletteType != null) + "); inactive.", WarnTypeId);
                    return;
                }
                recolorMethod = AccessTools.Method(fogMeshUpdateType, "Recolor", new[] { typeof(SectionLayer_FogOfWar), paletteType });
                prepareMethod = AccessTools.Method(localRockFogType, "Prepare", new[] { typeof(Map), settingsType });
                drawerSectionsField = AccessTools.Field(typeof(MapDrawer), "sections");
                settingsField = fogModType.GetField("settings", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                isActiveField = settingsType.GetField("IsActive", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                automaticRockField = settingsType.GetField("AutomaticRockColor", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                changedField = localRockFogType.GetField("Changed", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                paletteCellsField = paletteType.GetField("Cells", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                paletteWidthField = paletteType.GetField("Width", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                paletteHeightField = paletteType.GetField("Height", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (recolorMethod == null || prepareMethod == null || drawerSectionsField == null || settingsField == null
                    || isActiveField == null || automaticRockField == null || changedField == null
                    || paletteCellsField == null || paletteWidthField == null || paletteHeightField == null)
                {
                    Bound = false;
                    Log.WarningOnce("[RimExodus.Compat] fog color seam compat: absent (binding failed: Recolor="
                        + (recolorMethod != null) + " Prepare=" + (prepareMethod != null)
                        + " MapDrawer.sections=" + (drawerSectionsField != null)
                        + " settings=" + (settingsField != null) + " IsActive=" + (isActiveField != null)
                        + " AutomaticRockColor=" + (automaticRockField != null) + " Changed=" + (changedField != null)
                        + " PaletteFields=" + (paletteCellsField != null && paletteWidthField != null && paletteHeightField != null)
                        + "); inactive.", WarnBindId);
                    return;
                }

                prepareDelegate = CompilePrepare(prepareMethod, settingsType);
                paletteCellsGetter = CompileInstanceGetter<Color[]>(paletteCellsField);
                paletteWidthGetter = CompileInstanceGetter<int>(paletteWidthField);
                paletteHeightGetter = CompileInstanceGetter<int>(paletteHeightField);
                if (prepareDelegate == null || paletteCellsGetter == null || paletteWidthGetter == null || paletteHeightGetter == null)
                {
                    Bound = false;
                    Log.WarningOnce("[RimExodus.Compat] fog color seam compat: absent (palette delegate compile failed); inactive.", WarnBindId + 2);
                    return;
                }

                BindSettingsAccessors();

                changedHandler = OnFogChanged;
                try
                {
                    var current = changedField.GetValue(null) as Action<Map>;
                    changedField.SetValue(null, current == null ? changedHandler : (Action<Map>)Delegate.Combine(current, changedHandler));
                }
                catch (Exception error)
                {
                    Log.WarningOnce("[RimExodus.Compat] fog color seam compat: Changed hook failed; inactive: " + error.Message, WarnBindId + 1);
                    Bound = false;
                    return;
                }
                harmony.Patch(recolorMethod,
                    prefix: new HarmonyMethod(AccessTools.Method(typeof(FogColorSeamCompat), nameof(RecolorPrefix)))
                    {
                        priority = Priority.First
                    });
                Bound = true;
                initialDirtyPending = true;
                ResetRuntimeState();
                Log.Message("[RimExodus.Compat] fog color seam compat: bound (owner=RimExodus.WavesCompat, world-space multi-map blend band="
                    + WorldBlendBand + "); setting=" + SettingText() + " native=" + NativeActive());
            }
            catch (Exception error)
            {
                Bound = false;
                Log.WarningOnce("[RimExodus.Compat] fog color seam compat: failed to initialise; inactive: " + error.Message, WarnFailedId);
            }
        }

        private static void BindSettingsAccessors()
        {
            try
            {
                settingsGetter = CompileStaticGetter<object>(settingsField);
                settingsIsActiveGetter = CompileInstanceGetter<bool>(isActiveField);
                settingsAutoRockGetter = CompileInstanceGetter<bool>(automaticRockField);
                var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                settingsAutoSatGetter = CompileInstanceGetter<float>(settingsType.GetField("automaticSaturationMultiplier", flags));
                settingsAutoValueGetter = CompileInstanceGetter<float>(settingsType.GetField("automaticValueMultiplier", flags));
                settingsAutoBlurGetter = CompileInstanceGetter<int>(settingsType.GetField("automaticBlurRadius", flags));
                settingsAutoMultiGetter = CompileInstanceGetter<bool>(settingsType.GetField("automaticMultipleColors", flags));
                settingsRevealedOnlyGetter = CompileInstanceGetter<bool>(settingsType.GetField("automaticRevealedOnly", flags));
                settingsRockOnlyGetter = CompileInstanceGetter<bool>(settingsType.GetField("automaticRockOnly", flags));
                settingsBaseColorGetter = CompileInstanceColorGetter(
                    AccessTools.Method(settingsType, "GetUserBaseColor", Type.EmptyTypes));
                localRockSingleColorGetter = CompileStaticGetter<bool>(
                    localRockFogType?.GetField("SingleColor", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic));
            }
            catch { }
        }

        private static DynamicMethod NewDynamic(string name, Type returnType, Type[] args)
            => new DynamicMethod(name, returnType, args, typeof(FogColorSeamCompat).Module, true);

        private static Func<Map, object, object> CompilePrepare(MethodInfo method, Type settingsType)
        {
            if (method == null || settingsType == null) return null;
            var dm = NewDynamic("fogSeam_Prepare", typeof(object), new[] { typeof(Map), typeof(object) });
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Castclass, settingsType);
            il.Emit(OpCodes.Call, method);
            il.Emit(OpCodes.Ret);
            return (Func<Map, object, object>)dm.CreateDelegate(typeof(Func<Map, object, object>));
        }

        private static Func<object, T> CompileInstanceGetter<T>(FieldInfo field)
        {
            if (field == null) return null;
            var dm = NewDynamic("fogSeam_get_" + field.Name, typeof(T), new[] { typeof(object) });
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, field.DeclaringType);
            il.Emit(OpCodes.Ldfld, field);
            if (!typeof(T).IsValueType) il.Emit(OpCodes.Castclass, typeof(T));
            il.Emit(OpCodes.Ret);
            return (Func<object, T>)dm.CreateDelegate(typeof(Func<object, T>));
        }

        private static Func<T> CompileStaticGetter<T>(FieldInfo field)
        {
            if (field == null) return null;
            var dm = NewDynamic("fogSeam_static_get_" + field.Name, typeof(T), Type.EmptyTypes);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, field);
            if (!typeof(T).IsValueType) il.Emit(OpCodes.Castclass, typeof(T));
            il.Emit(OpCodes.Ret);
            return (Func<T>)dm.CreateDelegate(typeof(Func<T>));
        }

        private static Func<object, Color> CompileInstanceColorGetter(MethodInfo method)
        {
            if (method == null) return null;
            var dm = NewDynamic("fogSeam_call_" + method.Name, typeof(Color), new[] { typeof(object) });
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, method.DeclaringType);
            il.Emit(OpCodes.Call, method);
            il.Emit(OpCodes.Ret);
            return (Func<object, Color>)dm.CreateDelegate(typeof(Func<object, Color>));
        }

        private static object GetSettings()
        {
            try
            {
                if (settingsGetter != null) return settingsGetter();
                return settingsField != null ? settingsField.GetValue(null) : null;
            }
            catch { return null; }
        }

        private static object PreparePalette(Map map, object settings)
        {
            try
            {
                if (prepareDelegate != null) return prepareDelegate(map, settings);
                if (prepareMethod != null) return prepareMethod.Invoke(null, new object[] { map, settings });
            }
            catch { }
            return null;
        }

        private static bool TryReadPalette(object palette, out Color[] cells, out int width, out int height)
        {
            cells = null;
            width = 0;
            height = 0;
            if (palette == null) return false;
            try
            {
                cells = paletteCellsGetter != null ? paletteCellsGetter(palette) : paletteCellsField.GetValue(palette) as Color[];
                width = paletteWidthGetter != null ? paletteWidthGetter(palette) : (int)paletteWidthField.GetValue(palette);
                height = paletteHeightGetter != null ? paletteHeightGetter(palette) : (int)paletteHeightField.GetValue(palette);
                return cells != null && width > 0 && height > 0 && cells.Length >= width * height;
            }
            catch
            {
                cells = null;
                width = 0;
                height = 0;
                return false;
            }
        }

        private static string SettingText()
        {
            try { return WavesCompatMod.Settings != null && WavesCompatMod.Settings.fogColorSeamFix ? "true" : "false"; }
            catch { return "?"; }
        }

        private static bool NativeActive()
        {
            try { return RimExodus.SeamlessNativeRendering.Enabled; }
            catch { return false; }
        }

        private static bool SettingOn()
        {
            try { return WavesCompatMod.Settings != null && WavesCompatMod.Settings.fogColorSeamFix; }
            catch { return false; }
        }

        private static bool FogAutoActive()
        {
            try
            {
                var s = GetSettings();
                if (s == null) return false;
                var active = settingsIsActiveGetter != null ? settingsIsActiveGetter(s) : (bool)isActiveField.GetValue(s);
                var auto = settingsAutoRockGetter != null ? settingsAutoRockGetter(s) : (bool)automaticRockField.GetValue(s);
                return active && auto;
            }
            catch { return false; }
        }

        private static Assembly FindFogColorChanger()
        {
            try
            {
                foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (assembly == null) continue;
                    if (assembly.GetName().Name == "FogColorChanger") return assembly;
                }
            }
            catch { }
            return null;
        }

        private static Vector2 Origin(Map map)
        {
            try { return WaveSeamContext.OriginOf(map) ?? Vector2.zero; }
            catch { return Vector2.zero; }
        }

        // ================= 世界空间混合公式 =================

        /// <summary>
        /// 地图矩形 footprint 权重：本地 (x,z) 在图外 0；图内 d=到最近矩形边距离，d>=24 为 1，否则 smoothstep(d/24)。
        /// 地图矩形重叠区（典型 30–156 格）内多张图同时有权重，边缘权重→0，无硬切。
        /// </summary>
        internal static float FootprintWeight(float localX, float localZ, float sizeX, float sizeZ)
        {
            if (sizeX <= 0f || sizeZ <= 0f) return 0f;
            if (localX < 0f || localZ < 0f || localX > sizeX || localZ > sizeZ) return 0f;
            var d = Mathf.Min(Mathf.Min(localX, localZ), Mathf.Min(sizeX - localX, sizeZ - localZ));
            if (d <= 0f) return 0f;
            if (d >= WorldBlendBand) return 1f;
            var t = d / WorldBlendBand;
            return t * t * (3f - 2f * t);
        }

        /// <summary>
        /// 对一个世界坐标，按覆盖它的所有 candidate palette 做加权平均（权重=FootprintWeight，样本=各图本地坐标双线性）。
        /// 无任何覆盖（权重和≈0）时回退 ownIndex 的 palette（map 本地坐标；SamplePalette clamp 本图边缘），
        /// 绝不回退 focus/越界边缘黑。own palette 也缺失时返回 clear 并 usedFallback=true，由调用方保留原色。
        /// 离线探针直接调用；参数/候选数组由调用方复用，无每顶点分配。
        /// </summary>
        internal static Color SampleWorldBlend(BlendCandidate[] list, int count, int ownIdx, float worldX, float worldZ,
            out bool usedFallback, out int contributors)
        {
            usedFallback = false;
            contributors = 0;
            if (list == null || count <= 0) return Color.clear;
            var sum = 0f;
            var r = 0f;
            var g = 0f;
            var b = 0f;
            for (var i = 0; i < count; i++)
            {
                var c = list[i];
                if (c.Cells == null) continue;
                var lx = worldX - c.OriginX;
                var lz = worldZ - c.OriginY;
                var w = FootprintWeight(lx, lz, c.SizeX, c.SizeZ);
                if (w <= WeightEpsilon) continue;
                var col = SamplePalette(c.Cells, c.Width, c.Height, lx, lz);
                r += col.r * w;
                g += col.g * w;
                b += col.b * w;
                sum += w;
                contributors++;
            }
            if (sum > WeightEpsilon)
            {
                var inv = 1f / sum;
                return new Color(r * inv, g * inv, b * inv, 1f);
            }
            usedFallback = true;
            if (ownIdx >= 0 && ownIdx < count)
            {
                var own = list[ownIdx];
                if (own.Cells != null)
                {
                    var lx = worldX - own.OriginX;
                    var lz = worldZ - own.OriginY;
                    var col = SamplePalette(own.Cells, own.Width, own.Height, lx, lz);
                    col.a = 1f;
                    return col;
                }
            }
            // 本图 palette 缺失时退到第一个可用候选（候选顺序最近），仍不写黑。
            for (var i = 0; i < count; i++)
            {
                var c = list[i];
                if (c.Cells == null) continue;
                var col = SamplePalette(c.Cells, c.Width, c.Height, worldX - c.OriginX, worldZ - c.OriginY);
                col.a = 1f;
                return col;
            }
            return Color.clear;
        }

        /// <summary>与 FogColorChanger.LocalRockFog.Palette.Sample 完全一致的双线性采样（clamp 到该 palette 边缘）。</summary>
        internal static Color SamplePalette(Color[] cells, int width, int height, float x, float z)
        {
            var px = Mathf.Clamp(x - 0.5f, 0f, width - 1f);
            var pz = Mathf.Clamp(z - 0.5f, 0f, height - 1f);
            var x0 = Mathf.FloorToInt(px);
            var z0 = Mathf.FloorToInt(pz);
            var x1 = Math.Min(x0 + 1, width - 1);
            var z1 = Math.Min(z0 + 1, height - 1);
            var c00 = cells[x0 + z0 * width];
            var c10 = cells[x1 + z0 * width];
            var c01 = cells[x0 + z1 * width];
            var c11 = cells[x1 + z1 * width];
            var a = Color.Lerp(c00, c10, px - x0);
            var b = Color.Lerp(c01, c11, px - x0);
            return Color.Lerp(a, b, pz - z0);
        }

        // ================= 可见集 / 覆盖 / 缓存 =================

        private static bool IsFogEligibleMap(Map map)
        {
            try
            {
                if (map == null || map.Disposed) return false;
                if (map.IsPocketMap) return false;
                if (map.Parent is SpaceMapParent) return false;
                var tile = map.Tile;
                if (!tile.Valid) return false;
                var layer = tile.Layer;
                if (layer == null || !layer.IsRootSurface) return false;
                return true;
            }
            catch { return false; }
        }

        private static Map ResolveFrameHost(Game game)
        {
            Map host = null;
            try { host = MapRuntime.Current?.Rendering?.FrameHost; }
            catch { host = null; }
            if (host == null || host.Disposed)
            {
                try { host = game != null ? game.CurrentMap : null; }
                catch { host = null; }
            }
            return host;
        }

        private static int ComputeMapListSignature()
        {
            unchecked
            {
                var hash = 23;
                var maps = Find.Maps;
                if (maps == null) return 0;
                hash = hash * 31 + maps.Count;
                for (var i = 0; i < maps.Count; i++)
                {
                    var m = maps[i];
                    if (m == null) { hash = hash * 31 + 1; continue; }
                    hash = hash * 31 + m.uniqueID;
                    hash = hash * 31 + (m.Tile.Valid ? m.Tile.tileId : -1);
                    hash = hash * 31 + m.Size.x;
                    hash = hash * 31 + m.Size.z;
                    // 休眠/生成状态也纳入覆盖签名：PopulateNeighbors 会过滤休眠邻图，候选集随其变化；
                    // 状态变化按“地图覆盖变化”清缓存并重着色可见图（不是 focus 触发）。
                    bool dormant = false;
                    bool generating = false;
                    try { dormant = SeamlessDormancyManager.IsDormant(m); } catch { }
                    try { generating = IncrementalMapGenerator.IsGenerating(m); } catch { }
                    hash = hash * 31 + (dormant ? 1 : 0);
                    hash = hash * 31 + (generating ? 1 : 0);
                    // 不在此每帧调用 Origin(map)（WaveSeamContext.OriginOf 走反射 Invoke + 新 object[]）；
                    // RE 稳定原点契约下 origin 随地图/存档固定，地图列表变化/首次绑定/缓存构建时读取。
                }
                return hash;
            }
        }

        private static int ComputeVisibleSet(Game game, Map[] output)
        {
            var count = 0;
            var host = ResolveFrameHost(game);
            if (!IsFogEligibleMap(host)) return 0;
            output[count++] = host;
            try
            {
                neighborInfos.Clear();
                SeamlessTileGraph.PopulateNeighbors(host, neighborInfos);
                for (var i = 0; i < neighborInfos.Count && count < output.Length; i++)
                {
                    var nm = neighborInfos[i].map;
                    if (nm == null || nm.Disposed || ReferenceEquals(nm, host)) continue;
                    try
                    {
                        if (SeamlessDormancyManager.IsDormant(nm)) continue;
                        if (IncrementalMapGenerator.IsGenerating(nm)) continue;
                    }
                    catch { continue; }
                    if (!IsFogEligibleMap(nm)) continue;
                    try { if (nm.Tile.Layer != host.Tile.Layer) continue; }
                    catch { continue; }
                    if (!SeamlessViewProjection.TryProject(nm, Vector3.zero, host, out _)) continue;
                    output[count++] = nm;
                }
            }
            catch { }
            return count;
        }

        private static bool SameVisible(Map[] a, Map[] b, int count)
        {
            for (var i = 0; i < count; i++)
            {
                if (!ReferenceEquals(a[i], b[i])) return false;
            }
            return true;
        }

        private static bool EnsureVisibleSet()
        {
            if (visibleSetValid) return visibleCount > 0;
            var game = Current.Game;
            visibleCount = game != null ? ComputeVisibleSet(game, visibleMaps) : 0;
            visibleSetValid = true;
            return visibleCount > 0;
        }

        private static bool IsVisibleMap(Map map)
        {
            if (map == null) return false;
            for (var i = 0; i < visibleCount; i++)
            {
                if (ReferenceEquals(visibleMaps[i], map)) return true;
            }
            return false;
        }

        private static PaletteEntry GetPaletteEntry(Map map, object settings, object providedPalette)
        {
            if (map == null || map.Disposed || settings == null) return null;
            try
            {
                if (providedPalette != null)
                {
                    if (!TryReadPalette(providedPalette, out var cells, out var w, out var h)) return null;
                    if (paletteCache.TryGetValue(map, out var entry) && entry != null && entry.Cells != null)
                    {
                        entry.Map = map;
                        entry.Cells = cells;
                        entry.Width = w;
                        entry.Height = h;
                        // 复用缓存 origin/size（避免每个 section RecolorPrefix 都走 OriginOf 反射分配）。
                        if (entry.SizeX != map.Size.x || entry.SizeZ != map.Size.z)
                        {
                            entry.Origin = Origin(map);
                            entry.SizeX = map.Size.x;
                            entry.SizeZ = map.Size.z;
                        }
                        return entry;
                    }
                    entry = new PaletteEntry
                    {
                        Map = map,
                        Cells = cells,
                        Width = w,
                        Height = h,
                        Origin = Origin(map),
                        SizeX = map.Size.x,
                        SizeZ = map.Size.z
                    };
                    paletteCache[map] = entry;
                    return entry;
                }
                if (paletteCache.TryGetValue(map, out var cached) && cached != null && cached.Map != null && !cached.Map.Disposed
                    && cached.Cells != null)
                    return cached;

                var previousInPrepare = inPrepare;
                inPrepare = true;
                object palette;
                try { palette = PreparePalette(map, settings); }
                finally { inPrepare = previousInPrepare; }
                if (!TryReadPalette(palette, out var pcells, out var pw, out var ph))
                {
                    paletteCache.Remove(map);
                    return null;
                }
                if (!paletteCache.TryGetValue(map, out var fresh) || fresh == null)
                {
                    fresh = new PaletteEntry();
                }
                fresh.Map = map;
                fresh.Cells = pcells;
                fresh.Width = pw;
                fresh.Height = ph;
                fresh.Origin = Origin(map);
                fresh.SizeX = map.Size.x;
                fresh.SizeZ = map.Size.z;
                paletteCache[map] = fresh;
                return fresh;
            }
            catch { return null; }
        }

        private static BlendCandidate MakeCandidate(PaletteEntry entry)
        {
            return new BlendCandidate
            {
                Cells = entry.Cells,
                Width = entry.Width,
                Height = entry.Height,
                OriginX = entry.Origin.x,
                OriginY = entry.Origin.y,
                SizeX = entry.SizeX,
                SizeZ = entry.SizeZ
            };
        }

        /// <summary>
        /// 为目标地图构建「本图 + 直接邻图」候选集（按几何/地图关系，与 focus/可见集无关；直接邻图只 Prepare 一次并缓存）。
        /// 渲染覆盖目标六边形 footprint 的任何世界点只可能落在目标或目标直接邻图的矩形内（两跳图中心距>其矩形可达范围），
        /// 因而覆盖该点的图都在此候选集内；目标矩形内六边形外的边角（REF 裁剪不画）若被两跳图覆盖则回退 own。
        /// </summary>
        private static bool BuildCandidates(Map target, object providedOwnPalette, object settings)
        {
            candidateCount = 0;
            ownIndex = 0;
            var own = GetPaletteEntry(target, settings, providedOwnPalette);
            if (own == null) return false;
            candidates[0] = MakeCandidate(own);
            candidateCount = 1;
            try
            {
                neighborInfos.Clear();
                SeamlessTileGraph.PopulateNeighbors(target, neighborInfos);
                for (var i = 0; i < neighborInfos.Count && candidateCount < MaxBlendMaps; i++)
                {
                    var nm = neighborInfos[i].map;
                    if (nm == null || nm.Disposed || ReferenceEquals(nm, target)) continue;
                    var entry = GetPaletteEntry(nm, settings, null);
                    if (entry == null) continue;
                    candidates[candidateCount++] = MakeCandidate(entry);
                }
            }
            catch { }
            return candidateCount > 0;
        }

        // ================= 重着色 =================

        private static void RecolorLayerWorld(SectionLayer layer, float targetOriginX, float targetOriginZ)
        {
            var meshes = layer != null ? layer.subMeshes : null;
            if (meshes == null) return;
            for (var m = 0; m < meshes.Count; m++)
            {
                var mesh = meshes[m];
                if (mesh == null || mesh.disabled || mesh.mesh == null) continue;
                if (!ReferenceEquals(mesh.material, MatBases.FogOfWar)) continue;
                var verts = mesh.verts;
                var colors = mesh.colors;
                if (verts == null || colors == null) continue;
                var count = Math.Min(colors.Count, verts.Count);
                for (var i = 0; i < count; i++)
                {
                    var alpha = colors[i].a;
                    var v = verts[i];
                    var color = SampleWorldBlend(candidates, candidateCount, ownIndex,
                        v.x + targetOriginX, v.z + targetOriginZ, out _, out _);
                    var value = (Color32)color;
                    value.a = alpha;
                    colors[i] = value;
                }
                mesh.mesh.SetColors(colors);
            }
        }

        private static bool RecolorMapLayerWorld(Map map, SectionLayer layer, object ownPalette, object settings)
        {
            if (map == null || map.Disposed || layer == null) return false;
            if (!BuildCandidates(map, ownPalette, settings)) return false;
            RecolorLayerWorld(layer, candidates[ownIndex].OriginX, candidates[ownIndex].OriginY);
            return true;
        }

        private static bool RecolorMapWorld(Map map, object settings, ref int layerCount, ref int sectionCount)
        {
            try
            {
                if (map == null || map.Disposed || map.mapDrawer == null) return false;
                if (!BuildCandidates(map, null, settings)) return false;
                var sections = drawerSectionsField.GetValue(map.mapDrawer) as Section[,];
                if (sections == null) return false;
                var omX = candidates[ownIndex].OriginX;
                var omZ = candidates[ownIndex].OriginY;
                var len0 = sections.GetLength(0);
                var len1 = sections.GetLength(1);
                for (var i = 0; i < len0; i++)
                {
                    for (var j = 0; j < len1; j++)
                    {
                        var sec = sections[i, j];
                        if (sec == null) continue;
                        sectionCount++;
                        var layer = sec.GetLayer(typeof(SectionLayer_FogOfWar)) as SectionLayer_FogOfWar;
                        if (layer == null) continue;
                        RecolorLayerWorld(layer, omX, omZ);
                        layerCount++;
                    }
                }
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// 对当前可见地图（true frame host + 直接邻图）重着色现有 fog 层。forceAll=false 时跳过已 clean 的图；
        /// 换焦点只让进入可见集且尚未 clean 的图被处理，不重着色全图、不改变已 clean 图的颜色（候选集/缓存不变）。
        /// </summary>
        private static void RecolorVisibleFogLayersCore(bool forceAll, bool log)
        {
            try
            {
                if (!Bound) return;
                if (!SettingOn() || !NativeActive() || !FogAutoActive()) return;
                var game = Current.Game;
                if (game == null) return;
                if (!EnsureVisibleSet()) return;
                var settings = GetSettings();
                if (settings == null) return;
                if (recoloring) return;
                recoloring = true;
                try
                {
                    var maps = 0;
                    var layers = 0;
                    var sections = 0;
                    for (var i = 0; i < visibleCount; i++)
                    {
                        var map = visibleMaps[i];
                        if (map == null || map.Disposed) continue;
                        if (!forceAll && cleanMaps.Contains(map)) continue;
                        if (!RecolorMapWorld(map, settings, ref layers, ref sections)) continue;
                        cleanMaps.Add(map);
                        maps++;
                    }
                    if (maps > 0 && log)
                    {
                        Log.Message("[RimExodus.Compat] fog color seam compat: world-blend recoloured existing fog (maps="
                            + maps + " layers=" + layers + " sections=" + sections + " visible=" + visibleCount
                            + " palettes=" + paletteCache.Count + " clean=" + cleanMaps.Count + ")");
                    }
                }
                finally
                {
                    recoloring = false;
                }
            }
            catch { }
        }

        internal static void RecolorExistingFogLayers()
        {
            RecolorVisibleFogLayersCore(true, true);
        }

        /// <summary>初始 / settings 变化 / 覆盖变化 / 从关到开 / game 变化时清缓存并清 clean。</summary>
        private static void ResetRuntimeState()
        {
            paletteCache.Clear();
            cleanMaps.Clear();
            visibleCount = 0;
            visibleSetValid = false;
            mapListInitialized = false;
            pendingRecolor = false;
            settingsSignatureInitialized = false;
        }

        private static int ComputeSettingsSignature(object settings)
        {
            unchecked
            {
                if (settings == null) return 0;
                var hash = 17;
                if (settingsAutoSatGetter != null) hash = hash * 31 + BitConverter.SingleToInt32Bits(settingsAutoSatGetter(settings));
                if (settingsAutoValueGetter != null) hash = hash * 31 + BitConverter.SingleToInt32Bits(settingsAutoValueGetter(settings));
                if (settingsAutoBlurGetter != null) hash = hash * 31 + settingsAutoBlurGetter(settings);
                if (settingsAutoMultiGetter != null) hash = hash * 31 + (settingsAutoMultiGetter(settings) ? 1 : 0);
                if (settingsRevealedOnlyGetter != null) hash = hash * 31 + (settingsRevealedOnlyGetter(settings) ? 1 : 0);
                if (settingsRockOnlyGetter != null) hash = hash * 31 + (settingsRockOnlyGetter(settings) ? 1 : 0);
                if (settingsBaseColorGetter != null)
                {
                    var c = settingsBaseColorGetter(settings);
                    hash = hash * 31 + BitConverter.SingleToInt32Bits(c.r);
                    hash = hash * 31 + BitConverter.SingleToInt32Bits(c.g);
                    hash = hash * 31 + BitConverter.SingleToInt32Bits(c.b);
                }
                if (localRockSingleColorGetter != null) hash = hash * 31 + (localRockSingleColorGetter() ? 1 : 0);
                return hash;
            }
        }

        /// <summary>
        /// 每帧（WeatherCompatBootstrap.GameUpdatePlayPrefix）轮询：
        ///   - 门控关（setting/native/FogAuto/setting 关）→ 清缓存/可见集，零行为；
        ///   - 初始/首次启用、game/map 列表/settings 变化、pendingChanged → 清 cache/clean 并重着色可见集；
        ///   - 换聚焦/可见集变化 → 不清缓存；只对进入可见集且未 clean 的图按 world blend 补一次（已 clean 图不动）。
        /// </summary>
        internal static void PollFocus()
        {
            try
            {
                if (!Installed || !Bound) return;
                var game = Current.Game;
                var settings = GetSettings();
                var fixOn = SettingOn() && NativeActive() && FogAutoActive();
                if (!fixOn || game == null)
                {
                    if (lastFixOn || visibleSetValid || paletteCache.Count > 0 || cleanMaps.Count > 0 || pendingRecolor)
                        ResetRuntimeState();
                    lastFixOn = false;
                    lastFocus = game != null ? game.CurrentMap : null;
                    return;
                }

                var gameChanged = !ReferenceEquals(game, lastGame);
                if (gameChanged) lastGame = game;
                var mapSig = ComputeMapListSignature();
                var mapListChanged = !mapListInitialized || mapSig != lastMapListSignature;
                if (mapListChanged)
                {
                    lastMapListSignature = mapSig;
                    mapListInitialized = true;
                }
                if (gameChanged || mapListChanged)
                {
                    paletteCache.Clear();
                    cleanMaps.Clear();
                    pendingRecolor = false;
                }

                var newCount = ComputeVisibleSet(game, scratchVisibleMaps);
                var visibleChanged = !visibleSetValid || newCount != visibleCount
                    || !SameVisible(scratchVisibleMaps, visibleMaps, newCount);
                for (var i = 0; i < newCount; i++) visibleMaps[i] = scratchVisibleMaps[i];
                visibleCount = newCount;
                visibleSetValid = true;

                var settingsChanged = false;
                if (settings != null)
                {
                    var sig = ComputeSettingsSignature(settings);
                    if (!settingsSignatureInitialized)
                    {
                        settingsSignatureInitialized = true;
                        lastSettingsSignature = sig;
                    }
                    else if (sig != lastSettingsSignature)
                    {
                        lastSettingsSignature = sig;
                        settingsChanged = true;
                    }
                }
                if (settingsChanged)
                {
                    paletteCache.Clear();
                    cleanMaps.Clear();
                }

                var fixTransition = !lastFixOn;
                lastFixOn = true;
                var initialNow = false;
                if (initialDirtyPending && newCount > 0)
                {
                    initialDirtyPending = false;
                    initialNow = true;
                    cleanMaps.Clear();
                }
                var pendingNow = pendingRecolor;
                if (pendingNow)
                {
                    pendingRecolor = false;
                    cleanMaps.Clear();
                }
                var anyVisibleDirty = false;
                for (var i = 0; i < newCount; i++)
                {
                    if (!cleanMaps.Contains(visibleMaps[i]))
                    {
                        anyVisibleDirty = true;
                        break;
                    }
                }
                var forceAll = gameChanged || mapListChanged || settingsChanged || fixTransition || initialNow || pendingNow;
                if (newCount > 0 && (forceAll || visibleChanged || anyVisibleDirty))
                    RecolorVisibleFogLayersCore(forceAll, forceAll || visibleChanged || anyVisibleDirty);
                lastFocus = game.CurrentMap;
            }
            catch { }
        }

        /// <summary>任一 map 的 LocalRockFog palette 变化：失效该图 palette、清 clean；在 Prepare 重入期间延迟到下一帧。</summary>
        private static void OnFogChanged(Map map)
        {
            try
            {
                if (!Installed || !Bound) return;
                if (map != null) paletteCache.Remove(map);
                if (!SettingOn() || !NativeActive() || !FogAutoActive()) return;
                cleanMaps.Clear();
                if (inPrepare || recoloring)
                {
                    pendingRecolor = true;
                    return;
                }
                RecolorVisibleFogLayersCore(true, true);
            }
            catch { }
        }

        /// <summary>
        /// Prefix on FogColorChanger.FogMeshUpdate.Recolor(SectionLayer_FogOfWar, Palette)。
        /// 仅对当前可见/可渲染图生效（非可见图直接放行原方法，避免加载期给全地图 prepare）；
        /// 不区分 focus；用本图 palette 参数 + 直接邻图 palette 做世界空间混合。
        /// </summary>
        internal static bool RecolorPrefix(object[] __args)
        {
            try
            {
                if (!Bound) return true;
                if (__args == null || __args.Length < 2) return true;
                var layer = __args[0] as SectionLayer_FogOfWar;
                if (layer == null) return true;
                if (!SettingOn() || !NativeActive() || !FogAutoActive()) return true;
                var section = SectionRef(layer);
                var map = section != null ? section.map : null;
                var game = Current.Game;
                if (map == null || map.Disposed || game == null) return true;
                var settings = GetSettings();
                if (settings == null) return true;
                if (!EnsureVisibleSet() || !IsVisibleMap(map))
                {
                    // 非可见图的 fog 若被重建，原方法用本图 palette 写回；该图不再 clean，进入可见集时补 blend。
                    cleanMaps.Remove(map);
                    return true;
                }
                if (!RecolorMapLayerWorld(map, layer, __args[1], settings))
                {
                    cleanMaps.Remove(map);
                    return true;
                }
                return false;
            }
            catch
            {
                // 出错时回退原 Recolor（用本图自己的 palette 覆盖），绝不崩溃/写黑。
                return true;
            }
        }
    }
}
