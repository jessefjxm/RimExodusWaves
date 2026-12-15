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
    /// **dev-only** 相机钉住：读 `%TEMP%\rex-harness.txt` 里的一行 `cam=x,z,size`，每帧把镜头推回该点。
    ///
    /// 为什么需要它：座位里读档后 RE 会把镜头夹回合法区域，每次落点都不一样，导致"用户报的那个机位"
    /// 复现不出来（2026-12-05 为此白跑了 3 轮）。只在文件存在时生效，文件删掉立即恢复原版行为；
    /// 不写设置、不进工坊发布构建（靠文件门控），测试完必须删文件。
    /// </summary>
    internal static class DevCameraPin
    {
        private static float targetX = float.NaN;
        private static float targetZ;
        private static float targetSize;
        private static int lastCheckFrame = -9999;
        private static bool installed;

        private static readonly AccessTools.FieldRef<CameraDriver, Vector3> rootPosRef =
            AccessTools.FieldRefAccess<CameraDriver, Vector3>("rootPos");

        private static readonly AccessTools.FieldRef<CameraDriver, float> desiredSizeRef =
            AccessTools.FieldRefAccess<CameraDriver, float>("desiredSize");

        internal static void Install(Harmony harmony)
        {
            try
            {
                var target = AccessTools.Method(typeof(CameraDriver), nameof(CameraDriver.Update));
                if (target == null) return;
                harmony.Patch(target, postfix: new HarmonyMethod(AccessTools.Method(typeof(DevCameraPin), nameof(Postfix))));
                installed = true;
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] dev camera pin not installed: " + error.Message);
            }
        }

        private static void Postfix(CameraDriver __instance)
        {
            if (!installed) return;
            try
            {
                if (Time.frameCount - lastCheckFrame > 30)
                {
                    lastCheckFrame = Time.frameCount;
                    ReadConfig();
                }

                if (float.IsNaN(targetX)) return;
                var root = rootPosRef(__instance);
                if (Math.Abs(root.x - targetX) < 0.01f && Math.Abs(root.z - targetZ) < 0.01f
                    && Math.Abs(__instance.RootSize - targetSize) < 0.01f) return;
                rootPosRef(__instance) = new Vector3(targetX, root.y, targetZ);
                desiredSizeRef(__instance) = targetSize;
            }
            catch
            {
                // dev 工具，任何失败都静默
            }
        }

        private static void ReadConfig()
        {
            targetX = float.NaN;
            try
            {
                var path = Path.Combine(Path.GetTempPath(), "rex-harness.txt");
                if (!File.Exists(path)) return;
                // 横扫台工作时让位：否则两个 CameraDriver.Update 后置补丁会互相把镜头推回去。
                var panPath = Path.Combine(Path.GetTempPath(), "rex-pan.txt");
                if (File.Exists(panPath))
                {
                    var pan = File.ReadAllText(panPath);
                    if (pan.Contains("begin=") && !pan.Contains("end=")) return;
                }
                foreach (var line in File.ReadAllLines(path))
                {
                    var text = line?.Trim();
                    if (string.IsNullOrEmpty(text) || !text.StartsWith("cam=")) continue;
                    var parts = text.Substring(4).Split(',');
                    if (parts.Length < 3) continue;
                    if (!float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)) continue;
                    if (!float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var z)) continue;
                    if (!float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var size)) continue;
                    targetX = x;
                    targetZ = z;
                    targetSize = Math.Max(1f, size);
                    return;
                }
            }
            catch
            {
                targetX = float.NaN;
            }
        }
    }
}
#endif
