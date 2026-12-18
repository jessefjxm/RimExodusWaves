using System;
using System.Collections.Generic;
using System.IO;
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
    /// bug231（2026-12-17）：Quiet Wonders frost 跨图世界霜场（只做霜；QW 云雾保持 2f653f7 的 host-only）。
    ///
    /// 目标：native 多图下每张可见地图都画自己的 QW 霜，同一世界格跨图得到同一霜斑/覆盖，接缝连续；
    /// 同时不把邻图其它 QW 单图效果（rainbow/shafts/云/雾）放出来，不改 QW/RE/REF/Borderless/DA/WR。
    ///
    /// 组成：
    ///   1. 分流：native + `qwNativeHostOnly` 开时，QwNativeFix 对非 host 的 QWLandscape.Draw 不再一律 skip；
    ///      `qwFrostGlobal` 开且门控未关 → 只调用本类 DrawFrostForMap(map)（不调用原 Draw）；否则维持 host-only skip。
    ///      QWSky.Draw 自 bug238 起在 native 下全图（含 host）禁用；`qwNativeHostOnly` 关时本类完全不接管邻图（零行为）。
    ///   2. 按图 frost 状态隔离：Harmony Prefix/Finalizer 包住私有 QWLandscape.DrawFrost(Map, CellRect, Env)，
    ///      进入前把 QWLandscape 的 frost 专用静态字段按 Map swap 进来、退出还原上一层（host/邻图互不覆盖）。
    ///      host 自己照常走原 QWLandscape.Draw（rainbow/frost/shafts），其 DrawFrost 也经同一 swap。
    ///   3. 世界坐标霜斑：Transpiler 改 QWLandscape.ScanFrostChunk —— 雪条件改用 RE 全局雪（WorldSnowField
    ///      authority 只读镜像；不可用回退本图 snowGrid 并记一次日志），patch 噪声改用 canonical 世界坐标 +
    ///      世界种子（不再用 map.uniqueID/本地 x,z）；非本类启用（legacy/setting off/门控）时两个 helper
    ///      精确复现原公式与原 snowGrid 读取，保证零行为。
    ///   4. 按图气候 + F1 6h 渐退（task-51）：每张图（host/邻图）都用自己的 QWEffects.Read(map) 取
    ///      temp/hour/sun/snow/rain；读失败回退 frame host（warning once，探针 envSource=host）。每图维护
    ///      effectiveTemp（游戏 tick 线性 4°C/6h 趋近实际温度；暂停不推进）；DrawFrost 期间只临时把该 Env.temp
    ///      换成 effectiveTemp，finalizer/catch 立即还原（不改 QW 源，Env 其余字段/终态不变；无 Env 克隆/无每帧分配）。
    ///      host 仅保留跨图 shadowDir/Len（取 host 太阳）；
    ///      Shaded 的屋顶/建筑/树仍按各自 map；世界霜斑/RE 全局雪/按图 state swap 不变。
    ///   5. 生命周期：Map.Dispose / Current.Game 清理 per-map frost 状态（含 effectiveTemp）；
    ///      无每帧分配（槽位/Env.temp 访问器强类型编译 delegate；不传 object[] __args、不克隆 Env）。
    ///
    /// 设置：`qwFrostGlobal`（默认 true；旧 Config 缺省 true）；反门控 `%TEMP%\rex-qw-frost-global-off`（30 帧节流）。
    /// 启动 summary `qwFrost=global|hostOnly|off|missing`：
    ///   missing=QW 缺失/未绑定；off=hostOnly 关闭；hostOnly=全局霜关/门控关/绑定失败；global=生效。
    /// </summary>
    public static class QwFrostGlobal
    {
        private const string GateOffName = "rex-qw-frost-global-off";
        private const int GateCheckFrames = 30;
        private const float ChunkStaleSeconds = 1.5f;
        private const float ChunkStaleReal = 1.5f;
        // F1（task-51）：每图有效温度以 4°C / 6 游戏小时线性趋近实际温度（-2→2 约 6h；2→-2 同样 6h）。
        private const float TicksPerGameHour = 2500f;
        private const float FrostFadeHours = 6f;
        private const float FrostTempSpanC = 4f;
        private const float FrostTempRatePerTick = FrostTempSpanC / (FrostFadeHours * TicksPerGameHour);
        private const int EnvSourceUnknown = 0;
        private const int EnvSourceMap = 1;
        private const int EnvSourceHost = 2;

        internal static bool Installed { get; private set; }
        internal static bool Bound { get; private set; }
        internal static string BindFailure { get; private set; }
        internal static int StateCount => states.Count;
        internal static int SlotCount => slots.Count;
        internal static string LastStateError { get; private set; }

#if RIMEXODUS_DEV_PROBES
        // 仅 DevProbes 运行时探针使用（Release 不编译这些成员/调用）。
        internal static bool ProbeSnowBound => snowBound;
        internal static int ProbeStateCountNow => states.Count;
        internal static int ProbeCurrentStateId => currentState != null ? currentState.Id : -1;
        internal static int ProbeSlotCount => slots.Count;
        internal static bool ProbeActive => Active;
        internal static bool ProbeNativeActive => NativeActive();
        internal static Map ProbeHost(Map map) => ResolveFrameHost(map);
        internal static string ProbeStatus => StatusSummary();

        internal static Map ProbeFrameHost()
        {
            try { return MapRuntime.Current?.Rendering?.FrameHost ?? Current.Game?.CurrentMap; }
            catch { return null; }
        }

        internal static int ProbeStateIdFor(Map map)
        {
            try { return map != null && states.TryGetValue(map, out var s) ? s.Id : -1; }
            catch { return -1; }
        }

        internal static int ProbeStateMapUidFor(Map map)
        {
            try
            {
                if (map == null || !states.TryGetValue(map, out var s) || s.Map == null) return -1;
                return s.Map.uniqueID;
            }
            catch { return -1; }
        }

        internal static object ProbeReadEnv(Map map)
        {
            try { return map != null && readEnvDelegate != null ? readEnvDelegate(map) : null; }
            catch { return null; }
        }
        internal static float ProbeEnvTempFor(Map map)
        {
            try { return map != null && states.TryGetValue(map, out var s) ? s.EnvTemp : float.NaN; }
            catch { return float.NaN; }
        }
        internal static float ProbeEnvHourFor(Map map)
        {
            try { return map != null && states.TryGetValue(map, out var s) ? s.EnvHour : float.NaN; }
            catch { return float.NaN; }
        }
        internal static float ProbeEffectiveTempFor(Map map)
        {
            try { return map != null && states.TryGetValue(map, out var s) ? s.EffectiveTemp : float.NaN; }
            catch { return float.NaN; }
        }
        internal static float ProbeFrostFactorFor(Map map)
        {
            try { return map != null && states.TryGetValue(map, out var s) ? FrostFactorForTemp(s.EffectiveTemp) : float.NaN; }
            catch { return float.NaN; }
        }
        internal static string ProbeEnvSourceFor(Map map)
        {
            try
            {
                if (map == null || !states.TryGetValue(map, out var s)) return "?";
                if (s.EnvSourceKind == EnvSourceMap) return "map";
                if (s.EnvSourceKind == EnvSourceHost) return "host";
                return "?";
            }
            catch { return "?"; }
        }
#endif

        private static readonly string[] FrostFieldNames =
        {
            "frostSunCover", "frostShadeCover", "frostShown",
            "shadowDir", "shadowLen",
            "frostDefs", "frostOk", "shadeDay", "meltedDay", "frostOnDay",
            "frostDay", "frostDayMap", "frostMelting", "frostWasMelting", "frostShadeDir",
            "frostChunks", "frostCandBuf",
            "frostBlocks", "frostBlockW", "frostBlockMap", "frostBlockGame",
            "frostColorStamp", "frostShadeStamp",
            "frostDraw", "frostVis", "frostStale", "frostStaleCursor", "frostEvictCursor",
            "frostMatAlpha", "FrostShare",
            "cacheMap", "lightView", "lightVersion",
            "glassCells", "glassMap", "glassFrame",
        };

        private static bool loggedMissing;
        private static bool loggedBindFailure;
        private static bool loggedPrefixError;
        private static bool loggedStateError;
        private static bool loggedSnowFallback;
        private static bool loggedOriginMissing;
        private static bool loggedEnvironmentFallback;
        private static bool loggedTranspilerFailure;
        private static bool loggedCleanupFailure;

        private static bool gateOff;
        private static int gateCheckedFrame = -99999;
        private static int enabledFrame = -1;
        private static bool enabledCached;

        // QW types / methods / compiled delegates (soft bind; no compile-time QW reference).
        private static Type landscapeType;
        private static Type effectsType;
        private static Type environmentType;
        private static Type bandsType;
        private static Type modType;
        private static Type settingsType;
        private static MethodInfo drawFrostMethod;
        private static MethodInfo scanFrostChunkMethod;
        private static Action syncGameDelegate;
        private static Func<Map, bool> allowedDelegate;
        private static Func<Map, object> readEnvDelegate;
        private static Action<Map, CellRect, object> drawFrostDelegate;
        private static Func<CellRect> viewRectDelegate;
        private static Func<object> settingsObjectGetter;
        private static Func<object, bool> frostSettingGetter;
        private static Func<object, float> envGetTemp;
        private static Func<object, float> envGetHour;
        private static Action<object, float> envSetTemp;
        private static AccessTools.FieldRef<Vector2> shadowDirAccess;
        private static AccessTools.FieldRef<float> shadowLenAccess;
        private static AccessTools.FieldRef<float> frostMatAlphaAccess;
        private static FieldInfo frostChunksField;

        // Canonical world origin (RE SeamlessMapData.TileOrigin -> Func<Map, Vector2>).
        private static Func<Map, Vector2> originGetter;

        // RE WorldSnowField authority mirror (reflection; no compile-time RE dependency).
        private static bool snowBound;
        private static Func<bool> snowActiveGetter;
        private static Func<object> snowByMapGetter;
        private static Func<object> snowMapsGetter;
        private static Func<int> snowBuildGetter;
        private static Func<object, Map> snowMapRefMapGetter;
        private static Func<object, short[]> snowAuthMapGetter;
        private static Func<object, int[]> snowAuthIndexGetter;

        // Per-map frost state slots + swap bookkeeping.
        private sealed class FrostState
        {
            internal Map Map;
            internal int Id;
            // F1（task-51）：每图霜有效温度（游戏 tick 线性趋近实际温度）；无 Env 克隆/无每帧分配。
            internal float EnvTemp = float.NaN;
            internal float EnvHour = float.NaN;
            internal float EffectiveTemp;
            internal int LastTicks;
            internal bool TempInitialized;
            internal int EnvSourceKind = EnvSourceUnknown;
            internal int PendingEnvSourceKind = EnvSourceUnknown;
        }

        private struct FrostSwap
        {
            internal FrostState Previous;
            internal FrostState Current;
            internal bool Swapped;
            // F1：DrawFrost 期间临时把该图 Env.temp 换成 effectiveTemp，finalizer/catch 立即还原原值。
            internal object Env;
            internal float OriginalEnvTemp;
            internal bool EnvTempSwapped;
        }

        private abstract class Slot
        {
            internal FieldInfo Field;
            internal abstract void EnsureCapacity(int count);
            internal abstract void Capture(int id);
            internal abstract void Apply(int id);
            internal abstract void InitFresh(int id, object value);
            internal abstract void Clear(int id);
        }

        private sealed class Slot<T> : Slot
        {
            private readonly AccessTools.FieldRef<T> access;
            private T[] values = Array.Empty<T>();

            internal Slot(FieldInfo field)
            {
                Field = field;
                access = AccessTools.StaticFieldRefAccess<T>(field);
            }

            internal override void EnsureCapacity(int count)
            {
                if (values.Length < count)
                    Array.Resize(ref values, Math.Max(count, values.Length * 2 + 4));
            }

            internal override void Capture(int id)
            {
                EnsureCapacity(id + 1);
                values[id] = access();
            }

            internal override void Apply(int id)
            {
                access() = values[id];
            }

            internal override void InitFresh(int id, object value)
            {
                EnsureCapacity(id + 1);
                values[id] = value == null ? default(T) : (T)value;
            }

            internal override void Clear(int id)
            {
                if (id >= 0 && id < values.Length) values[id] = default(T);
            }
        }

        private static readonly List<Slot> slots = new List<Slot>();
        private static readonly List<FieldInfo> slotFields = new List<FieldInfo>();
        private static readonly Dictionary<Map, FrostState> states = new Dictionary<Map, FrostState>();
        private static FrostState currentState;
        private static Game statesGame;
        private static int stateCount;

        // Thread-static caches (no per-frame allocation, main-thread draw only).
        [ThreadStatic] private static Map originMap;
        [ThreadStatic] private static int originFrame = -1;
        [ThreadStatic] private static int originX;
        [ThreadStatic] private static int originZ;
        [ThreadStatic] private static int seedFrame = -1;
        [ThreadStatic] private static int shadowFrameCache = -1;
        [ThreadStatic] private static Map shadowHostCache;
        [ThreadStatic] private static Vector2 shadowDirCache;
        [ThreadStatic] private static float shadowLenCache = 1f;
        private static string seedStringCache;
        private static int seedHashInt;
        private static float seedOffsetA;
        private static float seedOffsetB;

        [ThreadStatic] private static int snowCacheFrame = -1;
        [ThreadStatic] private static int snowCacheBuild = -1;
        [ThreadStatic] private static Map snowCacheMap;
        [ThreadStatic] private static bool snowCacheLocal = true;
        [ThreadStatic] private static short[] snowCacheAuthMap;
        [ThreadStatic] private static int[] snowCacheAuthIndex;
        [ThreadStatic] private static Map[] snowCacheAuthMaps;
        [ThreadStatic] private static int snowCacheAuthCount;
        private static FieldInfo snowByMapField;
        private static FieldInfo snowMapsField;

        private static bool NativeActive()
        {
            try { return SeamlessNativeRendering.Enabled; }
            catch { return false; }
        }

        private static bool RefreshGateOff(int frame)
        {
            if (gateCheckedFrame >= 0 && frame >= gateCheckedFrame && frame - gateCheckedFrame < GateCheckFrames)
                return gateOff;
            gateCheckedFrame = frame;
            try
            {
                gateOff = File.Exists(Path.Combine(Path.GetTempPath(), GateOffName));
            }
            catch
            {
                gateOff = false;
            }
            return gateOff;
        }

        private static bool FrostGlobalSettingOn()
        {
            var settings = WavesCompatMod.Settings;
            if (settings != null && !settings.qwFrostGlobal) return false;
            return !RefreshGateOff(Time.frameCount);
        }

        /// <summary>本类是否接管（native + hostOnly 开 + qwFrostGlobal 开 + 门控关 + 绑定成功）。</summary>
        internal static bool Active
        {
            get
            {
                var frame = Time.frameCount;
                if (frame != enabledFrame)
                {
                    enabledFrame = frame;
                    enabledCached = ComputeActive();
                }
                return enabledCached;
            }
        }

        private static bool ComputeActive()
        {
            if (!Installed || !Bound) return false;
            if (!QwNativeFix.Installed || !QwNativeFix.Bound || !QwNativeFix.Enabled) return false;
            if (!NativeActive()) return false;
            if (!FrostGlobalSettingOn()) return false;
            return true;
        }

        internal static string StatusSummary()
        {
            if (!Installed || !QwNativeFix.Installed || !QwNativeFix.Bound) return "missing";
            if (!QwNativeFix.Enabled) return "off";
            if (!Bound) return "hostOnly";
            if (!FrostGlobalSettingOn()) return "hostOnly";
            return "global";
        }

        private static Type FindType(string fullName)
        {
            try
            {
                var type = AccessTools.TypeByName(fullName);
                if (type != null) return type;
            }
            catch { }
            try
            {
                var assemblies = AppDomain.CurrentDomain.GetAssemblies();
                for (var i = 0; i < assemblies.Length; i++)
                {
                    try
                    {
                        var type = assemblies[i].GetType(fullName, false);
                        if (type != null) return type;
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }

        internal static void Install(Harmony harmony)
        {
            if (Installed) return;
            Installed = true;
            BindFailure = null;
            try
            {
                landscapeType = FindType("QuietWonders.QWLandscape");
                effectsType = FindType("QuietWonders.QWEffects");
                bandsType = FindType("QuietWonders.QWBands");
                modType = FindType("QuietWonders.QuietWondersMod");
                settingsType = FindType("QuietWonders.QWSettings");
                if (landscapeType == null || effectsType == null || bandsType == null || modType == null || settingsType == null)
                {
                    Bound = false;
                    BindFailure = "Quiet Wonders types not found";
                    if (!loggedMissing)
                    {
                        loggedMissing = true;
                        Log.Message("[RimExodus.Compat] QW frost global: Quiet Wonders not present; disabled.");
                    }
                    return;
                }

                environmentType = effectsType.GetNestedType("Env", BindingFlags.Public | BindingFlags.NonPublic);
                var envTempField = environmentType?.GetField("temp", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                var envHourField = environmentType?.GetField("hour", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                drawFrostMethod = AccessTools.Method(landscapeType, "DrawFrost",
                    new[] { typeof(Map), typeof(CellRect), environmentType });
                scanFrostChunkMethod = AccessTools.Method(landscapeType, "ScanFrostChunk", new[]
                {
                    typeof(Map), typeof(CellRect), typeof(List<>).MakeGenericType(
                        landscapeType.GetNestedType("FrostCand", BindingFlags.NonPublic | BindingFlags.Public) ?? typeof(object))
                });
                if (scanFrostChunkMethod == null) scanFrostChunkMethod = AccessTools.Method(landscapeType, "ScanFrostChunk");
                var syncGameMethod = AccessTools.Method(landscapeType, "SyncGame", Type.EmptyTypes);
                var readEnvMethod = AccessTools.Method(effectsType, "Read", new[] { typeof(Map) });
                var allowedMethod = AccessTools.Method(effectsType, "Allowed", new[] { typeof(Map) });
                var viewRectGetter = AccessTools.PropertyGetter(bandsType, "ViewRect");
                var settingsField = modType.GetField("Settings", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                var frostField = settingsType.GetField("frost", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

                var missing = "";
                if (environmentType == null) missing += " QWEffects.Env;";
                if (envTempField == null) missing += " Env.temp;";
                if (envHourField == null) missing += " Env.hour;";
                if (drawFrostMethod == null) missing += " QWLandscape.DrawFrost;";
                if (scanFrostChunkMethod == null) missing += " QWLandscape.ScanFrostChunk;";
                if (syncGameMethod == null) missing += " QWLandscape.SyncGame;";
                if (readEnvMethod == null) missing += " QWEffects.Read;";
                if (allowedMethod == null) missing += " QWEffects.Allowed;";
                if (viewRectGetter == null) missing += " QWBands.ViewRect;";
                if (settingsField == null) missing += " QuietWondersMod.Settings;";
                if (frostField == null) missing += " QWSettings.frost;";
                if (missing.Length > 0)
                {
                    Bound = false;
                    BindFailure = "missing:" + missing;
                    LogBindFailure();
                    return;
                }

                syncGameDelegate = CompileAction(syncGameMethod);
                allowedDelegate = CompileMapBool(allowedMethod);
                readEnvDelegate = CompileMapObject(readEnvMethod);
                drawFrostDelegate = CompileDrawFrost(drawFrostMethod, environmentType);
                viewRectDelegate = CompileCellRect(viewRectGetter);
                settingsObjectGetter = CompileStaticFieldGetter<object>(settingsField);
                frostSettingGetter = CompileInstanceFieldGetter<bool>(frostField, settingsType);
                envGetTemp = CompileInstanceFieldGetter<float>(envTempField, environmentType);
                envGetHour = CompileInstanceFieldGetter<float>(envHourField, environmentType);
                envSetTemp = CompileInstanceFloatSetter(envTempField, environmentType);
                if (envGetTemp == null || envGetHour == null || envSetTemp == null)
                {
                    Bound = false;
                    BindFailure = "missing: env temp/hour accessor compile";
                    LogBindFailure();
                    return;
                }

                BindOrigin();
                BindSlots();
                BindSnow();

                var patched = 0;
                var failures = "";
                try
                {
                    var transpiler = new HarmonyMethod(typeof(QwFrostGlobal).GetMethod(nameof(ScanFrostChunkTranspiler),
                        BindingFlags.Static | BindingFlags.NonPublic))
                    {
                        priority = Priority.First
                    };
                    harmony.Patch(scanFrostChunkMethod, transpiler: transpiler);
                    patched++;
                }
                catch (Exception error)
                {
                    failures += " ScanFrostChunk transpiler: " + error.Message + ";";
                }

                try
                {
                    var prefix = new HarmonyMethod(typeof(QwFrostGlobal).GetMethod(nameof(DrawFrostPrefix),
                        BindingFlags.Static | BindingFlags.NonPublic))
                    {
                        priority = Priority.First
                    };
                    var finalizer = new HarmonyMethod(typeof(QwFrostGlobal).GetMethod(nameof(DrawFrostFinalizer),
                        BindingFlags.Static | BindingFlags.NonPublic));
                    harmony.Patch(drawFrostMethod, prefix: prefix, finalizer: finalizer);
                    patched++;
                }
                catch (Exception error)
                {
                    failures += " DrawFrost swap: " + error.Message + ";";
                }

                try
                {
                    var dispose = AccessTools.Method(typeof(Map), nameof(Map.Dispose));
                    if (dispose != null)
                    {
                        harmony.Patch(dispose, prefix: new HarmonyMethod(typeof(QwFrostGlobal).GetMethod(
                            nameof(MapDisposePrefix), BindingFlags.Static | BindingFlags.NonPublic)));
                    }
                    var gameSetter = AccessTools.Method(typeof(Current), "set_Game")
                        ?? AccessTools.PropertySetter(typeof(Current), nameof(Current.Game));
                    if (gameSetter != null)
                    {
                        harmony.Patch(gameSetter, prefix: new HarmonyMethod(typeof(QwFrostGlobal).GetMethod(
                            nameof(CurrentGamePrefix), BindingFlags.Static | BindingFlags.NonPublic)));
                    }
                }
                catch (Exception error)
                {
                    if (!loggedCleanupFailure)
                    {
                        loggedCleanupFailure = true;
                        Log.Warning("[RimExodus.Compat] QW frost global cleanup patch failed: " + error.Message);
                    }
                }

                Bound = patched == 2 && failures.Length == 0 && slots.Count == FrostFieldNames.Length;
                if (failures.Length > 0) BindFailure = failures.Trim();
                if (!Bound)
                {
                    LogBindFailure();
                    return;
                }
                if (failures.Length > 0)
                    Log.Warning("[RimExodus.Compat] QW frost global partial bind:" + failures);
                else if (!loggedBindFailure)
                    Log.Message("[RimExodus.Compat] QW frost global bound (isolated DrawFrost state + world patch/snow; slots="
                        + slots.Count + " snow=" + snowBound + ").");
            }
            catch (Exception error)
            {
                Bound = false;
                BindFailure = error.Message;
                LogBindFailure();
            }
        }

        private static void LogBindFailure()
        {
            if (loggedBindFailure) return;
            loggedBindFailure = true;
            Log.Warning("[RimExodus.Compat] QW frost global binding failed (" + (BindFailure ?? "?")
                + "); neighbor frost global disabled, QwNativeFix host-only remains.");
        }

        // ---- delegate compilation (no per-call reflection / object[] allocation) ----
        private static DynamicMethod NewDynamic(string name, Type returnType, Type[] args)
            => new DynamicMethod(name, returnType, args, typeof(QwFrostGlobal).Module, true);

        private static Action CompileAction(MethodInfo method)
        {
            var dm = NewDynamic("qwFrost_" + method.Name, typeof(void), Type.EmptyTypes);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Call, method);
            il.Emit(OpCodes.Ret);
            return (Action)dm.CreateDelegate(typeof(Action));
        }

        private static Func<Map, bool> CompileMapBool(MethodInfo method)
        {
            var dm = NewDynamic("qwFrost_" + method.Name, typeof(bool), new[] { typeof(Map) });
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, method);
            il.Emit(OpCodes.Ret);
            return (Func<Map, bool>)dm.CreateDelegate(typeof(Func<Map, bool>));
        }

        private static Func<Map, object> CompileMapObject(MethodInfo method)
        {
            var dm = NewDynamic("qwFrost_" + method.Name, typeof(object), new[] { typeof(Map) });
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, method);
            if (method.ReturnType.IsValueType) il.Emit(OpCodes.Box, method.ReturnType);
            il.Emit(OpCodes.Ret);
            return (Func<Map, object>)dm.CreateDelegate(typeof(Func<Map, object>));
        }

        private static Func<CellRect> CompileCellRect(MethodInfo method)
        {
            var dm = NewDynamic("qwFrost_ViewRect", typeof(CellRect), Type.EmptyTypes);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Call, method);
            il.Emit(OpCodes.Ret);
            return (Func<CellRect>)dm.CreateDelegate(typeof(Func<CellRect>));
        }

        private static Action<Map, CellRect, object> CompileDrawFrost(MethodInfo method, Type envType)
        {
            var dm = NewDynamic("qwFrost_DrawFrost", typeof(void), new[] { typeof(Map), typeof(CellRect), typeof(object) });
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Castclass, envType);
            il.Emit(OpCodes.Call, method);
            il.Emit(OpCodes.Ret);
            return (Action<Map, CellRect, object>)dm.CreateDelegate(typeof(Action<Map, CellRect, object>));
        }

        private static Func<T> CompileStaticFieldGetter<T>(FieldInfo field)
        {
            var dm = NewDynamic("qwFrost_get_" + field.Name, typeof(T), Type.EmptyTypes);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, field);
            if (!typeof(T).IsValueType) il.Emit(OpCodes.Castclass, typeof(T));
            il.Emit(OpCodes.Ret);
            return (Func<T>)dm.CreateDelegate(typeof(Func<T>));
        }

        private static Func<object, T> CompileInstanceFieldGetter<T>(FieldInfo field, Type declaring)
        {
            var dm = NewDynamic("qwFrost_get_" + field.Name, typeof(T), new[] { typeof(object) });
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, declaring);
            il.Emit(OpCodes.Ldfld, field);
            if (!typeof(T).IsValueType) il.Emit(OpCodes.Castclass, typeof(T));
            il.Emit(OpCodes.Ret);
            return (Func<object, T>)dm.CreateDelegate(typeof(Func<object, T>));
        }

        private static Action<object, float> CompileInstanceFloatSetter(FieldInfo field, Type declaring)
        {
            if (field == null || declaring == null) return null;
            var dm = NewDynamic("qwFrost_set_" + field.Name, typeof(void), new[] { typeof(object), typeof(float) });
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, declaring);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, field);
            il.Emit(OpCodes.Ret);
            return (Action<object, float>)dm.CreateDelegate(typeof(Action<object, float>));
        }

        private static Func<Map, Vector2> CompileVector2Map(MethodInfo method)
        {
            var dm = NewDynamic("qwFrost_Origin", typeof(Vector2), new[] { typeof(Map) });
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, method);
            il.Emit(OpCodes.Ret);
            return (Func<Map, Vector2>)dm.CreateDelegate(typeof(Func<Map, Vector2>));
        }

        // ---- binding ----
        private static void BindOrigin()
        {
            try
            {
                var mapDataType = FindType("RimExodus.SeamlessMapData");
                var method = mapDataType == null ? null : AccessTools.Method(mapDataType, "TileOrigin", new[] { typeof(Map) });
                if (method != null)
                {
                    originGetter = CompileVector2Map(method);
                    return;
                }
            }
            catch { }
            if (!loggedOriginMissing)
            {
                loggedOriginMissing = true;
                Log.Warning("[RimExodus.Compat] QW frost global: RimExodus.SeamlessMapData.TileOrigin not found; world patch origin falls back to 0.");
            }
        }

        private static void BindSlots()
        {
            slots.Clear();
            slotFields.Clear();
            var missing = "";
            for (var i = 0; i < FrostFieldNames.Length; i++)
            {
                var name = FrostFieldNames[i];
                var field = landscapeType.GetField(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (field == null)
                {
                    missing += " " + name + ";";
                    continue;
                }
                if (name == "frostChunks") frostChunksField = field;
                if (name == "shadowDir")
                {
                    try { shadowDirAccess = AccessTools.StaticFieldRefAccess<Vector2>(field); } catch { }
                }
                if (name == "shadowLen")
                {
                    try { shadowLenAccess = AccessTools.StaticFieldRefAccess<float>(field); } catch { }
                }
                if (name == "frostMatAlpha")
                {
                    try { frostMatAlphaAccess = AccessTools.StaticFieldRefAccess<float>(field); } catch { }
                }
                try
                {
                    var slotType = typeof(Slot<>).MakeGenericType(field.FieldType);
                    var slot = (Slot)Activator.CreateInstance(slotType,
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
                        new object[] { field }, null);
                    slots.Add(slot);
                    slotFields.Add(field);
                }
                catch (Exception error)
                {
                    missing += " slot:" + name + "(" + error.Message + ");";
                }
            }
            if (missing.Length > 0 || slots.Count != FrostFieldNames.Length || shadowDirAccess == null
                || shadowLenAccess == null || frostMatAlphaAccess == null)
                throw new InvalidOperationException("QW frost fields missing:" + missing);
        }

        private static void BindSnow()
        {
            snowBound = false;
            try
            {
                var type = FindType("RimExodus.WorldSnowField");
                if (type == null) return;
                var activeProperty = type.GetProperty("Active", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                snowByMapField = type.GetField("byMap", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                snowMapsField = type.GetField("maps", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                var buildField = type.GetField("buildCount", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (activeProperty == null || snowByMapField == null || snowMapsField == null || buildField == null) return;
                var mapRefType = snowByMapField.FieldType.GetGenericArguments()[1];
                var mapField = mapRefType.GetField("Map", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                var authMapField = mapRefType.GetField("AuthMap", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                var authIndexField = mapRefType.GetField("AuthIndex", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (mapField == null || authMapField == null || authIndexField == null) return;
                var activeGetter = activeProperty.GetGetMethod(true);
                if (activeGetter == null) return;
                snowActiveGetter = CompileStaticBoolGetter(activeGetter);
                snowByMapGetter = CompileStaticFieldGetter<object>(snowByMapField);
                snowMapsGetter = CompileStaticFieldGetter<object>(snowMapsField);
                snowBuildGetter = CompileStaticFieldGetter<int>(buildField);
                snowMapRefMapGetter = CompileInstanceFieldGetter<Map>(mapField, mapRefType);
                snowAuthMapGetter = CompileInstanceFieldGetter<short[]>(authMapField, mapRefType);
                snowAuthIndexGetter = CompileInstanceFieldGetter<int[]>(authIndexField, mapRefType);
                snowBound = true;
            }
            catch (Exception error)
            {
                snowBound = false;
                Log.Warning("[RimExodus.Compat] QW frost global: world snow binding failed: " + error.Message);
            }
        }

        private static Func<bool> CompileStaticBoolGetter(MethodInfo method)
        {
            var dm = NewDynamic("qwFrost_" + method.Name, typeof(bool), Type.EmptyTypes);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Call, method);
            il.Emit(OpCodes.Ret);
            return (Func<bool>)dm.CreateDelegate(typeof(Func<bool>));
        }

        // ---- state slots / swap ----
        private static object FreshValue(FieldInfo field)
        {
            var name = field.Name;
            switch (name)
            {
                case "shadowDir": return new Vector2(0f, -1f);
                case "shadowLen": return 1f;
                case "frostSunCover":
                case "frostShadeCover":
                case "frostMatAlpha": return -1f;
                case "frostBlockMap":
                case "frostDay":
                case "frostDayMap":
                case "cacheMap":
                case "lightVersion":
                case "glassMap":
                case "glassFrame": return -1;
                case "frostBlocks":
                case "frostDefs":
                case "frostOk":
                case "shadeDay":
                case "meltedDay":
                case "frostOnDay":
                    return Array.CreateInstance(field.FieldType.GetElementType(), 0);
                case "frostChunks":
                    return CreateChunks(field);
                case "frostDraw":
                case "frostVis":
                case "frostStale":
                case "frostCandBuf":
                case "frostShown":
                case "glassCells":
                    return Activator.CreateInstance(field.FieldType, true);
                case "frostBlockGame":
                    return null;
                case "FrostShare": return 0f;
                case "frostShadeDir": return Vector2.zero;
                case "lightView": return default(CellRect);
            }
            if (field.FieldType.IsValueType) return Activator.CreateInstance(field.FieldType);
            return null;
        }

        private static object CreateChunks(FieldInfo chunksField)
        {
            try
            {
                var chunkType = chunksField.FieldType;
                var scanType = chunkType.GetNestedType("Scanner", BindingFlags.Public | BindingFlags.NonPublic);
                if (scanType != null && scanType.IsGenericTypeDefinition)
                    scanType = scanType.MakeGenericType(chunkType.GetGenericArguments());
                if (scanType == null || scanFrostChunkMethod == null) return null;
                Delegate scanner = null;
                // 用 DynamicMethod 调私有 ScanFrostChunk 并绑定到 QWChunks<T>.Scanner：不触发 QW 静态构造，
                // 也避开跨程序集私有方法 Delegate.CreateDelegate 的访问检查（调用的是已 Harmony 打补丁的方法）。
                var err = "";
                try
                {
                    var invoke = scanType.GetMethod("Invoke");
                    if (invoke != null)
                    {
                        var ps = invoke.GetParameters();
                        var argTypes = new Type[ps.Length];
                        for (var i = 0; i < ps.Length; i++) argTypes[i] = ps[i].ParameterType;
                        var dm = new DynamicMethod("qwFrost_ScanFrostChunk", typeof(void), argTypes,
                            scanFrostChunkMethod.Module, true);
                        var il = dm.GetILGenerator();
                        for (var i = 0; i < argTypes.Length; i++)
                        {
                            if (i == 0) il.Emit(OpCodes.Ldarg_0);
                            else if (i == 1) il.Emit(OpCodes.Ldarg_1);
                            else if (i == 2) il.Emit(OpCodes.Ldarg_2);
                            else if (i == 3) il.Emit(OpCodes.Ldarg_3);
                            else il.Emit(OpCodes.Ldarg, (short)i);
                        }
                        il.Emit(OpCodes.Call, scanFrostChunkMethod);
                        il.Emit(OpCodes.Ret);
                        scanner = dm.CreateDelegate(scanType);
                    }
                }
                catch (Exception error) { scanner = null; err += "dm:" + error.GetType().Name + ":" + error.Message + " scan=" + scanType + " method=" + scanFrostChunkMethod + ";"; }
                if (scanner == null)
                {
                    try { scanner = Delegate.CreateDelegate(scanType, scanFrostChunkMethod); }
                    catch (Exception error) { scanner = null; err += "cd:" + error.Message + ";"; }
                }
                if (scanner == null)
                {
                    try
                    {
                        var template = chunksField.GetValue(null);
                        var scanField = chunkType.GetField("scan", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        scanner = scanField?.GetValue(template) as Delegate;
                    }
                    catch (Exception error) { scanner = null; err += "tpl:" + error.Message + ";"; }
                }
                if (scanner == null)
                {
                    LastStateError = "scanner null " + err;
                    return null;
                }
                return Activator.CreateInstance(chunkType, new object[] { scanner, ChunkStaleSeconds, ChunkStaleReal });
            }
            catch (Exception error)
            {
                LastStateError = "chunks:" + error.Message;
                return null;
            }
        }

        private static void EnsureGame()
        {
            var game = Current.Game;
            if (!ReferenceEquals(game, statesGame))
            {
                ClearAllStates();
                statesGame = game;
            }
        }

        private static FrostState GetOrCreateState(Map map)
        {
            if (map == null) return null;
            if (states.TryGetValue(map, out var existing)) return existing;
            var state = new FrostState { Map = map, Id = stateCount++ };
            try
            {
                for (var i = 0; i < slots.Count; i++)
                {
                    var field = slotFields[i];
                    var fresh = FreshValue(field);
                    if (fresh == null && field.Name != "frostBlockGame")
                        throw new InvalidOperationException("fresh null for " + field.Name);
                    slots[i].InitFresh(state.Id, fresh);
                }
            }
            catch (Exception error)
            {
                LastStateError = "state:" + error.Message;
                stateCount--;
                foreach (var slot in slots) slot.Clear(state.Id);
#if RIMEXODUS_DEV_PROBES
                try { QwFrostRuntimeProbe.State("initfail", map, -1, states.Count, currentState != null ? currentState.Id : -1, error.Message); } catch { }
#endif
                if (!loggedStateError)
                {
                    loggedStateError = true;
                    Log.Warning("[RimExodus.Compat] QW frost global state init failed (" + error.Message
                        + "); neighbor frost skipped.");
                }
                return null;
            }
            states[map] = state;
#if RIMEXODUS_DEV_PROBES
            try { QwFrostRuntimeProbe.State("create", map, state.Id, states.Count, currentState != null ? currentState.Id : -1, ""); } catch { }
#endif
            return state;
        }

        private static bool BeginSwap(Map map, out FrostSwap swap)
        {
            swap = default;
            if (!Active || map == null) return false;
            EnsureGame();
            var host = ResolveFrameHost(map);
            if (currentState == null)
            {
                var ownerMap = host ?? map;
                var ownerState = GetOrCreateState(ownerMap);
                if (ownerState == null) return false;
                // QWLandscape.Draw 在调用 DrawFrost 之前刚把 cacheMap/lightView/lightVersion 写在当前静态上；
                // 首次接管时这三个字段不属于 frost 状态，保留给 host 的 shafts/rainbow 继续使用。
                PreserveHostDraftSlots(ownerState);
                if (ReferenceEquals(ownerMap, map))
                {
                    ApplySlots(ownerState.Id);
                    currentState = ownerState;
                    swap = new FrostSwap { Previous = null, Current = ownerState, Swapped = true };
                    return true;
                }
                var next = GetOrCreateState(map);
                if (next == null) return false;
                ApplySlots(next.Id);
                currentState = next;
                swap = new FrostSwap { Previous = ownerState, Current = next, Swapped = true };
                return true;
            }
            var old = currentState;
            if (ReferenceEquals(old.Map, map)) return true;
            var nextState = GetOrCreateState(map);
            if (nextState == null) return false;
            CaptureSlots(old.Id);
            ApplySlots(nextState.Id);
            currentState = nextState;
            swap = new FrostSwap { Previous = old, Current = nextState, Swapped = true };
            return true;
        }

        private static void EndSwap(FrostSwap swap)
        {
            // F1：先还原 DrawFrost 期间临时替换的 Env.temp（即使未发生 state swap 也要还原）。
            try
            {
                if (swap.EnvTempSwapped && swap.Env != null && envSetTemp != null)
                    envSetTemp(swap.Env, swap.OriginalEnvTemp);
            }
            catch { }
            if (!swap.Swapped || swap.Current == null) return;
            try
            {
                CaptureSlots(swap.Current.Id);
            }
            finally
            {
                if (swap.Previous != null)
                {
                    ApplySlots(swap.Previous.Id);
                    currentState = swap.Previous;
                    // FrostMat 是共享材质；若邻图/host 的 alpha 曾不同（例如 host 环境读取失败的 fallback），
                    // 把恢复后的上一状态 alpha 清成 -1，下一次 QW DrawFrost 会按上一状态重新写材质颜色。
                    try { if (frostMatAlphaAccess != null) frostMatAlphaAccess() = -1f; } catch { }
                }
                else
                {
                    currentState = swap.Current;
                }
            }
        }

        private static void PreserveHostDraftSlots(FrostState state)
        {
            for (var i = 0; i < slots.Count; i++)
            {
                var name = slotFields[i].Name;
                if (name == "cacheMap" || name == "lightView" || name == "lightVersion")
                    slots[i].Capture(state.Id);
            }
        }

        private static void CaptureSlots(int id)
        {
            for (var i = 0; i < slots.Count; i++) slots[i].Capture(id);
        }

        private static void ApplySlots(int id)
        {
            for (var i = 0; i < slots.Count; i++) slots[i].Apply(id);
        }

        private static void ClearAllStates()
        {
#if RIMEXODUS_DEV_PROBES
            var probeCountBefore = stateCount;
#endif
            for (var i = 0; i < stateCount; i++)
            {
                for (var s = 0; s < slots.Count; s++) slots[s].Clear(i);
            }
            states.Clear();
            currentState = null;
            stateCount = 0;
#if RIMEXODUS_DEV_PROBES
            try { QwFrostRuntimeProbe.State("clear", null, -1, 0, -1, "countBefore=" + probeCountBefore); } catch { }
#endif
        }

        private static void RemoveState(Map map)
        {
            if (map == null) return;
            if (!states.TryGetValue(map, out var state)) return;
            states.Remove(map);
#if RIMEXODUS_DEV_PROBES
            try
            {
                QwFrostRuntimeProbe.State("remove", map, state.Id, states.Count,
                    currentState != null ? currentState.Id : -1,
                    ReferenceEquals(currentState, state) ? "tombstone" : "");
            }
            catch { }
#endif
            if (ReferenceEquals(currentState, state)) return; // tombstone until game change; static may still hold it
            for (var s = 0; s < slots.Count; s++) slots[s].Clear(state.Id);
        }

        private static void MapDisposePrefix(Map __instance)
        {
            try { RemoveState(__instance); }
            catch { }
        }

        private static void CurrentGamePrefix()
        {
            try
            {
                ClearAllStates();
                statesGame = null;
            }
            catch { }
        }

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

        private static void SetShadowFor(Map map)
        {
            try
            {
                var host = ResolveFrameHost(map);
                var sunMap = host != null && !ReferenceEquals(map, host) ? host : map;
                if (sunMap == null) return;
                var frame = Time.frameCount;
                if (!ReferenceEquals(shadowHostCache, sunMap) || shadowFrameCache != frame)
                {
                    var info = GenCelestial.GetLightSourceInfo(sunMap, (GenCelestial.LightType)0);
                    var vector = info.vector;
                    shadowLenCache = Mathf.Clamp(vector.magnitude, 0.6f, 3.2f);
                    shadowDirCache = vector.sqrMagnitude > 0.0001f ? vector.normalized : new Vector2(0f, -1f);
                    shadowHostCache = sunMap;
                    shadowFrameCache = frame;
                }
                shadowLenAccess() = shadowLenCache;
                shadowDirAccess() = shadowDirCache;
            }
            catch { }
        }

        // ---- F1（task-51）：按图气候 + 6 游戏小时线性渐退/形成 ----

        /// <summary>6h 线性趋近：每 tick 4°C/15000 = 0.0002667°C；deltaTicks=0（暂停）不推进。</summary>
        internal static float StepEffectiveTemp(float effective, float actual, int deltaTicks)
        {
            if (float.IsNaN(actual)) return float.IsNaN(effective) ? 0f : effective;
            if (float.IsNaN(effective)) return actual;
            if (deltaTicks <= 0) return effective;
            var step = deltaTicks * FrostTempRatePerTick;
            if (effective < actual)
            {
                var next = effective + step;
                return next >= actual ? actual : next;
            }
            if (effective > actual)
            {
                var next = effective - step;
                return next <= actual ? actual : next;
            }
            return actual;
        }

        /// <summary>与 QW DrawFrost 的 num=clamp01((2-temp)/5) 同式；0=无霜，-2°C=0.8，-3°C 及以下=1。</summary>
        internal static float FrostFactorForTemp(float temp)
        {
            return Mathf.Clamp01((2f - temp) / 5f);
        }

        private static bool TryReadMapEnv(Map map, out object env)
        {
            env = null;
            if (map == null || readEnvDelegate == null) return false;
            try { env = readEnvDelegate(map); }
            catch { env = null; }
            return env != null;
        }

        /// <summary>
        /// F1：每图优先读自己的 QWEffects.Read(map)（temp/hour/sun/snow/rain 均为本图）；读失败回退 frame host（warning once）。
        /// 返回实际 Env 对象；effective temp 在 UpdateEffectiveTemp 中单独计算，DrawFrost 期间只临时替换 Env.temp 并还原。
        /// </summary>
        private static bool ResolveMapEnv(Map map, out object env, out int sourceKind)
        {
            env = null;
            sourceKind = EnvSourceMap;
            if (TryReadMapEnv(map, out env)) return true;
            var host = ResolveFrameHost(map);
            if (host == null) host = map;
            if (TryReadMapEnv(host, out env))
            {
                sourceKind = EnvSourceHost;
                if (!loggedEnvironmentFallback)
                {
                    loggedEnvironmentFallback = true;
                    Log.Warning("[RimExodus.Compat] QW frost global: map env read failed; using frame host env fallback for this call.");
                }
                return true;
            }
            return false;
        }

        /// <summary>每图 effective temp：首帧=实际温度；之后按 TicksGame 线性 4°C/6h 趋近实际温度（暂停 delta=0 不推进）。</summary>
        private static bool UpdateEffectiveTemp(FrostState state, object env, int sourceKind)
        {
            if (state == null || env == null || envGetTemp == null) return false;
            try
            {
                var temp = envGetTemp(env);
                if (float.IsNaN(temp) || float.IsInfinity(temp)) temp = state.TempInitialized ? state.EnvTemp : 0f;
                var ticks = 0;
                try
                {
                    var tm = Find.TickManager;
                    if (tm != null) ticks = tm.TicksGame;
                }
                catch { ticks = 0; }
                if (!state.TempInitialized || ticks < state.LastTicks)
                {
                    state.EffectiveTemp = temp;
                    state.TempInitialized = true;
                }
                else
                {
                    state.EffectiveTemp = StepEffectiveTemp(state.EffectiveTemp, temp, ticks - state.LastTicks);
                }
                state.LastTicks = ticks;
                state.EnvTemp = temp;
                if (envGetHour != null)
                {
                    var hour = envGetHour(env);
                    if (!float.IsNaN(hour)) state.EnvHour = hour;
                }
                state.EnvSourceKind = sourceKind;
                return true;
            }
            catch { return false; }
        }

        // ---- Harmony patches ----
        private static bool DrawFrostPrefix(Map __0, object __2, out FrostSwap __state)
        {
            __state = default;
            try
            {
                if (!Active || __0 == null)
                {
#if RIMEXODUS_DEV_PROBES
                    if (__0 != null) QwFrostRuntimeProbe.Draw("prefix-inactive", __0, ProbeCurrentStateId, ProbeCurrentStateId, false);
#endif
                    return true;
                }
#if RIMEXODUS_DEV_PROBES
                var probeBefore = ProbeCurrentStateId;
#endif
                if (!BeginSwap(__0, out __state))
                {
                    __state = default;
#if RIMEXODUS_DEV_PROBES
                    try { QwFrostRuntimeProbe.Draw("prefix-failed", __0, probeBefore, ProbeCurrentStateId, false); } catch { }
#endif
                    return false;
                }
                SetShadowFor(__0);
                // F1：host 原始 QW DrawFrost 与邻图 DrawFrostForMap 都传入该图自己的 Env（hour/sun/snow/rain 原样）；
                // DrawFrost 期间只临时替换 Env.temp=effectiveTemp，finalizer/catch 立即还原（不改 QW envCache 终态）。
                if (__2 != null)
                {
                    var envState = __state.Current ?? currentState;
                    if (envState != null)
                    {
                        var sourceKind = envState.PendingEnvSourceKind != EnvSourceUnknown
                            ? envState.PendingEnvSourceKind : EnvSourceMap;
                        envState.PendingEnvSourceKind = EnvSourceUnknown;
                        if (UpdateEffectiveTemp(envState, __2, sourceKind) && envSetTemp != null)
                        {
                            var originalTemp = envGetTemp(__2);
                            envSetTemp(__2, envState.EffectiveTemp);
                            __state.Env = __2;
                            __state.OriginalEnvTemp = originalTemp;
                            __state.EnvTempSwapped = true;
                        }
                    }
                }
#if RIMEXODUS_DEV_PROBES
                try { QwFrostRuntimeProbe.Draw("prefix", __0, probeBefore, ProbeCurrentStateId, __state.Swapped); } catch { }
#endif
                return true;
            }
            catch (Exception error)
            {
                try { EndSwap(__state); } catch { }
                __state = default;
#if RIMEXODUS_DEV_PROBES
                try { QwFrostRuntimeProbe.Draw("prefix-failed", __0, -1, ProbeCurrentStateId, false); } catch { }
#endif
                if (!loggedPrefixError)
                {
                    loggedPrefixError = true;
                    Log.Warning("[RimExodus.Compat] QW frost global prefix failed (skip frost this call): " + error.Message);
                }
                return false;
            }
        }

        private static Exception DrawFrostFinalizer(Exception __exception, FrostSwap __state)
        {
            try { EndSwap(__state); }
            catch (Exception error)
            {
                if (!loggedPrefixError)
                {
                    loggedPrefixError = true;
                    Log.Warning("[RimExodus.Compat] QW frost global finalizer failed: " + error.Message);
                }
            }
#if RIMEXODUS_DEV_PROBES
            try
            {
                QwFrostRuntimeProbe.Draw("finalizer",
                    __state.Current != null ? __state.Current.Map : null,
                    __state.Previous != null ? __state.Previous.Id : -1,
                    ProbeCurrentStateId, __state.Swapped);
            }
            catch { }
#endif
            return __exception;
        }

        private static IEnumerable<CodeInstruction> ScanFrostChunkTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var original = new List<CodeInstruction>(instructions);
            var list = new List<CodeInstruction>(original);
            try
            {
                var snowOk = false;
                var snowHelper = typeof(QwFrostGlobal).GetMethod(nameof(GetFrostSnowDepth),
                    BindingFlags.Public | BindingFlags.Static);
                for (var i = 0; i < list.Count; i++)
                {
                    var ins = list[i];
                    if (ins.opcode != OpCodes.Callvirt || !(ins.operand is MethodInfo call)
                        || call.DeclaringType != typeof(SnowGrid) || call.Name != nameof(SnowGrid.GetDepth))
                        continue;
                    var j = i - 1;
                    while (j >= 0 && list[j].opcode != OpCodes.Ldfld) j--;
                    if (j < 0 || !(list[j].operand is FieldInfo field)
                        || field.DeclaringType != typeof(Map) || field.Name != "snowGrid")
                        continue;
                    var nop = new CodeInstruction(OpCodes.Nop);
                    nop.labels.AddRange(list[j].labels);
                    list[j] = nop;
                    var replacement = new CodeInstruction(OpCodes.Call, snowHelper);
                    replacement.labels.AddRange(ins.labels);
                    list[i] = replacement;
                    snowOk = true;
                    break;
                }

                var patchOk = false;
                var perlinIndex = -1;
                for (var i = 0; i < list.Count; i++)
                {
                    var ins = list[i];
                    if (ins.opcode == OpCodes.Call && ins.operand is MethodInfo method
                        && method.DeclaringType == typeof(Mathf) && method.Name == nameof(Mathf.PerlinNoise))
                    {
                        perlinIndex = i;
                        break;
                    }
                }
                if (perlinIndex > 0)
                {
                    var frostCall = -1;
                    for (var i = perlinIndex - 1; i >= 0; i--)
                    {
                        if (list[i].opcode == OpCodes.Call && list[i].operand is MethodInfo fm
                            && fm.Name == "FrostTerrain" && fm.DeclaringType == landscapeType)
                        {
                            frostCall = i;
                            break;
                        }
                    }
                    if (frostCall >= 0)
                    {
                        var branch = -1;
                        for (var i = frostCall + 1; i < perlinIndex; i++)
                        {
                            if (list[i].opcode == OpCodes.Brfalse || list[i].opcode == OpCodes.Brfalse_S)
                            {
                                branch = i;
                                break;
                            }
                        }
                        if (branch >= 0)
                        {
                            var start = branch + 1;
                            var stloc = -1;
                            for (var i = perlinIndex + 1; i < list.Count; i++)
                            {
                                var op = list[i].opcode;
                                if (op == OpCodes.Stloc_S || op == OpCodes.Stloc || op == OpCodes.Stloc_0
                                    || op == OpCodes.Stloc_1 || op == OpCodes.Stloc_2 || op == OpCodes.Stloc_3)
                                {
                                    stloc = i;
                                    break;
                                }
                            }
                            if (start < perlinIndex && stloc > perlinIndex)
                            {
                                var patchHelper = typeof(QwFrostGlobal).GetMethod(nameof(FrostPatch),
                                    BindingFlags.Public | BindingFlags.Static);
                                var first = new CodeInstruction(OpCodes.Ldarg_0);
                                first.labels.AddRange(list[start].labels);
                                var insert = new List<CodeInstruction>
                                {
                                    first,
                                    new CodeInstruction(OpCodes.Ldloc_3),
                                    new CodeInstruction(OpCodes.Call, patchHelper),
                                    list[stloc]
                                };
                                list.RemoveRange(start, stloc - start + 1);
                                list.InsertRange(start, insert);
                                patchOk = true;
                            }
                        }
                    }
                }

                if (!snowOk || !patchOk)
                {
                    if (!loggedTranspilerFailure)
                    {
                        loggedTranspilerFailure = true;
                        Log.Warning("[RimExodus.Compat] QW frost global: ScanFrostChunk pattern not matched (snow="
                            + snowOk + " patch=" + patchOk + "); frost uses original map-local snow/patch.");
                    }
                    return original;
                }
                return list;
            }
            catch (Exception error)
            {
                if (!loggedTranspilerFailure)
                {
                    loggedTranspilerFailure = true;
                    Log.Warning("[RimExodus.Compat] QW frost global: ScanFrostChunk transpiler failed: " + error.Message);
                }
                return original;
            }
        }

        // ---- public helpers called from transpiled ScanFrostChunk (must be public: cross-assembly IL call) ----
        /// <summary>
        /// 霜候选雪条件：启用全局霜时读 RE WorldSnowField 的权威深度（覆盖图 min uniqueID，共享格镜像；不改 RE/不写 snowGrid），
        /// 不可用/未激活时回退本图 snowGrid（日志一次）；未启用时精确等于原 map.snowGrid.GetDepth(cell)。
        /// </summary>
        public static float GetFrostSnowDepth(Map map, IntVec3 cell)
        {
            if (map == null || map.snowGrid == null) return 0f;
            try
            {
                if (!Active) return map.snowGrid.GetDepth(cell);
                if (TryGetWorldSnowDepth(map, cell, out var depth)) return depth;
                if (!loggedSnowFallback)
                {
                    loggedSnowFallback = true;
                    Log.Warning("[RimExodus.Compat] QW frost global: RimExodus WorldSnowField unavailable/inactive; "
                        + "frost snow condition falls back to per-map snowGrid.");
                }
            }
            catch
            {
            }
            return map.snowGrid.GetDepth(cell);
        }

        /// <summary>
        /// 霜斑 patch：启用时 world cell（local + canonical TileOrigin）+ 世界种子（同世界格跨图同值）；
        /// 未启用时精确复现 QW 原公式（map.uniqueID 相位 + 本地 x/z + uniqueID hash）。
        /// </summary>
        public static float FrostPatch(Map map, IntVec3 cell)
        {
            if (map == null) return 0f;
            if (!Active)
            {
                var num0 = (float)(map.uniqueID * 53 % 100) + 0.37f;
                var num1 = (float)(map.uniqueID * 29 % 100) + 0.71f;
                var hash0 = Gen.HashCombineInt(unchecked((cell.x * 48611) ^ (cell.z * 96769)), map.uniqueID);
                return Mathf.PerlinNoise(cell.x * 0.11f + num0, cell.z * 0.11f + num1)
                    + ((hash0 & 0xFF) / 255f - 0.5f) * 0.12f;
            }
            GetWorldOrigin(map, out var ox, out var oz);
            EnsureSeed();
            var wx = cell.x + ox;
            var wz = cell.z + oz;
            var hash = Gen.HashCombineInt(unchecked((wx * 48611) ^ (wz * 96769)), seedHashInt);
            return Mathf.PerlinNoise(wx * 0.11f + seedOffsetA, wz * 0.11f + seedOffsetB)
                + ((hash & 0xFF) / 255f - 0.5f) * 0.12f;
        }

        private static void GetWorldOrigin(Map map, out int ox, out int oz)
        {
            var frame = Time.frameCount;
            if (ReferenceEquals(originMap, map) && originFrame == frame)
            {
                ox = originX;
                oz = originZ;
                return;
            }
            originMap = map;
            originFrame = frame;
            var v = Vector2.zero;
            if (originGetter != null)
            {
                try { v = originGetter(map); }
                catch { }
            }
            originX = Mathf.RoundToInt(v.x);
            originZ = Mathf.RoundToInt(v.y);
            ox = originX;
            oz = originZ;
        }

        private static void EnsureSeed()
        {
            var frame = Time.frameCount;
            if (seedFrame == frame) return;
            seedFrame = frame;
            string seed = string.Empty;
            try { seed = Find.World?.info?.seedString ?? string.Empty; }
            catch { seed = string.Empty; }
            if (seed == seedStringCache) return;
            seedStringCache = seed;
            ulong h = 14695981039346656037UL;
            for (var i = 0; i < seed.Length; i++)
            {
                var c = seed[i];
                h ^= (byte)(c & 0xFF);
                h *= 1099511628211UL;
                h ^= (byte)(c >> 8);
                h *= 1099511628211UL;
            }
            seedOffsetA = (float)(h % 10000UL) / 100f + 0.37f;
            seedOffsetB = (float)((h >> 16) % 10000UL) / 100f + 0.71f;
            seedHashInt = (int)(h & 0x7FFFFFFFUL) ^ (int)((h >> 32) & 0x7FFFFFFFUL);
        }

        private static bool EnsureSnowCache(Map map, int frame)
        {
            if (!snowBound || map == null) return false;
            var build = 0;
            try { build = snowBuildGetter(); }
            catch { return false; }
            if (ReferenceEquals(snowCacheMap, map) && snowCacheFrame == frame && snowCacheBuild == build)
                return true;
            snowCacheMap = map;
            snowCacheFrame = frame;
            snowCacheBuild = build;
            snowCacheLocal = true;
            snowCacheAuthMap = null;
            snowCacheAuthIndex = null;
            snowCacheAuthCount = 0;
            try
            {
                if (!snowActiveGetter()) return false;
                var dict = snowByMapGetter() as System.Collections.IDictionary;
                if (dict == null) return false;
                var mapRef = dict[map];
                if (mapRef == null) return true; // map not part of S(W): per-map snowGrid is correct
                var authMap = snowAuthMapGetter(mapRef);
                if (authMap == null) return true; // no shared cells -> local snow
                var authIndex = snowAuthIndexGetter(mapRef);
                var list = snowMapsGetter() as System.Collections.IList;
                if (authIndex == null || list == null) return true;
                var count = list.Count;
                if (snowCacheAuthMaps == null || snowCacheAuthMaps.Length < count)
                    snowCacheAuthMaps = new Map[Math.Max(count, 4)];
                for (var i = 0; i < count; i++)
                {
                    object mapRef2 = list[i];
                    snowCacheAuthMaps[i] = mapRef2 == null ? null : snowMapRefMapGetter(mapRef2);
                }
                snowCacheAuthCount = count;
                snowCacheAuthMap = authMap;
                snowCacheAuthIndex = authIndex;
                snowCacheLocal = false;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryGetWorldSnowDepth(Map map, IntVec3 cell, out float depth)
        {
            depth = 0f;
            if (!snowBound || map == null || map.snowGrid == null) return false;
            if (!EnsureSnowCache(map, Time.frameCount)) return false;
            if (snowCacheLocal || snowCacheAuthMap == null || snowCacheAuthIndex == null || snowCacheAuthMaps == null)
            {
                depth = map.snowGrid.GetDepth(cell);
                return true;
            }
            try
            {
                var idx = map.cellIndices.CellToIndex(cell);
                if (idx < 0 || idx >= snowCacheAuthMap.Length)
                {
                    depth = map.snowGrid.GetDepth(cell);
                    return true;
                }
                var ai = snowCacheAuthMap[idx];
                if (ai < 0 || ai >= snowCacheAuthCount)
                {
                    depth = map.snowGrid.GetDepth(cell);
                    return true;
                }
                var auth = snowCacheAuthMaps[ai];
                if (auth == null || auth.Disposed || auth.snowGrid == null)
                {
                    depth = map.snowGrid.GetDepth(cell);
                    return true;
                }
                var aidx = idx < snowCacheAuthIndex.Length ? snowCacheAuthIndex[idx] : -1;
                if (aidx < 0)
                {
                    depth = map.snowGrid.GetDepth(cell);
                    return true;
                }
                var sizeX = auth.Size.x;
                if (sizeX <= 0 || aidx >= sizeX * auth.Size.z)
                {
                    depth = map.snowGrid.GetDepth(cell);
                    return true;
                }
                depth = auth.snowGrid.GetDepth(new IntVec3(aidx % sizeX, 0, aidx / sizeX));
                return true;
            }
            catch
            {
                return false;
            }
        }

        // ---- neighbor frost entry (called by QwNativeFix LandscapePrefix; never calls original QWLandscape.Draw) ----
        internal static void DrawFrostForMap(Map map)
        {
            try
            {
                if (!Active || map == null)
                {
#if RIMEXODUS_DEV_PROBES
                    try { QwFrostRuntimeProbe.Neighbor(map, "skip:inactive", default(CellRect), null); } catch { }
#endif
                    return;
                }
                if (!ReferenceEquals(Find.CurrentMap, map))
                {
#if RIMEXODUS_DEV_PROBES
                    try { QwFrostRuntimeProbe.Neighbor(map, "skip:not-current", default(CellRect), null); } catch { }
#endif
                    return;
                }
                if (!WorldRendererUtility.DrawingMap)
                {
#if RIMEXODUS_DEV_PROBES
                    try { QwFrostRuntimeProbe.Neighbor(map, "skip:not-drawing", default(CellRect), null); } catch { }
#endif
                    return;
                }
                if (allowedDelegate == null || !allowedDelegate(map))
                {
#if RIMEXODUS_DEV_PROBES
                    try { QwFrostRuntimeProbe.Neighbor(map, "skip:not-allowed", default(CellRect), null); } catch { }
#endif
                    return;
                }
                if (frostSettingGetter == null || settingsObjectGetter == null)
                {
#if RIMEXODUS_DEV_PROBES
                    try { QwFrostRuntimeProbe.Neighbor(map, "skip:settings-missing", default(CellRect), null); } catch { }
#endif
                    return;
                }
                var qwSettings = settingsObjectGetter();
                if (qwSettings != null && !frostSettingGetter(qwSettings))
                {
#if RIMEXODUS_DEV_PROBES
                    try { QwFrostRuntimeProbe.Neighbor(map, "skip:frost-setting-off", default(CellRect), null); } catch { }
#endif
                    return;
                }

                try { syncGameDelegate(); } catch { }
                // F1：邻图用该图自己的 Env（失败回退 host）；effective temp 在 DrawFrostPrefix（及此处供探针）计算。
                if (!ResolveMapEnv(map, out var env, out var sourceKind) || env == null)
                {
#if RIMEXODUS_DEV_PROBES
                    try { QwFrostRuntimeProbe.Neighbor(map, "skip:env-null", default(CellRect), null); } catch { }
#endif
                    return;
                }
                var envState = GetOrCreateState(map);
                if (envState == null)
                {
#if RIMEXODUS_DEV_PROBES
                    try { QwFrostRuntimeProbe.Neighbor(map, "skip:env-null", default(CellRect), null); } catch { }
#endif
                    return;
                }
                UpdateEffectiveTemp(envState, env, sourceKind);
                envState.PendingEnvSourceKind = sourceKind;
                if (viewRectDelegate == null || drawFrostDelegate == null)
                {
#if RIMEXODUS_DEV_PROBES
                    try { QwFrostRuntimeProbe.Neighbor(map, "skip:delegates-missing", default(CellRect), env); } catch { }
#endif
                    return;
                }
                var view = viewRectDelegate().ExpandedBy(1).ClipInsideMap(map);
                if (view.Width <= 0 || view.Height <= 0)
                {
#if RIMEXODUS_DEV_PROBES
                    try { QwFrostRuntimeProbe.Neighbor(map, "skip:empty-view", view, env); } catch { }
#endif
                    return;
                }
#if RIMEXODUS_DEV_PROBES
                try { QwFrostRuntimeProbe.Neighbor(map, "draw", view, env); } catch { }
#endif
                drawFrostDelegate(map, view, env);
            }
            catch (Exception error)
            {
#if RIMEXODUS_DEV_PROBES
                try { QwFrostRuntimeProbe.Neighbor(map, "error", default(CellRect), null); } catch { }
#endif
                if (!loggedPrefixError)
                {
                    loggedPrefixError = true;
                    Log.Warning("[RimExodus.Compat] QW frost global DrawFrostForMap failed (host-only fallback): " + error.Message);
                }
            }
        }
    }
}
