using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// Weather Reimagined native 多图兼容（Slice3 起默认开启；可在设置关闭或用 %TEMP% 门控临时回退）：公共开关 / 门控 / 反射字段交换 /
    /// 状态表 / 清理钩子。
    ///
    /// WR 的 Freiflaeche / LiveSchatten / FeuerSchattenMaske 等把"每图缓存"放在静态字段里，
    /// 每帧只放行第一张图，导致 native 逐图渲染时非首图没有遮挡/屋顶影/火影、切图销毁重建网格。
    /// 本文件不引用 WR 程序集：所有类型/方法/字段通过反射解析；每个补丁单独 try/catch，
    /// 绑定失败只记日志并让对应功能零行为。
    ///
    /// 状态交换（state swap）：进入 WR 入口时按 Map 取出该图的状态数组写入 WR 静态字段，
    /// 退出时把静态字段写回状态并恢复上一层（根状态或外层图）。所有入口用 Prefix 压栈 +
    /// Finalizer 弹栈，异常也不会把静态字段泄漏在别的图上。只在 <see cref="Enabled"/> 时压栈，
    /// legacy（native off）/设置关/门控关时完全等于基线。
    ///
    /// 门控：%TEMP%\rex-wr-native-fix 强制开；%TEMP%\rex-wr-native-fix-off 强制关（off 优先）。
    /// 检查节流 30 帧；Release 不产生每帧多文件 IO。默认值与 ExposeData 缺省均为 true；旧 Config 无节点按 true。
    /// </summary>
    internal static class WrNativeFix
    {
        private const string GateOnName = "rex-wr-native-fix";
        private const string GateOffName = "rex-wr-native-fix-off";
        private const int GateCheckFrames = 30;

        internal static bool Installed { get; private set; }
        internal static bool Bound { get; private set; }
        internal static bool WrTypeExists { get; private set; }
        internal static string BindFailure { get; private set; }
        private static bool loggedMissingTypes;
        private static bool loggedBindFailure;

        internal static Type FreiflaecheType { get; private set; }
        internal static Type LichtquellenType { get; private set; }
        internal static Type LiveSchattenType { get; private set; }
        internal static Type FeuerSchattenMaskeType { get; private set; }
        internal static Type SchattenAtlasType { get; private set; }
        internal static Type RoofGridType { get; private set; }

        private static readonly List<StateTable> tables = new List<StateTable>();

        private static bool gateOn;
        private static bool gateOff;
        private static int gateCheckedFrame = -99999;
        private static int enabledFrame = -1;
        private static bool enabledCached;
        private static int lastDebugLogFrame = -99999;

        internal static bool GateOn => gateOn;
        internal static bool GateOff => gateOff;
        internal static int TableCount => tables.Count;

        internal static string StatusSummary()
        {
            return "wrBound=" + Bound + " wrGate=" + (gateOff ? "off" : gateOn ? "on" : "setting")
                + " wrTables=" + tables.Count + " wrTypes=" + WrTypeExists;
        }

        internal static void Install(Harmony harmony)
        {
            if (Installed) return;
            try
            {
                FreiflaecheType = AccessTools.TypeByName("LivingWeather.Freiflaeche");
                LichtquellenType = AccessTools.TypeByName("LivingWeather.Lichtquellen");
                LiveSchattenType = AccessTools.TypeByName("LivingWeather.LiveSchatten");
                FeuerSchattenMaskeType = AccessTools.TypeByName("LivingWeather.FeuerSchattenMaske");
                SchattenAtlasType = AccessTools.TypeByName("LivingWeather.SchattenAtlas");
                RoofGridType = typeof(RoofGrid);
                var wrMod = AccessTools.TypeByName("LivingWeather.WetterMod");
                WrTypeExists = FreiflaecheType != null || LichtquellenType != null || LiveSchattenType != null
                    || FeuerSchattenMaskeType != null || SchattenAtlasType != null || wrMod != null;
                if (!WrTypeExists)
                {
                    // 保留 Installed=false，由 bootstrap 在后续帧安全重试；日志只打一次。
                    Bound = false;
                    BindFailure = "Weather Reimagined types not found";
                    if (!loggedMissingTypes)
                    {
                        loggedMissingTypes = true;
                        Log.Message("[RimExodus.Compat] WR native multi-map: Weather Reimagined not present yet; binding deferred.");
                    }
                    return;
                }
                Installed = true;
                BindFailure = null;

                var boundFeatures = 0;
                try
                {
                    if (WrFreiflaecheCompat.Bind())
                    {
                        WrFreiflaecheCompat.Patch(harmony);
                        boundFeatures++;
                    }
                }
                catch (Exception error)
                {
                    Log.Warning("[RimExodus.Compat] WR Freiflaeche compat bind failed: " + error.Message);
                }

                try
                {
                    boundFeatures += WrShadowCompat.BindAndPatch(harmony);
                }
                catch (Exception error)
                {
                    Log.Warning("[RimExodus.Compat] WR shadow compat bind failed: " + error.Message);
                }

                try
                {
                    boundFeatures += WrIceSnowCompat.BindAndPatch(harmony);
                }
                catch (Exception error)
                {
                    Log.Warning("[RimExodus.Compat] WR ice/snow compat bind failed: " + error.Message);
                }

                try
                {
                    var dispose = AccessTools.Method(typeof(Map), nameof(Map.Dispose));
                    if (dispose != null)
                    {
                        var prefix = AccessTools.Method(typeof(WrNativeFix), nameof(MapDisposePrefix));
                        harmony.Patch(dispose, prefix: new HarmonyMethod(prefix));
                    }
                }
                catch (Exception error)
                {
                    Log.Warning("[RimExodus.Compat] WR cleanup patch Map.Dispose failed: " + error.Message);
                }

                try
                {
                    var gameSetter = AccessTools.Method(typeof(Current), "set_Game")
                        ?? AccessTools.PropertySetter(typeof(Current), nameof(Current.Game));
                    if (gameSetter != null)
                    {
                        var prefix = AccessTools.Method(typeof(WrNativeFix), nameof(CurrentGamePrefix));
                        harmony.Patch(gameSetter, prefix: new HarmonyMethod(prefix));
                    }
                }
                catch (Exception error)
                {
                    Log.Warning("[RimExodus.Compat] WR cleanup patch Current.Game failed: " + error.Message);
                }

                Bound = boundFeatures > 0;
                if (!Bound)
                {
                    BindFailure = "no WR feature bound (signatures changed?)";
                    Log.Warning("[RimExodus.Compat] WR native multi-map: WR present but no patch bound; disabled (WR runs unchanged).");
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
                    Log.Warning("[RimExodus.Compat] WR native multi-map install failed: " + error);
                }
            }
        }

        private static void RefreshGates(int frame)
        {
            if (gateCheckedFrame >= 0 && frame - gateCheckedFrame < GateCheckFrames && gateCheckedFrame <= frame) return;
            gateCheckedFrame = frame;
            var oldOn = gateOn;
            var oldOff = gateOff;
            try
            {
                var temp = Path.GetTempPath();
                gateOn = File.Exists(Path.Combine(temp, GateOnName));
                gateOff = File.Exists(Path.Combine(temp, GateOffName));
            }
            catch
            {
                gateOn = false;
                gateOff = false;
            }
            var settings = WavesCompatMod.Settings;
            if (settings != null && settings.debugLog && (oldOn != gateOn || oldOff != gateOff))
                Log.Message("[RimExodus.Compat] WR native multi-map gate: on=" + gateOn + " off=" + gateOff);
        }

        private static bool ComputeEnabled()
        {
            if (!Installed || !Bound) return false;
            try
            {
                if (!RimExodus.SeamlessNativeRendering.Enabled) return false;
            }
            catch { return false; }
            var settings = WavesCompatMod.Settings;
            var settingOn = settings != null && settings.wrNativeMultiMap;
            var on = gateOn || settingOn;
            if (gateOff) on = false;
            return on;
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
                    var fresh = ComputeEnabled();
                    if (fresh != enabledCached)
                    {
                        enabledCached = fresh;
                        // 开关/门控热切换时释放每图状态，避免关闭期间跳过的事件留下陈旧缓存。
                        try { ReleaseAllStates(); } catch { }
                    }
                    var settings = WavesCompatMod.Settings;
                    if (settings != null && settings.debugLog && frame - lastDebugLogFrame >= 120)
                    {
                        lastDebugLogFrame = frame;
                        var counts = "";
                        try { counts = " daEnabled=" + DaCloudCompat.Enabled; }
                        catch { }
                        Log.Message("[RimExodus.Compat] WR native multi-map: " + StatusSummary() + counts);
                    }
                }
                return enabledCached;
            }
        }

        internal static void RegisterTable(StateTable table)
        {
            if (table != null && !tables.Contains(table)) tables.Add(table);
        }

        internal static void ReleaseMap(Map map)
        {
            if (map == null) return;
            for (var i = 0; i < tables.Count; i++)
            {
                try { tables[i].ReleaseMap(map); }
                catch { }
            }
        }

        internal static void ReleaseAllStates()
        {
            if (tables.Count == 0) return;
            for (var i = 0; i < tables.Count; i++)
            {
                try { tables[i].ReleaseAll(); }
                catch { }
            }
            try { WrShadowCompat.ResetThreadState(); }
            catch { }
        }

        private static void MapDisposePrefix(Map __instance)
        {
            try { ReleaseMap(__instance); }
            catch { }
        }

        private static void CurrentGamePrefix()
        {
            try { ReleaseAllStates(); }
            catch { }
        }

        // ---- 反射字段交换 ----
        internal static object NewContainer(Type type)
        {
            try { return Activator.CreateInstance(type, true); }
            catch { return null; }
        }

        internal static WrField MakeField(Type type, string name, Func<object> initial)
        {
            try
            {
                var field = type?.GetField(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (field == null) return null;
                var method = typeof(WrNativeFix).GetMethod(nameof(MakeFieldTyped),
                    BindingFlags.Static | BindingFlags.NonPublic);
                var access = (RefAccess)method.MakeGenericMethod(field.FieldType)
                    .Invoke(null, new object[] { field });
                return new WrField { Name = name, Info = field, Initial = initial, Get = access.Get, Set = access.Set };
            }
            catch
            {
                return null;
            }
        }

        private sealed class RefAccess
        {
            public Func<object> Get;
            public Action<object> Set;
        }

        private static RefAccess MakeFieldTyped<T>(FieldInfo field)
        {
            var access = AccessTools.StaticFieldRefAccess<T>(field);
            return new RefAccess
            {
                Get = () => (object)access(),
                Set = value => access() = (T)value
            };
        }

        internal static WrField MakeField(Type type, string name, Func<object> initial, out string error)
        {
            error = null;
            var f = MakeField(type, name, initial);
            if (f == null) error = (type?.Name ?? "?") + "." + name;
            return f;
        }

        internal static MethodInfo FindMethod(Type type, string name, params Type[] args)
        {
            if (type == null) return null;
            return AccessTools.Method(type, name, args);
        }

        internal static bool AllBound(WrField[] fields, out string missing)
        {
            missing = null;
            if (fields == null) { missing = "(null)"; return false; }
            for (var i = 0; i < fields.Length; i++)
            {
                if (fields[i] == null) { missing = "field #" + i; return false; }
            }
            return true;
        }
    }

    /// <summary>WR 静态字段的强类型引用（支持 static readonly，走 Harmony 的 ref 委托）。</summary>
    internal sealed class WrField
    {
        internal string Name;
        internal FieldInfo Info;
        internal Func<object> Initial;
        internal Func<object> Get;
        internal Action<object> Set;
    }

    /// <summary>按 Map 保存一份 object[] 状态并在入口处与 WR 静态字段互换。</summary>
    internal sealed class StateTable
    {
        private struct Frame
        {
            public Map map;
            public object[] state;
            public object[] prev;
            public bool swapped;
        }

        internal readonly string Name;
        internal readonly WrField[] Fields;
        private readonly Dictionary<string, int> indexByName = new Dictionary<string, int>();
        private readonly Dictionary<Map, object[]> states = new Dictionary<Map, object[]>();
        private readonly Dictionary<Map, int> lastUse = new Dictionary<Map, int>();
        private readonly List<Frame> frames = new List<Frame>();
        private object[] root;
        internal Action<object[]> DisposeState;
        private const int MaxStates = 32;

        internal int Count => states.Count;
        internal int Depth => frames.Count;
        internal const int DisabledState = -1;
        internal const int MarkAllDirtyState = -2;

        internal StateTable(string name, WrField[] fields)
        {
            Name = name;
            Fields = fields;
            for (var i = 0; i < fields.Length; i++) indexByName[fields[i].Name] = i;
        }

        internal int IndexOf(string name)
        {
            return indexByName.TryGetValue(name, out var i) ? i : -1;
        }

        internal object Get(object[] state, string name)
        {
            var i = IndexOf(name);
            return i >= 0 && state != null ? state[i] : null;
        }

        internal void Set(object[] state, string name, object value)
        {
            var i = IndexOf(name);
            if (i >= 0 && state != null) state[i] = value;
        }

        private object[] NewState()
        {
            var values = new object[Fields.Length];
            for (var i = 0; i < Fields.Length; i++) values[i] = Fields[i].Initial?.Invoke();
            return values;
        }

        private void Capture(object[] target)
        {
            for (var i = 0; i < Fields.Length; i++) target[i] = Fields[i].Get();
        }

        private void Restore(object[] source)
        {
            for (var i = 0; i < Fields.Length; i++) Fields[i].Set(source[i]);
        }

        internal int Push(Map map)
        {
            if (map == null) return DisabledState;
            // 返回 1 起始的栈深度：0 留给 Harmony "prefix 未执行" 的默认值，Finalizer 只在 >0 时弹栈。
            var prevDepth = frames.Count;
            if (frames.Count > 0 && ReferenceEquals(frames[frames.Count - 1].map, map))
            {
                frames.Add(new Frame { map = map, swapped = false });
                return prevDepth + 1;
            }

            object[] prev;
            if (frames.Count > 0)
            {
                prev = frames[frames.Count - 1].state;
                Capture(prev);
            }
            else
            {
                if (root == null) root = new object[Fields.Length];
                Capture(root);
                prev = root;
            }

            if (!states.TryGetValue(map, out var state))
            {
                state = NewState();
                states[map] = state;
                if (states.Count > MaxStates) Trim(map);
            }
            Restore(state);
            lastUse[map] = Time.frameCount;
            frames.Add(new Frame { map = map, state = state, prev = prev, swapped = true });
            return prevDepth + 1;
        }

        internal void Pop()
        {
            if (frames.Count == 0) return;
            var last = frames[frames.Count - 1];
            frames.RemoveAt(frames.Count - 1);
            if (!last.swapped) return;
            Capture(last.state);
            Restore(last.prev);
        }

        internal void ForEachState(Action<object[]> action)
        {
            if (action == null) return;
            foreach (var state in states.Values) action(state);
        }

        internal void MarkAllDirty(string boolField, string zeroFloatField)
        {
            var bi = IndexOf(boolField);
            var fi = IndexOf(zeroFloatField);
            foreach (var state in states.Values)
            {
                if (bi >= 0) state[bi] = true;
                if (fi >= 0) state[fi] = 0f;
            }
        }

        internal void ResetFieldsForAll(Action<object[]> action)
        {
            ForEachState(action);
        }

        private bool IsMapActive(Map map)
        {
            for (var i = 0; i < frames.Count; i++)
                if (ReferenceEquals(frames[i].map, map)) return true;
            return false;
        }

        internal void ReleaseMap(Map map)
        {
            if (map == null || IsMapActive(map)) return;
            if (states.TryGetValue(map, out var state))
            {
                states.Remove(map);
                lastUse.Remove(map);
                try { DisposeState?.Invoke(state); }
                catch { }
            }
        }

        internal void ReleaseAll()
        {
            if (frames.Count > 0) return;
            foreach (var state in states.Values)
            {
                try { DisposeState?.Invoke(state); }
                catch { }
            }
            states.Clear();
            lastUse.Clear();
        }

        /// <summary>只清理已 Disposed（或 key 为空）的地图状态；保留仍存活地图的缓存（如 FeldVergessen 只增加 feldStand 的情况）。</summary>
        internal void ReleaseDisposed()
        {
            if (states.Count == 0) return;
            var remove = new List<Map>();
            foreach (var kv in states)
            {
                if (kv.Key == null || kv.Key.Disposed)
                    if (!IsMapActive(kv.Key)) remove.Add(kv.Key);
            }
            for (var i = 0; i < remove.Count; i++) RemoveState(remove[i]);
        }

        private void Trim(Map keep)
        {
            var active = new HashSet<Map>();
            for (var i = 0; i < frames.Count; i++)
                if (frames[i].map != null) active.Add(frames[i].map);

            var remove = new List<Map>();
            foreach (var kv in states)
            {
                if (kv.Key == null || kv.Key.Disposed)
                    if (kv.Key != keep && !active.Contains(kv.Key)) remove.Add(kv.Key);
            }
            for (var i = 0; i < remove.Count; i++) RemoveState(remove[i]);
            if (states.Count <= MaxStates) return;

            remove.Clear();
            var candidates = new List<Map>();
            foreach (var kv in states)
            {
                if (kv.Key == keep || active.Contains(kv.Key)) continue;
                candidates.Add(kv.Key);
            }
            candidates.Sort((a, b) =>
            {
                lastUse.TryGetValue(a, out var fa);
                lastUse.TryGetValue(b, out var fb);
                return fa.CompareTo(fb);
            });
            for (var i = 0; i < candidates.Count && states.Count > MaxStates; i++)
                RemoveState(candidates[i]);
        }

        private void RemoveState(Map map)
        {
            if (!states.TryGetValue(map, out var state)) return;
            states.Remove(map);
            lastUse.Remove(map);
            try { DisposeState?.Invoke(state); }
            catch { }
        }
    }
}
