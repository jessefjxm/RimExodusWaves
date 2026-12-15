#if RIMEXODUS_DEV_PROBES
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// dev-only WR 多图探针：%TEMP%\rex-wr-probe 存在时写 %TEMP%\rex-wr-probe.txt。
    /// 只读记录 Freiflaeche / Lichtquellen.WetterSetzen / LiveSchatten.DachZeichnen /
    /// FeuerSchattenMaske / SchattenAtlas.Pflegen 的每图调用、守卫跳过、Leeren/重建计数。
    /// 只编进 -p:DevProbes=true 构建；门控不存在时零文件写入。
    /// </summary>
    internal static class WrMultiMapProbe
    {
        private const string GateName = "rex-wr-probe";
        private const string OutName = "rex-wr-probe.txt";
        private const int GateCheckFrames = 30;
        private const int FlushFrames = 30;
        private const long MaxBytes = 4L * 1024L * 1024L;

        private sealed class MapStat
        {
            public int id;
            public int zeichnen, fuer, leeren, maskSkip, maskDraw;
            public int tuer, tuerPass, tuerReject;
            public int baum, dachEv, traufe;
            public int wett, wettSkip;
            public int dachDraw, dachSkip, dachBuild;
            public int feuer, feuerSkip, feuerRun, feuerBuild;
            public int pflegen, pflegenRan, pflegenTrue;
            // B2 counters
            public int eisCalls, eisBuild, eisZellen, eisMaskW, eisMaskH;
            public int ausCalls, ausHit, ausMiss;
            public int insCalls, insAlloc, feldLen = -1;
            public int schneeCalls, schneeHitProxy, schneeTrue;
            public int traufenCalls, traufenHit, traufenTrue;
            public int deckeCalls, deckeBuild, deckeLen = -1;
        }

        private static bool installed;
        internal static bool Installed => installed;
        private static bool gatePresent;
        private static int lastGateFrame = -99999;
        private static int lastFlushFrame = -99999;
        private static string headerLine;
        private static readonly StringBuilder buffer = new StringBuilder();
        private static readonly List<MapStat> stats = new List<MapStat>();
        private static int curFrame = -1;
        private static int globalBerge, globalVergessen;
        private static int globalEisGeaendert, globalKartenVergessen, globalFeldVergessen, globalGrosseLeeren;
        private static int lastInsLen = -1;
        private static Map lastInsMap;

        private static Type freiflaecheType, liveType, feuerType, eisType, vorratType, schneeModType, grosseType;
        private static FieldInfo fKarte, fWetterBild, fTueren, fMaskenBild, fDachStand;
        private static FieldInfo lDachBild, lDachKarte, lDachTeil, lDachStand;
        private static FieldInfo feuerBild, feuerKarte;
        private static FieldInfo eKarte, eVeraltet, eZuletzt, eZellen, eMaske;
        private static FieldInfo vFeldKarte, vFelder;
        private static FieldInfo sSchneeKarte, sSchneeBild, sTraufenKarte, sTraufenBild;
        private static FieldInfo gDecke, gDeckeKarte, gDeckeBild, gDeckeLeer;

        private static string GatePath => Path.Combine(Path.GetTempPath(), GateName);
        private static string OutPath => Path.Combine(Path.GetTempPath(), OutName);

        internal static void Install(Harmony harmony)
        {
            if (installed) return;
            installed = true;
            try
            {
                freiflaecheType = AccessTools.TypeByName("LivingWeather.Freiflaeche");
                liveType = AccessTools.TypeByName("LivingWeather.LiveSchatten");
                feuerType = AccessTools.TypeByName("LivingWeather.FeuerSchattenMaske");
                if (freiflaecheType != null)
                {
                    const BindingFlags sf = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                    fKarte = freiflaecheType.GetField("karte", sf);
                    fWetterBild = freiflaecheType.GetField("wetterBild", sf);
                    fTueren = freiflaecheType.GetField("tueren", sf);
                    fMaskenBild = freiflaecheType.GetField("maskenBild", sf);
                    fDachStand = freiflaecheType.GetField("DachStand", sf);
                }
                if (liveType != null)
                {
                    const BindingFlags sf = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                    lDachBild = liveType.GetField("dachBild", sf);
                    lDachKarte = liveType.GetField("dachKarte", sf);
                    lDachTeil = liveType.GetField("dachTeil", sf);
                    lDachStand = liveType.GetField("dachStand", sf);
                }
                if (feuerType != null)
                {
                    const BindingFlags sf = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                    feuerBild = feuerType.GetField("bild", sf);
                    feuerKarte = feuerType.GetField("karte", sf);
                }
                // B2 types/fields
                {
                    const BindingFlags sf = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                    eisType = AccessTools.TypeByName("LivingWeather.Eisdecke");
                    vorratType = AccessTools.TypeByName("SnowOnTrees.SchneeVorrat");
                    schneeModType = AccessTools.TypeByName("SnowOnTrees.SchneeMod");
                    grosseType = AccessTools.TypeByName("LivingFire.GrosseBaeume");
                    if (eisType != null)
                    {
                        eKarte = eisType.GetField("karte", sf);
                        eVeraltet = eisType.GetField("veraltet", sf);
                        eZuletzt = eisType.GetField("zuletzt", sf);
                        eZellen = eisType.GetField("Zellen", sf);
                        eMaske = eisType.GetField("maske", sf);
                    }
                    if (vorratType != null)
                    {
                        vFeldKarte = vorratType.GetField("feldKarte", sf);
                        vFelder = vorratType.GetField("felder", sf);
                    }
                    if (schneeModType != null)
                    {
                        sSchneeKarte = schneeModType.GetField("schneeKarte", sf);
                        sSchneeBild = schneeModType.GetField("schneeBild", sf);
                        sTraufenKarte = schneeModType.GetField("traufenKarte", sf);
                        sTraufenBild = schneeModType.GetField("traufenBild", sf);
                    }
                    if (grosseType != null)
                    {
                        gDecke = grosseType.GetField("decke", sf);
                        gDeckeKarte = grosseType.GetField("deckeKarte", sf);
                        gDeckeBild = grosseType.GetField("deckeBild", sf);
                        gDeckeLeer = grosseType.GetField("deckeLeer", sf);
                    }
                }
                CheckGate(Time.frameCount, true);
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] WrMultiMapProbe install failed: " + error.Message);
            }
        }

        private static void CheckGate(int frame, bool force = false)
        {
            if (!force && lastGateFrame >= 0 && frame - lastGateFrame < GateCheckFrames) return;
            lastGateFrame = frame;
            bool present;
            try { present = File.Exists(GatePath); }
            catch { present = false; }
            gatePresent = present;
            if (!present)
            {
                buffer.Clear();
                headerLine = null;
                return;
            }
            if (headerLine == null)
            {
                headerLine = "# WrMultiMapProbe frame=" + frame
                    + " wrBound=" + WrNativeFix.Bound
                    + " wrGate=" + (WrNativeFix.GateOff ? "off" : WrNativeFix.GateOn ? "on" : "setting")
                    + " wrEnabled=" + WrNativeFix.Enabled
                    + " tables=" + WrNativeFix.TableCount
                    + " native=" + DaCloudCompat.NativeRenderingActive();
                AppendLine(headerLine);
                Flush();
            }
        }

        private static void Stamp()
        {
            var frame = Time.frameCount;
            if (frame == curFrame) return;
            if (curFrame >= 0) FlushSummary();
            curFrame = frame;
            stats.Clear();
            globalBerge = 0;
            globalVergessen = 0;
            globalEisGeaendert = 0;
            globalKartenVergessen = 0;
            globalFeldVergessen = 0;
            globalGrosseLeeren = 0;
            CheckGate(frame);
        }

        private static MapStat Stat(Map map)
        {
            var id = map != null ? map.uniqueID : -1;
            for (var i = 0; i < stats.Count; i++)
                if (stats[i].id == id) return stats[i];
            var s = new MapStat { id = id };
            stats.Add(s);
            return s;
        }

        private static T Read<T>(FieldInfo field, T fallback)
        {
            try
            {
                if (field == null) return fallback;
                var v = field.GetValue(null);
                return v is T t ? t : fallback;
            }
            catch { return fallback; }
        }

        internal static void OnFreiflaecheZeichnen(Map map)
        {
            if (!installed || map == null) return;
            try
            {
                Stamp();
                var s = Stat(map);
                s.zeichnen++;
                var mb = Read(fMaskenBild, -1);
                if (mb == Time.frameCount) s.maskSkip++; else s.maskDraw++;
            }
            catch { }
        }

        internal static void OnFreiflaecheFuer(Map map)
        {
            if (!installed || map == null) return;
            try
            {
                Stamp();
                var s = Stat(map);
                s.fuer++;
                var karte = Read<Map>(fKarte, null);
                if (!ReferenceEquals(karte, map)) s.leeren++;
            }
            catch { }
        }

        internal static void OnFreiflaecheTuer(Map map, Building_Door door)
        {
            if (!installed || map == null) return;
            try
            {
                Stamp();
                var s = Stat(map);
                s.tuer++;
                var karte = Read<Map>(fKarte, null);
                var wetterBild = Read(fWetterBild, -10);
                HashSet<int> tueren = null;
                try { tueren = fTueren?.GetValue(null) as HashSet<int>; }
                catch { }
                var pass = ReferenceEquals(karte, map) && Time.frameCount - wetterBild <= 1
                    && tueren != null && door != null && tueren.Contains(door.thingIDNumber);
                if (pass) s.tuerPass++; else s.tuerReject++;
            }
            catch { }
        }

        internal static void OnFreiflaecheBaum(Map map)
        {
            if (!installed || map == null) return;
            try { Stamp(); Stat(map).baum++; }
            catch { }
        }

        internal static void OnFreiflaecheDach(Map map)
        {
            if (!installed || map == null) return;
            try { Stamp(); Stat(map).dachEv++; }
            catch { }
        }

        internal static void OnFreiflaecheTraufe(Map map)
        {
            if (!installed || map == null) return;
            try { Stamp(); Stat(map).traufe++; }
            catch { }
        }

        internal static void OnFreiflaecheBergeChanged(bool value)
        {
            if (!installed) return;
            try { Stamp(); globalBerge++; }
            catch { }
        }

        internal static void OnFreiflaecheVergessen()
        {
            if (!installed) return;
            try { Stamp(); globalVergessen++; }
            catch { }
        }

        internal static void OnLichtquellen(Map map, bool skipped)
        {
            if (!installed || map == null) return;
            try
            {
                Stamp();
                var s = Stat(map);
                s.wett++;
                if (skipped) s.wettSkip++;
            }
            catch { }
        }

        internal static void OnDachZeichnen(Map map)
        {
            if (!installed || map == null) return;
            try
            {
                Stamp();
                var s = Stat(map);
                var bild = Read(lDachBild, -1);
                if (bild == Time.frameCount)
                {
                    s.dachSkip++;
                    return;
                }
                s.dachDraw++;
                var karte = Read<Map>(lDachKarte, null);
                var teil = lDachTeil?.GetValue(null);
                var stand = Read(lDachStand, -1);
                var globalStand = Read(fDachStand, 0);
                if (teil == null || !ReferenceEquals(karte, map) || stand != globalStand) s.dachBuild++;
            }
            catch { }
        }

        internal static void OnFeuerZeichnen(Map map)
        {
            if (!installed || map == null) return;
            try
            {
                Stamp();
                var s = Stat(map);
                s.feuer++;
                var bild = Read(feuerBild, -1);
                if (bild == Time.frameCount)
                {
                    s.feuerSkip++;
                    return;
                }
                s.feuerRun++;
                var karte = Read<Map>(feuerKarte, null);
                if (!ReferenceEquals(karte, map)) s.feuerBuild++;
            }
            catch { }
        }

        internal static void OnPflegen(Map map, bool ran, bool result)
        {
            if (!installed || map == null) return;
            try
            {
                Stamp();
                var s = Stat(map);
                s.pflegen++;
                if (ran) s.pflegenRan++;
                if (result) s.pflegenTrue++;
            }
            catch { }
        }

        // ---- B2 hooks ----
        internal static void OnEisdeckeZeichnen(Map map)
        {
            if (!installed || map == null) return;
            try
            {
                Stamp();
                var s = Stat(map);
                s.eisCalls++;
                var karte = Read<Map>(eKarte, null);
                var veraltet = Read(eVeraltet, false);
                var zuletzt = Read(eZuletzt, -1000);
                var zellen = Read(eZellen, 0);
                if (!ReferenceEquals(karte, map) || (veraltet && Time.frameCount - zuletzt >= 20)) s.eisBuild++;
                s.eisZellen = zellen;
                try
                {
                    var mask = eMaske?.GetValue(null) as Texture2D;
                    if (mask != null)
                    {
                        s.eisMaskW = mask.width;
                        s.eisMaskH = mask.height;
                    }
                }
                catch { }
            }
            catch { }
        }

        internal static void OnEisdeckeGeaendert()
        {
            if (!installed) return;
            try { Stamp(); globalEisGeaendert++; }
            catch { }
        }

        internal static void OnSchneeAusFeldBefore(Map map)
        {
            if (!installed || map == null) return;
            try
            {
                Stamp();
                var s = Stat(map);
                s.ausCalls++;
                try
                {
                    var felder = vFelder?.GetValue(null) as Array;
                    s.feldLen = felder != null ? felder.Length : -1;
                }
                catch { }
            }
            catch { }
        }

        internal static void OnSchneeAusFeldResult(Map map, bool hasResult)
        {
            if (!installed || map == null) return;
            try
            {
                Stamp();
                var s = Stat(map);
                if (hasResult) s.ausHit++; else s.ausMiss++;
            }
            catch { }
        }

        internal static void OnSchneeInsFeldBefore(Map map)
        {
            if (!installed || map == null) return;
            try
            {
                Stamp();
                var s = Stat(map);
                s.insCalls++;
                lastInsMap = map;
                try
                {
                    var felder = vFelder?.GetValue(null) as Array;
                    lastInsLen = felder != null ? felder.Length : -1;
                    s.feldLen = lastInsLen;
                }
                catch { lastInsLen = -1; }
            }
            catch { }
        }

        internal static void OnSchneeInsFeldAfter(Map map)
        {
            if (!installed || map == null) return;
            try
            {
                Stamp();
                var s = Stat(map);
                int len = -1;
                try
                {
                    var felder = vFelder?.GetValue(null) as Array;
                    len = felder != null ? felder.Length : -1;
                }
                catch { }
                if (lastInsLen < 0 && len > 0) s.insAlloc++;
                s.feldLen = len;
                lastInsLen = len;
            }
            catch { }
        }

        internal static void OnSchneeHatSchneeBefore(Map map)
        {
            if (!installed || map == null) return;
            try
            {
                Stamp();
                var s = Stat(map);
                s.schneeCalls++;
                var karte = Read<Map>(sSchneeKarte, null);
                var bild = Read(sSchneeBild, -1);
                if (ReferenceEquals(karte, map) && bild == (Time.frameCount >> 6)) s.schneeHitProxy++;
            }
            catch { }
        }

        internal static void OnSchneeHatSchneeResult(Map map, bool result)
        {
            if (!installed || map == null) return;
            try
            {
                Stamp();
                if (result) Stat(map).schneeTrue++;
            }
            catch { }
        }

        internal static void OnSchneeHatTraufenBefore(Map map)
        {
            if (!installed || map == null) return;
            try
            {
                Stamp();
                var s = Stat(map);
                s.traufenCalls++;
                var karte = Read<Map>(sTraufenKarte, null);
                var bild = Read(sTraufenBild, -1);
                if (ReferenceEquals(karte, map) && bild == Time.frameCount) s.traufenHit++;
            }
            catch { }
        }

        internal static void OnSchneeHatTraufenResult(Map map, bool result)
        {
            if (!installed || map == null) return;
            try
            {
                Stamp();
                if (result) Stat(map).traufenTrue++;
            }
            catch { }
        }

        internal static void OnFeldVergessen()
        {
            if (!installed) return;
            try { Stamp(); globalFeldVergessen++; }
            catch { }
        }

        internal static void OnKartenVergessen()
        {
            if (!installed) return;
            try { Stamp(); globalKartenVergessen++; }
            catch { }
        }

        internal static void OnGrosseBaeumeDecke(Map map)
        {
            if (!installed || map == null) return;
            try
            {
                Stamp();
                var s = Stat(map);
                s.deckeCalls++;
                var decke = gDecke?.GetValue(null) as float[];
                var karte = Read<Map>(gDeckeKarte, null);
                var bild = Read(gDeckeBild, -1000);
                var leer = Read(gDeckeLeer, false);
                if (decke != null) s.deckeLen = decke.Length;
                if (!ReferenceEquals(karte, map) || (decke == null && !leer) || Time.frameCount - bild >= 60)
                    s.deckeBuild++;
            }
            catch { }
        }

        internal static void OnGrosseBaeumeLeeren()
        {
            if (!installed) return;
            try { Stamp(); globalGrosseLeeren++; }
            catch { }
        }

        private static void FlushSummary()
        {
            if (!installed || !gatePresent) return;
            try
            {
                var sb = new StringBuilder();
                sb.Append("F ").Append(curFrame);
                sb.Append("|enabled=").Append(WrNativeFix.Enabled ? 1 : 0);
                sb.Append("|native=").Append(DaCloudCompat.NativeRenderingActive() ? 1 : 0);
                sb.Append("|berge=").Append(globalBerge);
                sb.Append("|verg=").Append(globalVergessen);
                sb.Append("|eg=").Append(globalEisGeaendert);
                sb.Append("|kv=").Append(globalKartenVergessen);
                sb.Append("|fv=").Append(globalFeldVergessen);
                sb.Append("|gl=").Append(globalGrosseLeeren);
                for (var i = 0; i < stats.Count; i++)
                {
                    var s = stats[i];
                    sb.Append("|m").Append(s.id).Append('[')
                      .Append("z=").Append(s.zeichnen)
                      .Append(",f=").Append(s.fuer)
                      .Append(",leer=").Append(s.leeren)
                      .Append(",ms=").Append(s.maskSkip).Append('/').Append(s.maskDraw)
                      .Append(",tuer=").Append(s.tuer).Append('/').Append(s.tuerPass).Append('/').Append(s.tuerReject)
                      .Append(",baum=").Append(s.baum)
                      .Append(",dache=").Append(s.dachEv)
                      .Append(",traufe=").Append(s.traufe)
                      .Append(",wett=").Append(s.wett).Append('/').Append(s.wettSkip)
                      .Append(",dd=").Append(s.dachDraw).Append('/').Append(s.dachSkip).Append('/').Append(s.dachBuild)
                      .Append(",feuer=").Append(s.feuer).Append('/').Append(s.feuerSkip).Append('/').Append(s.feuerRun).Append('/').Append(s.feuerBuild)
                      .Append(",pf=").Append(s.pflegen).Append('/').Append(s.pflegenRan).Append('/').Append(s.pflegenTrue)
                      .Append(",eis=").Append(s.eisCalls).Append('/').Append(s.eisBuild).Append('/')
                      .Append(s.eisZellen).Append('/').Append(s.eisMaskW).Append('x').Append(s.eisMaskH)
                      .Append(",aus=").Append(s.ausCalls).Append('/').Append(s.ausHit).Append('/').Append(s.ausMiss)
                      .Append(",ins=").Append(s.insCalls).Append('/').Append(s.insAlloc).Append('/').Append(s.feldLen)
                      .Append(",sn=").Append(s.schneeCalls).Append('/').Append(s.schneeHitProxy).Append('/').Append(s.schneeTrue)
                      .Append(",tr=").Append(s.traufenCalls).Append('/').Append(s.traufenHit).Append('/').Append(s.traufenTrue)
                      .Append(",gb=").Append(s.deckeCalls).Append('/').Append(s.deckeBuild).Append('/').Append(s.deckeLen)
                      .Append(']');
                }
                AppendLine(sb.ToString());
            }
            catch { }
        }

        private static void AppendLine(string line)
        {
            if (!gatePresent || line == null) return;
            if (buffer.Length > 0) buffer.Append('\n');
            buffer.Append(line);
            if (buffer.Length >= 65536 || Time.frameCount - lastFlushFrame >= FlushFrames) Flush();
        }

        private static void Flush()
        {
            if (!gatePresent || buffer.Length == 0) return;
            try
            {
                var path = OutPath;
                var length = File.Exists(path) ? new FileInfo(path).Length : 0L;
                if (length >= MaxBytes)
                    File.WriteAllText(path, (headerLine ?? "# WrMultiMapProbe rolled") + "\n");
                File.AppendAllText(path, buffer.ToString() + "\n");
                buffer.Clear();
                lastFlushFrame = Time.frameCount;
            }
            catch
            {
                buffer.Clear();
            }
        }
    }
}
#endif
