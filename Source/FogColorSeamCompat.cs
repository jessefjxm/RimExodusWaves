using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// FogColorChanger 自动岩石雾色的跨图接缝连续修复（bug222，2026-12-16，由 WavesCompat 软依赖承接）。
    ///
    /// 根因：FogColorChanger 自动雾色按“每图本地坐标 + 该图自己的 LocalRockFog palette”给
    /// SectionLayer_FogOfWar 顶点上色；RE native 多图渲染同时画当前图与邻图 fog 层，RE FogSeamAlign 又把共享格
    /// 雾 bit OR 进邻图 fog mesh，于是重叠区同一世界格在两张图上分别按各自的 palette 上色，在邻图 section
    /// 边界形成竖直硬边（bug222）。
    ///
    /// 修复：Harmony Prefix 接管 FogColorChanger.FogMeshUpdate.Recolor(SectionLayer_FogOfWar, Palette)：
    ///   - 仅在 fogColorSeamFix=true、RE native 邻图渲染 active、FogColorChanger 自动模式（IsActive &&
    ///     AutomaticRockColor）且存在真实聚焦图 Current.Game.CurrentMap 时生效（legacy/Fog 缺失/设置关零行为）；
    ///   - 聚焦图自己的 section 放行原方法（画面零改动）；
    ///   - task-49/bug233：邻图 section 采用**混合 palette**：顶点世界坐标 =
    ///     (v.x + origin(map).x - origin(focus).x, v.z + origin(map).y - origin(focus).y) 落在 **focus 地图 footprint**
    ///     （focus 本地 [0,map.Size.x]×[0,map.Size.z]）内 → focus palette（保持接缝连续）；落在 focus 地图外 →
    ///     该 fog section 所属地图自己的 palette（RecolorPrefix 的 palette 参数 / RecolorExisting 用 Prepare(map) 按需），
    ///     不再把 focus palette 越界 clamp 到边缘（暗/黑）；保留原 alpha；只处理 material == MatBases.FogOfWar 的子网格；
    ///   - task-26（消除初始整图重生成 8–9s 卡顿）：**不再调用 FogMeshUpdate.MarkDirty 标脏任何地图**。
    ///     首次绑定、切换聚焦图、聚焦 palette 变化（LocalRockFog.Changed）、设置从关到开时，直接调用
    ///     RecolorExistingFogLayers() 重着色**现有** fog 层 mesh（遍历 Find.Maps 的 MapDrawer.sections →
    ///     Section.GetLayer(typeof(SectionLayer_FogOfWar))，包含 focus 自身 originDelta=0），不重建 section；
    ///     后续 section 重建仍由 RecolorPrefix 处理；
    ///   - 任何反射目标缺失/异常：只 WarningOnce/回退原方法，绝不破坏游戏。
    ///
    /// 绑定延迟到 WeatherCompatBootstrap 首次 Game.UpdatePlay（构造期不解析 FogColorChanger 类型）。
    /// </summary>
    internal static class FogColorSeamCompat
    {
        private const int WarnTypeId = 8341720;
        private const int WarnBindId = 8341721;
        private const int WarnFailedId = 8341722;

        internal static bool Installed { get; private set; }
        internal static bool Bound { get; private set; }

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

        private static readonly AccessTools.FieldRef<SectionLayer, Section> SectionRef =
            AccessTools.FieldRefAccess<SectionLayer, Section>("section");

        private static bool inPrepare;
        private static bool pendingOtherDirty;
        private static Map lastFocus;
        private static Game lastFocusGame;
        private static bool focusInitialized;
        private static bool lastFixOn;
        // 绑定发生在地图加载/section 首次 Regenerate 之后：首次拿到 game/focus 且生效时，直接重着色已加载的
        // fog 层现有 mesh 一次（RecolorExistingFogLayers，不标脏/不重建）；之后由 Changed/焦点切换驱动。
        // 条件暂不满足时保留 pending。
        private static bool initialDirtyPending;

        internal static string StatusSummary()
        {
            return "fogSeamInstalled=" + Installed + " fogSeamBound=" + Bound
                + " fogSeamSetting=" + SettingText() + " fogSeamFocus=" + (lastFocus != null ? lastFocus.uniqueID : -1);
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
                Log.Message("[RimExodus.Compat] fog color seam compat: bound (owner=RimExodus.WavesCompat, focus palette authoritative); setting="
                    + SettingText() + " native=" + NativeActive());
            }
            catch (Exception error)
            {
                Bound = false;
                Log.WarningOnce("[RimExodus.Compat] fog color seam compat: failed to initialise; inactive: " + error.Message, WarnFailedId);
            }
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

        private static bool FogAutoActive()
        {
            try
            {
                if (settingsField == null || isActiveField == null || automaticRockField == null) return false;
                var s = settingsField.GetValue(null);
                if (s == null) return false;
                return (bool)isActiveField.GetValue(s) && (bool)automaticRockField.GetValue(s);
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

        /// <summary>
        /// Prefix on FogColorChanger.FogMeshUpdate.Recolor(SectionLayer_FogOfWar, Palette)。
        /// 用 __args 避免依赖参数名；邻图 section 用混合 palette（focus 地图 footprint 内 focus palette，外部本图 palette）
        /// 重着色并跳过原方法；聚焦图自身放行原方法。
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
                var focus = game != null ? game.CurrentMap : null;
                if (map == null || map.Disposed || focus == null || focus.Disposed) return true;
                if (ReferenceEquals(map, focus)) return true; // 聚焦图自己的雾保持原路径，画面零改动
                var settings = settingsField.GetValue(null);
                if (settings == null) return true;

                Color[] cells;
                int width, height;
                inPrepare = true;
                pendingOtherDirty = false;
                try
                {
                    var palette = PreparePalette(focus, settings);
                    if (!TryReadPalette(palette, out cells, out width, out height)) return true;
                }
                finally
                {
                    inPrepare = false;
                    if (pendingOtherDirty)
                    {
                        // Prepare(focus) 触发了 Changed(focus)：本 prefix 内不能递归重着色，Prepare 结束后直接重着色现有 fog 层。
                        pendingOtherDirty = false;
                        try { RecolorExistingFogLayers(); }
                        catch { }
                    }
                }
                // bug233：本图 palette = 原 Recolor 的 palette 参数（_args[1]），不每 section 重建；缺失时回退原方法。
                if (!TryReadPalette(__args[1], out var ownCells, out var ownWidth, out var ownHeight)) return true;
                var focusSizeX = focus.Size.x;
                var focusSizeZ = focus.Size.z;
                if (focusSizeX <= 0 || focusSizeZ <= 0) return true;

                var om = Origin(map);
                var of = Origin(focus);
                RecolorLayer(layer, cells, width, height, focusSizeX, focusSizeZ,
                    ownCells, ownWidth, ownHeight, om.x - of.x, om.y - of.y);
                return false;
            }
            catch
            {
                // 出错时回退原 Recolor（用邻图自己的 palette 重新覆盖所有 fog 子网格颜色），绝不崩溃/白雾。
                return true;
            }
        }

        private static bool SettingOn()
        {
            try { return WavesCompatMod.Settings != null && WavesCompatMod.Settings.fogColorSeamFix; }
            catch { return false; }
        }

        private static void RecolorLayer(SectionLayer layer,
            Color[] focusCells, int focusWidth, int focusHeight, float focusSizeX, float focusSizeZ,
            Color[] ownCells, int ownWidth, int ownHeight, float dx, float dz)
        {
            var meshes = layer.subMeshes;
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
                    var color = SampleHybrid(focusCells, focusWidth, focusHeight, focusSizeX, focusSizeZ,
                        ownCells, ownWidth, ownHeight, v.x, v.z, dx, dz, out _);
                    var value = (Color32)color;
                    value.a = alpha;
                    colors[i] = value;
                }
                mesh.mesh.SetColors(colors);
            }
        }

        /// <summary>
        /// task-26：直接重着色**现有** fog 层 mesh（不标脏、不重建 section、不调用 MarkDirty）。
        /// 遍历 Find.Maps（包括 focus 自身；focus 的 originDelta=0）：通过 MapDrawer.sections 取每个 Section，
        /// 用 Section.GetLayer(typeof(SectionLayer_FogOfWar)) 取 fog 层，再用与 RecolorPrefix 完全相同的
        /// RecolorLayer（只处理 MatBases.FogOfWar 子网格、focus footprint 内 focus palette / 外部本图 palette、保留 alpha、SetColors）。
        /// 触发：首次绑定、焦点切换、focus palette Changed、fogColorSeamFix 从关到开。
        /// 异常 catch 保留原 mesh 色；不修改任何 dirtyFlags。
        /// </summary>
        internal static void RecolorExistingFogLayers()
        {
            try
            {
                if (!Bound) return;
                if (!SettingOn() || !NativeActive() || !FogAutoActive()) return;
                var game = Current.Game;
                var focus = game != null ? game.CurrentMap : null;
                if (focus == null || focus.Disposed) return;
                if (drawerSectionsField == null) return;
                var settings = settingsField.GetValue(null);
                if (settings == null) return;

                Color[] cells;
                int width, height;
                inPrepare = true;
                pendingOtherDirty = false;
                try
                {
                    var palette = PreparePalette(focus, settings);
                    if (!TryReadPalette(palette, out cells, out width, out height)) return;
                }
                finally
                {
                    inPrepare = false;
                    pendingOtherDirty = false; // 本次已用最新 palette 重着色全部现有层，不再需要延迟动作
                }
                var focusSizeX = focus.Size.x;
                var focusSizeZ = focus.Size.z;
                if (focusSizeX <= 0 || focusSizeZ <= 0) return;
                var maps = Find.Maps;
                if (maps == null) return;
                var mapCount = 0;
                var layerCount = 0;
                var sectionCount = 0;
                var focusSeen = false;
                for (var i = 0; i < maps.Count; i++)
                {
                    var map = maps[i];
                    if (map == null || map.Disposed || map.mapDrawer == null) continue;
                    if (ReferenceEquals(map, focus)) focusSeen = true;
                    RecolorMapFogLayers(map, focus, cells, width, height, focusSizeX, focusSizeZ, settings,
                        ref mapCount, ref layerCount, ref sectionCount);
                }
                if (!focusSeen && !focus.Disposed && focus.mapDrawer != null)
                    RecolorMapFogLayers(focus, focus, cells, width, height, focusSizeX, focusSizeZ, settings,
                        ref mapCount, ref layerCount, ref sectionCount);
                if (layerCount > 0)
                {
                    Log.Message("[RimExodus.Compat] fog color seam compat: recoloured existing fog meshes (maps="
                        + mapCount + " layers=" + layerCount + " sections=" + sectionCount + ")");
                }
            }
            catch
            {
                // 直接重着色失败时保留原 mesh 颜色，绝不崩溃；后续 section 重建仍由 RecolorPrefix 处理。
            }
        }

        private static void RecolorMapFogLayers(Map map, Map focus,
            Color[] focusCells, int focusWidth, int focusHeight, float focusSizeX, float focusSizeZ, object settings,
            ref int mapCount, ref int layerCount, ref int sectionCount)
        {
            try
            {
                if (map == null || map.Disposed || map.mapDrawer == null) return;
                Color[] ownCells;
                int ownWidth, ownHeight;
                if (ReferenceEquals(map, focus))
                {
                    ownCells = focusCells;
                    ownWidth = focusWidth;
                    ownHeight = focusHeight;
                }
                else
                {
                    // bug233：focus 地图外必须用该图自己的 palette；FogColorChanger.Prepare 内部按图缓存，
                    // 此处仅在初始/焦点切换/Changed/设置开启时按需取一次（不每帧重建）。
                    // 临时置 inPrepare，防止 Prepare 触发 Changed(focus) 时递归重着色。
                    var previousInPrepare = inPrepare;
                    inPrepare = true;
                    object ownPalette;
                    try { ownPalette = PreparePalette(map, settings); }
                    finally { inPrepare = previousInPrepare; }
                    if (!TryReadPalette(ownPalette, out ownCells, out ownWidth, out ownHeight)) return;
                }
                var sections = drawerSectionsField.GetValue(map.mapDrawer) as Section[,];
                if (sections == null) return;
                mapCount++;
                var om = Origin(map);
                var of = Origin(focus);
                var dx = om.x - of.x;
                var dz = om.y - of.y;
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
                        RecolorLayer(layer, focusCells, focusWidth, focusHeight, focusSizeX, focusSizeZ,
                            ownCells, ownWidth, ownHeight, dx, dz);
                        layerCount++;
                    }
                }
            }
            catch { }
        }

        /// <summary>bug233：focus 地图 footprint = focus 本地坐标 [0, map.Size.x]×[0, map.Size.z]。</summary>
        internal static bool InsideFocusFootprint(float focusX, float focusZ, float focusSizeX, float focusSizeZ)
        {
            return focusX >= 0f && focusX <= focusSizeX && focusZ >= 0f && focusZ <= focusSizeZ;
        }

        /// <summary>
        /// bug233：按 world 顶点相对 focus 的坐标选 palette；focus 地图 footprint 内用 focus palette（接缝连续），
        /// 地图外用该 fog section 所属图自己的 palette（本图 local v.x/v.z，避免 focus palette 越界 clamp 黑）。
        /// 离线探针直接复用。
        /// </summary>
        internal static Color SampleHybrid(Color[] focusCells, int focusWidth, int focusHeight, float focusSizeX, float focusSizeZ,
            Color[] ownCells, int ownWidth, int ownHeight, float mapX, float mapZ, float dx, float dz, out bool usedFocus)
        {
            var fx = mapX + dx;
            var fz = mapZ + dz;
            if (InsideFocusFootprint(fx, fz, focusSizeX, focusSizeZ))
            {
                usedFocus = true;
                return SamplePalette(focusCells, focusWidth, focusHeight, fx, fz);
            }
            usedFocus = false;
            return SamplePalette(ownCells, ownWidth, ownHeight, mapX, mapZ);
        }

        /// <summary>与 FogColorChanger.LocalRockFog.Palette.Sample 完全一致的双线性采样（供离线探针对照）。</summary>
        internal static Color SamplePalette(Color[] cells, int width, int height, float x, float z)
        {
            var nx = Mathf.Clamp(x - 0.5f, 0f, width - 1f);
            var nz = Mathf.Clamp(z - 0.5f, 0f, height - 1f);
            var x0 = Mathf.FloorToInt(nx);
            var z0 = Mathf.FloorToInt(nz);
            var x1 = Math.Min(x0 + 1, width - 1);
            var z1 = Math.Min(z0 + 1, height - 1);
            var a = Color.Lerp(cells[x0 + z0 * width], cells[x1 + z0 * width], nx - x0);
            var b = Color.Lerp(cells[x0 + z1 * width], cells[x1 + z1 * width], nx - x0);
            return Color.Lerp(a, b, nz - z0);
        }

        private static void OnFogChanged(Map map)
        {
            try
            {
                if (!Bound) return;
                var focus = Current.Game != null ? Current.Game.CurrentMap : null;
                if (map == null || focus == null || !ReferenceEquals(map, focus)) return;
                if (!SettingOn() || !NativeActive() || !FogAutoActive()) return;
                if (inPrepare)
                {
                    pendingOtherDirty = true;
                    return;
                }
                // task-26：不再标脏任何地图；直接重着色所有现有 fog 层 mesh（focus palette 已变化）。
                RecolorExistingFogLayers();
            }
            catch { }
        }

        /// <summary>
        /// 每帧由 WeatherCompatBootstrap 的 Game.UpdatePlay 前缀调用：仅比较真实聚焦图 Current.Game.CurrentMap；
        /// 聚焦图变化或接缝修复开关从关到开时，直接重着色现有 fog 层 mesh（不标脏、不重建 section）。
        /// </summary>
        internal static void PollFocus()
        {
            try
            {
                if (!Installed || !Bound) return;
                var game = Current.Game;
                var focus = game != null ? game.CurrentMap : null;
                var fixOn = SettingOn() && NativeActive() && FogAutoActive();
                var maps = Find.Maps;
                if (!ReferenceEquals(game, lastFocusGame))
                {
                    lastFocusGame = game;
                    lastFocus = focus;
                    focusInitialized = true;
                    lastFixOn = fixOn;
                }
                else if (!focusInitialized)
                {
                    lastFocus = focus;
                    focusInitialized = true;
                    lastFixOn = fixOn;
                }
                else
                {
                    if (!ReferenceEquals(focus, lastFocus))
                    {
                        lastFocus = focus;
                        if (focus != null && fixOn) RecolorExistingFogLayers();
                    }
                    if (fixOn && !lastFixOn)
                        RecolorExistingFogLayers();
                    lastFixOn = fixOn;
                }
                // 首次绑定后（首次拿到 game/focus 且生效、已有地图）直接重着色已加载的 fog 层现有 mesh 一次（不标脏）。
                if (initialDirtyPending && focus != null && fixOn && maps != null && maps.Count > 0)
                {
                    initialDirtyPending = false;
                    RecolorExistingFogLayers();
                }
            }
            catch { }
        }
    }
}
