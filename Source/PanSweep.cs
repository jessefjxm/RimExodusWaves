#if RIMEXODUS_DEV_PROBES
using System;
using System.Globalization;
using System.IO;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// **dev-only** 镜头横扫台：读 `%TEMP%\rex-pan-on`，进图 20 秒后自动左右横扫镜头 16 秒，
    /// 并把起止时间（`Time.realtimeSinceStartup`）写进 `%TEMP%\rex-pan.txt`，
    /// 供 `tools/perf-gate.ps1 -RequirePan` 只统计「移动镜头」这段的 fps。
    ///
    /// 为什么需要：2026-12-05 用户报「左右移动时严重掉帧」，而静态 60 秒是 66fps 看不出问题；
    /// 座位里的键鼠拖动不可靠，只能让 mod 自己扫。文件不存在时零行为。
    /// </summary>
    internal static class PanSweep
    {
        private static readonly AccessTools.FieldRef<CameraDriver, Vector3> rootPosRef =
            AccessTools.FieldRefAccess<CameraDriver, Vector3>("rootPos");

        private static readonly AccessTools.FieldRef<CameraDriver, float> desiredSizeRef =
            AccessTools.FieldRefAccess<CameraDriver, float>("desiredSize");

        private static bool installed;
        private static bool enabled;
        private static bool checkedFlag;
        private static float baseX;
        private static float baseZ;
        private static float baseSize;
        private static bool begun;
        private static bool finished;

        internal static void Install(Harmony harmony)
        {
            try
            {
                var target = AccessTools.Method(typeof(CameraDriver), nameof(CameraDriver.Update));
                if (target == null) return;
                harmony.Patch(target, postfix: new HarmonyMethod(AccessTools.Method(typeof(PanSweep), nameof(Postfix))));
                installed = true;
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] dev pan sweep not installed: " + error.Message);
            }
        }

        private static string FlagPath => Path.Combine(Path.GetTempPath(), "rex-pan-on");
        private static string OutPath => Path.Combine(Path.GetTempPath(), "rex-pan.txt");

        private static void Postfix(CameraDriver __instance)
        {
            if (!installed) return;
            try
            {
                if (!checkedFlag)
                {
                    checkedFlag = true;
                    enabled = File.Exists(FlagPath);
                    if (enabled)
                    {
                        File.WriteAllText(OutPath, "# pan sweep armed\n");
                        Log.Warning("[RimExodus.Compat] dev pan sweep armed -> " + OutPath);
                    }
                }

                if (!enabled || finished) return;

                // 菜单阶段 Find.CurrentMap 为空、镜头 RootSize=0；不能在那时抓 base，
                // 否则横扫围绕 (0,0) 扫，等于没扫。等真正进图且镜头有效后再抓。
                if (Find.CurrentMap == null || __instance.RootSize <= 0.01f) return;

                var now = Time.realtimeSinceStartup;
                if (startTime < 0f)
                {
                    startTime = now;
                    var root = rootPosRef(__instance);
                    baseX = root.x;
                    baseZ = root.z;
                    baseSize = __instance.RootSize;
                    File.AppendAllText(OutPath, "base=" + baseX.ToString(CultureInfo.InvariantCulture) + "," + baseZ.ToString(CultureInfo.InvariantCulture) + "\n");
                    return;
                }

                // 进图后等 20 秒（让地图加载/补画稳定），再横扫 16 秒
                var elapsed = now - startTime;
                if (elapsed < 120f) return; // 环图生成（dev-gen 6 张）通常在前 1-2 分钟，横扫必须避开

                if (elapsed <= 136f)
                {
                    if (!begun)
                    {
                        begun = true;
                        File.AppendAllText(OutPath, "begin=" + now.ToString("F2", CultureInfo.InvariantCulture) + "\n");
                    }

                    var phase = (elapsed - 120f) / 16f * Mathf.PI * 2f;
                    var dx = Mathf.Sin(phase) * 25f;
                    var root = rootPosRef(__instance);
                    rootPosRef(__instance) = new Vector3(baseX + dx, root.y, baseZ);
                    desiredSizeRef(__instance) = baseSize;
                    return;
                }

                finished = true;
                rootPosRef(__instance) = new Vector3(baseX, rootPosRef(__instance).y, baseZ);
                File.AppendAllText(OutPath, "end=" + now.ToString("F2", CultureInfo.InvariantCulture) + "\n");
            }
            catch
            {
                // dev 工具，失败静默
            }
        }

        private static float startTime = -1f;
    }
}
#endif
