using System.IO;
using HarmonyLib;
using RimWorldWaves;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// dev 实验：`%TEMP%\rex-wavelod` 存在时，离相机超过 N 格的 section 的浪层不参与绘制，
    /// 用来判断远景掉帧是"浪层 draw" 还是 "浪层每帧重建"。
    /// `%TEMP%\rex-wavelod-radius` 里写半径（默认 30 格）。
    /// </summary>
    [HarmonyPatch(typeof(SectionLayer_Waves), "get_Visible")]
    internal static class DevWaveLod
    {
        private static readonly string Gate = Path.Combine(Path.GetTempPath(), "rex-wavelod");
        private static readonly string RadiusFile = Path.Combine(Path.GetTempPath(), "rex-wavelod-radius");
        private static readonly AccessTools.FieldRef<SectionLayer, Section> sectionRef =
            AccessTools.FieldRefAccess<SectionLayer, Section>("section");

        private static int radius = 30;
        private static int lastCheck = -9999;

        internal static void Install(Harmony harmony)
        {
            try
            {
                var target = AccessTools.Method(typeof(SectionLayer_Waves), "get_Visible");
                if (target == null) return;
                harmony.Patch(target, postfix: new HarmonyMethod(AccessTools.Method(typeof(DevWaveLod), nameof(Postfix))));
            }
            catch
            {
            }
        }

        private static void Postfix(SectionLayer_Waves __instance, ref bool __result)
        {
            if (!__result) return;
            if (UnityEngine.Time.frameCount - lastCheck > 30)
            {
                lastCheck = UnityEngine.Time.frameCount;
                var settings = WavesCompatMod.Settings;
                radius = settings != null ? settings.waveDrawRadius : 0;
                if (File.Exists(Gate))
                {
                    try
                    {
                        if (File.Exists(RadiusFile) && int.TryParse(File.ReadAllText(RadiusFile).Trim(), out var r))
                            radius = r;
                    }
                    catch
                    {
                    }
                }
            }

            if (radius <= 0) return;
            var section = sectionRef(__instance);
            if (section == null) return;
            var center = section.CellRect.CenterCell;
            var cam = Find.CameraDriver;
            if (cam == null || cam.transform == null) return;
            var pos = cam.transform.position;
            var dx = center.x - (int)pos.x;
            var dz = center.z - (int)pos.z;
            if (dx * dx + dz * dz > radius * radius) __result = false;
        }
    }
}
