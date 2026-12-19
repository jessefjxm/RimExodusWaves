using System;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// 外部模组兼容（Dynamic Atmosphere / Weather Reimagined / FogColorChanger / SmoothTerrain）的延迟引导（task-12/19/23/26）。
    ///
    /// task-26：SmoothTerrain 额外由 [StaticConstructorOnStartup] SmoothTerrainEarlyBootstrap 在地图加载前通过
    /// TryInstallEarly() 尝试早期安装（只解析 SmoothTerrain；DA/WR/Fog 仍延迟到首次 Game.UpdatePlay）。
    /// 早期装上后不再做 initial refresh；早期未装上才由 TryInitialize 重试并走定向接缝 section 标脏回退。
    ///
    /// 背景：WavesCompatMod 构造期运行在 Mod 内容/AssetBundle 加载完成之前；此时解析
    /// DynamicAtmosphere.* / LivingWeather.* 或读取它们的静态字段，会提前触发 DA_Shaders 等
    /// StaticConstructorOnStartup 静态构造（AssetBundle 尚未加载 → "Shader bundle not found"），
    /// 并把 DA 设置对象读成未初始化状态；FogColorChanger 等其他外部模组也统一延迟到启动完成后解析。
    ///
    /// 做法：WavesCompatMod 构造期只调用 <see cref="Install"/> 给 Verse.Game.UpdatePlay 挂一个
    /// Priority.First 的轻量 Prefix（只引用 Harmony/Verse/UnityEngine），不触碰任何外部模组类型。
    /// 第一次 UpdatePlay（已在所有 Mod 构造与 StaticConstructorOnStartup 之后、首张地图
    /// MapUpdate/Draw 之前，且 LongEventHandler 已不阻塞）才执行真正的绑定/探针安装：
    /// DA/WR 类型缺失（或晚加载）时保留 Installed=false 并按 120 帧节流安全重试，已绑定的部分不重复安装；
    /// FogColorSeamCompat / SmoothTerrainSeamCompat 尝试一次后即 Installed=true（缺对应外部模组也置 true，避免 bootstrap 卡住）。
    /// </summary>
    internal static class WeatherCompatBootstrap
    {
        private const int RetryFrames = 120;

        private static Harmony harmony;
        private static bool patchInstalled;
        private static bool tried;
        private static bool completed;
        private static int lastAttemptFrame = -99999;
        private static bool loggedSummary;
        private static bool loggedReadySummary;

        internal static void Install(Harmony instance)
        {
            try
            {
                if (patchInstalled) { harmony = instance; return; }
                harmony = instance;
                var target = AccessTools.Method(typeof(Verse.Game), nameof(Verse.Game.UpdatePlay));
                if (target == null)
                {
                    Log.Warning("[RimExodus.Compat] weather compat bootstrap: Game.UpdatePlay not found; DA/WR compat disabled.");
                    return;
                }
                var prefix = new HarmonyMethod(AccessTools.Method(typeof(WeatherCompatBootstrap), nameof(GameUpdatePlayPrefix)))
                {
                    priority = Priority.First
                };
                instance.Patch(target, prefix: prefix);
                patchInstalled = true;
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] weather compat bootstrap install failed: " + error.Message);
            }
        }

        /// <summary>
        /// task-26：SmoothTerrain 专用早期安装（由 [StaticConstructorOnStartup] SmoothTerrainEarlyBootstrap 在 mod 构造之后、
        /// 地图加载之前调用）。只解析 SmoothTerrain 自身类型/ShaderActive；不触碰 DA/WR/Fog 类型（保持它们的延迟绑定，
        /// 避免 DA_Shaders 静态构造提前）。HarmonyInstance 为 null 或 SmoothTerrain 类型暂缺时**不置 Installed、不 warn**，
        /// 留给首次 UpdatePlay 的 TryInitialize 重试（此时若已有 map，SmoothTerrainSeamCompat.Install 会保留定向标脏回退）。
        /// </summary>
        internal static void TryInstallEarly()
        {
            try
            {
                if (SmoothTerrainSeamCompat.Installed) return;
                var instance = WavesCompatMod.HarmonyInstance;
                if (instance == null) return;
                if (!SmoothTerrainSeamCompat.CanInstallEarly()) return;
                SmoothTerrainSeamCompat.Install(instance);
            }
            catch { }
        }

        /// <summary>
        /// 只做时间节流判断，不触发 DA/WR 类型解析；真正初始化在 NoInlining 的 <see cref="TryInitialize"/> 中。
        /// </summary>
        private static void GameUpdatePlayPrefix()
        {
            try
            {
                if (completed)
                {
                    // 每帧轻量轮询：FogColorSeamCompat 焦点切换/首次绑定直接重着色现有雾层；
                    // SmoothTerrainSeamCompat 仅晚绑定回退时做一次定向接缝 section 标脏。
                    PollCompat();
                    return;
                }
                var frame = Time.frameCount;
                if (tried && frame - lastAttemptFrame < RetryFrames)
                {
                    PollCompat();
                    return;
                }
                TryInitialize();
                PollCompat();
            }
            catch (Exception error)
            {
                if (!tried)
                {
                    tried = true;
                    Log.Warning("[RimExodus.Compat] weather compat bootstrap failed: " + error.Message);
                }
            }
        }

        /// <summary>
        /// 每帧轻量轮询（两个 Poll 内部各自 try/catch 并自检 Installed/Bound/设置，未绑定时零类型访问）。
        /// 必须在 completed 的 early return 之前调用，否则首次绑定后的整图失效/焦点轮询不会跑。
        /// </summary>
        private static void PollCompat()
        {
            try { FogColorSeamCompat.PollFocus(); } catch { }
            try { SmoothTerrainSeamCompat.PollRefresh(); } catch { }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TryInitialize()
        {
            tried = true;
            lastAttemptFrame = Time.frameCount;
            if (harmony == null) return;

            if (!DaCloudCompat.Installed) DaCloudCompat.Install(harmony);
            if (!DaWeatherBlend.Installed) DaWeatherBlend.Install(harmony);
            if (!WrNativeFix.Installed) WrNativeFix.Install(harmony);
            if (!FogColorSeamCompat.Installed) FogColorSeamCompat.Install(harmony);
            if (!SmoothTerrainSeamCompat.Installed) SmoothTerrainSeamCompat.Install(harmony);
            if (!QwNativeFix.Installed) QwNativeFix.Install(harmony);
            if (!QwFrostGlobal.Installed) QwFrostGlobal.Install(harmony);
            if (!WeatherOverlayFade.Installed) WeatherOverlayFade.Install(harmony);
            if (!RavenSacredLightCompat.Installed) RavenSacredLightCompat.Install(harmony);
#if RIMEXODUS_DEV_PROBES
            if (!DaCloudProbe.Installed) DaCloudProbe.Install(harmony);
            if (!DaWeatherBlendProbe.Installed) DaWeatherBlendProbe.Install(harmony);
            if (!WrMultiMapProbe.Installed) WrMultiMapProbe.Install(harmony);
            if (!Bug235DevHarness.Installed) Bug235DevHarness.Install(harmony);
#endif
            var allReady = DaCloudCompat.Installed && DaWeatherBlend.Installed && WrNativeFix.Installed
                && FogColorSeamCompat.Installed && SmoothTerrainSeamCompat.Installed && QwNativeFix.Installed
                && QwFrostGlobal.Installed && WeatherOverlayFade.Installed && RavenSacredLightCompat.Installed;
            if (!loggedSummary || (allReady && !loggedReadySummary))
            {
                loggedSummary = true;
                if (allReady) loggedReadySummary = true;
                try
                {
                    var settings = WavesCompatMod.Settings;
                    Log.Message("[RimExodus.Compat] weather compat. daGlobalCloud=" + settings?.daGlobalCloud
                        + " " + DaCloudCompat.StatusSummary()
                        + " " + DaWeatherBlend.StatusSummary()
                        + " wrNativeMultiMap=" + settings?.wrNativeMultiMap
                        + " " + WrNativeFix.StatusSummary()
                        + " fogColorSeamFix=" + settings?.fogColorSeamFix
                        + " " + FogColorSeamCompat.StatusSummary()
                        + " smoothTerrainSeamFix=" + settings?.smoothTerrainSeamFix
                        + " " + SmoothTerrainSeamCompat.StatusSummary()
                        + " qwNativeHostOnly=" + settings?.qwNativeHostOnly
                        + " qw=" + QwNativeFix.StatusSummary()
                        + " qwFrostGlobal=" + settings?.qwFrostGlobal
                        + " qwFrost=" + QwFrostGlobal.StatusSummary()
                        + " weatherFade=" + WeatherOverlayFade.StatusSummary()
                        + " ravenSacredLight=" + RavenSacredLightCompat.StatusSummary());
                }
                catch (Exception error)
                {
                    Log.Warning("[RimExodus.Compat] weather compat summary failed: " + error.Message);
                }
            }
            completed = allReady;
        }
    }
}
