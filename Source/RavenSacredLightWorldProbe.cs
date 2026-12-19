#if RIMEXODUS_DEV_PROBES
using System;
using System.Text;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// bug241 follow-up DevProbes-only diagnostics for the world-space SacredLight pass builder.
    /// Writes %TEMP%\\rex-raven-sacred-light-world-probe.txt every 30 frames with per-loaded-map
    /// offsets / active+fade counts / pass counts / skip reasons and the last submitted passes.
    /// Silence with %TEMP%\\rex-raven-sacred-light-probe-off or
    /// %TEMP%\\rex-raven-sacred-light-world-probe-off. Release contains no code from this file.
    /// </summary>
    [StaticConstructorOnStartup]
    internal static class RavenSacredLightWorldProbe
    {
        private const string ProbeFileName = "rex-raven-sacred-light-world-probe.txt";
        private const string ProbeOffGate = "rex-raven-sacred-light-probe-off";
        private const string WorldProbeOffGate = "rex-raven-sacred-light-world-probe-off";
        private const int WriteEveryFrames = 30;

        private static int lastWriteFrame = -99999;
        private static int lastTickFrame = -99999;

        static RavenSacredLightWorldProbe()
        {
            try
            {
                var harmony = new Harmony("RimExodus.WavesCompat.RavenWorldProbe");
                var target = AccessTools.Method(typeof(Game), nameof(Game.UpdatePlay));
                var prefix = AccessTools.Method(typeof(RavenSacredLightWorldProbe), nameof(UpdatePlayPrefix));
                if (target != null && prefix != null)
                    harmony.Patch(target, prefix: new HarmonyMethod(prefix) { priority = Priority.First });
            }
            catch { }
        }

        private static void UpdatePlayPrefix()
        {
            try
            {
                int frame;
                try { frame = Time.frameCount; } catch { frame = -1; }
                if (frame == lastTickFrame) return;
                lastTickFrame = frame;
                if (GateExists(ProbeOffGate) || GateExists(WorldProbeOffGate)) return;
                if (lastWriteFrame >= 0 && frame - lastWriteFrame < WriteEveryFrames) return;
                lastWriteFrame = frame;

                var sb = new StringBuilder(4096);
                sb.AppendLine("=== bug241 raven sacred light world probe ===");
                sb.AppendLine("time=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " frame=" + frame);
                try
                {
                    sb.AppendLine("compat status=" + RavenSacredLightCompat.StatusSummary()
                        + " active=" + RavenSacredLightCompat.ProbeIsActiveNow()
                        + " gateOff=" + RavenSacredLightCompat.ProbeGateOff
                        + " bound=" + RavenSacredLightCompat.ProbeBound
                        + " clipFound=" + RavenSacredLightCompat.ProbeClipFound
                        + " lastError=" + (RavenSacredLightCompat.ProbeLastError ?? ""));
                }
                catch { }
                try { sb.Append(RavenSacredLightWorld.DescribeProbe()); }
                catch (Exception error) { sb.AppendLine("world probe error: " + error.GetType().Name + ": " + error.Message); }
                System.IO.File.WriteAllText(GatePath(ProbeFileName), sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }

        private static bool GateExists(string fileName)
        {
            try { return System.IO.File.Exists(GatePath(fileName)); }
            catch { return false; }
        }

        private static string GatePath(string fileName)
        {
            try { return System.IO.Path.Combine(System.IO.Path.GetTempPath(), fileName); }
            catch { return fileName; }
        }
    }
}
#endif
