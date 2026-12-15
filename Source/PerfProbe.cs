#if RIMEXODUS_DEV_PROBES
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimExodus;
using Verse;
using UnityEngine;

namespace RimExodusWaves
{
    /// <summary>
    /// 临时性能探针（2026-12-04 用户报「暂停都不到 1fps」时加的定位工具）。
    ///
    /// 【开关】只有 `%TEMP%\rex-perf-on` 存在时才工作；输出 `%TEMP%\rex-perf.txt`（每秒一行）。
    /// 删掉 flag 文件即完全停用，零开销。
    ///
    /// 【输出】每秒一行：
    ///   `t=12.3 fps=0.8 frames=1 | draw=812.3ms x7 mesh=95.0ms weather=41.2ms collect=610.5ms ui=0.0ms`
    ///   - `draw`     RimExodus `SeamlessTileRenderer.MapComponentDraw`（无缝渲染总开销）
    ///   - `mesh`     `MapDrawer.MapMeshDrawerUpdate`（地形网格绘制）
    ///   - `weather`  `WeatherManager.DrawAllWeather`（天气覆盖层）
    ///   - `collect`  `WaveLayerBridge.Collect`（本包邻图层收集）
    ///   - `x7`      该秒内被调用次数（能看出「一帧画了 7 次」这类问题）
    /// </summary>
    internal static class PerfProbe
    {
        private static bool installed;
        private static readonly Dictionary<string, double> totals = new Dictionary<string, double>();
        private static readonly Dictionary<string, int> counts = new Dictionary<string, int>();
        private static readonly Dictionary<string, long> starts = new Dictionary<string, long>();

        private static Process currentProcess;
        private static TimeSpan lastCpu;
        private static double lastFlush = Time.realtimeSinceStartup;
        private static int framesSinceFlush;
        private static readonly StringBuilder line = new StringBuilder(256);

        private static string FlagPath => Path.Combine(Path.GetTempPath(), "rex-perf-on");
        private static string OutPath => Path.Combine(Path.GetTempPath(), "rex-perf.txt");

        /// <summary>探针是否在工作（flag 存在时启动才为 true）。给热路径里的手工分段计时用。</summary>
        internal static bool On { get; private set; }

        /// <summary>取一个计时起点；探针关着时返回 0，Add 直接忽略（零开销）。</summary>
        internal static long Stamp()
        {
            return On ? Stopwatch.GetTimestamp() : 0L;
        }

        /// <summary>把一段手工计时加进当前窗口（每秒 Flush 一次，跟 Hook 出来的段一起打印）。</summary>
        internal static void Add(string key, long start)
        {
            if (start == 0L) return;
            var ms = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            totals.TryGetValue(key, out var total);
            totals[key] = total + ms;
            counts.TryGetValue(key, out var count);
            counts[key] = count + 1;
        }

        internal static void Install(Harmony harmony)
        {
            if (installed) return;
            installed = true;
            try
            {
                if (!File.Exists(FlagPath)) return;
                Hook(harmony, "Verse.Root", "Update", "root", Type.EmptyTypes);
                Hook(harmony, "RimExodus.SeamlessTileRenderer", "MapComponentDraw", "draw", Type.EmptyTypes);
                Hook(harmony, "Verse.MapDrawer", "MapMeshDrawerUpdate", "mesh", Type.EmptyTypes);
                Hook(harmony, "RimWorld.WeatherManager", "DrawAllWeather", "weather", Type.EmptyTypes);
                Hook(harmony, "RimExodusWaves.WaveLayerBridge", "Collect", "collect", null);
                try { currentProcess = Process.GetCurrentProcess(); lastCpu = currentProcess.TotalProcessorTime; } catch { }
                On = true;
                File.WriteAllText(OutPath, "# rex-perf started " + DateTime.Now.ToString("HH:mm:ss") + "\n");
                Log.Warning("[RimExodus.Compat] perf probe ON -> " + OutPath);
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] perf probe failed: " + error.Message);
            }
        }

        private static void Hook(Harmony harmony, string typeName, string methodName, string key, Type[] args)
        {
            try
            {
                var type = AccessTools.TypeByName(typeName);
                if (type == null) return;
                var target = args == null ? AccessTools.Method(type, methodName) : AccessTools.Method(type, methodName, args);
                if (target == null) return;
                var prefix = new HarmonyMethod(AccessTools.Method(typeof(PerfProbe), nameof(Begin)));
                var postfix = new HarmonyMethod(AccessTools.Method(typeof(PerfProbe), nameof(End)));
                // 用 __state 传 key：Harmony 的 __state 每补丁对独立
                harmony.Patch(target,
                    prefix: new HarmonyMethod(AccessTools.Method(typeof(PerfProbe), nameof(BeginNamed))),
                    postfix: new HarmonyMethod(AccessTools.Method(typeof(PerfProbe), nameof(EndNamed))));
                probeKeys[target] = key;
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] perf probe hook " + typeName + "." + methodName + " failed: " + error.Message);
            }
        }

        private static readonly Dictionary<MethodBase, string> probeKeys = new Dictionary<MethodBase, string>();

        private static bool BeginNamed(MethodBase __originalMethod)
        {
            if (!probeKeys.TryGetValue(__originalMethod, out var key)) return true;
            Begin(key);
            return true;
        }

        private static void EndNamed(MethodBase __originalMethod)
        {
            if (!probeKeys.TryGetValue(__originalMethod, out var key)) return;
            End(key);
        }

        private static void Begin(string key)
        {
            starts[key] = Stopwatch.GetTimestamp();
        }

        private static void End(string key)
        {
            if (!starts.TryGetValue(key, out var start)) return;
            var ms = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            totals.TryGetValue(key, out var total);
            totals[key] = total + ms;
            counts.TryGetValue(key, out var count);
            counts[key] = count + 1;
            starts.Remove(key);
        }

        /// <summary>由 Root.Update 的 Postfix 每秒调一次。</summary>
        internal static void Flush(string rootKey)
        {
            if (!File.Exists(FlagPath)) { totals.Clear(); counts.Clear(); return; }
            framesSinceFlush++;
            var now = Time.realtimeSinceStartup;
            if (now - lastFlush < 1.0) return;

            var fps = framesSinceFlush / (now - lastFlush);
            line.Clear();
            line.Append("t=").Append(now.ToString("0.0"))
                .Append(" fps=").Append(fps.ToString("0.0"))
                .Append(" frames=").Append(framesSinceFlush);
            var cpuMs = -1.0;
            try
            {
                if (currentProcess != null)
                {
                    currentProcess.Refresh();
                    var cpu = currentProcess.TotalProcessorTime;
                    cpuMs = (cpu - lastCpu).TotalMilliseconds / (now - lastFlush);
                    lastCpu = cpu;
                }
            }
            catch { }
            if (cpuMs >= 0) line.Append(" cpu=").Append(cpuMs.ToString("0")).Append("ms/s");
            // 地图数量 + 每张图的休眠状态：区分「平移掉帧」是生成新图还是唤醒休眠图（2026-12-04 23:1x）
            try
            {
                var maps = Find.Maps;
                var awake = 0;
                for (var i = 0; i < maps.Count; i++)
                {
                    if (maps[i] != null && !maps[i].Disposed && !RimExodus.SeamlessDormancyManager.IsDormant(maps[i])) awake++;
                }
                line.Append(" maps=").Append(maps.Count).Append(" awake=").Append(awake);
            }
            catch { }
            foreach (var pair in totals)
            {
                line.Append(' ').Append(pair.Key).Append('=').Append(pair.Value.ToString("0.0")).Append("ms");
                if (counts.TryGetValue(pair.Key, out var c) && c > 0) line.Append(" x").Append(c);
            }
            line.AppendLine();
            try { File.AppendAllText(OutPath, line.ToString()); } catch { }

            totals.Clear();
            counts.Clear();
            framesSinceFlush = 0;
            lastFlush = now;
        }
    }
}
#else
using HarmonyLib;

namespace RimExodusWaves
{
    /// <summary>
    /// 生产构建（未定义 RIMEXODUS_DEV_PROBES）的无副作用占位：legacy 邻图桥 / WaveClip /
    /// NeighbourBandWaves 里保留了 PerfProbe.Stamp()/Add() 计时点，这里返回 0 / 直接忽略，
    /// 不碰 %TEMP%、不 File.Exists、不挂 Harmony 补丁。
    /// </summary>
    internal static class PerfProbe
    {
        internal static bool On => false;

        internal static long Stamp() => 0L;

        internal static void Add(string key, long start) { }

        internal static void Install(Harmony harmony) { }

        internal static void Flush(string rootKey) { }
    }
}
#endif
