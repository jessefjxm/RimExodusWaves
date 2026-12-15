using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// B1-2 ~ B1-5：WR 阴影相关每图状态化。
    ///   B1-2 LivingWeather.Lichtquellen.WetterSetzen：_WR_Wetter 每图一次（同图同帧跳过）；
    ///   B1-3 LivingWeather.LiveSchatten.DachZeichnen：dachTeil/dachKarte/dachStand/dachBild/dachLeer 每图；
    ///   B1-4 LivingWeather.FeuerSchattenMaske.Zeichnen：bild/stand/karte/bereich/zuletzt/leer/netz 每图；
    ///   B1-5 LivingWeather.SchattenAtlas.Pflegen：保留每帧一次后台收集，把"本帧有新图块"的通知
    ///        改成每图每帧一次（原实现只有首图收到 true）。
    /// 全部软依赖反射；每个子功能独立 try/catch，失败只跳过该子功能。
    /// </summary>
    internal static class WrShadowCompat
    {
        // ---- B1-2 Lichtquellen ----
        private static Type lichtType;
        private static MethodInfo wetterSetzenMethod;
        private static AccessTools.FieldRef<int> wetterBildRef;
        [ThreadStatic] private static Map lastWetterMap;
        [ThreadStatic] private static int lastWetterFrame = -1;

        // ---- B1-3 LiveSchatten Dach ----
        private static StateTable dachTable;
        private static MethodInfo dachZeichnenMethod;
        private static MethodInfo liveResetMethod;

        // ---- B1-4 FeuerSchattenMaske ----
        private static StateTable feuerTable;
        private static MethodInfo feuerZeichnenMethod;
        private static MethodInfo feuerResetMethod;

        // ---- B1-5 SchattenAtlas ----
        private static MethodInfo pflegenMethod;
        private static AccessTools.FieldRef<int> atlasBildRef;
        [ThreadStatic] private static int notifyFrame = -1;
        [ThreadStatic] private static bool newThisFrame;
        [ThreadStatic] private static bool capturedThisFrame;
        [ThreadStatic] private static List<Map> notifiedMaps;

        internal static void ResetThreadState()
        {
            lastWetterMap = null;
            lastWetterFrame = -1;
            notifyFrame = -1;
            newThisFrame = false;
            capturedThisFrame = false;
            if (notifiedMaps != null) notifiedMaps.Clear();
        }

        internal static int BindAndPatch(Harmony harmony)
        {
            var bound = 0;
            try { if (BindLichtquellen(harmony)) bound++; }
            catch (Exception e) { Log.Warning("[RimExodus.Compat] WR Lichtquellen compat failed: " + e.Message); }
            try { if (BindDach(harmony)) bound++; }
            catch (Exception e) { Log.Warning("[RimExodus.Compat] WR LiveSchatten.DachZeichnen compat failed: " + e.Message); }
            try { if (BindFeuer(harmony)) bound++; }
            catch (Exception e) { Log.Warning("[RimExodus.Compat] WR FeuerSchattenMaske compat failed: " + e.Message); }
            try { if (BindAtlas(harmony)) bound++; }
            catch (Exception e) { Log.Warning("[RimExodus.Compat] WR SchattenAtlas compat failed: " + e.Message); }
            return bound;
        }

        private static bool BindLichtquellen(Harmony harmony)
        {
            lichtType = WrNativeFix.LichtquellenType;
            if (lichtType == null) return false;
            var field = lichtType.GetField("wetterBild", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            wetterSetzenMethod = WrNativeFix.FindMethod(lichtType, "WetterSetzen", typeof(Map));
            if (field == null || wetterSetzenMethod == null)
            {
                Log.Warning("[RimExodus.Compat] WR Lichtquellen.WetterSetzen: field or method missing; skipped.");
                return false;
            }
            wetterBildRef = AccessTools.StaticFieldRefAccess<int>(field);
            if (wetterBildRef == null) return false;
            harmony.Patch(wetterSetzenMethod,
                prefix: new HarmonyMethod(AccessTools.Method(typeof(WrShadowCompat), nameof(WetterSetzenPrefix))));
            return true;
        }

        private static bool BindDach(Harmony harmony)
        {
            var type = WrNativeFix.LiveSchattenType;
            if (type == null) return false;
            var fields = new[]
            {
                WrNativeFix.MakeField(type, "dachTeil", () => null),
                WrNativeFix.MakeField(type, "dachKarte", () => null),
                WrNativeFix.MakeField(type, "dachStand", () => -1),
                WrNativeFix.MakeField(type, "dachBild", () => -1),
                WrNativeFix.MakeField(type, "dachLeer", () => true)
            };
            if (!WrNativeFix.AllBound(fields, out var missing))
            {
                Log.Warning("[RimExodus.Compat] WR LiveSchatten: missing field " + missing + "; skipped.");
                return false;
            }
            dachZeichnenMethod = WrNativeFix.FindMethod(type, "DachZeichnen", typeof(Map), typeof(bool));
            if (dachZeichnenMethod == null)
            {
                Log.Warning("[RimExodus.Compat] WR LiveSchatten.DachZeichnen: method missing; skipped.");
                return false;
            }
            liveResetMethod = WrNativeFix.FindMethod(type, "Zuruecksetzen", Type.EmptyTypes);
            dachTable = new StateTable("LiveSchatten.Dach", fields);
            dachTable.DisposeState = DisposeDachState;
            WrNativeFix.RegisterTable(dachTable);
            harmony.Patch(dachZeichnenMethod,
                prefix: new HarmonyMethod(AccessTools.Method(typeof(WrShadowCompat), nameof(DachPrefix))),
                finalizer: new HarmonyMethod(AccessTools.Method(typeof(WrShadowCompat), nameof(DachFinalizer))));
            if (liveResetMethod != null)
            {
                try
                {
                    harmony.Patch(liveResetMethod,
                        postfix: new HarmonyMethod(AccessTools.Method(typeof(WrShadowCompat), nameof(LiveResetPostfix))));
                }
                catch (Exception e)
                {
                    Log.Warning("[RimExodus.Compat] WR LiveSchatten.Zuruecksetzen patch failed: " + e.Message);
                }
            }
            return true;
        }

        private static bool BindFeuer(Harmony harmony)
        {
            var type = WrNativeFix.FeuerSchattenMaskeType;
            if (type == null) return false;
            var fields = new[]
            {
                WrNativeFix.MakeField(type, "bild", () => -1),
                WrNativeFix.MakeField(type, "stand", () => -1),
                WrNativeFix.MakeField(type, "karte", () => null),
                WrNativeFix.MakeField(type, "bereich", () => default(CellRect)),
                WrNativeFix.MakeField(type, "zuletzt", () => 0f),
                WrNativeFix.MakeField(type, "leer", () => true),
                WrNativeFix.MakeField(type, "netz", () => null)
            };
            if (!WrNativeFix.AllBound(fields, out var missing))
            {
                Log.Warning("[RimExodus.Compat] WR FeuerSchattenMaske: missing field " + missing + "; skipped.");
                return false;
            }
            feuerZeichnenMethod = WrNativeFix.FindMethod(type, "Zeichnen", typeof(Map));
            if (feuerZeichnenMethod == null)
            {
                Log.Warning("[RimExodus.Compat] WR FeuerSchattenMaske.Zeichnen: method missing; skipped.");
                return false;
            }
            feuerResetMethod = WrNativeFix.FindMethod(type, "Zuruecksetzen", Type.EmptyTypes);
            feuerTable = new StateTable("FeuerSchattenMaske", fields);
            feuerTable.DisposeState = DisposeFeuerState;
            WrNativeFix.RegisterTable(feuerTable);
            harmony.Patch(feuerZeichnenMethod,
                prefix: new HarmonyMethod(AccessTools.Method(typeof(WrShadowCompat), nameof(FeuerPrefix))),
                finalizer: new HarmonyMethod(AccessTools.Method(typeof(WrShadowCompat), nameof(FeuerFinalizer))));
            if (feuerResetMethod != null)
            {
                try
                {
                    harmony.Patch(feuerResetMethod,
                        postfix: new HarmonyMethod(AccessTools.Method(typeof(WrShadowCompat), nameof(FeuerResetPostfix))));
                }
                catch (Exception e)
                {
                    Log.Warning("[RimExodus.Compat] WR FeuerSchattenMaske.Zuruecksetzen patch failed: " + e.Message);
                }
            }
            return true;
        }

        private static bool BindAtlas(Harmony harmony)
        {
            var type = WrNativeFix.SchattenAtlasType;
            if (type == null) return false;
            var field = type.GetField("bild", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            pflegenMethod = WrNativeFix.FindMethod(type, "Pflegen", typeof(Map));
            if (field == null || pflegenMethod == null)
            {
                Log.Warning("[RimExodus.Compat] WR SchattenAtlas.Pflegen: field or method missing; skipped.");
                return false;
            }
            atlasBildRef = AccessTools.StaticFieldRefAccess<int>(field);
            if (atlasBildRef == null) return false;
            harmony.Patch(pflegenMethod,
                prefix: new HarmonyMethod(AccessTools.Method(typeof(WrShadowCompat), nameof(PflegenPrefix))),
                postfix: new HarmonyMethod(AccessTools.Method(typeof(WrShadowCompat), nameof(PflegenPostfix))));
            return true;
        }

        // ---- B1-2 ----
        private static bool WetterSetzenPrefix(Map __0)
        {
            if (!WrNativeFix.Enabled || __0 == null || wetterBildRef == null) return true;
            try
            {
                var frame = Time.frameCount;
                if (frame == lastWetterFrame && ReferenceEquals(lastWetterMap, __0))
                {
#if RIMEXODUS_DEV_PROBES
                    WrMultiMapProbe.OnLichtquellen(__0, true);
#endif
                    return false;
                }
                lastWetterMap = __0;
                lastWetterFrame = frame;
                // 关键：把全局每帧守卫改回 -1，让原方法按该图重算并写入 _WR_Wetter。
                wetterBildRef() = -1;
#if RIMEXODUS_DEV_PROBES
                WrMultiMapProbe.OnLichtquellen(__0, false);
#endif
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] WR Lichtquellen.WetterSetzen prefix failed: " + error.Message);
            }
            return true;
        }

        // ---- B1-3 ----
        private static bool DachPrefix(Map __0, bool __1, out int __state)
        {
            __state = StateTable.DisabledState;
            if (!WrNativeFix.Enabled || __0 == null || dachTable == null) return true;
            try
            {
                __state = dachTable.Push(__0);
#if RIMEXODUS_DEV_PROBES
                WrMultiMapProbe.OnDachZeichnen(__0);
#endif
            }
            catch (Exception error)
            {
                __state = StateTable.DisabledState;
                Log.Warning("[RimExodus.Compat] WR LiveSchatten.DachZeichnen prefix failed: " + error.Message);
            }
            return true;
        }

        private static Exception DachFinalizer(Exception __exception, int __state)
        {
            if (__state > 0 && dachTable != null)
            {
                try { dachTable.Pop(); }
                catch (Exception error) { Log.Warning("[RimExodus.Compat] WR Dach finalizer failed: " + error.Message); }
            }
            return __exception;
        }

        private static void LiveResetPostfix()
        {
            if (dachTable == null) return;
            try
            {
                dachTable.ForEachState(s =>
                {
                    dachTable.Set(s, "dachKarte", null);
                    dachTable.Set(s, "dachStand", -1);
                    dachTable.Set(s, "dachLeer", true);
                });
            }
            catch { }
        }

        private static void DisposeDachState(object[] state)
        {
            if (state == null || dachTable == null) return;
            try
            {
                var part = dachTable.Get(state, "dachTeil") as LayerSubMesh;
                if (part != null && part.mesh != null)
                {
                    UnityEngine.Object.Destroy(part.mesh);
                    part.mesh = null;
                }
            }
            catch { }
        }

        // ---- B1-4 ----
        private static bool FeuerPrefix(Map __0, out int __state)
        {
            __state = StateTable.DisabledState;
            if (!WrNativeFix.Enabled || __0 == null || feuerTable == null) return true;
            try
            {
                __state = feuerTable.Push(__0);
#if RIMEXODUS_DEV_PROBES
                WrMultiMapProbe.OnFeuerZeichnen(__0);
#endif
            }
            catch (Exception error)
            {
                __state = StateTable.DisabledState;
                Log.Warning("[RimExodus.Compat] WR FeuerSchattenMaske.Zeichnen prefix failed: " + error.Message);
            }
            return true;
        }

        private static Exception FeuerFinalizer(Exception __exception, int __state)
        {
            if (__state > 0 && feuerTable != null)
            {
                try { feuerTable.Pop(); }
                catch (Exception error) { Log.Warning("[RimExodus.Compat] WR Feuer finalizer failed: " + error.Message); }
            }
            return __exception;
        }

        private static void FeuerResetPostfix()
        {
            if (feuerTable == null) return;
            try
            {
                feuerTable.ForEachState(s =>
                {
                    feuerTable.Set(s, "karte", null);
                    feuerTable.Set(s, "stand", -1);
                    feuerTable.Set(s, "leer", true);
                });
            }
            catch { }
        }

        private static void DisposeFeuerState(object[] state)
        {
            if (state == null || feuerTable == null) return;
            try
            {
                var netz = feuerTable.Get(state, "netz") as Mesh;
                if (netz != null)
                {
                    UnityEngine.Object.Destroy(netz);
                    feuerTable.Set(state, "netz", null);
                }
            }
            catch { }
        }

        // ---- B1-5 ----
        private static bool PflegenPrefix(Map __0, ref bool __result)
        {
            if (!WrNativeFix.Enabled || __0 == null || atlasBildRef == null) return true;
            try
            {
                var frame = Time.frameCount;
                if (!EnsureNotifyFrame(frame)) { }
                int bild;
                try { bild = atlasBildRef(); }
                catch { return true; }
                if (bild == frame)
                {
                    var give = newThisFrame && !WasNotified(__0);
                    if (give) AddNotified(__0);
                    __result = give;
#if RIMEXODUS_DEV_PROBES
                    WrMultiMapProbe.OnPflegen(__0, false, give);
#endif
                    return false;
                }
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] WR SchattenAtlas.Pflegen prefix failed: " + error.Message);
            }
            return true;
        }

        private static void PflegenPostfix(Map __0, bool __result)
        {
            if (!WrNativeFix.Enabled || __0 == null || atlasBildRef == null) return;
            try
            {
                var frame = Time.frameCount;
                EnsureNotifyFrame(frame);
                int bild;
                try { bild = atlasBildRef(); }
                catch { return; }
                if (bild != frame) return;
                if (!capturedThisFrame)
                {
                    capturedThisFrame = true;
                    newThisFrame = __result;
                    AddNotified(__0);
                }
#if RIMEXODUS_DEV_PROBES
                WrMultiMapProbe.OnPflegen(__0, true, __result);
#endif
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] WR SchattenAtlas.Pflegen postfix failed: " + error.Message);
            }
        }

        private static bool EnsureNotifyFrame(int frame)
        {
            if (frame == notifyFrame) return false;
            notifyFrame = frame;
            newThisFrame = false;
            capturedThisFrame = false;
            if (notifiedMaps != null) notifiedMaps.Clear();
            return true;
        }

        private static bool WasNotified(Map map)
        {
            if (notifiedMaps == null) return false;
            for (var i = 0; i < notifiedMaps.Count; i++)
                if (ReferenceEquals(notifiedMaps[i], map)) return true;
            return false;
        }

        private static void AddNotified(Map map)
        {
            if (notifiedMaps == null) notifiedMaps = new List<Map>();
            notifiedMaps.Add(map);
        }
    }
}
