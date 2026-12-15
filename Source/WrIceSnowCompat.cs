using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// WR B2（Slice 2，Slice3 起随 wrNativeMultiMap 默认开启）：Eisdecke / SchneeVorrat / SchneeMod 缓存 / GrosseBaeume 每图状态化。
    /// 复用 WrNativeFix 的 wrNativeMultiMap 开关、%TEMP%\rex-wr-native-fix 门控、StateTable/WrField
    /// 与 Map.Dispose / Current.Game 清理；全部通过反射软依赖 WR 类型，不改 WR 源。
    ///
    ///   B2-1 LivingWeather.Eisdecke：maske/pixel/karte/veraltet/zuletzt/Zellen + 每图 material 副本
    ///         （material/hoch/seite 也进入 state，首次进入每图各自创建独立 Material，避免共享材质
    ///         被后画的图 SetTexture 覆盖）；Geaendert Postfix 标脏所有图；清理销毁 Texture2D + Material。
    ///   B2-2 SnowOnTrees.SchneeVorrat：AusFeld/InsFeld 每图 feldKarte/felder；feldStand 全局不交换；
    ///         FeldVergessen Postfix 只清理已 Disposed 图的状态（保留存活图数组，feldStand++ 已全局失效）。
    ///   B2-3 SnowOnTrees.SchneeMod：KarteHatSchnee / KarteHatTraufen 每图缓存；KartenVergessen 清表。
    ///   B2-4 LivingFire.GrosseBaeume：Decke 每图 decke/deckeKarte/deckeBild/deckeLeer；Leeren 清表。
    /// </summary>
    internal static class WrIceSnowCompat
    {
        // ---- B2-1 Eisdecke ----
        private static StateTable eisTable;
        private static MethodInfo eisZeichnen;
        private static MethodInfo eisGeaendert;

        // ---- B2-2 SchneeVorrat ----
        private static StateTable vorratTable;
        private static MethodInfo vorratAusFeld;
        private static MethodInfo vorratInsFeld;
        private static MethodInfo vorratFeldVergessen;

        // ---- B2-3 SchneeMod ----
        private static StateTable schneeTable;
        private static StateTable traufenTable;
        private static MethodInfo schneeHatSchnee;
        private static MethodInfo schneeHatTraufen;
        private static MethodInfo schneeKartenVergessen;

        // ---- B2-4 GrosseBaeume ----
        private static StateTable grosseTable;
        private static MethodInfo grosseDecke;
        private static MethodInfo grosseLeeren;

        internal static int TableCount
        {
            get
            {
                var n = 0;
                if (eisTable != null) n++;
                if (vorratTable != null) n++;
                if (schneeTable != null) n++;
                if (traufenTable != null) n++;
                if (grosseTable != null) n++;
                return n;
            }
        }

        internal static int BindAndPatch(Harmony harmony)
        {
            var bound = 0;
            try { if (BindEisdecke(harmony)) bound++; }
            catch (Exception error) { Log.Warning("[RimExodus.Compat] WR Eisdecke compat failed: " + error.Message); }
            try { if (BindSchneeVorrat(harmony)) bound++; }
            catch (Exception error) { Log.Warning("[RimExodus.Compat] WR SchneeVorrat compat failed: " + error.Message); }
            try { if (BindSchneeMod(harmony)) bound++; }
            catch (Exception error) { Log.Warning("[RimExodus.Compat] WR SchneeMod compat failed: " + error.Message); }
            try { if (BindGrosseBaeume(harmony)) bound++; }
            catch (Exception error) { Log.Warning("[RimExodus.Compat] WR GrosseBaeume compat failed: " + error.Message); }
            return bound;
        }

        // ---- field binding helpers ----
        private static bool BindFields(Type type, string feature, string[] names, Func<string, Func<object>> initials,
            out WrField[] fields)
        {
            fields = new WrField[names.Length];
            if (type == null)
            {
                fields = null;
                return false;
            }
            for (var i = 0; i < names.Length; i++)
            {
                fields[i] = WrNativeFix.MakeField(type, names[i], initials(names[i]));
                if (fields[i] == null)
                {
                    Log.Warning("[RimExodus.Compat] WR " + feature + ": missing static field " + names[i] + "; skipped.");
                    fields = null;
                    return false;
                }
            }
            return true;
        }

        private static void PatchWithFinalizer(Harmony harmony, MethodInfo target, string label,
            string prefixName, string finalizerName, string devPostfixName = null)
        {
            if (target == null)
            {
                Log.Warning("[RimExodus.Compat] WR " + label + ": target method missing; skipped.");
                return;
            }
            try
            {
                HarmonyMethod postfix = null;
#if RIMEXODUS_DEV_PROBES
                if (devPostfixName != null)
                {
                    var pm = AccessTools.Method(typeof(WrIceSnowCompat), devPostfixName);
                    if (pm != null) postfix = new HarmonyMethod(pm);
                }
#endif
                harmony.Patch(target,
                    prefix: new HarmonyMethod(AccessTools.Method(typeof(WrIceSnowCompat), prefixName)),
                    postfix: postfix,
                    finalizer: new HarmonyMethod(AccessTools.Method(typeof(WrIceSnowCompat), finalizerName)));
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] WR " + label + " patch failed: " + error.Message);
            }
        }

        private static string DevPostfix(string name)
        {
#if RIMEXODUS_DEV_PROBES
            return name;
#else
            return null;
#endif
        }

        private static void PatchPostfix(Harmony harmony, MethodInfo target, string label, string postfixName)
        {
            if (target == null) return;
            try
            {
                harmony.Patch(target,
                    postfix: new HarmonyMethod(AccessTools.Method(typeof(WrIceSnowCompat), postfixName)));
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] WR " + label + " postfix patch failed: " + error.Message);
            }
        }

        // ================= B2-1 Eisdecke =================
        private static bool BindEisdecke(Harmony harmony)
        {
            var type = AccessTools.TypeByName("LivingWeather.Eisdecke");
            if (type == null) return false;
            var names = new[] { "maske", "pixel", "karte", "veraltet", "zuletzt", "Zellen", "material", "hoch", "seite" };
            Func<string, Func<object>> initials = name =>
            {
                switch (name)
                {
                    case "veraltet": return () => true;
                    case "zuletzt": return () => -1000;
                    case "Zellen": return () => 0;
                    default: return () => null;
                }
            };
            if (!BindFields(type, "Eisdecke", names, initials, out var fields)) return false;
            eisZeichnen = WrNativeFix.FindMethod(type, "Zeichnen", typeof(Map));
            eisGeaendert = WrNativeFix.FindMethod(type, "Geaendert", Type.EmptyTypes);
            if (eisZeichnen == null || eisGeaendert == null)
            {
                Log.Warning("[RimExodus.Compat] WR Eisdecke: Zeichnen/Geaendert signature mismatch; skipped.");
                return false;
            }
            eisTable = new StateTable("Eisdecke", fields);
            eisTable.DisposeState = DisposeEisdeckeState;
            WrNativeFix.RegisterTable(eisTable);
            PatchWithFinalizer(harmony, eisZeichnen, "Eisdecke.Zeichnen",
                nameof(EisZeichnenPrefix), nameof(EisFinalizer));
            PatchPostfix(harmony, eisGeaendert, "Eisdecke.Geaendert", nameof(EisGeaendertPostfix));
            return true;
        }

        private static bool EisZeichnenPrefix(Map __0, out int __state)
        {
            __state = StateTable.DisabledState;
            if (__0 == null) return true;
            if (WrNativeFix.Enabled && eisTable != null)
            {
                try { __state = eisTable.Push(__0); }
                catch (Exception error)
                {
                    __state = StateTable.DisabledState;
                    Log.Warning("[RimExodus.Compat] WR Eisdecke.Zeichnen prefix failed: " + error.Message);
                }
            }
#if RIMEXODUS_DEV_PROBES
            // 基线（Enabled=false）也记录，便于对比每图重建/串图次数。
            WrMultiMapProbe.OnEisdeckeZeichnen(__0);
#endif
            return true;
        }

        private static Exception EisFinalizer(Exception __exception, int __state)
        {
            if (__state > 0 && eisTable != null)
            {
                try { eisTable.Pop(); }
                catch (Exception error) { Log.Warning("[RimExodus.Compat] WR Eisdecke finalizer failed: " + error.Message); }
            }
            return __exception;
        }

        private static void EisGeaendertPostfix()
        {
            if (WrNativeFix.Enabled && eisTable != null)
            {
                try
                {
                    eisTable.ForEachState(s => eisTable.Set(s, "veraltet", true));
                }
                catch (Exception error)
                {
                    Log.Warning("[RimExodus.Compat] WR Eisdecke.Geaendert postfix failed: " + error.Message);
                }
            }
#if RIMEXODUS_DEV_PROBES
            WrMultiMapProbe.OnEisdeckeGeaendert();
#endif
        }

        private static void DisposeEisdeckeState(object[] state)
        {
            if (state == null || eisTable == null) return;
            try
            {
                var mask = eisTable.Get(state, "maske") as Texture2D;
                if (mask != null) UnityEngine.Object.Destroy(mask);
            }
            catch { }
            // 每图 material/hoch/seite 副本：hoch 在无 WR_Ice3D shader 时可能与 material 同引用，去重销毁。
            var mats = new List<Material>(3);
            for (var i = 0; i < 3; i++)
            {
                var name = i == 0 ? "material" : i == 1 ? "hoch" : "seite";
                try
                {
                    var mat = eisTable.Get(state, name) as Material;
                    if (mat == null) continue;
                    var dup = false;
                    for (var j = 0; j < mats.Count; j++)
                        if (ReferenceEquals(mats[j], mat)) { dup = true; break; }
                    if (!dup) mats.Add(mat);
                }
                catch { }
            }
            for (var i = 0; i < mats.Count; i++)
            {
                try { UnityEngine.Object.Destroy(mats[i]); }
                catch { }
            }
        }

        // ================= B2-2 SchneeVorrat =================
        private static bool BindSchneeVorrat(Harmony harmony)
        {
            var type = AccessTools.TypeByName("SnowOnTrees.SchneeVorrat");
            if (type == null) return false;
            var names = new[] { "feldKarte", "felder" };
            if (!BindFields(type, "SchneeVorrat", names, _ => () => null, out var fields)) return false;
            vorratAusFeld = WrNativeFix.FindMethod(type, "AusFeld",
                typeof(Plant), typeof(Graphic), typeof(Map), typeof(float));
            vorratInsFeld = WrNativeFix.FindMethod(type, "InsFeld",
                typeof(Plant), typeof(Graphic), typeof(Map), typeof(float), typeof(Graphic));
            if (vorratAusFeld == null || vorratInsFeld == null)
            {
                Log.Warning("[RimExodus.Compat] WR SchneeVorrat: AusFeld/InsFeld signature mismatch; skipped.");
                return false;
            }
            vorratTable = new StateTable("SchneeVorrat.Feld", fields);
            WrNativeFix.RegisterTable(vorratTable);
            PatchWithFinalizer(harmony, vorratAusFeld, "SchneeVorrat.AusFeld",
                nameof(AusFeldPrefix), nameof(VorratFinalizer), DevPostfix("AusFeldDevPostfix"));
            PatchWithFinalizer(harmony, vorratInsFeld, "SchneeVorrat.InsFeld",
                nameof(InsFeldPrefix), nameof(VorratFinalizer), DevPostfix("InsFeldDevPostfix"));
            vorratFeldVergessen = WrNativeFix.FindMethod(type, "FeldVergessen", Type.EmptyTypes);
            if (vorratFeldVergessen != null)
                PatchPostfix(harmony, vorratFeldVergessen, "SchneeVorrat.FeldVergessen", nameof(FeldVergessenPostfix));
            else
                Log.Warning("[RimExodus.Compat] WR SchneeVorrat.FeldVergessen missing; cleanup patch skipped.");
            return true;
        }

        private static bool AusFeldPrefix(Plant __0, Graphic __1, Map __2, float __3, out int __state)
        {
            __state = StateTable.DisabledState;
            if (__2 == null) return true;
            if (WrNativeFix.Enabled && vorratTable != null)
            {
                try { __state = vorratTable.Push(__2); }
                catch (Exception error)
                {
                    __state = StateTable.DisabledState;
                    Log.Warning("[RimExodus.Compat] WR SchneeVorrat.AusFeld prefix failed: " + error.Message);
                }
            }
#if RIMEXODUS_DEV_PROBES
            WrMultiMapProbe.OnSchneeAusFeldBefore(__2);
#endif
            return true;
        }

        private static bool InsFeldPrefix(Plant __0, Graphic __1, Map __2, float __3, Graphic __4, out int __state)
        {
            __state = StateTable.DisabledState;
            if (__2 == null) return true;
            if (WrNativeFix.Enabled && vorratTable != null)
            {
                try { __state = vorratTable.Push(__2); }
                catch (Exception error)
                {
                    __state = StateTable.DisabledState;
                    Log.Warning("[RimExodus.Compat] WR SchneeVorrat.InsFeld prefix failed: " + error.Message);
                }
            }
#if RIMEXODUS_DEV_PROBES
            WrMultiMapProbe.OnSchneeInsFeldBefore(__2);
#endif
            return true;
        }

        private static Exception VorratFinalizer(Exception __exception, int __state)
        {
            if (__state > 0 && vorratTable != null)
            {
                try { vorratTable.Pop(); }
                catch (Exception error) { Log.Warning("[RimExodus.Compat] WR SchneeVorrat finalizer failed: " + error.Message); }
            }
            return __exception;
        }

#if RIMEXODUS_DEV_PROBES
        private static void AusFeldDevPostfix(Graphic __result, Map __2)
        {
            try { WrMultiMapProbe.OnSchneeAusFeldResult(__2, __result != null); }
            catch { }
        }

        private static void InsFeldDevPostfix(Map __2)
        {
            try { WrMultiMapProbe.OnSchneeInsFeldAfter(__2); }
            catch { }
        }
#endif

        private static void FeldVergessenPostfix()
        {
            if (vorratTable != null)
            {
                try { vorratTable.ReleaseDisposed(); }
                catch (Exception error) { Log.Warning("[RimExodus.Compat] WR SchneeVorrat.FeldVergessen postfix failed: " + error.Message); }
            }
#if RIMEXODUS_DEV_PROBES
            WrMultiMapProbe.OnFeldVergessen();
#endif
        }

        // ================= B2-3 SchneeMod =================
        private static bool BindSchneeMod(Harmony harmony)
        {
            var type = AccessTools.TypeByName("SnowOnTrees.SchneeMod");
            if (type == null) return false;
            var schneeNames = new[] { "schneeKarte", "schneeBild", "schneeStand", "schneeGrenze", "schneeDa", "schneeStelle" };
            Func<string, Func<object>> schneeInitials = name =>
            {
                switch (name)
                {
                    case "schneeBild": return () => -1;
                    case "schneeStand": return () => 0d;
                    case "schneeGrenze": return () => 0f;
                    case "schneeDa": return () => true;
                    case "schneeStelle": return () => -1;
                    default: return () => null;
                }
            };
            if (!BindFields(type, "SchneeMod.schnee", schneeNames, schneeInitials, out var schneeFields)) return false;
            var traufenNames = new[] { "traufenKarte", "traufenBild", "traufenDa" };
            Func<string, Func<object>> traufenInitials = name =>
            {
                switch (name)
                {
                    case "traufenBild": return () => -1;
                    case "traufenDa": return () => false;
                    default: return () => null;
                }
            };
            if (!BindFields(type, "SchneeMod.traufen", traufenNames, traufenInitials, out var traufenFields)) return false;
            schneeHatSchnee = WrNativeFix.FindMethod(type, "KarteHatSchnee", typeof(Map));
            schneeHatTraufen = WrNativeFix.FindMethod(type, "KarteHatTraufen", typeof(Map));
            if (schneeHatSchnee == null || schneeHatTraufen == null)
            {
                Log.Warning("[RimExodus.Compat] WR SchneeMod: KarteHatSchnee/KarteHatTraufen signature mismatch; skipped.");
                return false;
            }
            schneeTable = new StateTable("SchneeMod.Schnee", schneeFields);
            traufenTable = new StateTable("SchneeMod.Traufen", traufenFields);
            WrNativeFix.RegisterTable(schneeTable);
            WrNativeFix.RegisterTable(traufenTable);
            PatchWithFinalizer(harmony, schneeHatSchnee, "SchneeMod.KarteHatSchnee",
                nameof(SchneeHatPrefix), nameof(SchneeFinalizer), DevPostfix("SchneeHatDevPostfix"));
            PatchWithFinalizer(harmony, schneeHatTraufen, "SchneeMod.KarteHatTraufen",
                nameof(TraufenPrefix), nameof(TraufenFinalizer), DevPostfix("TraufenDevPostfix"));
            schneeKartenVergessen = WrNativeFix.FindMethod(type, "KartenVergessen", Type.EmptyTypes);
            if (schneeKartenVergessen != null)
                PatchPostfix(harmony, schneeKartenVergessen, "SchneeMod.KartenVergessen", nameof(KartenVergessenPostfix));
            else
                Log.Warning("[RimExodus.Compat] WR SchneeMod.KartenVergessen missing; cleanup patch skipped.");
            return true;
        }

        private static bool SchneeHatPrefix(Map __0, out int __state)
        {
            __state = StateTable.DisabledState;
            if (__0 == null) return true;
            if (WrNativeFix.Enabled && schneeTable != null)
            {
                try { __state = schneeTable.Push(__0); }
                catch (Exception error)
                {
                    __state = StateTable.DisabledState;
                    Log.Warning("[RimExodus.Compat] WR SchneeMod.KarteHatSchnee prefix failed: " + error.Message);
                }
            }
#if RIMEXODUS_DEV_PROBES
            WrMultiMapProbe.OnSchneeHatSchneeBefore(__0);
#endif
            return true;
        }

        private static Exception SchneeFinalizer(Exception __exception, int __state)
        {
            if (__state > 0 && schneeTable != null)
            {
                try { schneeTable.Pop(); }
                catch (Exception error) { Log.Warning("[RimExodus.Compat] WR SchneeMod.KarteHatSchnee finalizer failed: " + error.Message); }
            }
            return __exception;
        }

        private static bool TraufenPrefix(Map __0, out int __state)
        {
            __state = StateTable.DisabledState;
            if (__0 == null) return true;
            if (WrNativeFix.Enabled && traufenTable != null)
            {
                try { __state = traufenTable.Push(__0); }
                catch (Exception error)
                {
                    __state = StateTable.DisabledState;
                    Log.Warning("[RimExodus.Compat] WR SchneeMod.KarteHatTraufen prefix failed: " + error.Message);
                }
            }
#if RIMEXODUS_DEV_PROBES
            WrMultiMapProbe.OnSchneeHatTraufenBefore(__0);
#endif
            return true;
        }

        private static Exception TraufenFinalizer(Exception __exception, int __state)
        {
            if (__state > 0 && traufenTable != null)
            {
                try { traufenTable.Pop(); }
                catch (Exception error) { Log.Warning("[RimExodus.Compat] WR SchneeMod.KarteHatTraufen finalizer failed: " + error.Message); }
            }
            return __exception;
        }

#if RIMEXODUS_DEV_PROBES
        private static void SchneeHatDevPostfix(Map __0, bool __result)
        {
            try { WrMultiMapProbe.OnSchneeHatSchneeResult(__0, __result); }
            catch { }
        }

        private static void TraufenDevPostfix(Map __0, bool __result)
        {
            try { WrMultiMapProbe.OnSchneeHatTraufenResult(__0, __result); }
            catch { }
        }
#endif

        private static void KartenVergessenPostfix()
        {
            if (schneeTable != null)
            {
                try { schneeTable.ReleaseAll(); }
                catch (Exception error) { Log.Warning("[RimExodus.Compat] WR SchneeMod.KartenVergessen (schnee) failed: " + error.Message); }
            }
            if (traufenTable != null)
            {
                try { traufenTable.ReleaseAll(); }
                catch (Exception error) { Log.Warning("[RimExodus.Compat] WR SchneeMod.KartenVergessen (traufen) failed: " + error.Message); }
            }
#if RIMEXODUS_DEV_PROBES
            WrMultiMapProbe.OnKartenVergessen();
#endif
        }

        // ================= B2-4 GrosseBaeume =================
        private static bool BindGrosseBaeume(Harmony harmony)
        {
            var type = AccessTools.TypeByName("LivingFire.GrosseBaeume");
            if (type == null) return false;
            var names = new[] { "decke", "deckeKarte", "deckeBild", "deckeLeer" };
            Func<string, Func<object>> initials = name =>
            {
                switch (name)
                {
                    case "deckeBild": return () => -1000;
                    case "deckeLeer": return () => false;
                    default: return () => null;
                }
            };
            if (!BindFields(type, "GrosseBaeume", names, initials, out var fields)) return false;
            grosseDecke = WrNativeFix.FindMethod(type, "Decke", typeof(Map), typeof(IntVec3));
            grosseLeeren = WrNativeFix.FindMethod(type, "Leeren", Type.EmptyTypes);
            if (grosseDecke == null)
            {
                Log.Warning("[RimExodus.Compat] WR GrosseBaeume.Decke signature mismatch; skipped.");
                return false;
            }
            grosseTable = new StateTable("GrosseBaeume.Decke", fields);
            WrNativeFix.RegisterTable(grosseTable);
            PatchWithFinalizer(harmony, grosseDecke, "GrosseBaeume.Decke",
                nameof(GrossePrefix), nameof(GrosseFinalizer));
            if (grosseLeeren != null)
                PatchPostfix(harmony, grosseLeeren, "GrosseBaeume.Leeren", nameof(GrosseLeerenPostfix));
            else
                Log.Warning("[RimExodus.Compat] WR GrosseBaeume.Leeren missing; cleanup patch skipped.");
            return true;
        }

        private static bool GrossePrefix(Map __0, IntVec3 __1, out int __state)
        {
            __state = StateTable.DisabledState;
            if (__0 == null) return true;
            if (WrNativeFix.Enabled && grosseTable != null)
            {
                try { __state = grosseTable.Push(__0); }
                catch (Exception error)
                {
                    __state = StateTable.DisabledState;
                    Log.Warning("[RimExodus.Compat] WR GrosseBaeume.Decke prefix failed: " + error.Message);
                }
            }
#if RIMEXODUS_DEV_PROBES
            WrMultiMapProbe.OnGrosseBaeumeDecke(__0);
#endif
            return true;
        }

        private static Exception GrosseFinalizer(Exception __exception, int __state)
        {
            if (__state > 0 && grosseTable != null)
            {
                try { grosseTable.Pop(); }
                catch (Exception error) { Log.Warning("[RimExodus.Compat] WR GrosseBaeume finalizer failed: " + error.Message); }
            }
            return __exception;
        }

        private static void GrosseLeerenPostfix()
        {
            if (grosseTable != null)
            {
                try { grosseTable.ReleaseAll(); }
                catch (Exception error) { Log.Warning("[RimExodus.Compat] WR GrosseBaeume.Leeren postfix failed: " + error.Message); }
            }
#if RIMEXODUS_DEV_PROBES
            WrMultiMapProbe.OnGrosseBaeumeLeeren();
#endif
        }
    }
}
