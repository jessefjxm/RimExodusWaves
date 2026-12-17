using System;
using System.IO;
using HarmonyLib;
using RimExodus;
using RimExodus.Maps;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// bug230-QW（2026-12-17）：Quiet Wonders native 多图 host-only 兼容。
    ///
    /// 根因：QW 是单图 mod。其 `QWLandscape.Draw(Map)`（rainbow/frost/shafts）与 `QWSky.Draw(Map, QWSettings)`
    /// （cloudShadows/fogBanks，由 QWClassics.Draw 调用）都以 `map == Find.CurrentMap` 为“当前图”守卫，
    /// 但 RE native 逐图渲染的 `MapRenderScope` 会把 `Find.CurrentMap` 临时改写成每个邻图；于是 QW 对
    /// 每张邻图都执行 Draw。QW 的 frost 块/双缓冲网格（`frostBlocks`/`frostDraw`/`meshes[cur]`）、
    /// `cacheMap`/`shadowDir` 等是静态单图共享状态，邻图绘制与 host 交替覆盖 → 暂停 0°C 下 host 的
    /// frost 白斑每 ~3–6 帧单/双层 toggle；legacy（native off）只画真实当前图，稳定。
    ///
    /// 做法（只改 WavesCompat，不改 QW/RE/REF）：延迟绑定（WeatherCompatBootstrap.Install 之后的首次
    /// Game.UpdatePlay，等 QW 类型/静态构造可用）后用 Harmony 给 QW 两个 Draw 入口挂 Prefix：
    ///   - 仅在 native 渲染启用且 `MapRenderPlan.CurrentNativeView != null`（native 逐图 scope）时生效；
    ///   - 取得真正的 frame host（REF `MapRuntime.Current?.Rendering?.FrameHost`，失败回退
    ///     `Current.Game.CurrentMap`）；非 host map 直接返回 false 跳过 QW Draw；host 正常执行；
    ///   - host 在非 host scope 里（plan.Source != host）也跳过，避免被邻图 plan 平移/裁剪；
    ///   - legacy/native off、无 plan（非逐图 scope）、host 本身、QW 缺失、设置/门控关闭 → 零行为。
    ///
    /// 不触碰 QW Tick、设置、Frost 状态；不永久禁用 frost（host 仍正常绘制白霜）。若其他 QW 入口
    /// （Puddles/Life/Extra/Classics/Floors/Stars/Icicles…）之后也出现共享静态状态污染，再按需扩展。
    ///
    /// 设置：`qwNativeHostOnly`（默认 true）；反门控 `%TEMP%\rex-qw-native-fix-off`（每 30 帧节流检查一次，
    /// 无每帧 IO）。启动 summary 输出 `qw=hostOnly|off|missing`。
    /// </summary>
    internal static class QwNativeFix
    {
        private const string GateOffName = "rex-qw-native-fix-off";
        private const int GateCheckFrames = 30;

        internal static bool Installed { get; private set; }
        internal static bool Bound { get; private set; }
        internal static string BindFailure { get; private set; }

        private static bool loggedMissing;
        private static bool loggedBindFailure;
        private static bool loggedPrefixError;

        private static bool gateOff;
        private static int gateCheckedFrame = -99999;
        private static int enabledFrame = -1;
        private static bool enabledCached;

        internal static bool GateOff => gateOff;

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

        internal static bool Enabled
        {
            get
            {
                var frame = Time.frameCount;
                if (frame != enabledFrame)
                {
                    enabledFrame = frame;
                    var settings = WavesCompatMod.Settings;
                    var on = settings == null || settings.qwNativeHostOnly;
                    if (on && RefreshGateOff(frame)) on = false;
                    enabledCached = on;
                }
                return enabledCached;
            }
        }

        internal static string StatusSummary()
        {
            if (!Installed || !Bound) return "missing";
            return Enabled ? "hostOnly" : "off";
        }

        /// <summary>按全名查类型；先 AccessTools，再逐程序集 GetType（不枚举全部类型，避免无关类型的 TypeLoadException）。</summary>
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
            try
            {
                var landscape = FindType("QuietWonders.QWLandscape");
                var sky = FindType("QuietWonders.QWSky");
                var settingsType = FindType("QuietWonders.QWSettings");
                if (landscape == null && sky == null)
                {
                    // QW 未安装：零行为；置 Installed=true 避免 bootstrap 无限重试（QW 在 UpdatePlay 前已加载完毕）。
                    Installed = true;
                    Bound = false;
                    BindFailure = "Quiet Wonders types not found";
                    if (!loggedMissing)
                    {
                        loggedMissing = true;
                        Log.Message("[RimExodus.Compat] QW native host-only: Quiet Wonders not present; disabled.");
                    }
                    return;
                }

                Installed = true;
                BindFailure = null;
                var patched = 0;
                var failures = "";

                if (landscape == null)
                {
                    failures += " QWLandscape type not found;";
                }
                else
                {
                    var draw = AccessTools.Method(landscape, "Draw", new[] { typeof(Map) });
                    if (draw == null)
                    {
                        failures += " QWLandscape.Draw(Map) not found;";
                    }
                    else
                    {
                        try
                        {
                            harmony.Patch(draw, prefix: new HarmonyMethod(AccessTools.Method(typeof(QwNativeFix), nameof(HostOnlyPrefix)))
                            {
                                priority = Priority.First
                            });
                            patched++;
                        }
                        catch (Exception error)
                        {
                            failures += " QWLandscape.Draw patch failed: " + error.Message + ";";
                        }
                    }
                }

                if (sky == null || settingsType == null)
                {
                    failures += " QWSky/QWSettings type not found;";
                }
                else
                {
                    var draw = AccessTools.Method(sky, "Draw", new[] { typeof(Map), settingsType });
                    if (draw == null)
                    {
                        failures += " QWSky.Draw(Map, QWSettings) not found;";
                    }
                    else
                    {
                        try
                        {
                            harmony.Patch(draw, prefix: new HarmonyMethod(AccessTools.Method(typeof(QwNativeFix), nameof(HostOnlyPrefix)))
                            {
                                priority = Priority.First
                            });
                            patched++;
                        }
                        catch (Exception error)
                        {
                            failures += " QWSky.Draw patch failed: " + error.Message + ";";
                        }
                    }
                }

                Bound = patched > 0;
                if (!Bound)
                {
                    BindFailure = failures.Length > 0 ? failures.Trim() : "QW draw entry points not found";
                    if (!loggedBindFailure)
                    {
                        loggedBindFailure = true;
                        Log.Warning("[RimExodus.Compat] QW native host-only binding failed (" + BindFailure + "); disabled.");
                    }
                    return;
                }
                if (failures.Length > 0)
                {
                    // 部分绑定失败：已绑定的入口照常 host-only，缺失项安全忽略（QW 更新可能改签名）。
                    Log.Warning("[RimExodus.Compat] QW native host-only partial bind:" + failures);
                }
                else
                {
                    Log.Message("[RimExodus.Compat] QW native host-only bound (QWLandscape + QWSky).");
                }
            }
            catch (Exception error)
            {
                Installed = true;
                Bound = false;
                BindFailure = error.Message;
                if (!loggedBindFailure)
                {
                    loggedBindFailure = true;
                    Log.Warning("[RimExodus.Compat] QW native host-only install failed: " + error);
                }
            }
        }

        /// <summary>
        /// 纯判定（离线探针）：仅 native + 逐图 scope 下、非 frame host 的 map 跳过；
        /// host 在非 host scope 也跳过；legacy/off/无 plan/无法确定 host 时 fail-open 正常执行。
        /// </summary>
        internal static bool ShouldSkipForHostOnly(Map map, Map planSource, bool inNativeScope, Map frameHost, bool nativeActive)
        {
            if (!nativeActive || !inNativeScope) return false;
            if (map == null || frameHost == null) return false;
            if (!ReferenceEquals(map, frameHost)) return true;
            if (!ReferenceEquals(planSource, frameHost)) return true;
            return false;
        }

        /// <summary>QWLandscape.Draw(Map) / QWSky.Draw(Map, QWSettings) 共用 Prefix；__args[0] 是 map。</summary>
        internal static bool HostOnlyPrefix(object[] __args)
        {
            try
            {
                if (!Bound || !Enabled) return true;
                var map = __args != null && __args.Length > 0 ? __args[0] as Map : null;
                if (map == null) return true;
                var nativeActive = NativeActive();
                if (!nativeActive) return true;

                MapRenderPlan plan = null;
                try { plan = MapRenderPlan.CurrentNativeView; }
                catch { plan = null; }
                var inScope = plan != null;

                Map host = null;
                if (inScope)
                {
                    try { host = MapRuntime.Current?.Rendering?.FrameHost; }
                    catch { host = null; }
                    if (host == null)
                    {
                        try { host = Current.Game?.CurrentMap; }
                        catch { host = null; }
                    }
                }

                if (ShouldSkipForHostOnly(map, plan?.Source, inScope, host, nativeActive)) return false;
                return true;
            }
            catch (Exception error)
            {
                if (!loggedPrefixError)
                {
                    loggedPrefixError = true;
                    Log.Warning("[RimExodus.Compat] QW native host-only prefix failed (fail-open): " + error.Message);
                }
                return true;
            }
        }
    }
}
