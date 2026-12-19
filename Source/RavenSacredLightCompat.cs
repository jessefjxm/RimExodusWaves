using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimExodus;
using UnityEngine;
using Verse;
using WaylithMaterial = Waylith.Rendering.Material;
using WaylithShader = Waylith.Rendering.Shader;

namespace RimExodusWaves
{
    /// <summary>
    /// bug241（用户标 bug236）：RavenRace 浴日中枢「全图辉光」的屏幕后处理在 native 多图下露馅。
    ///
    /// Raven 的 RavenSacredLightClip 是宿主单图的 waylith 全屏后处理：shader 用 host map.Size
    /// 做方形 step 硬切，而 RE native 下 host 的“真地图”是六边形 footprint，且相机能看到邻图
    /// （光带先越过真接缝进入邻图，再在方形边 x=mapSize 硬切）。本类只改 WavesCompat：
    /// - 软绑定 RavenSacredLightClip（不引用 Raven 程序集、不改 Raven 源/资源/ClMaterialPool 共享材质）；
    /// - Harmony Prefix BuildFrame：在 native 多图 + 设置开 + 门控未开时，把 clip 私有 material
    ///   字段换成本 mod 的 WavesRavenSacredLightFade（复制 SacredLight 视觉公式 + 六边形边界
    ///   24 格 fade）；并用 clip 私有 properties 注入 `_WavesRavenEdge0..5` / `_WavesRavenMask`；
    /// - host = Find.CurrentMap（Efx PostFx 阶段无 MapRenderScope，即真实 focus）；host 在 native
    ///   使用 identity 矩阵，world 即 host 本地 (x,z)，无显示偏移；六边形用
    ///   SeamlessPolygonGeometry.BuildPolygonVertices(host.Tile.tileId, host.Size.x)，
    ///   5/6 边全开，band = DaHazeGeometry.Band = 24（与天气边界一致）；
    /// - legacy / native off / Raven 缺失 / shader 不可用 / 绑定失败 / 设置关 / 门控开
    ///   → fail-open 保留原 Ravens 材质与行为；不逐帧抛异常（log once）。
    /// - 世界空间跨图（bug241 跟进）：激活时 Prefix 接管 BuildFrame 并返回 false，由
    ///   RavenSacredLightWorld 对全部已加载地图按 Map 维护 Raven 等价 fade 状态（切焦持久）、
    ///   host+非 host 所有有源地图都生成 pass；邻图 hub 与六边形 footprint 用 RE 邻图偏移
    ///   （NeighborViewOffset / 链接 BFS，含 2-hop）平移到 host 本地坐标；邻图 pass 用
    ///   mask.w=1 关闭方形 `_MapSize` guard（host 本地坐标可为负），host pass 保持原样
    ///   （mask.w=0 + host `_MapSize`）。原版在 Find.CurrentMap 无源时提前 return 导致整层
    ///   消失的问题因此修复；Raven/RimUnity 软绑定失败或异常时回退原 BuildFrame。
    /// </summary>
    internal static class RavenSacredLightCompat
    {
        internal const string ShaderDefName = "WavesRavenSacredLightFade";
        private const string OurMaterialName = "WavesRavenSacredLightFade.ScreenEfx";
        private const string RavenShaderName = "Raven/SacredLight";
        private const string RavenMaterialName = "RavenSacredLight.ScreenEfx";
        private const string GateFileName = "rex-raven-sacred-light-fade-off";
        private const int ShaderRetryFrames = 30;
        private const int GateCheckFrames = 30;
        private const int MaxEdges = 6;
        private const float Band = DaHazeGeometry.Band;

        internal static bool Installed { get; private set; }
        internal static bool Bound { get; private set; }
        internal static string BindFailure { get; private set; }

        private static Type clipType;
        private static bool clipFound;
        private static MethodInfo buildFrameMethod;
        private static FieldInfo materialField;
        private static FieldInfo propertiesField;
        private static FieldInfo mapField;
        private static Type materialFieldType;
        private static Type frameBuilderType;

        private static bool loggedBindFailure;
        private static bool loggedShaderMissing;
        private static bool loggedUnknownMaterial;
        private static bool loggedRuntimeError;
        private static bool loggedPolygonError;
        private static bool loggedActive;
        private static bool loggedUnsupportedMaterialType;

        private static bool shadersReady;
        private static bool shaderFailed;
        private static int shaderAttemptFrame = -99999;
        private static WaylithShader waylithShader;
        // NOTE: do not keep a static UnityEngine.Shader/Material field here:
        // StaticConstructorOnStartupUtility warns for Unity asset fields in types without
        // [StaticConstructorOnStartup]. Resolve the Unity shader wrapper on demand instead
        // (UnityEngine.Shader.ForDef caches it by defName).
        private static MethodInfo clMaterialPoolGet;
        private static bool clMaterialPoolLookedUp;

        private static int gateCheckedFrame = -99999;
        private static bool gateOff;

#if RIMEXODUS_DEV_PROBES
        internal static object ProbeClip;
        internal static int ProbeBuildFrameCalls;
        internal static int ProbeActiveCalls;
        internal static int ProbeSwapAttempts;
        internal static int ProbeSwapSuccesses;
        internal static int ProbeRestoreAttempts;
        internal static int ProbeRestoreSuccesses;
        internal static string ProbeLastError;
        internal static bool ProbeShadersReady => shadersReady;
        internal static bool ProbeShaderFailed => shaderFailed;
        internal static bool ProbeShadersResolved => waylithShader != null;
        internal static bool ProbeShaderHasErrors => waylithShader != null && waylithShader.HasErrors;
        internal static bool ProbeGateOff => RefreshGateSafe();
        internal static bool ProbeIsActiveNow() => IsActiveNow();
        internal static int ProbeEdgeCount => hostEdgeCount;
        internal static int ProbeCachedTile => cachedTile;
        internal static bool ProbeBound => Bound;
        internal static bool ProbeInstalled => Installed;
        internal static bool ProbeClipFound => clipFound;
        internal static string ProbeBindFailure => BindFailure;
        private const string MagentaGateFileName = "rex-raven-sacred-light-magenta";
#endif

        private static int neighborFrame = -99999;
        private static bool neighborResult;

        private struct Edge
        {
            internal float nx;
            internal float nz;
            internal float c;
        }

        private static readonly Edge[] edges = new Edge[MaxEdges];
        private static Map cachedMap;
        private static int cachedTile = int.MinValue;
        private static int cachedSizeX = -1;
        private static int cachedSizeZ = -1;
        private static int hostEdgeCount;
        private static float hostMinX;
        private static float hostMaxX;
        private static float hostMinZ;
        private static float hostMaxZ;

        private static readonly int[] EdgeIds =
        {
            UnityEngine.Shader.PropertyToID("_WavesRavenEdge0"),
            UnityEngine.Shader.PropertyToID("_WavesRavenEdge1"),
            UnityEngine.Shader.PropertyToID("_WavesRavenEdge2"),
            UnityEngine.Shader.PropertyToID("_WavesRavenEdge3"),
            UnityEngine.Shader.PropertyToID("_WavesRavenEdge4"),
            UnityEngine.Shader.PropertyToID("_WavesRavenEdge5")
        };
        private static readonly int MaskId = UnityEngine.Shader.PropertyToID("_WavesRavenMask");
        private static readonly Color DefaultColor = new Color(1f, 0.9f, 0.62f, 1f);

        internal static void Install(Harmony harmony)
        {
            if (Installed) return;
            Installed = true;
            try
            {
                clipType = FindClipType();
                if (clipType == null)
                {
                    clipFound = false;
                    BindFailure = "RavenSacredLightClip type not found in loaded assemblies";
                    LogWarningOnce(
                        "[RimExodus.Compat] Raven SacredLight fade: " + BindFailure
                        + " (full name RavenRace.Features.PostProcessing.SacredLight.RavenSacredLightClip); "
                        + "original Raven material is kept.");
                    return;
                }
                clipFound = true;
                materialField = clipType.GetField("material", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    ?? AccessTools.Field(clipType, "material");
                propertiesField = clipType.GetField("properties", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    ?? AccessTools.Field(clipType, "properties");
                mapField = clipType.GetField("map", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    ?? AccessTools.Field(clipType, "map");
                try
                {
                    var methods = clipType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    for (var i = 0; i < methods.Length; i++)
                        if (methods[i].Name == "BuildFrame") { buildFrameMethod = methods[i]; break; }
                }
                catch { }
                if (buildFrameMethod == null) buildFrameMethod = AccessTools.Method(clipType, "BuildFrame");
                try
                {
                    var frameParams = buildFrameMethod != null ? buildFrameMethod.GetParameters() : null;
                    if (frameParams != null && frameParams.Length == 1) frameBuilderType = frameParams[0].ParameterType;
                }
                catch { frameBuilderType = null; }
                if (harmony == null || buildFrameMethod == null || materialField == null || propertiesField == null)
                {
                    BindFailure = "RavenSacredLightClip member(s) not found";
                    LogWarningOnce(
                        "[RimExodus.Compat] Raven SacredLight fade binding failed (" + BindFailure
                        + "); original Raven SacredLight behaviour is kept.");
                    return;
                }
                materialFieldType = materialField.FieldType;
                var prefix = AccessTools.Method(typeof(RavenSacredLightCompat), nameof(BuildFramePrefix));
                if (prefix == null)
                {
                    BindFailure = "BuildFramePrefix not found";
                    LogWarningOnce("[RimExodus.Compat] Raven SacredLight fade binding failed (" + BindFailure + ").");
                    return;
                }
                harmony.Patch(buildFrameMethod, prefix: new HarmonyMethod(prefix) { priority = Priority.First });
                if (materialFieldType == typeof(WaylithMaterial))
                {
                    // Defensive branch for a future Raven that stores a Waylith material directly:
                    // Raven's own OnRelease would not dispose it; release ours here.
                    var release = AccessTools.Method(clipType, "OnRelease");
                    var releasePrefix = AccessTools.Method(typeof(RavenSacredLightCompat), nameof(OnReleasePrefix));
                    if (release != null && releasePrefix != null)
                        harmony.Patch(release, prefix: new HarmonyMethod(releasePrefix));
                }
                Bound = true;
            }
            catch (Exception error)
            {
                Bound = false;
                BindFailure = error.Message;
                LogWarningOnce(
                    "[RimExodus.Compat] Raven SacredLight fade binding failed (" + error.Message
                    + "); original Raven SacredLight behaviour is kept.");
            }
        }

        /// <summary>
        /// Harmony 3's AccessTools.TypeByName can miss internal types in mod assemblies loaded
        /// under a different AssemblyLoadContext (bug241 live finding). Walk loaded assemblies
        /// explicitly first, then fall back to AccessTools.TypeByName.
        /// </summary>
        private static Type FindClipType()
        {
            return FindLoadedType("RavenRace.Features.PostProcessing.SacredLight.RavenSacredLightClip");
        }

        internal static Type FindLoadedType(string fullName)
        {
            try
            {
                var assemblies = AppDomain.CurrentDomain.GetAssemblies();
                for (var i = 0; i < assemblies.Length; i++)
                {
                    var asm = assemblies[i];
                    if (asm == null) continue;
                    if (asm.IsDynamic) continue;
                    try
                    {
                        var type = asm.GetType(fullName, false);
                        if (type != null) return type;
                    }
                    catch { }
                }
            }
            catch { }
            try
            {
                var all = GenTypes.AllTypes;
                if (all != null)
                    for (var i = 0; i < all.Count; i++)
                        if (all[i] != null && all[i].FullName == fullName) return all[i];
            }
            catch { }
            try { return AccessTools.TypeByName(fullName); }
            catch { return null; }
        }

        private static void LogWarningOnce(string message)
        {
            if (loggedBindFailure) return;
            loggedBindFailure = true;
            try { Log.Warning(message); } catch { }
        }

        private static void LogShaderMissing()
        {
            if (loggedShaderMissing) return;
            loggedShaderMissing = true;
            shaderFailed = true;
            try
            {
                Log.Warning("[RimExodus.Compat] Raven SacredLight fade disabled: shader def "
                    + ShaderDefName + " is missing or unsupported; original square boundary is kept.");
            }
            catch { }
        }

        private static void LogUnknownMaterial(object material)
        {
            if (loggedUnknownMaterial) return;
            loggedUnknownMaterial = true;
            try
            {
                Log.Warning("[RimExodus.Compat] Raven SacredLight fade: unexpected material type/name ("
                    + DescribeMaterial(material) + "); original Raven material is kept.");
            }
            catch { }
        }

        private static void LogRuntimeErrorOnce(Exception error)
        {
            if (loggedRuntimeError) return;
            loggedRuntimeError = true;
            try
            {
                Log.Warning("[RimExodus.Compat] Raven SacredLight fade runtime error ("
                    + error.GetType().Name + ": " + error.Message + "); fallback to original Raven path.");
            }
            catch { }
        }

        private static void LogPolygonError(string reason)
        {
            if (loggedPolygonError) return;
            loggedPolygonError = true;
            try
            {
                Log.Warning("[RimExodus.Compat] Raven SacredLight fade: host hex polygon unavailable ("
                    + reason + "); using original square mask.");
            }
            catch { }
        }

        internal static string StatusSummary()
        {
            try
            {
                if (!Installed) return "deferred";
                if (!clipFound) return "missing";
                if (!Bound) return "fail";
                if (!SettingsEnabled()) return "off";
                if (!NativeRenderingActive()) return "off";
                if (RefreshGateSafe()) return "off";
                if (!shadersReady)
                {
                    if (EnsureShaders()) return "fade";
                    return shaderFailed ? "fail" : "pending";
                }
                return "fade";
            }
            catch
            {
                return "fail";
            }
        }

        private static bool SettingsEnabled()
        {
            try
            {
                var settings = WavesCompatMod.Settings;
                return settings == null || settings.ravenSacredLightFade;
            }
            catch { return false; }
        }

        private static bool NativeRenderingActive()
        {
            try { return RimExodus.SeamlessNativeRendering.Enabled; }
            catch { return false; }
        }

        private static bool RefreshGateSafe()
        {
            int frame = -1;
            try { frame = Time.frameCount; } catch { }
            return RefreshGate(frame);
        }

        private static bool RefreshGate(int frame)
        {
            if (gateCheckedFrame >= 0 && frame - gateCheckedFrame < GateCheckFrames) return gateOff;
            gateCheckedFrame = frame;
            bool off = false;
            try
            {
                off = System.IO.File.Exists(System.IO.Path.Combine(
                    System.IO.Path.GetTempPath(), GateFileName));
            }
            catch { off = false; }
            gateOff = off;
            return gateOff;
        }

        private static bool HasDirectNeighbor(Map host)
        {
            if (host == null) return false;
            int frame = -1;
            try { frame = Time.frameCount; } catch { }
            if (neighborFrame == frame) return neighborResult;
            neighborFrame = frame;
            neighborResult = false;
            try
            {
                var maps = Find.Maps;
                if (maps != null)
                {
                    for (var i = 0; i < maps.Count; i++)
                    {
                        var map = maps[i];
                        if (map == null || map == host || map.Disposed) continue;
                        // Native multi-map means another loaded map exists. We do not require
                        // TryProject here: the host may be a non-seamless parent whose links are
                        // only registered at runtime; requiring a successful projection could
                        // silently disable the fix in the exact bug241 save.
                        neighborResult = true;
                        break;
                    }
                }
            }
            catch { neighborResult = false; }
            return neighborResult;
        }

        private static bool IsActiveNow()
        {
            try
            {
                if (!SettingsEnabled() || !NativeRenderingActive()) return false;
                if (RefreshGateSafe()) return false;
                var host = Find.CurrentMap;
                if (host == null || host.Disposed) return false;
                return HasDirectNeighbor(host);
            }
            catch { return false; }
        }

        private static bool EnsureShaders()
        {
            if (shadersReady) return true;
            if (!UnityEngine.Shader.EngineRegistryReady) return false;
            int frame = -1;
            try { frame = Time.frameCount; } catch { }
            if (shaderAttemptFrame >= 0 && frame - shaderAttemptFrame < ShaderRetryFrames) return false;
            shaderAttemptFrame = frame;
            try
            {
                if (DefDatabase<ShaderDef>.GetNamedSilentFail(ShaderDefName) == null)
                {
                    LogShaderMissing();
                    return false;
                }
                if (!Waylith.Rendering.ShaderRegistry.TryResolve(ShaderDefName, out var resolved)
                    || resolved == null || resolved.HasErrors)
                {
                    LogShaderMissing();
                    return false;
                }
                waylithShader = resolved;
                if (ResolveUnityShader() == null)
                {
                    LogShaderMissing();
                    return false;
                }
                shadersReady = true;
                shaderFailed = false;
                return true;
            }
            catch (Exception error)
            {
                shaderFailed = true;
                if (!loggedShaderMissing)
                {
                    loggedShaderMissing = true;
                    try
                    {
                        Log.Warning("[RimExodus.Compat] Raven SacredLight fade: shader resolve failed ("
                            + error.Message + "); original Raven material is kept.");
                    }
                    catch { }
                }
                return false;
            }
        }

        private static UnityEngine.Shader ResolveUnityShader()
        {
            try
            {
                if (!shadersReady && waylithShader == null) return null;
                if (DefDatabase<ShaderDef>.GetNamedSilentFail(ShaderDefName) == null) return null;
                return UnityEngine.Shader.ForDef(ShaderDefName, waylithShader);
            }
            catch { return null; }
        }

        private static string DescribeMaterial(object material)
        {
            if (material == null) return "null";
            try
            {
                var shaderName = GetShaderName(material);
                var name = GetMaterialName(material);
                return (material.GetType().FullName ?? "?") + " name=" + (name ?? "?")
                    + " shader=" + (shaderName ?? "?");
            }
            catch { return material.GetType().FullName ?? "?"; }
        }

        private static string GetShaderName(object material)
        {
            if (material is UnityEngine.Material unity)
            {
                var shader = unity.shader;
                return shader != null ? shader.name : null;
            }
            if (material is WaylithMaterial waylith)
            {
                var shader = waylith.Shader;
                return shader != null ? shader.Name : null;
            }
            return null;
        }

        private static string GetMaterialName(object material)
        {
            if (material is UnityEngine.Material unity) return unity.name;
            if (material is WaylithMaterial waylith) return waylith.DebugName;
            return null;
        }

        private static bool IsOurMaterial(object material)
        {
            if (material == null) return false;
            try
            {
                var name = GetMaterialName(material);
                if (string.Equals(name, OurMaterialName, StringComparison.Ordinal)) return true;
                return string.Equals(GetShaderName(material), ShaderDefName, StringComparison.Ordinal);
            }
            catch { return false; }
        }

        private static bool IsRavenMaterial(object material)
        {
            if (material == null) return false;
            try
            {
                var shader = GetShaderName(material);
                if (string.Equals(shader, RavenShaderName, StringComparison.Ordinal)) return true;
                return string.Equals(GetMaterialName(material), RavenMaterialName, StringComparison.Ordinal);
            }
            catch { return false; }
        }

        private static Color GetMaterialColor(object material)
        {
            try
            {
                if (material is UnityEngine.Material unity) return unity.color;
                // Waylith.Rendering.Material.GetColor uses Waylith.Math.Color; the real Raven
                // material is a UnityStubs UnityEngine.Material, and its _Color is the def default.
                return DefaultColor;
            }
            catch { }
            return DefaultColor;
        }

        private static bool TrySwapMaterial(object clip, object current)
        {
            if (!EnsureShaders()) return false;
            try
            {
                if (materialFieldType == typeof(UnityEngine.Material))
                {
                    var unityShader = ResolveUnityShader();
                    if (unityShader == null)
                    {
                        LogShaderMissing();
                        return false;
                    }
                    var color = current != null ? GetMaterialColor(current) : DefaultColor;
                    var replacement = new UnityEngine.Material(unityShader)
                    {
                        name = OurMaterialName
                    };
                    try { replacement.color = color; } catch { }
                    materialField.SetValue(clip, replacement);
                    DestroyRavenClone(current);
                    return true;
                }
                if (materialFieldType == typeof(WaylithMaterial))
                {
                    var color = current != null ? GetMaterialColor(current) : DefaultColor;
                    var replacement = new WaylithMaterial(waylithShader, OurMaterialName);
                    try
                    {
                        replacement.SetColor(UnityEngine.Shader.PropertyToID("_Color"),
                            new System.Numerics.Vector4(color.r, color.g, color.b, color.a));
                    }
                    catch { }
                    materialField.SetValue(clip, replacement);
                    if (current is WaylithMaterial old && IsRavenMaterial(old))
                    {
                        try { old.Dispose(); } catch { }
                    }
                    return true;
                }
                if (!loggedUnsupportedMaterialType)
                {
                    loggedUnsupportedMaterialType = true;
                    try
                    {
                        Log.Warning("[RimExodus.Compat] Raven SacredLight fade: unsupported material field type "
                            + (materialFieldType?.FullName ?? "?") + "; original Raven material is kept.");
                    }
                    catch { }
                }
                return false;
            }
            catch (Exception error)
            {
                LogRuntimeErrorOnce(error);
                return false;
            }
        }

        private static void DestroyRavenClone(object material)
        {
            try
            {
                if (material is UnityEngine.Material unity && unity.name == RavenMaterialName)
                    UnityEngine.Object.Destroy(unity);
            }
            catch { }
        }

        private static void DestroyOurClone(object material)
        {
            try
            {
                if (material is UnityEngine.Material unity && IsOurMaterial(unity))
                    UnityEngine.Object.Destroy(unity);
                else if (material is WaylithMaterial waylith && IsOurMaterial(waylith))
                    waylith.Dispose();
            }
            catch { }
        }

        /// <summary>
        /// Gate/setting/native off after a swap: restore the exact original Raven material clone
        /// from ClMaterialPool (never the shared pool object itself), so the control path is
        /// byte-for-byte Raven's own shader. If ClMaterialPool cannot be bound, the caller keeps
        /// our shader with mask=0 (identical square-mask behaviour).
        /// </summary>
        private static bool TryRestoreRavenMaterial(object clip, object current)
        {
            try
            {
                if (!clMaterialPoolLookedUp)
                {
                    clMaterialPoolLookedUp = true;
                    try
                    {
                        var poolType = FindLoadedType("ChezhouLib.ObjectPool.ClMaterialPool");
                        clMaterialPoolGet = poolType?.GetMethod("GetByDefName",
                            BindingFlags.Static | BindingFlags.Public, null, new[] { typeof(string) }, null);
                    }
                    catch { clMaterialPoolGet = null; }
                }
                if (clMaterialPoolGet == null) return false;
                var poolMat = clMaterialPoolGet.Invoke(null, new object[] { "Raven_SacredLight_Material" });
                if (poolMat == null) return false;
                if (materialFieldType == typeof(UnityEngine.Material) && poolMat is UnityEngine.Material poolUnity)
                {
                    var clone = new UnityEngine.Material(poolUnity) { name = RavenMaterialName };
                    materialField.SetValue(clip, clone);
                    DestroyOurClone(current);
                    return true;
                }
                if (materialFieldType == typeof(WaylithMaterial) && poolMat is WaylithMaterial poolWay)
                {
                    var clone = new WaylithMaterial(poolWay);
                    materialField.SetValue(clip, clone);
                    DestroyOurClone(current);
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static void OnReleasePrefix(object __instance)
        {
            try
            {
                if (__instance == null || materialField == null) return;
                if (materialField.GetValue(__instance) is WaylithMaterial ours && IsOurMaterial(ours))
                {
                    materialField.SetValue(__instance, null);
                    try { ours.Dispose(); } catch { }
                }
            }
            catch { }
        }

        private static bool BuildFramePrefix(object __instance, object __0)
        {
#if RIMEXODUS_DEV_PROBES
            if (__instance != null)
            {
                ProbeClip = __instance;
                ProbeBuildFrameCalls++;
            }
#endif
            if (!Bound || __instance == null) return true;
            try
            {
                var host = Find.CurrentMap;
                var active = IsActiveNow();
#if RIMEXODUS_DEV_PROBES
                if (active) ProbeActiveCalls++;
#endif
                var current = materialField.GetValue(__instance);
                var ours = IsOurMaterial(current);
                if (active && !ours)
                {
                    if (current == null || IsRavenMaterial(current))
                    {
#if RIMEXODUS_DEV_PROBES
                        ProbeSwapAttempts++;
#endif
                        if (!TrySwapMaterial(__instance, current)) return true;
#if RIMEXODUS_DEV_PROBES
                        ProbeSwapSuccesses++;
#endif
                        current = materialField.GetValue(__instance);
                        ours = IsOurMaterial(current);
                    }
                    else
                    {
                        LogUnknownMaterial(current);
                        return true;
                    }
                }
                else if (!active && ours)
                {
#if RIMEXODUS_DEV_PROBES
                    ProbeRestoreAttempts++;
#endif
                    if (TryRestoreRavenMaterial(__instance, current))
                    {
#if RIMEXODUS_DEV_PROBES
                        ProbeRestoreSuccesses++;
#endif
                        return true;
                    }
                }
                if (!ours) return true;
                var block = propertiesField.GetValue(__instance) as MaterialPropertyBlock;
                if (block == null) return true;
                var magenta = false;
#if RIMEXODUS_DEV_PROBES
                magenta = ProbeGateExists(MagentaGateFileName);
                try
                {
                    var debugColor = magenta ? new Color(1f, 0f, 1f, 1f) : DefaultColor;
                    if (current is UnityEngine.Material currentUnity) currentUnity.color = debugColor;
                    else if (current is WaylithMaterial currentWaylith)
                        currentWaylith.SetColor(UnityEngine.Shader.PropertyToID("_Color"),
                            new System.Numerics.Vector4(debugColor.r, debugColor.g, debugColor.b, debugColor.a));
                }
                catch { }
#endif
                if (active && host != null)
                {
                    EnsureHostEdges(host);
                    if (hostEdgeCount > 0 && __0 != null && frameBuilderType != null)
                    {
                        if (RavenSacredLightWorld.TryTakeOver(__0, frameBuilderType, current, materialFieldType,
                            block, host, magenta, out _))
                        {
                            try { if (mapField != null) mapField.SetValue(__instance, host); } catch { }
                            LogActiveOnce();
                            return false;
                        }
                    }
                    // Fallback: let Raven's original BuildFrame run with our material and the host
                    // hex fade (the previous bug241 behaviour).
                    WriteMask(block, hostEdgeCount, magenta);
                    if (hostEdgeCount > 0)
                    {
                        for (var i = 0; i < hostEdgeCount; i++)
                        {
                            var e = edges[i];
                            block.SetVector(EdgeIds[i], new Vector4(e.nx, e.nz, e.c, 0f));
                        }
                        LogActiveOnce();
                    }
                    return true;
                }
                // Keep our shader identical to Raven's square-masked behaviour when disabled.
                WriteMask(block, 0, magenta);
                return true;
            }
            catch (Exception error)
            {
#if RIMEXODUS_DEV_PROBES
                ProbeLastError = error.GetType().Name + ": " + error.Message;
#endif
                try
                {
                    if (__instance != null && IsOurMaterial(materialField.GetValue(__instance)))
                    {
                        var block = propertiesField.GetValue(__instance) as MaterialPropertyBlock;
                        if (block != null) WriteMask(block, 0, false);
                    }
                }
                catch { }
                LogRuntimeErrorOnce(error);
                return true;
            }
        }

        private static void LogActiveOnce()
        {
            if (loggedActive) return;
            loggedActive = true;
            try
            {
                Log.Message("[RimExodus.Compat] ravenSacredLight=fade tile="
                    + cachedTile + " edges=" + hostEdgeCount + " band=" + Band + ".");
            }
            catch { }
        }

        internal static bool WorldHostGeometryReady => hostEdgeCount > 0;
        internal static int WorldHostEdgeCount => hostEdgeCount;

        internal static void GetWorldHostEdge(int index, out float nx, out float nz, out float c)
        {
            nx = 0f;
            nz = 0f;
            c = 0f;
            if (index < 0 || index >= hostEdgeCount) return;
            var e = edges[index];
            nx = e.nx;
            nz = e.nz;
            c = e.c;
        }

        internal static void GetWorldHostBounds(out float minX, out float maxX, out float minZ, out float maxZ)
        {
            minX = hostMinX;
            maxX = hostMaxX;
            minZ = hostMinZ;
            maxZ = hostMaxZ;
        }

        internal static void NoteWorldError(Exception error)
        {
#if RIMEXODUS_DEV_PROBES
            try { ProbeLastError = error.GetType().Name + ": " + error.Message; } catch { }
#endif
            LogRuntimeErrorOnce(error);
        }

        private static void WriteMask(MaterialPropertyBlock block, int count, bool magentaDebug)
        {
            try
            {
                block.SetVector(MaskId, new Vector4(count, Band, magentaDebug ? 1f : 0f, 0f));
            }
            catch { }
        }

#if RIMEXODUS_DEV_PROBES
        private static bool ProbeGateExists(string fileName)
        {
            try
            {
                return System.IO.File.Exists(System.IO.Path.Combine(System.IO.Path.GetTempPath(), fileName));
            }
            catch { return false; }
        }
#endif

        private static void EnsureHostEdges(Map host)
        {
            if (host == null)
            {
                cachedMap = null;
                hostEdgeCount = 0;
                hostMinX = hostMaxX = hostMinZ = hostMaxZ = 0f;
                return;
            }
            var tile = host.Tile.Valid ? host.Tile.tileId : -1;
            if (ReferenceEquals(host, cachedMap) && tile == cachedTile
                && host.Size.x == cachedSizeX && host.Size.z == cachedSizeZ)
                return;
            cachedMap = host;
            cachedTile = tile;
            cachedSizeX = host.Size.x;
            cachedSizeZ = host.Size.z;
            hostEdgeCount = 0;
            hostMinX = hostMaxX = hostMinZ = hostMaxZ = 0f;
            if (tile < 0) return;
            try
            {
                var polygon = SeamlessPolygonGeometry.BuildPolygonVertices(tile, host.Size.x);
                if (polygon == null || polygon.Count < 3 || polygon.Count > MaxEdges)
                {
                    LogPolygonError("edge count=" + (polygon != null ? polygon.Count : 0));
                    return;
                }
                var minX = polygon[0].x;
                var maxX = polygon[0].x;
                var minZ = polygon[0].y;
                var maxZ = polygon[0].y;
                for (var i = 1; i < polygon.Count; i++)
                {
                    if (polygon[i].x < minX) minX = polygon[i].x;
                    if (polygon[i].x > maxX) maxX = polygon[i].x;
                    if (polygon[i].y < minZ) minZ = polygon[i].y;
                    if (polygon[i].y > maxZ) maxZ = polygon[i].y;
                }
                var inward = DaHazeGeometry.BuildInwardEdges(polygon);
                if (inward == null || inward.Count != polygon.Count)
                {
                    LogPolygonError("inward edges mismatch");
                    return;
                }
                hostMinX = minX;
                hostMaxX = maxX;
                hostMinZ = minZ;
                hostMaxZ = maxZ;
                var count = Math.Min(inward.Count, MaxEdges);
                for (var i = 0; i < count; i++)
                {
                    var edge = inward[i];
                    // Inward edge: N (unit, pointing inside) and A on the edge.
                    // Shader convention: n = outward normal, f = c - dot(n, world) (inside distance).
                    // n = -N, c = -dot(N, A)  ->  f = dot(N, world - A).
                    edges[i] = new Edge
                    {
                        nx = -edge.N.x,
                        nz = -edge.N.y,
                        c = -(edge.N.x * edge.A.x + edge.N.y * edge.A.y)
                    };
                }
                hostEdgeCount = count;
            }
            catch (Exception error)
            {
                hostEdgeCount = 0;
                LogPolygonError(error.Message);
            }
        }
    }
}
