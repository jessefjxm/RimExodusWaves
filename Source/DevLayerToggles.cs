#if RIMEXODUS_DEV_PROBES
using System;
using System.IO;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    // Harmony 目标按名字手动挂（见 DevLayerToggles.Install），不能再用
    // [HarmonyPatch(typeof(SectionLayer_Waves), ...)]：Waves 是可选的，PatchAll 扫到缺类型的属性会崩。

    /// <summary>
    /// **dev-only** 运行时图层开关（`%TEMP%` 文件门控），用来回答"这条像素到底是哪一层画的"。
    ///
    /// - `rex-no-host-waves`：跳过**当前图自己**的 `SectionLayer_Waves.DrawLayer`。
    ///   邻图浪面是走 `WaveLayerBridge` 复制子网格提交的，不受影响 → 能区分"宿主浪层"和"邻图补画"。
    /// - `rex-no-neighbour-waves`：`WaveLayerBridge` 不再收集邻图浪层（其余层照常）。
    ///
    /// 文件每 30 帧检查一次（运行时增删立即生效，不用重启）。发布构建里没有文件时零行为。
    /// </summary>
    internal static class DevLayerToggles
    {
        private static readonly string HostWavesFlag = Path.Combine(Path.GetTempPath(), "rex-no-host-waves");
        private static readonly string NeighbourWavesFlag = Path.Combine(Path.GetTempPath(), "rex-no-neighbour-waves");

        private static int lastFrame = -9999;
        private static bool hostWavesOff;
        private static bool neighbourWavesOff;

        internal static bool HostWavesOff
        {
            get
            {
                Refresh();
                return hostWavesOff;
            }
        }

        internal static bool NeighbourWavesOff
        {
            get
            {
                Refresh();
                return neighbourWavesOff;
            }
        }

        private static void Refresh()
        {
            if (Time.frameCount - lastFrame <= 30) return;
            lastFrame = Time.frameCount;
            try
            {
                hostWavesOff = File.Exists(HostWavesFlag);
                neighbourWavesOff = File.Exists(NeighbourWavesFlag);
            }
            catch
            {
                hostWavesOff = false;
                neighbourWavesOff = false;
            }
        }

        internal static void Install(Harmony harmony)
        {
            try
            {
                var wavesType = WavesCompatPresence.SectionLayerWavesType;
                if (harmony == null || wavesType == null) return;
                var target = AccessTools.Method(wavesType, "DrawLayer");
                if (target == null) return;
                harmony.Patch(target,
                    prefix: new HarmonyMethod(AccessTools.Method(typeof(Patch_DevNoHostWaves), nameof(Patch_DevNoHostWaves.Prefix))));
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] dev no-host-waves binding failed: " + error.Message);
            }
        }
    }

    internal static class Patch_DevNoHostWaves
    {
        internal static bool Prefix()
        {
            return !DevLayerToggles.HostWavesOff;
        }
    }
}
#endif
