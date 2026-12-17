#if RIMEXODUS_DEV_PROBES
using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// bug235 dev-only harness/probe (never compiled into Release):
    /// - control file %TEMP%\rex-bug235-ctl.txt: lines `focus=<mapUid>`, `cam=x,z,size`,
    ///   `pan=mapUid,x0,z0,x1,z1,size,seconds`, `pause=1`; applies focus/camera after Game.UpdatePlay.
    /// - weather gate %TEMP%\rex-bug235-weather-probe: writes per-frame WR weather draw summary to
    ///   %TEMP%\rex-bug235-weather-probe.txt (WetterZeichnen calls / Panner fog draws / focus).
    /// </summary>
    internal static class Bug235DevHarness
    {
        internal static bool Installed { get; private set; }
        private static readonly string CtlPath = Path.Combine(Path.GetTempPath(), "rex-bug235-ctl.txt");
        private static readonly string ProbeGate = Path.Combine(Path.GetTempPath(), "rex-bug235-weather-probe");
        private static readonly string ProbeOut = Path.Combine(Path.GetTempPath(), "rex-bug235-weather-probe.txt");
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private static readonly AccessTools.FieldRef<CameraDriver, Vector3> rootPosRef =
            AccessTools.FieldRefAccess<CameraDriver, Vector3>("rootPos");
        private static readonly AccessTools.FieldRef<CameraDriver, float> rootSizeRef =
            AccessTools.FieldRefAccess<CameraDriver, float>("rootSize");
        private static readonly AccessTools.FieldRef<CameraDriver, float> desiredSizeRef =
            AccessTools.FieldRefAccess<CameraDriver, float>("desiredSize");
        private static readonly MethodInfo applyPosMethod = AccessTools.Method(typeof(CameraDriver), "ApplyPositionToGameObject");

        private static bool panActive;
        private static int panMapUid = -1;
        private static float panX0, panZ0, panX1, panZ1, panSize, panSeconds;
        private static double panStart;

        private static bool probeGate;
        private static int probeGateFrame = -99999;
        private static StringBuilder frameSb = new StringBuilder(512);
        private static int probeFrame = -1;
        private static bool dumpedDefs;
        private static string lastWeatherCmd;

        internal static void Install(Harmony harmony)
        {
            if (Installed) return;
            Installed = true;
            try
            {
                var target = AccessTools.Method(typeof(Game), nameof(Game.UpdatePlay));
                if (target != null)
                    harmony.Patch(target, postfix: new HarmonyMethod(AccessTools.Method(typeof(Bug235DevHarness), nameof(GameUpdatePlayPostfix))));
            }
            catch (Exception e) { Log.Warning("[RimExodus.Compat] bug235 harness install: " + e.Message); }
            try
            {
                var wt = AccessTools.TypeByName("LivingWeather.WetterMod");
                var m = wt?.GetMethod("WetterZeichnen", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (m != null)
                {
                    harmony.Patch(m,
                        prefix: new HarmonyMethod(AccessTools.Method(typeof(Bug235DevHarness), nameof(WetterPrefix))),
                        postfix: new HarmonyMethod(AccessTools.Method(typeof(Bug235DevHarness), nameof(WetterPostfix))));
                    Log.Warning("[RimExodus.Compat] bug235 harness: WR WetterZeichnen patched");
                }
                else Log.Warning("[RimExodus.Compat] bug235 harness: WR WetterZeichnen not found");
            }
            catch (Exception e) { Log.Warning("[RimExodus.Compat] bug235 harness WR patch: " + e.Message); }
            try
            {
                var pt = AccessTools.TypeByName("LivingWeather.Panner");
                var m = pt?.GetMethod("Zeichnen", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (m != null)
                {
                    harmony.Patch(m, prefix: new HarmonyMethod(AccessTools.Method(typeof(Bug235DevHarness), nameof(PannerPrefix))));
                    Log.Warning("[RimExodus.Compat] bug235 harness: WR Panner patched");
                }
                else Log.Warning("[RimExodus.Compat] bug235 harness: WR Panner not found");
            }
            catch (Exception e) { Log.Warning("[RimExodus.Compat] bug235 harness WR Panner patch: " + e.Message); }
            try
            {
                var st = AccessTools.TypeByName("LivingWeather.SchichtUeberlagerung");
                var m = st?.GetMethod("DrawOverlay", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (m != null)
                {
                    harmony.Patch(m, prefix: new HarmonyMethod(AccessTools.Method(typeof(Bug235DevHarness), nameof(SchichtPrefix))));
                    Log.Warning("[RimExodus.Compat] bug235 harness: WR SchichtUeberlagerung patched");
                }
                else Log.Warning("[RimExodus.Compat] bug235 harness: WR SchichtUeberlagerung not found");
            }
            catch (Exception e) { Log.Warning("[RimExodus.Compat] bug235 harness WR Schicht patch: " + e.Message); }
        }

        private static void RefreshProbeGate()
        {
            var f = Time.frameCount;
            if (f - probeGateFrame < 30) return;
            probeGateFrame = f;
            try { probeGate = File.Exists(ProbeGate); } catch { probeGate = false; }
            if (probeGate && !File.Exists(ProbeOut))
            {
                try { File.WriteAllText(ProbeOut, "# bug235 weather probe\n", new UTF8Encoding(false)); } catch { }
            }
        }

        private static void AppendStr(string text)
        {
            if (frameSb.Length > 4000) return;
            frameSb.Append(text);
        }

        private static string Uid(Map m) => m != null ? m.uniqueID.ToString(Inv) : "null";

        internal static void WetterPrefix(Map __0)
        {
            try
            {
                RefreshProbeGate();
                if (!probeGate || __0 == null) return;
                var cur = Find.CurrentMap;
                var visibleScope = ReferenceEquals(cur, __0);
                var weather = __0.weatherManager?.curWeather?.defName ?? "null";
                if (!visibleScope && weather != "Fog") return;
                if (Time.frameCount != probeFrame) { probeFrame = Time.frameCount; frameSb.Clear(); }
                AppendStr("W:"); frameSb.Append(Uid(__0))
                    .Append(":").Append(visibleScope ? "scope" : "nos")
                    .Append(":cur=").Append(Uid(cur))
                    .Append(":weather=").Append(weather)
                    .Append(':').Append(__0.Disposed ? "dis" : "ok")
                    .Append(":draw=").Append(WorldRendererUtility.DrawingMap ? "1" : "0")
                    .Append(":wait=").Append(LongEventHandler.ShouldWaitForEvent ? "1" : "0")
                    .Append(" | ");
            }
            catch { }
        }

        internal static void WetterPostfix(Map __0)
        {
            try
            {
                if (!probeGate) return;
            }
            catch { }
        }

        internal static void SchichtPrefix(object __instance, Map map)
        {
            try
            {
                RefreshProbeGate();
                if (!probeGate) return;
                if (Time.frameCount != probeFrame) { probeFrame = Time.frameCount; frameSb.Clear(); }
                AppendStr("S:"); frameSb.Append(__instance != null ? __instance.GetType().Name : "null")
                    .Append(':').Append(Uid(map))
                    .Append(":w=").Append(map?.weatherManager?.curWeather?.defName ?? "null")
                    .Append(":cur=").Append(Uid(Find.CurrentMap))
                    .Append(" | ");
            }
            catch { }
        }

        internal static void PannerPrefix(WeatherOverlayDualPanner __0, Map __1)
        {
            try
            {
                RefreshProbeGate();
                if (!probeGate || __0 == null || __1 == null) return;
                var isFog = __0 is RimWorld.WeatherOverlay_Fog;
                if (!isFog) return;
                if (Time.frameCount != probeFrame) { probeFrame = Time.frameCount; frameSb.Clear(); }
                var mat = __0.worldOverlayMat;
                var a = mat != null ? mat.color.a : -1f;
                AppendStr("F:"); frameSb.Append(Uid(__1))
                    .Append(":w=").Append(__1.weatherManager?.curWeather?.defName ?? "null")
                    .Append(":a=").Append(a.ToString("0.###", Inv))
                    .Append(":cur=").Append(Uid(Find.CurrentMap))
                    .Append(" | ");
            }
            catch { }
        }

        private static void GameUpdatePlayPostfix()
        {
            try
            {
                RefreshProbeGate();
                if (probeGate && !dumpedDefs)
                {
                    dumpedDefs = true;
                    try
                    {
                        var sb = new StringBuilder();
                        foreach (var nm in new[] { "Clear", "Overcast", "Fog", "Rain", "SnowGentle", "SnowHard", "FogRain" })
                        {
                            var def = DefDatabase<WeatherDef>.GetNamedSilentFail(nm);
                            if (def == null) continue;
                            sb.Append(nm).Append("=[");
                            var ov = def.Worker?.overlays;
                            if (ov != null)
                                for (var i = 0; i < ov.Count; i++)
                                {
                                    if (i > 0) sb.Append(',');
                                    sb.Append(ov[i] != null ? ov[i].GetType().FullName : "null");
                                }
                            sb.Append("] ");
                        }
                        File.AppendAllText(ProbeOut, "# defs " + sb + "\n", new UTF8Encoding(false));
                    }
                    catch { }
                }
                if (probeGate && frameSb.Length > 0)
                {
                    frameSb.Insert(0, "FRAME " + Time.frameCount.ToString(Inv) + " focus="
                        + Uid(Current.Game?.CurrentMap) + " cam=" + CameraPosText() + " :: ");
                    AppendLine();
                }
                ApplyControl();
            }
            catch { }
        }

        private static string CameraPosText()
        {
            try
            {
                var d = Find.CameraDriver;
                if (d == null || rootPosRef == null) return "?";
                var p = rootPosRef(d);
                return p.x.ToString("0.##", Inv) + "," + p.z.ToString("0.##", Inv) + ","
                    + d.RootSize.ToString("0.##", Inv);
            }
            catch { return "?"; }
        }

        private static void AppendLine()
        {
            try { File.AppendAllText(ProbeOut, frameSb.ToString() + "\n", new UTF8Encoding(false)); }
            catch { }
            frameSb.Clear();
        }

        private static void ApplyControl()
        {
            try
            {
                if (!File.Exists(CtlPath))
                {
                    panActive = false;
                    return;
                }
                var game = Current.Game;
                if (game == null) return;
                var driver = Find.CameraDriver;
                if (driver == null) return;
                string[] lines;
                try { lines = File.ReadAllLines(CtlPath); } catch { return; }
                var paused = false;
                var wantCam = false;
                float cx = 0f, cz = 0f, csize = 0f;
                int focusUid = -1;
                string weatherCmd = null;
                foreach (var raw in lines)
                {
                    var line = raw?.Trim();
                    if (string.IsNullOrEmpty(line)) continue;
                    if (line == "pause=1") paused = true;
                    else if (line.StartsWith("weather=")) weatherCmd = line.Substring(8);
                    else if (line.StartsWith("focus="))
                    {
                        int.TryParse(line.Substring(6), NumberStyles.Integer, Inv, out focusUid);
                    }
                    else if (line.StartsWith("cam="))
                    {
                        var p = line.Substring(4).Split(',');
                        if (p.Length >= 3)
                        {
                            float.TryParse(p[0], NumberStyles.Float, Inv, out cx);
                            float.TryParse(p[1], NumberStyles.Float, Inv, out cz);
                            float.TryParse(p[2], NumberStyles.Float, Inv, out csize);
                            wantCam = true;
                        }
                    }
                    else if (line.StartsWith("pan="))
                    {
                        var p = line.Substring(4).Split(',');
                        if (p.Length >= 7 && !panActive)
                        {
                            int.TryParse(p[0], NumberStyles.Integer, Inv, out panMapUid);
                            float.TryParse(p[1], NumberStyles.Float, Inv, out panX0);
                            float.TryParse(p[2], NumberStyles.Float, Inv, out panZ0);
                            float.TryParse(p[3], NumberStyles.Float, Inv, out panX1);
                            float.TryParse(p[4], NumberStyles.Float, Inv, out panZ1);
                            float.TryParse(p[5], NumberStyles.Float, Inv, out panSize);
                            float.TryParse(p[6], NumberStyles.Float, Inv, out panSeconds);
                            panStart = Time.realtimeSinceStartupAsDouble;
                            panActive = true;
                        }
                    }
                }
                if (paused)
                {
                    if (Find.TickManager != null) Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                }
                if (focusUid >= 0)
                {
                    Map target = null;
                    var allMaps = game.Maps;
                    for (var i = 0; i < allMaps.Count; i++)
                        if (allMaps[i] != null && allMaps[i].uniqueID == focusUid) target = allMaps[i];
                    if (target != null && !ReferenceEquals(game.CurrentMap, target))
                    {
                        game.CurrentMap = target;
                        // match a direct jump: clear pan so explicit cam applies
                        panActive = false;
                    }
                }
                if (panActive)
                {
                    var t = (float)((Time.realtimeSinceStartupAsDouble - panStart) / Math.Max(0.05, panSeconds));
                    if (t >= 1f) { t = 1f; panActive = false; }
                    // Hermite smooth for pan feel
                    var s = t * t * (3f - 2f * t);
                    cx = panX0 + (panX1 - panX0) * s;
                    cz = panZ0 + (panZ1 - panZ0) * s;
                    csize = panSize;
                    wantCam = true;
                }
                if (!string.IsNullOrEmpty(weatherCmd) && weatherCmd != lastWeatherCmd)
                {
                    lastWeatherCmd = weatherCmd;
                    try
                    {
                        var parts = weatherCmd.Split('@');
                        var wdef = DefDatabase<WeatherDef>.GetNamedSilentFail(parts[0]);
                        Map wm = null;
                        if (parts.Length > 1 && int.TryParse(parts[1], NumberStyles.Integer, Inv, out var wuid))
                        {
                            var maps = game.Maps;
                            for (var i = 0; i < maps.Count; i++)
                                if (maps[i] != null && maps[i].uniqueID == wuid) wm = maps[i];
                        }
                        if (wm == null) wm = game.CurrentMap;
                        if (wdef != null && wm != null)
                        {
                            wm.weatherManager.TransitionTo(wdef);
                            var maps = game.Maps;
                            for (var i = 0; i < maps.Count; i++)
                            {
                                var m = maps[i];
                                if (m != null && m.weatherManager != null && m.weatherManager.curWeather == wdef)
                                    m.weatherManager.curWeatherAge = 4000;
                            }
                            Log.Warning("[RimExodus.Compat] bug235 harness: weather " + parts[0] + " applied to uid " + wm.uniqueID);
                        }
                    }
                    catch (Exception e) { Log.Warning("[RimExodus.Compat] bug235 harness weather failed: " + e.Message); }
                }
                if (wantCam)
                {
                    var root = rootPosRef(driver);
                    root.x = cx; root.z = cz;
                    rootPosRef(driver) = root;
                    rootSizeRef(driver) = csize;
                    desiredSizeRef(driver) = csize;
                    try { applyPosMethod?.Invoke(driver, null); } catch { }
                }
            }
            catch { }
        }
    }
}
#endif
