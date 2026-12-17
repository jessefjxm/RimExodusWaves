using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using RimExodus;
using RimExodus.Maps;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// Dynamic Atmosphere 云影全局化（Slice3 起默认开启；可在设置关闭或用 %TEMP% 门控临时回退）。
    ///
    /// 背景：DA 的 <c>MapComponent_Atmosphere.Draw()</c> 每张图各自调
    /// <c>DA_MapCloudField.Prepare(map, wind, t, 230)</c>，而 Prepare 用「本图本地 rect + 含
    /// map.uniqueID 的缓存键 + 单个静态 RT」——native 逐图绘制时每张图都重画一次并覆盖同一个 RT，
    /// 于是云影在接缝两侧错位、切图跳变。
    ///
    /// 方案（plan §2.3-2.6）：
    ///   A-P1 <c>MapComponent_Atmosphere.Draw</c> Prefix：每帧按 Map 去重，native scope 内标记受管上下文；
    ///   A-P2 <c>DA_MapCloudField.Prepare</c> Prefix：受管调用改成世界并集 rect + 世界风 + 单 RT（每帧 ≤1 次 Blit）；
    ///        世界风只统一方向，速度幅度对齐 DA 宿主地图风（task-39；仅 host Prepare 更新 targetSpeed，邻图不覆盖）；
    ///   A-P3 <c>DA_MapCloudField.Unpublish</c> Prefix：已有全局场发布时不把 Ready 清零；
    ///   A-P4 <c>MapComponent_Atmosphere.DrawQuad</c> Prefix：只对云影材质把 _Wind 换成世界风；
    ///   A-P5 <c>Map.MapUpdate</c> Postfix：WR 不存在时，native scope 中给每张可见图补 DA Draw（邻图只补云影）；
    ///   A-P6 <c>Current.Game</c> setter Prefix：释放世界 RT/材质/键并复位帧状态。
    ///
    /// 全部软依赖：只通过 AccessTools 反射 DA 类型；不引用 DA 程序集，不 PatchAll 动态类。
    /// 任何绑定失败只记一条日志并置 bound=false（零行为）。legacy（native off）或设置/门控关闭时
    /// Enabled=false，所有前缀立即放行，行为与未装本补丁完全一致。
    ///
    /// 门控：%TEMP%\rex-da-global-cloud 强制开；%TEMP%\rex-da-cloud-global-off 强制关（off 优先）；
    /// %TEMP%\rex-da-cloud-local 存在 → 坐标分支 L（默认分支 W）。检查节流 30 帧。
    /// 默认值与 ExposeData 缺省均为 true；旧 Config 无节点按 true。
    /// </summary>
    internal static class DaCloudCompat
    {
        internal const string HarmonyId = "RimExodus.WavesCompat";
        private const string GateOnName = "rex-da-global-cloud";
        private const string GateOffName = "rex-da-cloud-global-off";
        private const string GateLocalName = "rex-da-cloud-local";
        private const int GateCheckFrames = 30;

        internal static bool Installed { get; private set; }
        internal static bool Bound { get; private set; }

        internal static bool WrTypeExists { get; private set; }
        internal static bool DaTypeExists { get; private set; }
        internal static string BindFailure { get; private set; }

        // ---- DA 反射缓存（安装时解析一次）----
        private static Type compType;
        private static Type fieldType;
        private static Type shadersType;
        private static Type modType;
        private static Type settingsType;

        private static MethodInfo drawMethod;
        private static MethodInfo prepareMethod;
        private static MethodInfo unpublishMethod;
        private static MethodInfo drawQuadMethod;
        private static MethodInfo ofMethod;

        private static FieldInfo settingsField;
        private static FieldInfo shadowMatField;
        private static FieldInfo stateField;
        private static FieldInfo cloudCoverField;
        private static FieldInfo cloudDarknessField;

        private static FieldInfo settingsEnabledField;
        private static FieldInfo settingsMapEffectsField;
        private static FieldInfo settingsMapCloudShadowsField;
        private static FieldInfo settingsMapFieldTextureField;
        private static FieldInfo settingsMapPrecipitationField;
        private static FieldInfo settingsMapHazeField;
        private static FieldInfo settingsMapEventsField;

        private static FieldInfo shaderCloudShadowField;
        private static FieldInfo shaderCloudFieldField;
        private static FieldInfo shaderMapBundleLoadedField;

        private static bool loggedBindFailure;
        private static bool loggedMissingTypes;
        private static bool loggedRunError;

        // ---- 门控 ----
        private static bool gateOn;
        private static bool gateOff;
        private static bool useLocalCoords;
        private static int gateCheckedFrame = -99999;
        private static int enabledFrame = -1;
        private static bool enabledCached;
        private static int lastDebugLogFrame = -99999;

        // ---- 帧状态 ----
        private static int stateFrame = -1;
        private static readonly List<Map> drawnMaps = new List<Map>();
        private static bool frameActive;
        private static int managedCount;

        [ThreadStatic] private static MapComponent activeComp;
        [ThreadStatic] private static Map activeMap;
        [ThreadStatic] private static bool activeInScope;

        internal static bool UseLocalCoords => useLocalCoords;
        internal static bool GateOn => gateOn;
        internal static bool GateOff => gateOff;
        internal static int ManagedCount => managedCount;
        internal static int StateFrame => stateFrame;
        internal static bool FrameActive => frameActive;
        internal static Map ActiveMap => activeMap;
        internal static bool ActiveInScope => activeInScope;
        internal static bool ActiveManaged => activeInScope && activeComp != null && activeMap != null;
        internal static MapComponent ActiveComp => activeComp;

        internal static bool NativeRenderingActive()
        {
            try { return SeamlessNativeRendering.Enabled; }
            catch { return false; }
        }

        internal static string StatusSummary()
        {
            return "daBound=" + Bound + " daGate=" + (gateOff ? "off" : gateOn ? "on" : "setting")
                + " local=" + useLocalCoords + " wr=" + WrTypeExists;
        }

        internal static void Install(Harmony harmony)
        {
            if (Installed) return;
            try
            {
                WrTypeExists = AccessTools.TypeByName("LivingWeather.WetterMod") != null;
                compType = AccessTools.TypeByName("DynamicAtmosphere.MapComponent_Atmosphere");
                fieldType = AccessTools.TypeByName("DynamicAtmosphere.DA_MapCloudField");
                shadersType = AccessTools.TypeByName("DynamicAtmosphere.DA_Shaders");
                modType = AccessTools.TypeByName("DynamicAtmosphere.DynamicAtmosphereMod");
                DaTypeExists = compType != null && fieldType != null;
                if (!DaTypeExists)
                {
                    // 不在构造期绑定：Assembly/AssetBundle 可能尚未加载完。保留 Installed=false，
                    // 由 WeatherCompatBootstrap 在后续帧安全重试；这条日志只打一次。
                    Bound = false;
                    BindFailure = "DynamicAtmosphere types not found";
                    if (!loggedMissingTypes)
                    {
                        loggedMissingTypes = true;
                        Log.Message("[RimExodus.Compat] DA cloud compat: Dynamic Atmosphere not present yet; binding deferred.");
                    }
                    return;
                }
                Installed = true;
                BindFailure = null;

                if (!TryBind())
                {
                    Bound = false;
                    if (!loggedBindFailure)
                    {
                        loggedBindFailure = true;
                        Log.Warning("[RimExodus.Compat] DA cloud compat binding failed (" + BindFailure
                            + "); disabled, Dynamic Atmosphere runs unchanged.");
                    }
                    return;
                }

                Bound = true;
                var failures = 0;
                failures += PatchOne(harmony, drawMethod, "A-P1 Draw",
                    new HarmonyMethod(AccessTools.Method(typeof(Patch_DaAtmosphere_Draw), nameof(Patch_DaAtmosphere_Draw.Prefix))),
                    new HarmonyMethod(AccessTools.Method(typeof(Patch_DaAtmosphere_Draw), nameof(Patch_DaAtmosphere_Draw.Postfix))),
                    new HarmonyMethod(AccessTools.Method(typeof(Patch_DaAtmosphere_Draw), nameof(Patch_DaAtmosphere_Draw.Finalizer))));
                failures += PatchOne(harmony, prepareMethod, "A-P2 Prepare",
                    new HarmonyMethod(AccessTools.Method(typeof(Patch_DaCloudField_Prepare), nameof(Patch_DaCloudField_Prepare.Prefix))));
                failures += PatchOne(harmony, unpublishMethod, "A-P3 Unpublish",
                    new HarmonyMethod(AccessTools.Method(typeof(Patch_DaCloudField_Unpublish), nameof(Patch_DaCloudField_Unpublish.Prefix))));
                failures += PatchOne(harmony, drawQuadMethod, "A-P4 DrawQuad",
                    new HarmonyMethod(AccessTools.Method(typeof(Patch_DaCloud_DrawQuad), nameof(Patch_DaCloud_DrawQuad.Prefix))));
                failures += PatchOne(harmony, AccessTools.Method(typeof(Map), nameof(Map.MapUpdate)), "A-P5 MapUpdate",
                    postfix: new HarmonyMethod(AccessTools.Method(typeof(Patch_Map_MapUpdate_DaCloud), nameof(Patch_Map_MapUpdate_DaCloud.Postfix))));
                failures += PatchOne(harmony, AccessTools.Method(typeof(Current), "set_Game"), "A-P6 Current.Game",
                    prefix: new HarmonyMethod(AccessTools.Method(typeof(Patch_CurrentGame_DaRelease), nameof(Patch_CurrentGame_DaRelease.Prefix))));
                if (failures > 0)
                {
                    Bound = false;
                    if (!loggedBindFailure)
                    {
                        loggedBindFailure = true;
                        Log.Warning("[RimExodus.Compat] DA cloud compat: " + failures
                            + " patch binding(s) failed; disabled, Dynamic Atmosphere runs unchanged.");
                    }
                }
            }
            catch (Exception error)
            {
                Bound = false;
                Installed = true;
                BindFailure = error.Message;
                if (!loggedBindFailure)
                {
                    loggedBindFailure = true;
                    Log.Warning("[RimExodus.Compat] DA cloud compat install failed: " + error);
                }
            }
        }

        private static int PatchOne(Harmony harmony, MethodBase target, string label,
            HarmonyMethod prefix = null, HarmonyMethod postfix = null, HarmonyMethod finalizer = null)
        {
            try
            {
                if (target == null || prefix?.method == null && postfix?.method == null && finalizer?.method == null)
                {
                    Log.Warning("[RimExodus.Compat] DA cloud compat: missing target for " + label + ".");
                    return 1;
                }
                harmony.Patch(target, prefix: prefix, postfix: postfix, finalizer: finalizer);
                return 0;
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] DA cloud compat: failed to patch " + label + ": " + error.Message);
                return 1;
            }
        }

        private static bool TryBind()
        {
            try
            {
                drawMethod = AccessTools.Method(compType, "Draw", Type.EmptyTypes);
                prepareMethod = AccessTools.Method(fieldType, "Prepare",
                    new[] { typeof(Map), typeof(Vector2), typeof(float), typeof(float) });
                unpublishMethod = AccessTools.Method(fieldType, "Unpublish", Type.EmptyTypes);
                drawQuadMethod = AccessTools.Method(compType, "DrawQuad",
                    new[] { typeof(Material), typeof(Vector3), typeof(float) });
                ofMethod = AccessTools.Method(compType, "Of", new[] { typeof(Map) });

                modType = modType ?? AccessTools.TypeByName("DynamicAtmosphere.DynamicAtmosphereMod");
                if (modType == null)
                {
                    BindFailure = "DynamicAtmosphereMod missing";
                    return false;
                }
                settingsField = modType.GetField("Settings", BindingFlags.Public | BindingFlags.Static);
                settingsType = settingsField?.FieldType;
                if (settingsField == null || settingsType == null)
                {
                    BindFailure = "DynamicAtmosphereMod.Settings missing";
                    return false;
                }

                settingsEnabledField = Field(settingsType, "enabled");
                settingsMapEffectsField = Field(settingsType, "mapEffects");
                settingsMapCloudShadowsField = Field(settingsType, "mapCloudShadows");
                settingsMapFieldTextureField = Field(settingsType, "mapFieldTexture");
                settingsMapPrecipitationField = Field(settingsType, "mapPrecipitation");
                settingsMapHazeField = Field(settingsType, "mapHaze");
                settingsMapEventsField = Field(settingsType, "mapEvents");
                if (drawMethod == null || prepareMethod == null || unpublishMethod == null
                    || drawQuadMethod == null || ofMethod == null
                    || settingsEnabledField == null || settingsMapEffectsField == null
                    || settingsMapCloudShadowsField == null || settingsMapFieldTextureField == null
                    || settingsMapPrecipitationField == null || settingsMapHazeField == null
                    || settingsMapEventsField == null)
                {
                    BindFailure = "method/settings field signature mismatch";
                    return false;
                }

                shadowMatField = compType.GetField("shadowMat", BindingFlags.Instance | BindingFlags.NonPublic);
                stateField = compType.GetField("state", BindingFlags.Instance | BindingFlags.NonPublic);
                if (stateField != null)
                {
                    var stateType = stateField.FieldType;
                    cloudCoverField = stateType.GetField("cloudCover", BindingFlags.Instance | BindingFlags.Public);
                    cloudDarknessField = stateType.GetField("cloudDarkness", BindingFlags.Instance | BindingFlags.Public);
                }
                if (shadowMatField == null)
                {
                    BindFailure = "shadowMat field missing";
                    return false;
                }

                shadersType = shadersType ?? AccessTools.TypeByName("DynamicAtmosphere.DA_Shaders");
                if (shadersType != null)
                {
                    shaderCloudShadowField = shadersType.GetField("MapCloudShadow", BindingFlags.Public | BindingFlags.Static);
                    shaderCloudFieldField = shadersType.GetField("MapCloudField", BindingFlags.Public | BindingFlags.Static);
                    shaderMapBundleLoadedField = shadersType.GetField("MapBundleLoaded", BindingFlags.Public | BindingFlags.Static);
                }
                if (shaderCloudFieldField == null)
                {
                    BindFailure = "DA_Shaders.MapCloudField missing";
                    return false;
                }
                return true;
            }
            catch (Exception error)
            {
                BindFailure = error.Message;
                return false;
            }
        }

        private static FieldInfo Field(Type type, string name)
        {
            return type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        }

        // ---- 反射给 GlobalCloudField / 探针用的小访问器 ----
        internal static Shader MapCloudFieldShader()
        {
            try
            {
                if (shaderCloudFieldField == null) return null;
                return shaderCloudFieldField.GetValue(null) as Shader;
            }
            catch { return null; }
        }

        internal static Shader MapCloudShadowShader()
        {
            try
            {
                if (shaderCloudShadowField == null) return null;
                return shaderCloudShadowField.GetValue(null) as Shader;
            }
            catch { return null; }
        }

        internal static bool MapBundleLoaded()
        {
            try
            {
                if (shaderMapBundleLoadedField == null) return true;
                return (bool)shaderMapBundleLoadedField.GetValue(null);
            }
            catch { return true; }
        }

        internal static object GetDASettings()
        {
            try { return settingsField?.GetValue(null); }
            catch { return null; }
        }

        internal static bool GetSettingBool(FieldInfo field, object settings)
        {
            if (field == null || settings == null) return false;
            try { return (bool)field.GetValue(settings); }
            catch { return false; }
        }

        internal static void SetSettingBool(FieldInfo field, object settings, bool value)
        {
            if (field == null || settings == null) return;
            try { field.SetValue(settings, value); }
            catch { }
        }

        internal static bool DASettingsAllOn()
        {
            var s = GetDASettings();
            if (s == null) return false;
            return GetSettingBool(settingsEnabledField, s)
                   && GetSettingBool(settingsMapEffectsField, s)
                   && GetSettingBool(settingsMapCloudShadowsField, s)
                   && GetSettingBool(settingsMapFieldTextureField, s);
        }

        internal static bool GetMapCloudShadows()
        {
            return GetSettingBool(settingsMapCloudShadowsField, GetDASettings());
        }

        internal static bool SettingsEnabled => GetSettingBool(settingsEnabledField, GetDASettings());
        internal static bool SettingsMapEffects => GetSettingBool(settingsMapEffectsField, GetDASettings());
        internal static bool SettingsMapFieldTexture => GetSettingBool(settingsMapFieldTextureField, GetDASettings());

        internal static bool IsMapPrecipitation { get => GetSettingBool(settingsMapPrecipitationField, GetDASettings()); set => SetSettingBool(settingsMapPrecipitationField, GetDASettings(), value); }
        internal static bool IsMapHaze { get => GetSettingBool(settingsMapHazeField, GetDASettings()); set => SetSettingBool(settingsMapHazeField, GetDASettings(), value); }
        internal static bool IsMapEvents { get => GetSettingBool(settingsMapEventsField, GetDASettings()); set => SetSettingBool(settingsMapEventsField, GetDASettings(), value); }

        internal static void SetActive(MapComponent comp, Map map, bool inScope)
        {
            activeComp = comp;
            activeMap = map;
            activeInScope = inScope;
            if (inScope)
            {
                frameActive = true;
                managedCount++;
            }
        }

        internal static void ClearActive()
        {
            activeComp = null;
            activeMap = null;
            activeInScope = false;
        }

        internal static bool ReadCloudState(object comp, out float cover, out float darkness)
        {
            cover = 0f;
            darkness = 0f;
            try
            {
                if (comp == null || stateField == null) return false;
                var state = stateField.GetValue(comp);
                if (state == null) return false;
                if (cloudCoverField != null) cover = (float)cloudCoverField.GetValue(state);
                if (cloudDarknessField != null) darkness = (float)cloudDarknessField.GetValue(state);
                return cloudCoverField != null;
            }
            catch { return false; }
        }

        internal static bool IsShadowMaterial(Material mat)
        {
            if (mat == null) return false;
            try
            {
                var comp = activeComp;
                if (comp != null && shadowMatField != null)
                {
                    var shadowMat = shadowMatField.GetValue(comp) as Material;
                    if (shadowMat != null && ReferenceEquals(shadowMat, mat)) return true;
                }
            }
            catch { }
            try { return mat.name == "DA_MapCloudShadow"; }
            catch { return false; }
        }

        internal static float ActiveCover
        {
            get
            {
                if (ReadCloudState(activeComp, out var c, out _)) return c;
                return 0f;
            }
        }

        internal static float ActiveDarkness
        {
            get
            {
                if (ReadCloudState(activeComp, out _, out var d)) return d;
                return 0f;
            }
        }

        // ---- 门控 / 总开关 ----
        private static void RefreshGates(int frame)
        {
            if (gateCheckedFrame >= 0 && frame - gateCheckedFrame < GateCheckFrames && gateCheckedFrame <= frame) return;
            gateCheckedFrame = frame;
            try
            {
                var temp = Path.GetTempPath();
                gateOn = File.Exists(Path.Combine(temp, GateOnName));
                gateOff = File.Exists(Path.Combine(temp, GateOffName));
                useLocalCoords = File.Exists(Path.Combine(temp, GateLocalName));
            }
            catch
            {
                gateOn = false;
                gateOff = false;
                useLocalCoords = false;
            }
        }

        private static bool ComputeEnabled()
        {
            if (!Installed || !Bound) return false;
            if (!NativeRenderingActive()) return false;
            var settings = WavesCompatMod.Settings;
            var settingOn = settings != null && settings.daGlobalCloud;
            var on = gateOn || settingOn;
            if (gateOff) on = false;
            if (!on) return false;
            if (!MapBundleLoaded()) return false;
            return DASettingsAllOn();
        }

        internal static bool Enabled
        {
            get
            {
                var frame = Time.frameCount;
                if (frame != enabledFrame)
                {
                    enabledFrame = frame;
                    RefreshGates(frame);
                    enabledCached = ComputeEnabled();
                    var settings = WavesCompatMod.Settings;
                    if (settings != null && settings.debugLog && frame - lastDebugLogFrame >= 120)
                    {
                        lastDebugLogFrame = frame;
                        Log.Message("[RimExodus.Compat] DA cloud: " + DebugLine());
                    }
                }
                return enabledCached;
            }
        }

        internal static void ResetFrameIfNeeded()
        {
            var frame = Time.frameCount;
            if (frame == stateFrame) return;
            stateFrame = frame;
            drawnMaps.Clear();
            frameActive = false;
            managedCount = 0;
        }

        internal static bool AlreadyDrawn(Map map)
        {
            for (var i = 0; i < drawnMaps.Count; i++)
                if (ReferenceEquals(drawnMaps[i], map)) return true;
            return false;
        }

        internal static void MarkDrawn(Map map)
        {
            drawnMaps.Add(map);
        }

        internal static void ResetAll()
        {
            stateFrame = -1;
            drawnMaps.Clear();
            frameActive = false;
            managedCount = 0;
            activeComp = null;
            activeMap = null;
            activeInScope = false;
            enabledFrame = -1;
            enabledCached = false;
        }

        // ---- 供 A-P5 / patch 类调用 ----
        internal static void InvokeDraw(MapComponent comp)
        {
            try
            {
                if (comp == null || drawMethod == null) return;
                drawMethod.Invoke(comp, null);
            }
            catch (Exception error)
            {
                LogErrorOnce("Draw invoke failed: " + error);
            }
        }

        internal static MapComponent ComponentOf(Map map)
        {
            try
            {
                if (map == null || ofMethod == null) return null;
                return ofMethod.Invoke(null, new object[] { map }) as MapComponent;
            }
            catch { return null; }
        }

        internal static void LogErrorOnce(string text)
        {
            if (loggedRunError) return;
            loggedRunError = true;
            Log.Warning("[RimExodus.Compat] DA cloud compat: " + text);
        }

        internal static string DebugLine()
        {
            return "daGlobalCloud=" + WavesCompatMod.Settings?.daGlobalCloud
                + " enabled=" + Enabled + " bound=" + Bound
                + " gate=" + (gateOff ? "off" : gateOn ? "on" : "setting")
                + " local=" + useLocalCoords
                + " drawn=" + drawnMaps.Count + " managed=" + managedCount
                + " blit=" + GlobalCloudField.BlitCount + "/" + GlobalCloudField.BlitCountFrame
                + " rt=" + GlobalCloudField.RtWidth + "x" + GlobalCloudField.RtHeight
                + " rect=" + GlobalCloudField.WorldRect.xMin.ToString("F1") + ","
                + GlobalCloudField.WorldRect.yMin.ToString("F1") + " "
                + GlobalCloudField.WorldRect.width.ToString("F1") + "x"
                + GlobalCloudField.WorldRect.height.ToString("F1");
        }
    }

    /// <summary>
    /// 世界锚定云场：单 RT（≤2048²）+ 世界并集 rect + 世界风；每帧最多一次 Blit，
    /// 每图只发布各自的 _DA_MapFieldRect（分支 L/W）而不再重画。
    /// </summary>
    internal static class GlobalCloudField
    {
        internal const float TexelsPerCell = 2f;
        internal const int MarginCells = 128;
        internal const int MaxSide = 2048;
        internal const float CloudScale = 230f;

        internal static readonly int ID_Field = Shader.PropertyToID("_DA_MapField");
        internal static readonly int ID_Rect = Shader.PropertyToID("_DA_MapFieldRect");
        internal static readonly int ID_Ready = Shader.PropertyToID("_DA_MapFieldReady");
        internal static readonly int ID_Wind = Shader.PropertyToID("_Wind");
        internal static readonly int ID_MapTime = Shader.PropertyToID("_MapTime");
        internal static readonly int ID_Scale = Shader.PropertyToID("_Scale");
        internal static readonly int ID_FieldRect = Shader.PropertyToID("_FieldRect");

        private struct FieldKey
        {
            public float xMin, yMin, width, height, windX, windY, t, scale;

            public bool Same(in FieldKey o)
            {
                return xMin == o.xMin && yMin == o.yMin && width == o.width && height == o.height
                    && windX == o.windX && windY == o.windY && t == o.t && scale == o.scale;
            }
        }

        internal static RenderTexture rt;
        internal static Material fieldMat;
        private static bool matTried;
        private static bool rtFailed;
        private static bool loggedMaterialFail;
        private static bool loggedRtFail;
        private static bool loggedFieldFail;

        private static int preparedFrame = -1;
        private static bool preparedOk;
        private static bool hasKey;
        private static FieldKey lastKey;
        private static Rect worldRect;
        private static Vector2 worldWind;
        private static Vector4 worldWind4;
        private static float worldTime;
        private static bool hasWorldWind;
        // 2026-12-17（task-39 bug230 第二症状）：世界风速度对齐 DA 宿主地图风幅度。
        // 仅 frame host 的 Prepare(referenceWind) 更新 targetSpeed；邻图不得覆盖（host 尚未出现时用邻图 reference 兜底但不落盘）。
        // 0 = 尚未收到 host 速度（首帧/邻图先绘制时使用 reference 或上次 host 速度）。
        private static float targetSpeed;

        internal static bool HasPublished { get; private set; }
        internal static int PublishedFrame { get; private set; } = -1;
        internal static Map PublishedMap { get; private set; }
        internal static Vector2 PublishedOw { get; private set; }
        internal static Vector2 PublishedOd { get; private set; }
        internal static Vector4 PublishedRect { get; private set; }
        internal static int RtWidth { get; private set; }
        internal static int RtHeight { get; private set; }
        internal static int BlitCount { get; private set; }
        internal static int BlitCountFrame { get; private set; }
        internal static int LastBlitFrame { get; private set; } = -1;
        internal static int PrepareFrameAttempts { get; private set; }
        internal static bool PreparedThisFrame => preparedFrame == Time.frameCount && preparedOk;

        internal static Rect WorldRect => worldRect;
        internal static Vector2 WorldWind => worldWind;
        internal static Vector4 WorldWind4 => worldWind4;
        internal static float WorldTime => worldTime;
        internal static bool HasWorldWind => hasWorldWind;
        internal static float TargetSpeed => targetSpeed;

        [ThreadStatic] private static List<SeamlessTileGraph.NeighborInfo> neighbors;

        /// <summary>frame host：REF FrameHost → 真实 Current.Game.CurrentMap → fallback map（native scope 下 Find.CurrentMap 已被改写，不用）。</summary>
        private static Map ResolveFrameHost(Map fallback)
        {
            Map host = null;
            try { host = MapRuntime.Current?.Rendering?.FrameHost; }
            catch { host = null; }
            if (host == null)
            {
                try { host = Current.Game?.CurrentMap; }
                catch { host = null; }
            }
            if (host == null || host.Disposed) host = fallback;
            return host;
        }

        /// <summary>
        /// 世界风速度选择（纯函数，供离线探针与 EnsureOnce 共用）：host 用自身 DA 风幅度（clamp 0.1..1.25）并写入
        /// lastHostSpeed；邻图只用 lastHostSpeed（不覆盖）；host 尚未出现（首帧或邻图先画）时暂用邻图 reference 兜底、
        /// 不改 lastHostSpeed，host 的 Prepare 之后（同帧后续或下一帧）以 host 为准。
        /// </summary>
        internal static float ResolveWorldSpeed(bool isHost, float referenceMagnitude, float lastHostSpeed, out float newHostSpeed)
        {
            var clamped = Mathf.Clamp(referenceMagnitude, 0.1f, 1.25f);
            if (isHost)
            {
                newHostSpeed = clamped;
                return clamped;
            }
            newHostSpeed = lastHostSpeed;
            if (lastHostSpeed > 0f) return lastHostSpeed;
            return clamped;
        }

        internal static bool EnsureOnce(Map map, float t, Vector2 referenceWind)
        {
            var frame = Time.frameCount;
            var host = ResolveFrameHost(map);
            var isHost = host != null && ReferenceEquals(map, host);
            // 先更新 host 速度（即使本帧已由邻图先 Prepare 过，host 速度也写入 targetSpeed，下一帧生效，保持每帧 ≤1 Blit）。
            var speed = ResolveWorldSpeed(isHost, referenceWind.magnitude, targetSpeed, out var newTargetSpeed);
            targetSpeed = newTargetSpeed;
            if (preparedFrame == frame) return preparedOk;
            preparedFrame = frame;
            preparedOk = false;
            preparedFrameStart(frame);
            try
            {
                if (!DaCloudCompat.Bound) return false;
                if (host == null || host.Disposed) host = map;
                if (!ComputeUnionRect(host, out var rect)) return false;
                worldRect = rect;

                if (!ComputeWorldWind(t, speed)) return false;

                if (!EnsureMaterial()) return false;
                if (!EnsureRT(rect, out var w, out var h)) return false;
                RtWidth = w;
                RtHeight = h;

                var key = new FieldKey
                {
                    xMin = rect.xMin,
                    yMin = rect.yMin,
                    width = rect.width,
                    height = rect.height,
                    windX = worldWind.x,
                    windY = worldWind.y,
                    t = t,
                    scale = CloudScale
                };
                if (!hasKey || !key.Same(lastKey))
                {
                    fieldMat.SetVector(ID_Wind, worldWind4);
                    fieldMat.SetFloat(ID_MapTime, t);
                    fieldMat.SetFloat(ID_Scale, CloudScale);
                    fieldMat.SetVector(ID_FieldRect, new Vector4(rect.xMin, rect.yMin, rect.width, rect.height));
                    var active = RenderTexture.active;
                    try { Graphics.Blit(null, rt, fieldMat); }
                    finally { RenderTexture.active = active; }
                    lastKey = key;
                    hasKey = true;
                    BlitCount++;
                    BlitCountFrame++;
                    LastBlitFrame = frame;
                }
                preparedOk = true;
                return true;
            }
            catch (Exception error)
            {
                if (!loggedFieldFail)
                {
                    loggedFieldFail = true;
                    Log.Warning("[RimExodus.Compat] DA cloud field failed (falling back to DA Prepare): " + error);
                }
                preparedOk = false;
                return false;
            }
        }

        private static void preparedFrameStart(int frame)
        {
            if (lastFrameSeed != frame)
            {
                lastFrameSeed = frame;
                BlitCountFrame = 0;
                PrepareFrameAttempts++;
            }
        }

        private static int lastFrameSeed = -1;

        private static bool EnsureMaterial()
        {
            if (fieldMat != null) return true;
            if (matTried) return false;
            matTried = true;
            try
            {
                var shader = DaCloudCompat.MapCloudFieldShader();
                if (shader == null)
                {
                    if (!loggedMaterialFail)
                    {
                        loggedMaterialFail = true;
                        Log.Warning("[RimExodus.Compat] DA cloud field: DA_Shaders.MapCloudField is null; falling back to DA per-map field.");
                    }
                    return false;
                }
                if (!shader.isSupported) return false;
                fieldMat = new Material(shader) { name = "Rex_DA_MapCloudField" };
                return true;
            }
            catch (Exception error)
            {
                if (!loggedMaterialFail)
                {
                    loggedMaterialFail = true;
                    Log.Warning("[RimExodus.Compat] DA cloud field material failed: " + error.Message);
                }
                return false;
            }
        }

        private static bool EnsureRT(Rect rect, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (rtFailed) return false;
            if (rect.width <= 0f || rect.height <= 0f) return false;

            var density = Mathf.Min(TexelsPerCell, Mathf.Min(MaxSide / rect.width, MaxSide / rect.height));
            if (density < 0.25f)
            {
                if (!loggedRtFail)
                {
                    loggedRtFail = true;
                    Log.Warning("[RimExodus.Compat] DA cloud field: union rect too large (" + rect.width + "x" + rect.height + "); falling back to DA.");
                }
                return false;
            }
            width = Mathf.Clamp(Mathf.CeilToInt(rect.width * density), 1, MaxSide);
            height = Mathf.Clamp(Mathf.CeilToInt(rect.height * density), 1, MaxSide);

            if (rt != null && rt.width == width && rt.height == height && rt.IsCreated())
            {
                return true;
            }
            if (rt != null)
            {
                try
                {
                    if (RenderTexture.active == rt) RenderTexture.active = null;
                    rt.Release();
                    UnityEngine.Object.Destroy(rt);
                }
                catch { }
                rt = null;
                hasKey = false;
            }

            RenderTextureFormat fmt;
            if (SystemInfo.SupportsRenderTextureFormat((RenderTextureFormat)23)) fmt = (RenderTextureFormat)23;
            else if (SystemInfo.SupportsRenderTextureFormat((RenderTextureFormat)13)) fmt = (RenderTextureFormat)13;
            else if (SystemInfo.SupportsRenderTextureFormat((RenderTextureFormat)2)) fmt = (RenderTextureFormat)2;
            else
            {
                rtFailed = true;
                if (!loggedRtFail)
                {
                    loggedRtFail = true;
                    Log.Warning("[RimExodus.Compat] DA cloud field: no 16-bit two-channel render texture format; falling back to DA.");
                }
                return false;
            }

            try
            {
                var created = new RenderTexture(width, height, 0, fmt, RenderTextureReadWrite.Linear)
                {
                    name = "Rex_DA_MapCloudField",
                    filterMode = FilterMode.Bilinear,
                    wrapMode = TextureWrapMode.Clamp,
                    useMipMap = false,
                    autoGenerateMips = false,
                    anisoLevel = 0
                };
                if (!created.Create())
                {
                    UnityEngine.Object.Destroy(created);
                    rtFailed = true;
                    if (!loggedRtFail)
                    {
                        loggedRtFail = true;
                        Log.Warning("[RimExodus.Compat] DA cloud field: could not create " + width + "x" + height + " RT; falling back to DA.");
                    }
                    return false;
                }
                rt = created;
                hasKey = false;
                return true;
            }
            catch (Exception error)
            {
                rtFailed = true;
                if (!loggedRtFail)
                {
                    loggedRtFail = true;
                    Log.Warning("[RimExodus.Compat] DA cloud field RT failed: " + error.Message);
                }
                return false;
            }
        }

        private static bool ComputeUnionRect(Map host, out Rect rect)
        {
            rect = default;
            if (host == null) return false;
            float minX = float.MaxValue, minZ = float.MaxValue;
            float maxX = float.MinValue, maxZ = float.MinValue;
            var any = false;

            if (Accumulate(host, ref minX, ref minZ, ref maxX, ref maxZ)) any = true;
            try
            {
                var list = neighbors ?? (neighbors = new List<SeamlessTileGraph.NeighborInfo>());
                list.Clear();
                SeamlessTileGraph.PopulateNeighbors(host, list);
                for (var i = 0; i < list.Count; i++)
                {
                    var m = list[i].map;
                    if (Accumulate(m, ref minX, ref minZ, ref maxX, ref maxZ)) any = true;
                }
            }
            catch
            {
                // 邻居读取失败时只使用 host 的 rect，仍按世界锚处理。
            }
            if (!any) return false;
            var w = maxX - minX;
            var h = maxZ - minZ;
            if (w <= 0f || h <= 0f) return false;
            rect = new Rect(minX - MarginCells, minZ - MarginCells, w + MarginCells * 2f, h + MarginCells * 2f);
            return true;
        }

        private static bool Accumulate(Map map, ref float minX, ref float minZ, ref float maxX, ref float maxZ)
        {
            if (map == null || map.Disposed) return false;
            try
            {
                if (IncrementalMapGenerator.IsGenerating(map)) return false;
            }
            catch { }
            var o = RoundVec(WaveSeamContext.OriginOf(map) ?? Vector2.zero);
            var sx = map.Size.x;
            var sz = map.Size.z;
            if (o.x < minX) minX = o.x;
            if (o.y < minZ) minZ = o.y;
            if (o.x + sx > maxX) maxX = o.x + sx;
            if (o.y + sz > maxZ) maxZ = o.y + sz;
            return true;
        }

        internal static Vector2 RoundVec(Vector2 v)
        {
            return new Vector2(Mathf.Round(v.x), Mathf.Round(v.y));
        }

        /// <summary>
        /// 世界风只统一方向（世界种子相位 + 随时间缓慢变化的 Perlin 角度），速度幅度取 DA 宿主地图风
        /// （task-39：原实现 0.9*(0.65+0.55*Perlin) 约 0.58–1.08、t=0 时 0.882，约宿主地图 0.43 的 2 倍；
        /// 现直接用 host 传入的参考风幅度 targetSpeed，保持暂停 t=0 的角度/相位公式不变）。
        /// </summary>
        private static bool ComputeWorldWind(float t, float speed)
        {
            try
            {
                var seed = Find.World?.info?.seedString ?? string.Empty;
                ulong h = 14695981039346656037UL;
                for (var i = 0; i < seed.Length; i++)
                {
                    var c = seed[i];
                    h ^= (byte)(c & 0xFF);
                    h *= 1099511628211UL;
                    h ^= (byte)(c >> 8);
                    h *= 1099511628211UL;
                }
                var phase = (h & 0xFFFFFFUL) / 16777216f;
                const float PI2 = Mathf.PI * 2f;
                var angle = phase * PI2
                    + (Mathf.PerlinNoise(t * 0.013f + phase * 7.13f, 0.37f) - 0.5f) * 2.6f;
                speed = Mathf.Clamp(speed, 0.1f, 1.25f);
                worldWind = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * speed;
                worldWind4 = new Vector4(worldWind.x, worldWind.y, 0f, 0f);
                worldTime = t;
                hasWorldWind = true;
                return true;
            }
            catch
            {
                hasWorldWind = false;
                return false;
            }
        }

        internal static bool PublishForMap(Map map)
        {
            if (!preparedOk || rt == null || !hasWorldWind || map == null) return false;
            try
            {
                var ow = RoundVec(WaveSeamContext.OriginOf(map) ?? Vector2.zero);
                var od = Vector2.zero;
                try
                {
                    var plan = MapRenderPlan.CurrentNativeView;
                    if (plan != null && ReferenceEquals(plan.Source, map))
                    {
                        var m = plan.Transform.Matrix;
                        od = new Vector2(m.m03, m.m23);
                    }
                }
                catch { }

                Vector4 fieldRect;
                if (DaCloudCompat.UseLocalCoords)
                {
                    // 分支 L：shader 用图本地 / 对象坐标采样。
                    fieldRect = new Vector4(worldRect.xMin - ow.x, worldRect.yMin - ow.y,
                        1f / worldRect.width, 1f / worldRect.height);
                }
                else
                {
                    // 分支 W（默认）：shader 用 display 世界坐标采样（含 plan 平移）。
                    var shift = ow - od;
                    fieldRect = new Vector4(worldRect.xMin - shift.x, worldRect.yMin - shift.y,
                        1f / worldRect.width, 1f / worldRect.height);
                }

                Shader.SetGlobalTexture(ID_Field, rt);
                Shader.SetGlobalVector(ID_Rect, fieldRect);
                Shader.SetGlobalFloat(ID_Ready, 1f);
                HasPublished = true;
                PublishedFrame = Time.frameCount;
                PublishedMap = map;
                PublishedOw = ow;
                PublishedOd = od;
                PublishedRect = fieldRect;
                return true;
            }
            catch (Exception error)
            {
                if (!loggedFieldFail)
                {
                    loggedFieldFail = true;
                    Log.Warning("[RimExodus.Compat] DA cloud field publish failed: " + error.Message);
                }
                return false;
            }
        }

        internal static void Release()
        {
            try
            {
                if (rt != null)
                {
                    if (RenderTexture.active == rt) RenderTexture.active = null;
                    rt.Release();
                    UnityEngine.Object.Destroy(rt);
                }
            }
            catch { }
            try { if (fieldMat != null) UnityEngine.Object.Destroy(fieldMat); }
            catch { }
            rt = null;
            fieldMat = null;
            matTried = false;
            rtFailed = false;
            hasKey = false;
            preparedFrame = -1;
            preparedOk = false;
            hasWorldWind = false;
            worldWind = Vector2.zero;
            worldWind4 = Vector4.zero;
            worldTime = 0f;
            targetSpeed = 0f;
            worldRect = default;
            HasPublished = false;
            PublishedFrame = -1;
            PublishedMap = null;
            PublishedOw = Vector2.zero;
            PublishedOd = Vector2.zero;
            PublishedRect = Vector4.zero;
            RtWidth = 0;
            RtHeight = 0;
            BlitCountFrame = 0;
            lastFrameSeed = -1;
            try { Shader.SetGlobalFloat(ID_Ready, 0f); }
            catch { }
        }
    }

    // ================= A 的 6 个补丁类（全部由 DaCloudCompat.Install 手工绑定） =================

    internal static class Patch_DaAtmosphere_Draw
    {
        internal static bool Prefix(object __instance, out bool __state)
        {
            __state = false;
            try
            {
#if RIMEXODUS_DEV_PROBES
                DaCloudProbe.BeginFrame();
#endif
                if (!DaCloudCompat.Installed || !DaCloudCompat.Bound) return true;
                if (!DaCloudCompat.Enabled)
                {
#if RIMEXODUS_DEV_PROBES
                    var probeComp = __instance as MapComponent;
                    if (probeComp != null && probeComp.map != null)
                    {
                        var probeInScope = false;
                        try { probeInScope = MapRenderPlan.CurrentNativeView != null; }
                        catch { }
                        DaCloudProbe.OnDrawUnmanaged(probeComp, probeComp.map, probeInScope);
                    }
#endif
                    return true;
                }
                DaCloudCompat.ResetFrameIfNeeded();
                var comp = __instance as MapComponent;
                var map = comp?.map;
                if (comp == null || map == null || map.Disposed) return true;

                if (DaCloudCompat.AlreadyDrawn(map))
                {
#if RIMEXODUS_DEV_PROBES
                    DaCloudProbe.OnDrawDuplicate(map, DaCloudCompat.WrTypeExists);
#endif
                    return false;
                }
                DaCloudCompat.MarkDrawn(map);

                bool inScope;
                try { inScope = MapRenderPlan.CurrentNativeView != null; }
                catch { inScope = false; }
                if (inScope)
                {
                    DaCloudCompat.SetActive(comp, map, true);
                    __state = true;
                }
                else
                {
                    DaCloudCompat.SetActive(comp, map, false);
#if RIMEXODUS_DEV_PROBES
                    DaCloudProbe.OnDrawUnmanaged(comp, map, inScope);
#endif
                }
                return true;
            }
            catch (Exception error)
            {
                DaCloudCompat.LogErrorOnce("Draw prefix failed: " + error.Message);
                return true;
            }
        }

        internal static void Postfix(bool __state)
        {
            if (!__state) return;
#if RIMEXODUS_DEV_PROBES
            DaCloudProbe.OnDrawManaged(DaCloudCompat.ActiveComp, DaCloudCompat.ActiveMap, true);
#endif
            DaCloudCompat.ClearActive();
        }

        internal static Exception Finalizer(Exception __exception, bool __state)
        {
            if (__state) DaCloudCompat.ClearActive();
            return __exception;
        }
    }

    internal static class Patch_DaCloudField_Prepare
    {
        internal static bool Prefix(Map __0, Vector2 __1, float __2, float __3)
        {
            try
            {
                if (!DaCloudCompat.Enabled || !DaCloudCompat.ActiveManaged)
                {
#if RIMEXODUS_DEV_PROBES
                    if (__0 != null) DaCloudProbe.OnPrepare(__0, __1, __2, __3, false);
#endif
                    return true;
                }
                var map = DaCloudCompat.ActiveMap;
                if (map == null || (__0 != null && !ReferenceEquals(__0, map)))
                {
#if RIMEXODUS_DEV_PROBES
                    if (__0 != null) DaCloudProbe.OnPrepare(__0, __1, __2, __3, false);
#endif
                    return true;
                }

                var ok = GlobalCloudField.EnsureOnce(map, __2, __1);
#if RIMEXODUS_DEV_PROBES
                DaCloudProbe.OnPrepare(map, __1, __2, __3, ok);
#endif
                if (!ok) return true;
                if (!GlobalCloudField.PublishForMap(map)) return true;
                return false;
            }
            catch (Exception error)
            {
                DaCloudCompat.LogErrorOnce("Prepare prefix failed: " + error.Message);
                return true;
            }
        }
    }

    internal static class Patch_DaCloudField_Unpublish
    {
        internal static bool Prefix()
        {
            try
            {
                var managed = DaCloudCompat.Enabled && DaCloudCompat.ActiveManaged;
#if RIMEXODUS_DEV_PROBES
                if (!managed) DaCloudProbe.OnUnpublish(DaCloudCompat.ActiveMap);
#endif
                if (!managed) return true;
                if (!GlobalCloudField.HasPublished) return true;
#if RIMEXODUS_DEV_PROBES
                DaCloudProbe.OnUnpublish(DaCloudCompat.ActiveMap);
#endif
                return false;
            }
            catch
            {
                return true;
            }
        }
    }

    internal static class Patch_DaCloud_DrawQuad
    {
        internal static bool Prefix(Material __0, Vector3 __1, float __2)
        {
            try
            {
                if (__0 == null) return true;
                var managed = DaCloudCompat.Enabled && DaCloudCompat.ActiveManaged;
                var shadow = DaCloudCompat.IsShadowMaterial(__0);
#if RIMEXODUS_DEV_PROBES
                DaCloudProbe.OnDrawQuad(__0, __1, __2, shadow, managed ? DaCloudCompat.ActiveMap : null);
#endif
                // 只有全局场本帧真的发布成功时才用世界风；否则保持 DA 原参数（兜底路径）。
                if (!managed || !shadow) return true;
                if (!GlobalCloudField.HasWorldWind) return true;
                if (GlobalCloudField.PublishedFrame != Time.frameCount) return true;
                __0.SetVector(GlobalCloudField.ID_Wind, GlobalCloudField.WorldWind4);
                return true;
            }
            catch
            {
                return true;
            }
        }
    }

    internal static class Patch_Map_MapUpdate_DaCloud
    {
        internal static void Postfix(Map __instance)
        {
            try
            {
                if (!DaCloudCompat.Installed || !DaCloudCompat.Bound) return;
                if (!DaCloudCompat.Enabled) return;
                if (DaCloudCompat.WrTypeExists) return;
                if (__instance == null || __instance.Disposed) return;
                if (!WorldRendererUtility.DrawingMap || LongEventHandler.ShouldWaitForEvent) return;

                MapRenderPlan plan;
                try { plan = MapRenderPlan.CurrentNativeView; }
                catch { plan = null; }
                if (plan == null || !ReferenceEquals(plan.Source, __instance)) return;

                DaCloudCompat.ResetFrameIfNeeded();
                if (DaCloudCompat.AlreadyDrawn(__instance)) return;

                Map host;
                try { host = MapRuntime.Current?.Rendering?.FrameHost; }
                catch { host = null; }
                if (host == null) return;

                var comp = DaCloudCompat.ComponentOf(__instance);
                if (comp == null) return;

                var isHost = ReferenceEquals(host, __instance);
#if RIMEXODUS_DEV_PROBES
                DaCloudProbe.OnMapUpdate(__instance, host, isHost);
#endif
                if (isHost)
                {
                    DaCloudCompat.InvokeDraw(comp);
                    return;
                }

                if (DaCloudCompat.GetDASettings() == null || !DaCloudCompat.GetMapCloudShadows()) return;
                var oldPrecip = DaCloudCompat.IsMapPrecipitation;
                var oldHaze = DaCloudCompat.IsMapHaze;
                var oldEvents = DaCloudCompat.IsMapEvents;
                try
                {
                    DaCloudCompat.IsMapPrecipitation = false;
                    DaCloudCompat.IsMapHaze = false;
                    DaCloudCompat.IsMapEvents = false;
                    DaCloudCompat.InvokeDraw(comp);
                }
                finally
                {
                    DaCloudCompat.IsMapPrecipitation = oldPrecip;
                    DaCloudCompat.IsMapHaze = oldHaze;
                    DaCloudCompat.IsMapEvents = oldEvents;
                }
            }
            catch (Exception error)
            {
                DaCloudCompat.LogErrorOnce("MapUpdate postfix failed: " + error.Message);
            }
        }
    }

    internal static class Patch_CurrentGame_DaRelease
    {
        internal static void Prefix()
        {
            try
            {
                GlobalCloudField.Release();
                DaCloudCompat.ResetAll();
                WrNativeFix.ReleaseAllStates();
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] DA cloud release failed: " + error.Message);
            }
        }
    }
}
