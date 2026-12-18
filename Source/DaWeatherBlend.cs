using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimExodus;
using RimExodus.Maps;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// bug232-weather A2-DA：Dynamic Atmosphere 逐图大气呈现（cloud / darkness / haze / precip）共享
    /// （task-47；render-only，软反射，不改 DA 源码/模拟/存档；默认开，反门控 %TEMP%\rex-da-weather-blend-off）。
    ///
    /// 背景：bug232 的图1 硬边探针确认为 DA `MapComponent_Atmosphere.Draw()` 逐图读取自己的
    /// `MapVisualState`（cloudCover/cloudDarkness/haze/hazeTint/precip）画 wholeMapPlane；host map29
    /// `Overcast/Clear` 与邻图 map26 `Fog/SnowHard` 的 DA 状态不同。Borderless SkyOverlay 层不可行
    /// （Fog/SnowHard 被 DA 换成 no-op DA_NullOverlay；WR 另有自定义雪 overlay）。
    ///
    /// 方案：在 DA `Draw()` 的 Prefix 把组件私有 `state`（readonly 字段，编译期 DynamicMethod stfld）
    /// 临时指向我们的 `MapVisualState` 混合对象，Draw 返回后 Postfix/Finalizer 立即还原；
    /// 目标值按**相机 24 格权重**混合 host + 参与邻居的 DA 展示字段（cloudCover/cloudDarkness/haze/
    /// hazeTint/precip；events 不共享，仍用当前图原 events 列表），2.0s 指数缓动（tau=2s，dt clamp 0.25）。
    /// DA Draw 每 6 帧在内部调 `Resolve()` 重建 `state`；Resolve 的 Prefix/Postfix 在 swap 期间临时把
    /// state 换回原对象让 Resolve 写原对象，Resolve 后再换回 blend 并重写展示字段，保证既共享呈现又不丢
    /// 原图 Resolve 结果（原 state 始终由 DA 自己维护）。
    ///
    /// 门控/边界：
    /// - DA 类型/字段/方法缺失或签名不符：软绑定失败 → Bound=false，原版 DA（fail-open）。
    /// - legacy / native off（RE SeamlessNativeRendering 关闭）、Borderless 总开关关/缺失、EH 激活、
    ///   当前非 Playing/正在长事件/非 DrawingMap、无 native MapRenderScope 或 scope 不是当前 map、
    ///   当前 map 或 host 无效/非根地表图（pocket/Space/非根层/disableSkyLighting/无 SkyManager）→ 不 swap。
    /// - 反门控 `%TEMP%\rex-da-weather-blend-off`（30 帧节流）；off 时零 swap，恢复时 snap。
    /// - 不碰 DA 材质/模拟/存档字段；不新增 draw call；无每帧分配/反射 Invoke/IO（字段用编译 delegate）；
    ///   不修改 DaCloudCompat / DaCloudGlobal 的云影/风门控与语义；`daGlobalCloud`/`rex-da-global-cloud-off`
    ///   保持原行为（A2-DA 独立于它们，仅共享 DA 展示 state）。
    ///
    /// bug235（世界空间 haze）：haze/hazeTint 不再参与上述相机权重混合（target/eased 的 haze 仅保留作探针诊断）。
    /// 接管可用时（DA_Shaders.MapHaze + MapBundleLoaded + DA settings.mapHaze，软反射）把 blendState.haze 置 0
    /// 抑制原生整图 uniform haze，由 DaHazeWorld 在 EndDraw 同一 MapRenderScope 内按每图 own state 自绘，并在
    /// 本图 own haze 高于邻图的边界绘制 24 格渐变带；接管不可用时退回 blendState.haze = 每图 own haze
    /// （DA 原路径按 own state 画，世界空间、不黑不消失）。cloud/dark 的现有混合与 2s 缓动保持不变。
    /// bug236（世界空间 precip/ripple）：blendState.precip 永远不再写相机混合值——接管可用时写本图 own 层的
    /// 零强度占位（保留 DA Draw 的 roofMask/MapCloudField 路径），由 DaHazeWorld.DrawPrecip 按每图 own precip
    /// 层自绘（MapPrecip/MapRipples + 24 格渐变带）；接管不可用时写本图 own precip 真实强度，DA 原生按图 own 绘制。
    ///
    /// 覆盖范围：DA Atmosphere 的 cloud/dark/haze/precip；不覆盖 WR 自己的天气 overlay（Ueberlagerung_* /
    /// Panner / Freiflaeche 雪层等仍按图绘制，可能留下硬边）与 DA events（闪电/极光等仍按图）。见报告。
    /// </summary>
    internal static class DaWeatherBlend
    {
        internal const string GateOffName = "rex-da-weather-blend-off";
        private const int GateCheckFrames = 30;
        internal const float TauSeconds = 2.0f;
        internal const float BlendBand = 24f;
        internal const float SnapEpsilon = 0.01f;
        internal const float MaxDeltaSeconds = 0.25f;
        private const int MaxPrecipKinds = 16;
        private static readonly Color HazeSuppressedTint = new Color(0f, 0f, 0f, 1f);
        private const string EndlessHorizonPackageId = "jongsh.endlesshorizon";

        // bug236：DA precip 单层快照（own state 读取；零分配到调用方复用数组）。
        internal struct PrecipLayerSnapshot
        {
            internal int kind;
            internal float intensity;
            internal Color color;
            internal float size;
            internal float speed;
        }
        private const string EndlessHorizonCompatTypeName = "RimExodus.SeamlessEndlessHorizonCompat";

        internal static bool Installed { get; private set; }
        internal static bool Bound { get; private set; }
        internal static bool DaTypeExists { get; private set; }
        internal static string BindFailure { get; private set; }

        private static bool loggedMissingTypes;
        private static bool loggedBindFailure;
        private static bool loggedRunError;

        // ---- DA 反射/编译访问器（Install 一次）----
        private static Type compType;
        private static Type stateType;
        private static Type precipElemType;
        private static FieldInfo stateField;
        private static FieldInfo cloudField;
        private static FieldInfo darkField;
        private static FieldInfo hazeField;
        private static FieldInfo hazeTintField;
        private static FieldInfo precipField;
        private static FieldInfo eventsField;
        private static FieldInfo precipKindField;
        private static FieldInfo precipIntensityField;
        private static FieldInfo precipColorField;
        private static FieldInfo precipSizeField;
        private static FieldInfo precipSpeedField;
        private static MethodInfo drawMethod;
        private static MethodInfo resolveMethod;
        private static MethodInfo ofMethod;
        private static MethodInfo precipClearMethod;
        private static MethodInfo precipAddMethod;
        private static MethodInfo precipCountMethod;
        private static MethodInfo precipItemMethod;
        private static MethodInfo offerPrecipMethod;

        private static Func<object, object> stateGetter;
        private static Action<object, object> stateSetter;
        private static Action<object> callResolve;
        private static Func<object, object> eventsGetter;
        private static Action<object, object> eventsSetter;
        private static Func<object, float> getCloud;
        private static Action<object, float> setCloud;
        private static Func<object, float> getDark;
        private static Action<object, float> setDark;
        private static Func<object, float> getHaze;
        private static Action<object, float> setHaze;
        private static Func<object, Color> getHazeTint;
        private static Action<object, Color> setHazeTint;
        private static Action<object> clearBlendPrecip;
        private static Action<object, int, float, Color, float, float> addBlendPrecip;
        private static Action<object, float> readPrecip;
        private static Func<Map, object> getComp;
        // bug236：own precip list 只读编译访问器（kind/intensity/color/size/speed，最多 2 层）。
        private static Func<object, int> precipCountGetter;
        private static Func<object, int, int> precipKindAt;
        private static Func<object, int, float> precipIntensityAt;
        private static Func<object, int, Color> precipColorAt;
        private static Func<object, int, float> precipSizeAt;
        private static Func<object, int, float> precipSpeedAt;

        private static object blendState;
        private static AccessTools.FieldRef<CameraDriver, Vector3> cameraRootPos;

        // ---- 条件/门控缓存 ----
        private static int conditionFrame = -1;
        private static bool conditionOk;
        private static int gateCheckedFrame = -99999;
        private static bool gateOff;
        private static bool gateWasOff;
        private static bool gateInitialized;
        private static bool ehChecked;
        private static bool ehActive;
        private static FieldInfo ehReadyField;
        private static bool borderlessChecked;
        private static Func<bool> borderlessMasterGetter;
        private static bool borderlessMaster;

        // ---- 帧/呈现状态 ----
        private static int evalFrame = -1;
        private static bool frameActive;
        private static bool hasState;
        private static bool fallbackFocus;
        private static Game gameRef;
        private static int mapListSignature;
        private static bool mapListValid;
        private static Map frameHost;
        private static int frameHostUid = -1;
        private static float frameCamX;
        private static float frameCamZ;
        // bug238：邻图 DA state 预热（每 comp 节流 6 帧；直接调用 DA MapComponent_Atmosphere.Resolve 的编译 delegate）。
        // 不参与混合/相机逻辑；仅保证未绘制的邻图 own state 也被 Resolve 出 haze/cloud/precip，避免 nh=0 假淡出。
        private const int ResolveWarmupIntervalFrames = 6;
        private static readonly Dictionary<object, int> resolveWarmupFrames =
            new Dictionary<object, int>(16, ReferenceEqualityComparer.Instance);
        private static readonly List<object> resolveWarmupStale = new List<object>(16);

        private static float targetCloud, targetDark, targetHaze;
        private static Color targetHazeTint = Color.white;
        private static float easedCloud, easedDark, easedHaze;
        private static Color easedHazeTint = Color.white;

        private static readonly float[] targetPI = new float[MaxPrecipKinds];
        private static readonly Color[] targetPC = new Color[MaxPrecipKinds];
        private static readonly float[] targetPCW = new float[MaxPrecipKinds];
        private static readonly float[] targetPSz = new float[MaxPrecipKinds];
        private static readonly float[] targetPSp = new float[MaxPrecipKinds];
        private static readonly float[] easedPI = new float[MaxPrecipKinds];
        private static readonly Color[] easedPC = new Color[MaxPrecipKinds];
        private static readonly float[] easedPSz = new float[MaxPrecipKinds];
        private static readonly float[] easedPSp = new float[MaxPrecipKinds];

        private static readonly Map[] participantMaps = new Map[16];
        private static readonly float[] participantWeights = new float[16];
        private static int participantCount;
        private static readonly List<SeamlessTileGraph.NeighborInfo> neighbors = new List<SeamlessTileGraph.NeighborInfo>(8);

        #if RIMEXODUS_DEV_PROBES
        // task-49：探针用“直接邻居”证据（不影响 Release 逻辑/分配）。participant 仍由 participantMaps 决定。
        private const int MaxNeighborDiag = 16;
        private const int ReasonParticipant = 0;
        private const int ReasonDormant = 1;
        private const int ReasonGenerating = 2;
        private const int ReasonIneligible = 3;
        private const int ReasonLayer = 4;
        private const int ReasonProjection = 5;
        private const int ReasonNull = 6;
        private const int ReasonCap = 7;
        private const int ReasonNotNeighbor = 8;
        private static readonly Map[] neighborDiagMaps = new Map[MaxNeighborDiag];
        private static readonly bool[] neighborDiagProjected = new bool[MaxNeighborDiag];
        private static readonly bool[] neighborDiagEligible = new bool[MaxNeighborDiag];
        private static readonly bool[] neighborDiagVisible = new bool[MaxNeighborDiag];
        private static readonly int[] neighborDiagReason = new int[MaxNeighborDiag];
        private static int neighborDiagCount;
        private static readonly Map[] frameDrawnMaps = new Map[32];
        private static int frameDrawnCount;
        #endif

        private sealed class PolyEntry
        {
            internal int tileId;
            internal int mapSize;
            internal List<Vector2> vertices;
        }

        private static readonly Dictionary<int, PolyEntry> polygonCache = new Dictionary<int, PolyEntry>(8);

        private static long swapCount;
        private static long restoreCount;
        private static long mismatchCount;
        private static long resolveSwapCount;
        #if RIMEXODUS_DEV_PROBES
        private static long resolveLeaveCount;
        #endif
        private static long snapCount;

        // Draw 期现场（单线程顺序 Draw；非重入；Postfix/Finalizer 幂等还原）。
        [ThreadStatic] private static object activeComp;
        [ThreadStatic] private static Map activeMap;
        [ThreadStatic] private static object activeOriginalState;
        [ThreadStatic] private static bool activeSwap;
        [ThreadStatic] private static bool activeResolveSwapped;
        // bug235：本次 Draw swap 是否接管 haze（自绘世界空间 haze + 渐变带）。
        [ThreadStatic] private static bool activeHazeTakeover;
        // bug236：本次 Draw swap 是否接管 precip（DA MapPrecip/MapRipples 每图 own + 渐变带）。
        [ThreadStatic] private static bool activePrecipTakeover;
        [ThreadStatic] private static readonly PrecipLayerSnapshot[] ownPrecipScratch =
            new PrecipLayerSnapshot[2];

        internal static string StatusSummary()
        {
            return "daWeatherBlend=" + (!Installed ? "deferred" : Bound ? "bound" : "unbound")
                + " gate=" + (gateOff ? "off" : "on")
                + " da=" + (DaTypeExists ? "yes" : "no")
                + " fallback=" + (fallbackFocus ? "1" : "0")
                + " haze=" + DaHazeWorld.StatusSummary()
                + " precip=" + DaHazeWorld.PrecipStatusSummary();
        }

        // ================= 安装/绑定 =================

        internal static void Install(Harmony harmony)
        {
            if (Installed) return;
            try
            {
                compType = AccessTools.TypeByName("DynamicAtmosphere.MapComponent_Atmosphere");
                if (compType == null)
                {
                    Bound = false;
                    BindFailure = "DynamicAtmosphere.MapComponent_Atmosphere not found";
                    if (!loggedMissingTypes)
                    {
                        loggedMissingTypes = true;
                        Log.Message("[RimExodus.Compat] DA weather blend: Dynamic Atmosphere not present yet; binding deferred.");
                    }
                    return;
                }
                Installed = true;
                DaTypeExists = true;
                BindFailure = null;
                if (!TryBind())
                {
                    Bound = false;
                    if (!loggedBindFailure)
                    {
                        loggedBindFailure = true;
                        Log.Warning("[RimExodus.Compat] DA weather blend binding failed (" + BindFailure
                            + "); disabled, Dynamic Atmosphere runs unchanged.");
                    }
                    return;
                }

                var failures = 0;
                var drawPrefix = AccessTools.Method(typeof(Patch_DaAtmosphere_Draw_DaWeatherBlend), nameof(Patch_DaAtmosphere_Draw_DaWeatherBlend.Prefix));
                var drawPostfix = AccessTools.Method(typeof(Patch_DaAtmosphere_Draw_DaWeatherBlend), nameof(Patch_DaAtmosphere_Draw_DaWeatherBlend.Postfix));
                var drawFinalizer = AccessTools.Method(typeof(Patch_DaAtmosphere_Draw_DaWeatherBlend), nameof(Patch_DaAtmosphere_Draw_DaWeatherBlend.Finalizer));
                failures += PatchOne(harmony, drawMethod, "A2-DA Draw", drawPrefix, drawPostfix, drawFinalizer);
                var resolvePrefix = AccessTools.Method(typeof(Patch_DaAtmosphere_Resolve_DaWeatherBlend), nameof(Patch_DaAtmosphere_Resolve_DaWeatherBlend.Prefix));
                var resolvePostfix = AccessTools.Method(typeof(Patch_DaAtmosphere_Resolve_DaWeatherBlend), nameof(Patch_DaAtmosphere_Resolve_DaWeatherBlend.Postfix));
                failures += PatchOne(harmony, resolveMethod, "A2-DA Resolve", resolvePrefix, resolvePostfix, null);
                if (failures > 0)
                {
                    Bound = false;
                    if (!loggedBindFailure)
                    {
                        loggedBindFailure = true;
                        Log.Warning("[RimExodus.Compat] DA weather blend: " + failures
                            + " patch binding(s) failed; disabled, Dynamic Atmosphere runs unchanged.");
                    }
                    return;
                }
                Bound = true;
                // bug235：haze 世界空间自绘（独立软绑定；失败只退回每图 own haze 的 DA 原生路径，不影响混合补丁）。
                try { DaHazeWorld.Bind(compType, harmony); } catch { }
            }
            catch (Exception error)
            {
                Bound = false;
                Installed = true;
                BindFailure = error.Message;
                if (!loggedBindFailure)
                {
                    loggedBindFailure = true;
                    Log.Warning("[RimExodus.Compat] DA weather blend install failed: " + error);
                }
            }
        }

        private static int PatchOne(Harmony harmony, MethodBase target, string label,
            MethodInfo prefix, MethodInfo postfix, MethodInfo finalizer)
        {
            try
            {
                if (target == null || prefix == null && postfix == null && finalizer == null)
                {
                    Log.Warning("[RimExodus.Compat] DA weather blend: missing target for " + label + ".");
                    return 1;
                }
                harmony.Patch(target,
                    prefix: prefix != null ? new HarmonyMethod(prefix) : null,
                    postfix: postfix != null ? new HarmonyMethod(postfix) : null,
                    finalizer: finalizer != null ? new HarmonyMethod(finalizer) : null);
                return 0;
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] DA weather blend: failed to patch " + label + ": " + error.Message);
                return 1;
            }
        }

        private static bool TryBind()
        {
            try
            {
                drawMethod = AccessTools.Method(compType, "Draw", Type.EmptyTypes);
                resolveMethod = AccessTools.Method(compType, "Resolve", Type.EmptyTypes);
                ofMethod = AccessTools.Method(compType, "Of", new[] { typeof(Map) });
                stateField = compType.GetField("state", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (drawMethod == null || resolveMethod == null || ofMethod == null || stateField == null)
                {
                    BindFailure = "Draw/Resolve/Of/state signature mismatch";
                    return false;
                }
                stateType = stateField.FieldType;
                cloudField = stateType.GetField("cloudCover", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                darkField = stateType.GetField("cloudDarkness", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                hazeField = stateType.GetField("haze", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                hazeTintField = stateType.GetField("hazeTint", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                precipField = stateType.GetField("precip", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                eventsField = stateType.GetField("events", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (cloudField == null || darkField == null || hazeField == null || hazeTintField == null
                    || precipField == null || eventsField == null)
                {
                    BindFailure = "MapVisualState fields missing";
                    return false;
                }
                if (!precipField.FieldType.IsGenericType)
                {
                    BindFailure = "precip field not generic list";
                    return false;
                }
                precipElemType = precipField.FieldType.GetGenericArguments()[0];
                precipKindField = precipElemType.GetField("kind", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                precipIntensityField = precipElemType.GetField("intensity", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                precipColorField = precipElemType.GetField("color", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                precipSizeField = precipElemType.GetField("size", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                precipSpeedField = precipElemType.GetField("speed", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (precipKindField == null || precipIntensityField == null || precipColorField == null
                    || precipSizeField == null || precipSpeedField == null)
                {
                    BindFailure = "PrecipLayer fields missing";
                    return false;
                }
                precipClearMethod = precipField.FieldType.GetMethod("Clear", Type.EmptyTypes);
                precipAddMethod = precipField.FieldType.GetMethod("Add", new[] { precipElemType });
                precipCountMethod = precipField.FieldType.GetMethod("get_Count", Type.EmptyTypes);
                precipItemMethod = precipField.FieldType.GetMethod("get_Item", new[] { typeof(int) });
                if (precipClearMethod == null || precipAddMethod == null || precipCountMethod == null || precipItemMethod == null)
                {
                    BindFailure = "precip list methods missing";
                    return false;
                }

                offerPrecipMethod = typeof(DaWeatherBlend).GetMethod(nameof(OfferPrecip),
                    BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (offerPrecipMethod == null)
                {
                    BindFailure = "OfferPrecip missing";
                    return false;
                }

                stateGetter = CompileRefGetter(compType, stateField);
                stateSetter = CompileRefSetter(compType, stateField);
                eventsGetter = CompileRefGetter(stateType, eventsField);
                eventsSetter = CompileRefSetter(stateType, eventsField);
                getCloud = CompileFloatGetter(stateType, cloudField);
                setCloud = CompileFloatSetter(stateType, cloudField);
                getDark = CompileFloatGetter(stateType, darkField);
                setDark = CompileFloatSetter(stateType, darkField);
                getHaze = CompileFloatGetter(stateType, hazeField);
                setHaze = CompileFloatSetter(stateType, hazeField);
                getHazeTint = CompileColorGetter(stateType, hazeTintField);
                setHazeTint = CompileColorSetter(stateType, hazeTintField);
                clearBlendPrecip = CompileClearPrecip();
                addBlendPrecip = CompileAddPrecip();
                readPrecip = CompileReadPrecip();
                getComp = CompileGetComp();
                precipCountGetter = CompilePrecipCount();
                precipKindAt = CompilePrecipKindAt();
                precipIntensityAt = CompilePrecipFloatAt(precipIntensityField);
                precipColorAt = CompilePrecipColorAt();
                precipSizeAt = CompilePrecipFloatAt(precipSizeField);
                precipSpeedAt = CompilePrecipFloatAt(precipSpeedField);
                callResolve = CompileCallResolve();

                blendState = Activator.CreateInstance(stateType);
                if (blendState == null || stateGetter == null || stateSetter == null || eventsGetter == null
                    || eventsSetter == null || getCloud == null || setCloud == null || getDark == null
                    || setDark == null || getHaze == null || setHaze == null || getHazeTint == null
                    || setHazeTint == null || clearBlendPrecip == null || addBlendPrecip == null
                    || readPrecip == null || getComp == null || precipCountGetter == null
                    || precipKindAt == null || precipIntensityAt == null || precipColorAt == null
                    || precipSizeAt == null || precipSpeedAt == null || callResolve == null)
                {
                    BindFailure = "compiled accessor creation failed";
                    return false;
                }
                try { cameraRootPos = AccessTools.FieldRefAccess<CameraDriver, Vector3>("rootPos"); }
                catch { cameraRootPos = null; }
                return true;
            }
            catch (Exception error)
            {
                BindFailure = error.Message;
                return false;
            }
        }

        private static DynamicMethod NewDynamic(string name, Type returnType, Type[] args)
        {
            return new DynamicMethod(name, returnType, args, typeof(DaWeatherBlend).Module, true);
        }

        private static Func<object, object> CompileRefGetter(Type owner, FieldInfo field)
        {
            var dm = NewDynamic("Get_" + field.Name, typeof(object), new[] { typeof(object) });
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, owner);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Ret);
            return (Func<object, object>)dm.CreateDelegate(typeof(Func<object, object>));
        }

        private static Action<object, object> CompileRefSetter(Type owner, FieldInfo field)
        {
            var dm = NewDynamic("Set_" + field.Name, typeof(void), new[] { typeof(object), typeof(object) });
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, owner);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Castclass, field.FieldType);
            il.Emit(OpCodes.Stfld, field);
            il.Emit(OpCodes.Ret);
            return (Action<object, object>)dm.CreateDelegate(typeof(Action<object, object>));
        }

        private static Func<object, float> CompileFloatGetter(Type owner, FieldInfo field)
        {
            var dm = NewDynamic("Get_" + field.Name, typeof(float), new[] { typeof(object) });
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, owner);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Ret);
            return (Func<object, float>)dm.CreateDelegate(typeof(Func<object, float>));
        }

        private static Action<object, float> CompileFloatSetter(Type owner, FieldInfo field)
        {
            var dm = NewDynamic("Set_" + field.Name, typeof(void), new[] { typeof(object), typeof(float) });
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, owner);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, field);
            il.Emit(OpCodes.Ret);
            return (Action<object, float>)dm.CreateDelegate(typeof(Action<object, float>));
        }

        private static Func<object, Color> CompileColorGetter(Type owner, FieldInfo field)
        {
            var dm = NewDynamic("Get_" + field.Name, typeof(Color), new[] { typeof(object) });
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, owner);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Ret);
            return (Func<object, Color>)dm.CreateDelegate(typeof(Func<object, Color>));
        }

        private static Action<object, Color> CompileColorSetter(Type owner, FieldInfo field)
        {
            var dm = NewDynamic("Set_" + field.Name, typeof(void), new[] { typeof(object), typeof(Color) });
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, owner);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, field);
            il.Emit(OpCodes.Ret);
            return (Action<object, Color>)dm.CreateDelegate(typeof(Action<object, Color>));
        }

        private static Action<object> CompileClearPrecip()
        {
            var dm = NewDynamic("ClearPrecip", typeof(void), new[] { typeof(object) });
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, stateType);
            il.Emit(OpCodes.Ldfld, precipField);
            il.Emit(OpCodes.Callvirt, precipClearMethod);
            il.Emit(OpCodes.Ret);
            return (Action<object>)dm.CreateDelegate(typeof(Action<object>));
        }

        private static Action<object, int, float, Color, float, float> CompileAddPrecip()
        {
            var dm = NewDynamic("AddPrecip", typeof(void),
                new[] { typeof(object), typeof(int), typeof(float), typeof(Color), typeof(float), typeof(float) });
            var il = dm.GetILGenerator();
            var layer = il.DeclareLocal(precipElemType);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, stateType);
            il.Emit(OpCodes.Ldfld, precipField);
            il.Emit(OpCodes.Ldloca_S, layer);
            il.Emit(OpCodes.Initobj, precipElemType);
            il.Emit(OpCodes.Ldloca_S, layer);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, precipKindField);
            il.Emit(OpCodes.Ldloca_S, layer);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Stfld, precipIntensityField);
            il.Emit(OpCodes.Ldloca_S, layer);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Stfld, precipColorField);
            il.Emit(OpCodes.Ldloca_S, layer);
            il.Emit(OpCodes.Ldarg, (short)4);
            il.Emit(OpCodes.Stfld, precipSizeField);
            il.Emit(OpCodes.Ldloca_S, layer);
            il.Emit(OpCodes.Ldarg, (short)5);
            il.Emit(OpCodes.Stfld, precipSpeedField);
            il.Emit(OpCodes.Ldloc, layer);
            il.Emit(OpCodes.Callvirt, precipAddMethod);
            il.Emit(OpCodes.Ret);
            return (Action<object, int, float, Color, float, float>)dm.CreateDelegate(
                typeof(Action<object, int, float, Color, float, float>));
        }

        private static Action<object, float> CompileReadPrecip()
        {
            var dm = NewDynamic("ReadPrecip", typeof(void), new[] { typeof(object), typeof(float) });
            var il = dm.GetILGenerator();
            var listLocal = il.DeclareLocal(precipField.FieldType);
            var indexLocal = il.DeclareLocal(typeof(int));
            var layerLocal = il.DeclareLocal(precipElemType);
            var loop = il.DefineLabel();
            var condition = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, stateType);
            il.Emit(OpCodes.Ldfld, precipField);
            il.Emit(OpCodes.Stloc, listLocal);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, indexLocal);
            il.Emit(OpCodes.Br, condition);
            il.MarkLabel(loop);
            il.Emit(OpCodes.Ldloc, listLocal);
            il.Emit(OpCodes.Ldloc, indexLocal);
            il.Emit(OpCodes.Callvirt, precipItemMethod);
            il.Emit(OpCodes.Stloc, layerLocal);
            il.Emit(OpCodes.Ldloca_S, layerLocal);
            il.Emit(OpCodes.Ldfld, precipKindField);
            il.Emit(OpCodes.Ldloca_S, layerLocal);
            il.Emit(OpCodes.Ldfld, precipIntensityField);
            il.Emit(OpCodes.Ldloca_S, layerLocal);
            il.Emit(OpCodes.Ldfld, precipColorField);
            il.Emit(OpCodes.Ldloca_S, layerLocal);
            il.Emit(OpCodes.Ldfld, precipSizeField);
            il.Emit(OpCodes.Ldloca_S, layerLocal);
            il.Emit(OpCodes.Ldfld, precipSpeedField);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, offerPrecipMethod);
            il.Emit(OpCodes.Ldloc, indexLocal);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, indexLocal);
            il.MarkLabel(condition);
            il.Emit(OpCodes.Ldloc, indexLocal);
            il.Emit(OpCodes.Ldloc, listLocal);
            il.Emit(OpCodes.Callvirt, precipCountMethod);
            il.Emit(OpCodes.Blt, loop);
            il.Emit(OpCodes.Ret);
            return (Action<object, float>)dm.CreateDelegate(typeof(Action<object, float>));
        }

        private static Action<object> CompileCallResolve()
        {
            var dm = NewDynamic("CallResolve", typeof(void), new[] { typeof(object) });
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, compType);
            il.Emit(OpCodes.Callvirt, resolveMethod);
            il.Emit(OpCodes.Ret);
            return (Action<object>)dm.CreateDelegate(typeof(Action<object>));
        }

        private static Func<object, int> CompilePrecipCount()
        {
            var dm = NewDynamic("PrecipCount", typeof(int), new[] { typeof(object) });
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, stateType);
            il.Emit(OpCodes.Ldfld, precipField);
            il.Emit(OpCodes.Callvirt, precipCountMethod);
            il.Emit(OpCodes.Ret);
            return (Func<object, int>)dm.CreateDelegate(typeof(Func<object, int>));
        }

        private static Func<object, int, int> CompilePrecipKindAt()
        {
            var dm = NewDynamic("PrecipKindAt", typeof(int), new[] { typeof(object), typeof(int) });
            var il = dm.GetILGenerator();
            var layer = il.DeclareLocal(precipElemType);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, stateType);
            il.Emit(OpCodes.Ldfld, precipField);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, precipItemMethod);
            il.Emit(OpCodes.Stloc, layer);
            il.Emit(OpCodes.Ldloca_S, layer);
            il.Emit(OpCodes.Ldfld, precipKindField);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ret);
            return (Func<object, int, int>)dm.CreateDelegate(typeof(Func<object, int, int>));
        }

        private static Func<object, int, float> CompilePrecipFloatAt(FieldInfo field)
        {
            var dm = NewDynamic("PrecipFloatAt_" + field.Name, typeof(float), new[] { typeof(object), typeof(int) });
            var il = dm.GetILGenerator();
            var layer = il.DeclareLocal(precipElemType);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, stateType);
            il.Emit(OpCodes.Ldfld, precipField);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, precipItemMethod);
            il.Emit(OpCodes.Stloc, layer);
            il.Emit(OpCodes.Ldloca_S, layer);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Ret);
            return (Func<object, int, float>)dm.CreateDelegate(typeof(Func<object, int, float>));
        }

        private static Func<object, int, Color> CompilePrecipColorAt()
        {
            var dm = NewDynamic("PrecipColorAt", typeof(Color), new[] { typeof(object), typeof(int) });
            var il = dm.GetILGenerator();
            var layer = il.DeclareLocal(precipElemType);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, stateType);
            il.Emit(OpCodes.Ldfld, precipField);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, precipItemMethod);
            il.Emit(OpCodes.Stloc, layer);
            il.Emit(OpCodes.Ldloca_S, layer);
            il.Emit(OpCodes.Ldfld, precipColorField);
            il.Emit(OpCodes.Ret);
            return (Func<object, int, Color>)dm.CreateDelegate(typeof(Func<object, int, Color>));
        }

        private static Func<Map, object> CompileGetComp()
        {
            var dm = NewDynamic("GetComp", typeof(object), new[] { typeof(Map) });
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, ofMethod);
            il.Emit(OpCodes.Ret);
            return (Func<Map, object>)dm.CreateDelegate(typeof(Func<Map, object>));
        }

        // ================= 纯数学（可离线测试） =================

        internal static float EdgeWeight(float distance)
        {
            if (distance <= 0f) return 1f;
            var w = 1f - distance / BlendBand;
            return w > 0f ? w : 0f;
        }

        internal static float EaseFactor(float dt, float tau)
        {
            if (dt < 0f) dt = 0f;
            else if (dt > MaxDeltaSeconds) dt = MaxDeltaSeconds;
            if (dt <= 0f || tau <= 0f) return 0f;
            return 1f - Mathf.Exp(-dt / tau);
        }

        internal static float StepEased(float eased, float target, float k, out bool snapped)
        {
            var next = eased + (target - eased) * k;
            snapped = Mathf.Abs(next - target) <= SnapEpsilon;
            return snapped ? target : next;
        }

        private static Color StepColor(Color eased, Color target, float k)
        {
            return new Color(
                StepEased(eased.r, target.r, k, out _),
                StepEased(eased.g, target.g, k, out _),
                StepEased(eased.b, target.b, k, out _),
                StepEased(eased.a, target.a, k, out _));
        }

        // ================= 条件/门控 =================

        private static void RefreshGate(int frame)
        {
            if (gateCheckedFrame >= 0 && frame - gateCheckedFrame < GateCheckFrames)
            {
                if (gateOff) hasState = false;
                return;
            }
            gateCheckedFrame = frame;
            var off = false;
            try { off = System.IO.File.Exists(System.IO.Path.Combine(System.IO.Path.GetTempPath(), GateOffName)); }
            catch { off = false; }
            if (!gateInitialized)
            {
                gateInitialized = true;
                gateWasOff = off;
            }
            else if (off != gateWasOff)
            {
                // 反门控状态变化：恢复或关闭都丢弃缓动，下一次生效 snap。
                hasState = false;
                gateWasOff = off;
            }
            gateOff = off;
            if (off) hasState = false;
        }

        private static bool NativeRenderingActive()
        {
            try { return SeamlessNativeRendering.Enabled; }
            catch { return false; }
        }

        private static bool BorderlessMasterEnabled()
        {
            if (!borderlessChecked)
            {
                borderlessChecked = true;
                try
                {
                    var type = AccessTools.TypeByName("RimExodusBorderless.BorderlessSettings");
                    if (type != null)
                    {
                        var prop = type.GetProperty("MasterEnabled", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                        var getter = prop?.GetGetMethod(true);
                        if (getter != null)
                        {
                            var dm = NewDynamic("GetBorderlessMaster", typeof(bool), Type.EmptyTypes);
                            var il = dm.GetILGenerator();
                            il.Emit(OpCodes.Call, getter);
                            il.Emit(OpCodes.Ret);
                            borderlessMasterGetter = (Func<bool>)dm.CreateDelegate(typeof(Func<bool>));
                        }
                    }
                }
                catch { borderlessMasterGetter = null; }
            }
            if (borderlessMasterGetter == null)
            {
                borderlessMaster = false;
                return false;
            }
            try { borderlessMaster = borderlessMasterGetter(); }
            catch { borderlessMaster = false; }
            return borderlessMaster;
        }

        private static bool EndlessHorizonActive()
        {
            if (ehChecked) return ehActive;
            ehChecked = true;
            try
            {
                if (ModsConfig.IsActive(EndlessHorizonPackageId))
                {
                    ehActive = true;
                    return true;
                }
            }
            catch
            {
                // 模组列表读不到时按 EH 在场处理（保守，退回原版 DA）。
                ehActive = true;
                return true;
            }
            try
            {
                var type = AccessTools.TypeByName(EndlessHorizonCompatTypeName);
                ehReadyField = type?.GetField("ready", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (ehReadyField != null && ehReadyField.GetValue(null) is bool ready && ready) ehActive = true;
            }
            catch { ehActive = false; }
            return ehActive;
        }

        private static bool ConditionsOk(int frame)
        {
            if (conditionFrame == frame) return conditionOk;
            conditionFrame = frame;
            RefreshGate(frame);
            var ok = false;
            try
            {
                ok = !gateOff
                    && Installed && Bound
                    && Current.Game != null
                    && Current.ProgramState == ProgramState.Playing
                    && !LongEventHandler.AnyEventNowOrWaiting
                    && WorldRendererUtility.DrawingMap
                    && NativeRenderingActive()
                    && BorderlessMasterEnabled()
                    && !EndlessHorizonActive();
            }
            catch { ok = false; }
            if (!ok)
            {
                frameActive = false;
                hasState = false;
            }
            conditionOk = ok;
            return ok;
        }

        internal static bool IsEligibleMap(Map map)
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
                if (map.Biome != null && map.Biome.disableSkyLighting) return false;
                if (map.skyManager == null) return false;
                return true;
            }
            catch { return false; }
        }

        internal static Map ResolveFrameHost(Map fallback)
        {
            Map host = null;
            try { host = MapRuntime.Current?.Rendering?.FrameHost; }
            catch { host = null; }
            if (host == null || host.Disposed)
            {
                try { host = Current.Game?.CurrentMap; }
                catch { host = null; }
            }
            if (host == null || host.Disposed) host = fallback;
            return host;
        }

        // ================= 相机权重 =================

        private static int ComputeMapListSignature()
        {
            unchecked
            {
                var hash = 17;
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
                }
                return hash;
            }
        }

        private static List<Vector2> PolygonOf(Map map)
        {
            if (map == null || map.Disposed) return null;
            var tile = map.Tile;
            if (!tile.Valid) return null;
            var size = map.Size.x;
            var id = map.uniqueID;
            if (polygonCache.TryGetValue(id, out var entry) && entry != null
                && entry.tileId == tile.tileId && entry.mapSize == size)
                return entry.vertices;
            try
            {
                var polygon = SeamlessPolygonGeometry.BuildPolygonVertices(tile.tileId, size);
                if (polygon == null || polygon.Count < 3) return null;
                if (entry == null)
                {
                    entry = new PolyEntry();
                    polygonCache[id] = entry;
                }
                entry.tileId = tile.tileId;
                entry.mapSize = size;
                entry.vertices = polygon;
                return polygon;
            }
            catch { return null; }
        }

        private static float DistanceToPolygon(List<Vector2> polygon, float offsetX, float offsetZ)
        {
            var best = float.MaxValue;
            var count = polygon.Count;
            for (var i = 0; i < count; i++)
            {
                var j = (i + 1) % count;
                var ax = polygon[i].x + offsetX;
                var az = polygon[i].y + offsetZ;
                var bx = polygon[j].x + offsetX;
                var bz = polygon[j].y + offsetZ;
                var abx = bx - ax;
                var abz = bz - az;
                var len2 = abx * abx + abz * abz;
                var t = len2 > 1e-6f ? Mathf.Clamp01(((frameCamX - ax) * abx + (frameCamZ - az) * abz) / len2) : 0f;
                var dx = frameCamX - (ax + abx * t);
                var dz = frameCamZ - (az + abz * t);
                var d = dx * dx + dz * dz;
                if (d < best) best = d;
            }
            return best >= float.MaxValue ? float.MaxValue : Mathf.Sqrt(best);
        }

        private static float WeightOf(List<Vector2> polygon, float offsetX, float offsetZ)
        {
            var localX = frameCamX - offsetX;
            var localZ = frameCamZ - offsetZ;
            if (SeamlessPolygonGeometry.ContainsPointAt(polygon, localX, localZ)) return 1f;
            return EdgeWeight(DistanceToPolygon(polygon, offsetX, offsetZ));
        }

        private static void AddParticipant(Map map, float weight)
        {
            if (participantCount >= participantMaps.Length) return;
            participantMaps[participantCount] = map;
            participantWeights[participantCount] = weight;
            participantCount++;
        }

        private static bool IsParticipantMap(Map map)
        {
            if (map == null) return false;
            for (var i = 0; i < participantCount; i++)
            {
                if (ReferenceEquals(participantMaps[i], map)) return true;
            }
            return false;
        }

        /// <summary>
        /// task-49：参与集 = host + 所有 native 可渲染的直接邻居（不因相机权重 0 被剔除）。
        /// 权重用于目标混合；可见但相机权重 0 的图仍是参与者（共享呈现、不贡献 target）。
        /// 权重全 0/相机或 host 多边形不可用/NaN → focus fallback：host=1，其余邻居=0（仍在参与集内）。
        /// </summary>
        internal static void NormalizeWeights(float[] weights, int count, int hostIndex, out bool fallback)
        {
            fallback = false;
            if (weights == null || count <= 0) { fallback = true; return; }
            var sum = 0f;
            for (var i = 0; i < count; i++)
            {
                var w = weights[i];
                if (float.IsNaN(w) || float.IsInfinity(w) || w < 0f) { w = 0f; weights[i] = 0f; }
                sum += w;
            }
            if (hostIndex < 0 || hostIndex >= count || sum <= 1e-5f || float.IsNaN(sum) || float.IsInfinity(sum))
            {
                fallback = true;
                for (var i = 0; i < count; i++) weights[i] = i == hostIndex ? 1f : 0f;
                return;
            }
            for (var i = 0; i < count; i++) weights[i] /= sum;
        }

        #if RIMEXODUS_DEV_PROBES
        private static int BeginNeighborDiag(Map map)
        {
            if (neighborDiagCount >= MaxNeighborDiag) return -1;
            var i = neighborDiagCount++;
            neighborDiagMaps[i] = map;
            neighborDiagProjected[i] = false;
            neighborDiagEligible[i] = false;
            neighborDiagVisible[i] = false;
            neighborDiagReason[i] = ReasonNull;
            return i;
        }

        private static void MarkNeighborDiag(int index, int reason, bool eligible, bool projected, bool visible)
        {
            if (index < 0 || index >= neighborDiagCount) return;
            neighborDiagReason[index] = reason;
            neighborDiagEligible[index] = eligible;
            neighborDiagProjected[index] = projected;
            neighborDiagVisible[index] = visible;
        }

        private static void MarkFrameDrawn(Map map)
        {
            if (map == null) return;
            for (var i = 0; i < frameDrawnCount; i++)
            {
                if (ReferenceEquals(frameDrawnMaps[i], map)) return;
            }
            if (frameDrawnCount < frameDrawnMaps.Length) frameDrawnMaps[frameDrawnCount++] = map;
        }
        #endif

        private static bool ComputeWeights(Map host)
        {
            participantCount = 0;
            fallbackFocus = false;
            #if RIMEXODUS_DEV_PROBES
            neighborDiagCount = 0;
            #endif
            var cameraOk = false;
            try
            {
                var driver = Find.CameraDriver;
                if (driver != null)
                {
                    Vector3 pos;
                    if (cameraRootPos != null)
                    {
                        try { pos = cameraRootPos(driver); }
                        catch { pos = driver.MapPosition.ToVector3(); }
                    }
                    else pos = driver.MapPosition.ToVector3();
                    frameCamX = pos.x;
                    frameCamZ = pos.z;
                    cameraOk = true;
                }
            }
            catch { cameraOk = false; }

            var hostWeight = 0f;
            if (cameraOk)
            {
                try
                {
                    var hostPoly = PolygonOf(host);
                    if (hostPoly != null && hostPoly.Count >= 3) hostWeight = WeightOf(hostPoly, 0f, 0f);
                    else cameraOk = false;
                }
                catch { cameraOk = false; }
            }
            if (float.IsNaN(hostWeight) || float.IsInfinity(hostWeight) || hostWeight < 0f) hostWeight = 0f;
            // host 永远是 participant[0]（即便权重 0 / fallback）。
            AddParticipant(host, hostWeight);

            neighbors.Clear();
            try { SeamlessTileGraph.PopulateNeighbors(host, neighbors); }
            catch { neighbors.Clear(); }
            for (var i = 0; i < neighbors.Count; i++)
            {
                var nmap = neighbors[i].map;
                #if RIMEXODUS_DEV_PROBES
                var diag = BeginNeighborDiag(nmap);
                #endif
                if (nmap == null || nmap.Disposed)
                {
                    #if RIMEXODUS_DEV_PROBES
                    MarkNeighborDiag(diag, ReasonNull, false, false, false);
                    #endif
                    continue;
                }
                try
                {
                    if (SeamlessDormancyManager.IsDormant(nmap))
                    {
                        #if RIMEXODUS_DEV_PROBES
                        MarkNeighborDiag(diag, ReasonDormant, false, false, false);
                        #endif
                        continue;
                    }
                    if (IncrementalMapGenerator.IsGenerating(nmap))
                    {
                        #if RIMEXODUS_DEV_PROBES
                        MarkNeighborDiag(diag, ReasonGenerating, false, false, false);
                        #endif
                        continue;
                    }
                }
                catch
                {
                    #if RIMEXODUS_DEV_PROBES
                    MarkNeighborDiag(diag, ReasonDormant, false, false, false);
                    #endif
                    continue;
                }
                if (!IsEligibleMap(nmap))
                {
                    #if RIMEXODUS_DEV_PROBES
                    MarkNeighborDiag(diag, ReasonIneligible, false, false, false);
                    #endif
                    continue;
                }
                try
                {
                    if (nmap.Tile.Layer != host.Tile.Layer)
                    {
                        #if RIMEXODUS_DEV_PROBES
                        MarkNeighborDiag(diag, ReasonLayer, true, false, false);
                        #endif
                        continue;
                    }
                }
                catch
                {
                    #if RIMEXODUS_DEV_PROBES
                    MarkNeighborDiag(diag, ReasonLayer, true, false, false);
                    #endif
                    continue;
                }
                if (!SeamlessViewProjection.TryProject(nmap, Vector3.zero, host, out var projected))
                {
                    #if RIMEXODUS_DEV_PROBES
                    MarkNeighborDiag(diag, ReasonProjection, true, false, false);
                    #endif
                    continue;
                }
                if (participantCount >= participantMaps.Length)
                {
                    #if RIMEXODUS_DEV_PROBES
                    MarkNeighborDiag(diag, ReasonCap, true, true, false);
                    #endif
                    continue;
                }
                var w = 0f;
                if (cameraOk)
                {
                    try
                    {
                        var poly = PolygonOf(nmap);
                        if (poly != null && poly.Count >= 3) w = WeightOf(poly, projected.x, projected.z);
                    }
                    catch { w = 0f; }
                }
                if (float.IsNaN(w) || float.IsInfinity(w) || w < 0f) w = 0f;
                // task-49：权重 0 的直接可见邻居也要进入参与集（不再 `if (w <= 0) continue`）。
                AddParticipant(nmap, w);
                #if RIMEXODUS_DEV_PROBES
                MarkNeighborDiag(diag, ReasonParticipant, true, true, true);
                #endif
            }
            NormalizeWeights(participantWeights, participantCount, 0, out var fallback);
            fallbackFocus = fallback;
            return participantCount > 0;
        }

        // ================= 目标/缓动 =================

        private static void OfferPrecip(int kind, float intensity, Color color, float size, float speed, float weight)
        {
            if (kind < 0 || kind >= MaxPrecipKinds || weight <= 0f) return;
            if (float.IsNaN(intensity) || intensity <= 0.001f) return;
            var weightedIntensity = weight * intensity;
            targetPI[kind] += weightedIntensity;
            var cw = weightedIntensity;
            targetPC[kind] = new Color(
                targetPC[kind].r + color.r * cw,
                targetPC[kind].g + color.g * cw,
                targetPC[kind].b + color.b * cw,
                targetPC[kind].a + color.a * cw);
            targetPCW[kind] += cw;
            targetPSz[kind] += size * cw;
            targetPSp[kind] += speed * cw;
        }

        private static void ResetTargets()
        {
            targetCloud = targetDark = targetHaze = 0f;
            targetHazeTint = Color.clear;
            for (var i = 0; i < MaxPrecipKinds; i++)
            {
                targetPI[i] = 0f;
                targetPC[i] = Color.clear;
                targetPCW[i] = 0f;
                targetPSz[i] = 0f;
                targetPSp[i] = 0f;
            }
        }

        private static bool ComputeTargets()
        {
            ResetTargets();
            var sum = 0f;
            var hazeWeight = 0f;
            var hazeTintSum = Color.clear;
            var weightTintSum = Color.clear;
            for (var i = 0; i < participantCount; i++)
            {
                var map = participantMaps[i];
                var weight = participantWeights[i];
                if (map == null || map.Disposed || weight <= 0f) continue;
                object comp;
                try { comp = getComp(map); }
                catch { comp = null; }
                if (comp == null) continue;
                object state;
                try { state = stateGetter(comp); }
                catch { state = null; }
                if (state == null) continue;
                float cloud, dark, haze;
                Color tint;
                try
                {
                    cloud = getCloud(state);
                    dark = getDark(state);
                    haze = getHaze(state);
                    tint = getHazeTint(state);
                }
                catch { continue; }
                targetCloud += cloud * weight;
                targetDark += dark * weight;
                targetHaze += haze * weight;
                var hw = haze * weight;
                hazeWeight += hw;
                if (hw > 0f)
                {
                    hazeTintSum = new Color(
                        hazeTintSum.r + tint.r * hw,
                        hazeTintSum.g + tint.g * hw,
                        hazeTintSum.b + tint.b * hw,
                        hazeTintSum.a + tint.a * hw);
                }
                weightTintSum = new Color(
                    weightTintSum.r + tint.r * weight,
                    weightTintSum.g + tint.g * weight,
                    weightTintSum.b + tint.b * weight,
                    weightTintSum.a + tint.a * weight);
                try { readPrecip(state, weight); }
                catch { }
                sum += weight;
            }
            if (sum <= 1e-5f || float.IsNaN(sum) || float.IsInfinity(sum))
            {
                return false;
            }
            targetCloud /= sum;
            targetDark /= sum;
            targetHaze /= sum;
            if (hazeWeight > 1e-5f)
            {
                targetHazeTint = new Color(
                    hazeTintSum.r / hazeWeight,
                    hazeTintSum.g / hazeWeight,
                    hazeTintSum.b / hazeWeight,
                    1f);
            }
            else
            {
                targetHazeTint = new Color(
                    weightTintSum.r / sum,
                    weightTintSum.g / sum,
                    weightTintSum.b / sum,
                    1f);
            }

            for (var k = 0; k < MaxPrecipKinds; k++)
            {
                var pi = Mathf.Clamp01(targetPI[k]);
                targetPI[k] = pi;
                var cw = targetPCW[k];
                if (cw > 1e-5f)
                {
                    targetPC[k] = new Color(
                        Mathf.Clamp01(targetPC[k].r / cw),
                        Mathf.Clamp01(targetPC[k].g / cw),
                        Mathf.Clamp01(targetPC[k].b / cw),
                        Mathf.Clamp01(targetPC[k].a / cw));
                    targetPSz[k] /= cw;
                    targetPSp[k] /= cw;
                }
                else
                {
                    targetPC[k] = Color.clear;
                    targetPSz[k] = 0f;
                    targetPSp[k] = 0f;
                }
            }
            return true;
        }

        private static void EaseTargets()
        {
            var snap = !hasState;
            var k = EaseFactor(Time.unscaledDeltaTime, TauSeconds);
            if (snap)
            {
                easedCloud = targetCloud;
                easedDark = targetDark;
                easedHaze = targetHaze;
                easedHazeTint = targetHazeTint;
                for (var i = 0; i < MaxPrecipKinds; i++)
                {
                    easedPI[i] = targetPI[i];
                    easedPC[i] = targetPC[i];
                    easedPSz[i] = targetPSz[i];
                    easedPSp[i] = targetPSp[i];
                }
                hasState = true;
                snapCount++;
            }
            else
            {
                easedCloud = StepEased(easedCloud, targetCloud, k, out _);
                easedDark = StepEased(easedDark, targetDark, k, out _);
                easedHaze = StepEased(easedHaze, targetHaze, k, out _);
                easedHazeTint = StepColor(easedHazeTint, targetHazeTint, k);
                for (var i = 0; i < MaxPrecipKinds; i++)
                {
                    easedPI[i] = StepEased(easedPI[i], targetPI[i], k, out _);
                    easedPC[i] = StepColor(easedPC[i], targetPC[i], k);
                    easedPSz[i] = StepEased(easedPSz[i], targetPSz[i], k, out _);
                    easedPSp[i] = StepEased(easedPSp[i], targetPSp[i], k, out _);
                }
            }
            easedCloud = Mathf.Clamp01(easedCloud);
            easedDark = Mathf.Clamp01(easedDark);
            easedHaze = Mathf.Clamp01(easedHaze);
            easedHazeTint.a = 1f;
        }

        private static void ResetState()
        {
            frameActive = false;
            hasState = false;
            fallbackFocus = false;
            frameHost = null;
            frameHostUid = -1;
            participantCount = 0;
            #if RIMEXODUS_DEV_PROBES
            neighborDiagCount = 0;
            frameDrawnCount = 0;
            #endif
            polygonCache.Clear();
            mapListValid = false;
            neighbors.Clear();
            resolveWarmupFrames.Clear();
            resolveWarmupStale.Clear();
            evalFrame = -1;
            activeHazeTakeover = false;
            activePrecipTakeover = false;
            try { DaHazeWorld.ReleaseAll(); } catch { }
            for (var i = 0; i < MaxPrecipKinds; i++)
            {
                easedPI[i] = 0f;
                easedPC[i] = Color.clear;
                easedPSz[i] = 0f;
                easedPSp[i] = 0f;
            }
            #if RIMEXODUS_DEV_PROBES
            DaWeatherBlendProbe.OnReset("reset");
            #endif
        }

        private static bool EnsureFrame(Map currentMap, int frame)
        {
            if (evalFrame == frame) return frameActive;
            evalFrame = frame;
            #if RIMEXODUS_DEV_PROBES
            frameDrawnCount = 0;
            #endif
            try
            {
                var game = Current.Game;
                if (game == null) { frameActive = false; hasState = false; return false; }
                if (!ReferenceEquals(game, gameRef))
                {
                    ResetState();
                    gameRef = game;
                }
                var host = ResolveFrameHost(currentMap);
                if (!IsEligibleMap(host)) { frameActive = false; hasState = false; return false; }
                frameHost = host;
                frameHostUid = host.uniqueID;
                var sig = ComputeMapListSignature();
                if (!mapListValid || sig != mapListSignature)
                {
                    mapListSignature = sig;
                    mapListValid = true;
                    polygonCache.Clear();
                    resolveWarmupFrames.Clear();
                    hasState = false;
                    try { DaHazeWorld.OnMapListChanged(); } catch { }
                }
                if (!ComputeWeights(host))
                {
                    frameActive = false;
                    hasState = false;
                    return false;
                }
                if (!ComputeTargets())
                {
                    frameActive = false;
                    hasState = false;
                    return false;
                }
                EaseTargets();
                frameActive = true;
                return true;
            }
            catch (Exception error)
            {
                LogErrorOnce("frame eval failed: " + error.Message);
                frameActive = false;
                hasState = false;
                return false;
            }
        }

        // ================= 状态混合/交换 =================

        private static void ApplyBlendToState(object originalState)
        {
            if (blendState == null || originalState == null) return;
            setCloud(blendState, easedCloud);
            setDark(blendState, easedDark);
            if (activeHazeTakeover)
            {
                // bug235：haze 不参与相机权重混合。把 blendState.haze 置 0 抑制 DA 原生 haze，
                // 由 DaHazeWorld 在 EndDraw 同一 scope 内按本图 own state 自绘（带边界渐变）。
                setHaze(blendState, 0f);
                setHazeTint(blendState, HazeSuppressedTint);
            }
            else
            {
                // 回退：DA MapHaze shader/字段不可用或 DA 设置关闭时，让 DA 原路径按每图 own haze 画
                // （世界空间、焦点无关，至少保证不黑不消失）。
                var ownHaze = 0f;
                var ownTint = Color.white;
                try
                {
                    if (originalState != null)
                    {
                        ownHaze = getHaze(originalState);
                        ownTint = getHazeTint(originalState);
                    }
                }
                catch
                {
                    ownHaze = 0f;
                    ownTint = Color.white;
                }
                if (float.IsNaN(ownHaze) || float.IsInfinity(ownHaze) || ownHaze < 0f) ownHaze = 0f;
                setHaze(blendState, ownHaze);
                setHazeTint(blendState, ownTint);
            }
            try
            {
                var ev = eventsGetter(originalState);
                if (ev != null) eventsSetter(blendState, ev);
            }
            catch { }
            clearBlendPrecip(blendState);
            // bug236：precip 永远不再写全局混合值。
            // 接管可用：写本图 own 层的零强度占位（kind/color/size/speed 保留，intensity=0）让 DA Draw
            // 仍走 precip.Count>0 分支（EnsureRoofMask / DA_MapCloudField.Prepare 照常），原生零强度
            // precip/ripple 不出可见粒子，实际降水由 DaHazeWorld.DrawPrecip 按每图 own + 渐变带自绘。
            // 接管不可用：写本图 own precip 真实强度，DA 原生按每图 own state 画（不串图，无渐变）。
            try
            {
                var ownLayers = ownPrecipScratch;
                var layerCount = CopyPrecipLayers(originalState, ownLayers, ownLayers.Length);
                for (var i = 0; i < layerCount; i++)
                {
                    var layer = ownLayers[i];
                    var intensity = layer.intensity;
                    if (float.IsNaN(intensity) || float.IsInfinity(intensity) || intensity < 0f) intensity = 0f;
                    else if (intensity > 1f) intensity = 1f;
                    if (activePrecipTakeover) intensity = 0f;
                    addBlendPrecip(blendState, layer.kind, intensity, layer.color, layer.size, layer.speed);
                }
            }
            catch { }
        }

        internal static void TryBeginDraw(object instance, out object originalState)
        {
            originalState = null;
            if (activeSwap) return;
            var comp = instance as MapComponent;
            if (comp == null) return;
            var map = comp.map;
            if (map == null || map.Disposed) return;
            var frame = Time.frameCount;
            if (!ConditionsOk(frame)) return;
            if (!IsEligibleMap(map)) return;
            MapRenderPlan plan;
            try { plan = MapRenderPlan.CurrentNativeView; }
            catch { plan = null; }
            if (plan == null || !ReferenceEquals(plan.Source, map)) return;
            if (!EnsureFrame(map, frame)) return;
            if (!IsParticipantMap(map))
            {
                // task-49：只允许参与集（host + native 可渲染直接邻居）swap；非参与图跳过并留探针依据。
                #if RIMEXODUS_DEV_PROBES
                DaWeatherBlendProbe.OnSkip(instance, map);
                #endif
                return;
            }
            object orig;
            try { orig = stateGetter(comp); }
            catch { orig = null; }
            if (orig == null) return;
            // bug235：haze 接管判定（shader/反射字段/DA 设置均可用才抑制原生 haze 并自绘）。
            activeHazeTakeover = DaHazeWorld.CanTakeOver();
            // bug236：precip/ripple 接管判定（与 haze 独立，任一失败只回退对应部分）。
            activePrecipTakeover = DaHazeWorld.CanTakeOverPrecip();
            ApplyBlendToState(orig);
            stateSetter(comp, blendState);
            activeComp = comp;
            activeMap = map;
            activeOriginalState = orig;
            activeSwap = true;
            activeResolveSwapped = false;
            swapCount++;
            #if RIMEXODUS_DEV_PROBES
            MarkFrameDrawn(map);
            #endif
            originalState = orig;
        }

        /// <summary>
        /// bug238：邻图 DA state 预热。DA 只在被绘制/Resolve 时更新 own state，sleeping/未绘制邻图的
        /// `MapComponent_Atmosphere.state` 停留在空/旧值 → DaHazeWorld 读到 nh=0 → 同雾邻图也生成 fade 边
        /// （假淡沟）。这里通过 DA 私有 `Resolve()` 的编译 delegate 直接更新该 comp 的 own state（每 comp
        /// 6 帧节流）；不进入 blend swap，不改变云/暗混合语义（Resolve 只重算 own state，不触碰我们的
        /// activeSwap/blendState；OnResolve Prefix/Postfix 在 activeSwap=false 时早退）。异常 fail-open。
        /// </summary>
        internal static void EnsureResolved(object comp, int frame)
        {
            if (comp == null || callResolve == null) return;
            try
            {
                if (activeSwap || activeResolveSwapped) return;
                if (ReferenceEquals(comp, activeComp)) return;
                var mc = comp as MapComponent;
                if (mc == null || mc.map == null || mc.map.Disposed) return;
                if (resolveWarmupFrames.TryGetValue(comp, out var last)
                    && frame >= last && frame - last < ResolveWarmupIntervalFrames)
                    return;
                resolveWarmupFrames[comp] = frame;
                try { callResolve(comp); }
                catch { }
                if (resolveWarmupFrames.Count > 32) PruneResolveWarmup();
            }
            catch { }
        }

        private static void PruneResolveWarmup()
        {
            try
            {
                resolveWarmupStale.Clear();
                foreach (var pair in resolveWarmupFrames)
                {
                    var mc = pair.Key as MapComponent;
                    if (mc == null || mc.map == null || mc.map.Disposed) resolveWarmupStale.Add(pair.Key);
                }
                for (var i = 0; i < resolveWarmupStale.Count; i++) resolveWarmupFrames.Remove(resolveWarmupStale[i]);
                if (resolveWarmupFrames.Count > 128) resolveWarmupFrames.Clear();
            }
            catch { try { resolveWarmupStale.Clear(); } catch { } }
        }

        internal static void EndDraw()
        {
            if (!activeSwap) return;
            var comp = activeComp;
            var orig = activeOriginalState;
            var map = activeMap;
            var takeover = activeHazeTakeover;
            var precipTakeover = activePrecipTakeover;
            var restored = false;
            try
            {
                if (comp != null && orig != null)
                {
                    stateSetter(comp, orig);
                    restored = ReferenceEquals(stateGetter(comp), orig);
                }
            }
            catch
            {
                restored = false;
            }
            if (!restored) mismatchCount++;
            restoreCount++;
            activeComp = null;
            activeMap = null;
            activeOriginalState = null;
            activeSwap = false;
            activeResolveSwapped = false;
            activeHazeTakeover = false;
            activePrecipTakeover = false;
            #if RIMEXODUS_DEV_PROBES
            DaWeatherBlendProbe.OnRestore(comp, map, restored);
            #endif
            // bug235：仍在 DA Draw Postfix 的 MapRenderScope 内自绘本图世界空间 haze（own state）。
            // DA Draw 已把 blendState.haze 置 0，原生 haze 不绘制；此处失败则下一帧 CanTakeOver=false
            // 退回到每图 own haze 的 DA 原生路径。
            if (takeover)
            {
                try
                {
                    if (comp != null && orig != null && map != null && !map.Disposed)
                    {
                        var ownHaze = getHaze != null ? getHaze(orig) : 0f;
                        var ownTint = getHazeTint != null ? getHazeTint(orig) : Color.white;
                        DaHazeWorld.Draw(map, comp, ownHaze, ownTint);
                    }
                }
                catch (Exception error)
                {
                    LogErrorOnce("haze world draw dispatch failed: " + error.Message);
                    DaHazeWorld.OnRuntimeError(error.Message);
                }
            }
            // bug236：DA precip/ripple 自绘（独立于 haze；失败只禁用 precip 接管）。
            if (precipTakeover)
            {
                try
                {
                    if (comp != null && orig != null && map != null && !map.Disposed)
                        DaHazeWorld.DrawPrecip(map, comp, orig);
                }
                catch (Exception error)
                {
                    LogErrorOnce("precip world draw dispatch failed: " + error.Message);
                    DaHazeWorld.OnPrecipRuntimeError(error.Message);
                }
            }
        }

        // bug235：DaHazeWorld 读取其他图 DA own haze 用的只读访问器（编译 delegate，无反射 Invoke/分配）。
        internal static object GetCompOf(Map map)
        {
            if (map == null || map.Disposed || getComp == null) return null;
            try { return getComp(map); }
            catch { return null; }
        }

        internal static float HazeOfComp(object comp)
        {
            if (comp == null || stateGetter == null || getHaze == null) return 0f;
            try
            {
                var state = stateGetter(comp);
                return state == null ? 0f : getHaze(state);
            }
            catch { return 0f; }
        }

        // bug236：DA precip/ripple 自绘用的只读编译访问器（零反射 Invoke/零分配）。
        internal static object StateOfComp(object comp)
        {
            if (comp == null || stateGetter == null) return null;
            try { return stateGetter(comp); }
            catch { return null; }
        }

        internal static float CloudCoverOfState(object state)
        {
            if (state == null || getCloud == null) return 0f;
            try
            {
                var v = getCloud(state);
                if (float.IsNaN(v) || float.IsInfinity(v)) return 0f;
                return v < 0f ? 0f : (v > 1f ? 1f : v);
            }
            catch { return 0f; }
        }

        internal static int CopyPrecipLayers(object state, PrecipLayerSnapshot[] dst, int max)
        {
            if (state == null || dst == null || max <= 0 || precipCountGetter == null) return 0;
            try
            {
                var n = precipCountGetter(state);
                if (n <= 0) return 0;
                if (n > max) n = max;
                if (n > dst.Length) n = dst.Length;
                var written = 0;
                for (var i = 0; i < n; i++)
                {
                    var layer = new PrecipLayerSnapshot
                    {
                        kind = precipKindAt(state, i),
                        intensity = precipIntensityAt(state, i),
                        color = precipColorAt(state, i),
                        size = precipSizeAt(state, i),
                        speed = precipSpeedAt(state, i)
                    };
                    dst[written++] = layer;
                }
                return written;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>邻居 own state 中同 kind 层的 intensity（只读 DA 实际会画的前 2 层；无则 0）。</summary>
        internal static float PrecipIntensityOfKind(object state, int kind)
        {
            if (state == null || precipCountGetter == null) return 0f;
            try
            {
                var n = precipCountGetter(state);
                if (n > 2) n = 2;
                for (var i = 0; i < n; i++)
                {
                    if (precipKindAt(state, i) != kind) continue;
                    var v = precipIntensityAt(state, i);
                    if (float.IsNaN(v) || float.IsInfinity(v) || v < 0f) return 0f;
                    return v > 1f ? 1f : v;
                }
            }
            catch { }
            return 0f;
        }

        internal static void OnResolvePrefix(object instance)
        {
            if (!activeSwap || !ReferenceEquals(activeComp, instance)) return;
            try
            {
                stateSetter(activeComp, activeOriginalState);
                activeResolveSwapped = true;
                resolveSwapCount++;
                #if RIMEXODUS_DEV_PROBES
                DaWeatherBlendProbe.OnResolve(activeComp, activeMap, true);
                #endif
            }
            catch { }
        }

        internal static void OnResolvePostfix(object instance)
        {
            if (!activeSwap || !activeResolveSwapped || !ReferenceEquals(activeComp, instance)) return;
            try
            {
                stateSetter(activeComp, blendState);
                activeResolveSwapped = false;
                ApplyBlendToState(activeOriginalState);
                #if RIMEXODUS_DEV_PROBES
                resolveLeaveCount++;
                DaWeatherBlendProbe.OnResolve(activeComp, activeMap, false);
                #endif
            }
            catch { }
        }

        internal static void LogErrorOnce(string message)
        {
            if (loggedRunError) return;
            loggedRunError = true;
            Log.Warning("[RimExodus.Compat] DA weather blend: " + message);
        }

        #if RIMEXODUS_DEV_PROBES
        // ---- DevProbes 只读调试接口（Release 不编译）----
        internal static bool DebugFrameActive => frameActive;
        internal static bool DebugHasState => hasState;
        internal static bool DebugBound => Bound;
        internal static bool DebugInstalled => Installed;
        internal static bool DebugDaTypeExists => DaTypeExists;
        internal static bool DebugGateOff => gateOff;
        internal static bool DebugFallbackFocus => fallbackFocus;
        internal static int DebugHostUid => frameHostUid;
        internal static int DebugParticipantCount => participantCount;
        internal static long DebugSwaps => swapCount;
        internal static long DebugRestores => restoreCount;
        internal static long DebugMismatches => mismatchCount;
        internal static long DebugResolveSwaps => resolveSwapCount;
        internal static long DebugSnaps => snapCount;
        internal static bool DebugNative => NativeRenderingActive();
        internal static bool DebugBorderless => BorderlessMasterEnabled();
        internal static bool DebugEh => EndlessHorizonActive();
        internal static bool DebugActiveSwap => activeSwap;
        internal static object DebugCurrentState(object comp)
        {
            try { return comp != null && stateGetter != null ? stateGetter(comp) : null; }
            catch { return null; }
        }
        internal static object DebugOriginalState(object state) => state;
        internal static void DebugRefreshGate()
        {
            try { RefreshGate(Time.frameCount); } catch { }
        }
        internal static string DebugTargetSummary()
        {
            return "cloud=" + F(targetCloud) + ",dark=" + F(targetDark) + ",haze=" + F(targetHaze)
                + ",tint=" + C(targetHazeTint) + ",precip=" + PrecipSummary(targetPI, targetPC);
        }
        internal static string DebugEasedSummary()
        {
            return "cloud=" + F(easedCloud) + ",dark=" + F(easedDark) + ",haze=" + F(easedHaze)
                + ",tint=" + C(easedHazeTint) + ",precip=" + PrecipSummary(easedPI, easedPC);
        }
        internal static string DebugRoleOf(Map map)
        {
            if (map == null) return "?";
            var uid = map.uniqueID;
            if (uid == frameHostUid && frameHostUid >= 0) return "host";
            for (var i = 0; i < participantCount; i++)
            {
                if (participantMaps[i] != null && participantMaps[i].uniqueID == uid) return "participant";
            }
            return "other";
        }
        internal static Map DebugHostMapForProbe() => frameHost;
        internal static Map DebugParticipantMap(int index)
        {
            return index >= 0 && index < participantCount ? participantMaps[index] : null;
        }
        internal static float DebugParticipantWeight(int index)
        {
            return index >= 0 && index < participantCount ? participantWeights[index] : 0f;
        }
        internal static string DebugStateOfMap(Map map)
        {
            try
            {
                if (map == null || map.Disposed) return "null";
                var comp = getComp(map);
                if (comp == null) return "nocomp";
                var state = stateGetter(comp);
                return state == null ? "null" : DebugSnapshotState(state);
            }
            catch (Exception error) { return "err:" + error.GetType().Name; }
        }
        internal static long DebugResolveLeaves => resolveLeaveCount;
        internal static int DebugNeighborCount => neighborDiagCount;
        internal static Map DebugNeighborMap(int index)
        {
            return index >= 0 && index < neighborDiagCount ? neighborDiagMaps[index] : null;
        }
        internal static bool DebugNeighborProjected(int index)
        {
            return index >= 0 && index < neighborDiagCount && neighborDiagProjected[index];
        }
        internal static bool DebugNeighborEligible(int index)
        {
            return index >= 0 && index < neighborDiagCount && neighborDiagEligible[index];
        }
        internal static bool DebugNeighborVisible(int index)
        {
            return index >= 0 && index < neighborDiagCount && neighborDiagVisible[index];
        }
        internal static bool DebugNeighborParticipant(int index)
        {
            return index >= 0 && index < neighborDiagCount && IsParticipantMap(neighborDiagMaps[index]);
        }
        internal static float DebugNeighborWeight(int index)
        {
            return index >= 0 && index < neighborDiagCount ? DebugWeightOf(neighborDiagMaps[index]) : 0f;
        }
        internal static string DebugReasonName(int reason)
        {
            switch (reason)
            {
                case ReasonParticipant: return "participant";
                case ReasonDormant: return "dormant";
                case ReasonGenerating: return "generating";
                case ReasonIneligible: return "ineligible";
                case ReasonLayer: return "layer";
                case ReasonProjection: return "projection";
                case ReasonNull: return "null";
                case ReasonCap: return "cap";
                default: return "not-neighbor";
            }
        }
        internal static string DebugNeighborReasonName(int index)
        {
            if (index < 0 || index >= neighborDiagCount) return "none";
            return DebugReasonName(neighborDiagReason[index]);
        }
        internal static bool DebugDirectOf(Map map)
        {
            if (map == null) return false;
            for (var i = 0; i < neighborDiagCount; i++)
            {
                if (ReferenceEquals(neighborDiagMaps[i], map)) return true;
            }
            return false;
        }
        internal static bool DebugVisibleOf(Map map)
        {
            if (map == null) return false;
            if (ReferenceEquals(map, frameHost)) return true;
            for (var i = 0; i < neighborDiagCount; i++)
            {
                if (ReferenceEquals(neighborDiagMaps[i], map)) return neighborDiagVisible[i];
            }
            return false;
        }
        internal static float DebugWeightOf(Map map)
        {
            if (map == null) return 0f;
            for (var i = 0; i < participantCount; i++)
            {
                if (ReferenceEquals(participantMaps[i], map)) return participantWeights[i];
            }
            return 0f;
        }
        internal static bool DebugDrawnThisFrame(Map map)
        {
            if (map == null) return false;
            for (var i = 0; i < frameDrawnCount; i++)
            {
                if (ReferenceEquals(frameDrawnMaps[i], map)) return true;
            }
            return false;
        }
        internal static bool DebugNeighborInfo(Map map, out bool direct, out bool visible, out int reason)
        {
            direct = false;
            visible = false;
            reason = ReasonNotNeighbor;
            if (map == null) return false;
            if (ReferenceEquals(map, frameHost))
            {
                visible = true;
                reason = ReasonParticipant;
                return false;
            }
            for (var i = 0; i < neighborDiagCount; i++)
            {
                if (!ReferenceEquals(neighborDiagMaps[i], map)) continue;
                direct = true;
                visible = neighborDiagVisible[i];
                reason = neighborDiagReason[i];
                return true;
            }
            return false;
        }
        internal static string DebugParticipants()
        {
            if (participantCount <= 0) return "-";
            var sb = new System.Text.StringBuilder(96);
            for (var i = 0; i < participantCount; i++)
            {
                if (i > 0) sb.Append(';');
                var m = participantMaps[i];
                sb.Append(m != null ? m.uniqueID.ToString() : "?").Append(':').Append(participantWeights[i].ToString("0.###"));
            }
            return sb.ToString();
        }
        internal static string DebugSnapshotState(object state)
        {
            if (state == null) return "null";
            try
            {
                var cloud = getCloud(state);
                var dark = getDark(state);
                var haze = getHaze(state);
                var tint = getHazeTint(state);
                return "cloud=" + F(cloud) + ",dark=" + F(dark) + ",haze=" + F(haze) + ",tint=" + C(tint)
                    + ",precip=" + SnapshotPrecip(state);
            }
            catch (Exception error) { return "err:" + error.GetType().Name; }
        }
        private static string SnapshotPrecip(object state)
        {
            try
            {
                var list = precipField.GetValue(state) as System.Collections.IList;
                if (list == null || list.Count == 0) return "-";
                var sb = new System.Text.StringBuilder(48);
                for (var i = 0; i < list.Count; i++)
                {
                    var item = list[i];
                    if (item == null) continue;
                    if (i > 0) sb.Append(',');
                    var t = item.GetType();
                    var kind = precipKindField.GetValue(item);
                    var intensity = precipIntensityField.GetValue(item);
                    sb.Append(Convert.ToInt32(kind)).Append('@').Append(Convert.ToSingle(intensity).ToString("0.###"));
                }
                return sb.Length == 0 ? "-" : sb.ToString();
            }
            catch { return "?"; }
        }
        private static string PrecipSummary(float[] intensity, Color[] color)
        {
            var sb = new System.Text.StringBuilder(48);
            var any = false;
            for (var i = 0; i < MaxPrecipKinds; i++)
            {
                if (intensity[i] <= 0.001f) continue;
                if (any) sb.Append(',');
                any = true;
                sb.Append(i).Append('@').Append(intensity[i].ToString("0.###"));
            }
            return any ? sb.ToString() : "-";
        }
        private static string F(float v) => v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        private static string C(Color c) => F(c.r) + "/" + F(c.g) + "/" + F(c.b) + "/" + F(c.a);
        #endif
    }

    // ================= Harmony 补丁（由 DaWeatherBlend.Install 手动绑定） =================

    internal static class Patch_DaAtmosphere_Draw_DaWeatherBlend
    {
        internal static void Prefix(object __instance)
        {
            try
            {
                DaWeatherBlend.TryBeginDraw(__instance, out var originalState);
                #if RIMEXODUS_DEV_PROBES
                if (originalState != null)
                {
                    var comp = __instance as MapComponent;
                    DaWeatherBlendProbe.OnSwap(__instance, comp != null ? comp.map : null, originalState);
                }
                #endif
            }
            catch (Exception error)
            {
                DaWeatherBlend.LogErrorOnce("Draw prefix failed: " + error.Message);
            }
        }

        internal static void Postfix()
        {
            try { DaWeatherBlend.EndDraw(); } catch { }
        }

        internal static Exception Finalizer(Exception __exception)
        {
            try { DaWeatherBlend.EndDraw(); } catch { }
            return __exception;
        }
    }

    internal static class Patch_DaAtmosphere_Resolve_DaWeatherBlend
    {
        internal static void Prefix(object __instance)
        {
            try { DaWeatherBlend.OnResolvePrefix(__instance); }
            catch (Exception error) { DaWeatherBlend.LogErrorOnce("Resolve prefix failed: " + error.Message); }
        }

        internal static void Postfix(object __instance)
        {
            try { DaWeatherBlend.OnResolvePostfix(__instance); } catch { }
        }
    }
}
