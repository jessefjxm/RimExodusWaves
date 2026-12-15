using System;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// 外部模组兼容（Dynamic Atmosphere / Weather Reimagined / FogColorChanger）的延迟引导（task-12/19）。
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
    /// FogColorCompat 尝试一次后即 Installed=true（缺 FogColorChanger 也置 true，避免 bootstrap 卡住）。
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
        /// 只做时间节流判断，不触发 DA/WR 类型解析；真正初始化在 NoInlining 的 <see cref="TryInitialize"/> 中。
        /// </summary>
        private static void GameUpdatePlayPrefix()
        {
            if (completed) return;
            try
            {
                var frame = Time.frameCount;
                if (tried && frame - lastAttemptFrame < RetryFrames) return;
                TryInitialize();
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

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TryInitialize()
        {
            tried = true;
            lastAttemptFrame = Time.frameCount;
            if (harmony == null) return;

            if (!DaCloudCompat.Installed) DaCloudCompat.Install(harmony);
            if (!WrNativeFix.Installed) WrNativeFix.Install(harmony);
            if (!FogColorCompat.Installed) FogColorCompat.Install(harmony);
#if RIMEXODUS_DEV_PROBES
            if (!DaCloudProbe.Installed) DaCloudProbe.Install(harmony);
            if (!WrMultiMapProbe.Installed) WrMultiMapProbe.Install(harmony);
#endif
            var allReady = DaCloudCompat.Installed && WrNativeFix.Installed && FogColorCompat.Installed;
            if (!loggedSummary || (allReady && !loggedReadySummary))
            {
                loggedSummary = true;
                if (allReady) loggedReadySummary = true;
                try
                {
                    var settings = WavesCompatMod.Settings;
                    Log.Message("[RimExodus.Compat] weather compat. daGlobalCloud=" + settings?.daGlobalCloud
                        + " " + DaCloudCompat.StatusSummary()
                        + " wrNativeMultiMap=" + settings?.wrNativeMultiMap
                        + " " + WrNativeFix.StatusSummary()
                        + " fogColorHotfix=" + settings?.fogColorHotfix
                        + " " + FogColorCompat.StatusSummary());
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
