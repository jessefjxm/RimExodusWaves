using System.IO;
using HarmonyLib;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// dev-only：`%TEMP%\rex-force-rebuild` 存在时，每秒把当前相机视区内的格标脏一次，
    /// 强制 `SectionLayer_Waves.Regenerate` 重跑 —— 用来做"羽化 / 硬切"的同帧 A/B
    /// （`WaveEdgeTrim` 的行为只在 Regen 时生效，固定机位下本来不会重建）。
    /// </summary>
    [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.Update))]
    internal static class DevForceWaveRebuild
    {
        private static readonly string Gate = Path.Combine(Path.GetTempPath(), "rex-force-rebuild");

        internal static void Install(Harmony harmony)
        {
            try
            {
                var target = AccessTools.Method(typeof(CameraDriver), nameof(CameraDriver.Update));
                if (target == null) return;
                harmony.Patch(target, postfix: new HarmonyMethod(AccessTools.Method(typeof(DevForceWaveRebuild), nameof(Postfix))));
            }
            catch
            {
            }
        }
        private static int lastTick = -9999;

        private static readonly AccessTools.FieldRef<Section, System.Collections.Generic.List<SectionLayer>> layersRef =
            AccessTools.FieldRefAccess<Section, System.Collections.Generic.List<SectionLayer>>("layers");

        private static void Postfix()
        {
            if (!File.Exists(Gate)) return;
            var now = Find.TickManager != null ? Find.TickManager.TicksGame : 0;
            if (now - lastTick < 60) return;
            lastTick = now;
            var map = Find.CurrentMap;
            if (map == null) return;
            var rect = Find.CameraDriver.CurrentViewRect;
            var seen = new System.Collections.Generic.HashSet<Section>();
            for (var z = rect.minZ; z <= rect.maxZ; z++)
            for (var x = rect.minX; x <= rect.maxX; x++)
            {
                var c = new IntVec3(x, 0, z);
                if (!c.InBounds(map)) continue;
                var section = map.mapDrawer.SectionAt(c);
                if (section == null || !seen.Add(section)) continue;
                var layers = layersRef(section);
                if (layers == null) continue;
                for (var i = 0; i < layers.Count; i++)
                    if (layers[i] is RimWorldWaves.SectionLayer_Waves waves)
                        waves.Regenerate();
            }
        }
    }
}
