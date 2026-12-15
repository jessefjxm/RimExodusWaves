using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// B1-1：LivingWeather.Freiflaeche 每图状态化（屋顶/山/门/树天气遮挡掩码）。
    ///
    /// 原实现把 karte / netze / masken / tueren / traufen / wetterBild 等全部放在静态字段：
    /// native 逐图渲染时 Fuer 每次换图都会 Leeren() 销毁重建网格，Zeichnen 的 maskenBild 守卫
    /// 只放行第一张图，TuerZeichnen 的 map != karte / wetterBild 守卫也只认最后一张图。
    /// 这里按 plan §3.2 把全部每图静态字段放入 StateTable（含 readonly 容器；用 Harmony 的
    /// StaticFieldRefAccess 引用委托交换，可写 static readonly），所有入口 Prefix 压栈 + Finalizer 弹栈。
    /// 全局字段（maskenMaterial / baumMaterial / baumDefs / Berge / DachStand / ueberTraufen）
    /// 与只做临时缓冲的 netzEcken/sammel* 不交换。
    /// </summary>
    internal static class WrFreiflaecheCompat
    {
        internal const string Name = "Freiflaeche";
        private static StateTable table;
        private static FieldInfo netzeJeField;
        private static FieldInfo netzeStandField;
        private static AccessTools.FieldRef<bool> bergeRef;

        private static MethodInfo zeichnenMethod;
        private static MethodInfo fuerMethod;
        private static MethodInfo tuerZeichnenMethod;
        private static MethodInfo baumGeaendertMethod;
        private static MethodInfo dachGeaendertMethod;
        private static MethodInfo traufeGeaendertMethod;
        private static MethodInfo bergeSetzenMethod;
        private static MethodInfo vergessenMethod;

        private static AccessTools.FieldRef<RoofGrid, Map> roofMapRef;
        private static bool roofMapLookupDone;
        private static bool roofMapAvailable;

        internal static bool Bound => table != null;

        internal static bool Bind()
        {
            var type = WrNativeFix.FreiflaecheType;
            if (type == null) return false;
            try
            {
                var fields = new List<WrField>();
                fields.Add(Required(type, "karte", () => null));
                fields.Add(Required(type, "veraendert", () => false));
                fields.Add(Required(type, "naechste", () => 0f));
                fields.Add(Required(type, "netze", () => Container(type, "netze")));
                fields.Add(Required(type, "frisch", () => Container(type, "frisch")));
                fields.Add(Required(type, "masken", () => Container(type, "masken")));
                fields.Add(Required(type, "trocken", () => Container(type, "trocken")));
                fields.Add(Required(type, "trockenOben", () => Container(type, "trockenOben")));
                fields.Add(Required(type, "kronenOben", () => Container(type, "kronenOben")));
                fields.Add(Required(type, "gefuellt", () => Array.CreateInstance(typeof(bool), 2)));
                fields.Add(Required(type, "tueren", () => Container(type, "tueren")));
                fields.Add(Required(type, "maskenStand", () => 0));
                fields.Add(Required(type, "trockenNetze", () => Container(type, "trockenNetze")));
                fields.Add(Required(type, "nassNetze", () => Container(type, "nassNetze")));
                fields.Add(Required(type, "obenNetze", () => Container(type, "obenNetze")));
                fields.Add(Required(type, "kronenObenNetze", () => Container(type, "kronenObenNetze")));
                fields.Add(Required(type, "gruppen", () => Container(type, "gruppen")));
                fields.Add(Required(type, "maskenBild", () => -1));
                fields.Add(Required(type, "pruefen", () => false));
                fields.Add(Required(type, "signatur", () => 0UL));
                fields.Add(Required(type, "traufen", () => null));
                fields.Add(Required(type, "feinBaum", () => null));
                fields.Add(Required(type, "feineZeile", () => null));
                fields.Add(Required(type, "vorratFeld", () => null));
                fields.Add(Required(type, "vorratBaum", () => null));
                fields.Add(Required(type, "vorratZeile", () => null));
                fields.Add(Required(type, "dachSumme", () => null));
                fields.Add(Required(type, "summenBreite", () => 0));
                fields.Add(Required(type, "wetterBild", () => -10));
                for (var i = 0; i < fields.Count; i++)
                {
                    if (fields[i] == null)
                    {
                        Log.Warning("[RimExodus.Compat] WR Freiflaeche: missing field #" + i + "; disabled.");
                        return false;
                    }
                }

                var nested = type.GetNestedType("Netze", BindingFlags.NonPublic);
                netzeJeField = nested?.GetField("je", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                netzeStandField = nested?.GetField("stand", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (nested == null || netzeJeField == null)
                {
                    Log.Warning("[RimExodus.Compat] WR Freiflaeche: Netze.je field missing; disabled.");
                    return false;
                }

                var bergeField = type.GetField("Berge", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (bergeField != null) bergeRef = AccessTools.StaticFieldRefAccess<bool>(bergeField);

                zeichnenMethod = WrNativeFix.FindMethod(type, "Zeichnen",
                    typeof(Map), typeof(Matrix4x4), typeof(Material), typeof(bool), typeof(bool), typeof(bool));
                fuerMethod = WrNativeFix.FindMethod(type, "Fuer", typeof(Map), typeof(bool), typeof(bool), typeof(bool));
                tuerZeichnenMethod = WrNativeFix.FindMethod(type, "TuerZeichnen",
                    typeof(Building_Door), typeof(Vector3), typeof(float), typeof(Graphic), typeof(Vector3));
                baumGeaendertMethod = WrNativeFix.FindMethod(type, "BaumGeaendert", typeof(Plant));
                dachGeaendertMethod = WrNativeFix.FindMethod(type, "DachGeaendert", typeof(RoofGrid), typeof(IntVec3), typeof(RoofDef));
                traufeGeaendertMethod = WrNativeFix.FindMethod(type, "TraufeGeaendert", typeof(Building));
                bergeSetzenMethod = WrNativeFix.FindMethod(type, "BergeSetzen", typeof(bool));
                vergessenMethod = WrNativeFix.FindMethod(type, "Vergessen", Type.EmptyTypes);
                if (zeichnenMethod == null || fuerMethod == null)
                {
                    Log.Warning("[RimExodus.Compat] WR Freiflaeche: Zeichnen/Fuer signature mismatch; disabled.");
                    return false;
                }

                table = new StateTable(Name, fields.ToArray());
                table.DisposeState = DisposeState;
                WrNativeFix.RegisterTable(table);
                return true;
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] WR Freiflaeche bind failed: " + error.Message);
                return false;
            }
        }

        private static WrField Required(Type type, string name, Func<object> initial)
        {
            return WrNativeFix.MakeField(type, name, initial);
        }

        private static object Container(Type type, string fieldName)
        {
            var f = type.GetField(fieldName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (f == null) return null;
            return WrNativeFix.NewContainer(f.FieldType);
        }

        internal static void Patch(Harmony harmony)
        {
            PatchOne(harmony, zeichnenMethod, "Zeichnen", nameof(ZeichnenPrefix), nameof(Finalizer));
            PatchOne(harmony, fuerMethod, "Fuer", nameof(FuerPrefix), nameof(Finalizer));
            PatchOne(harmony, tuerZeichnenMethod, "TuerZeichnen", nameof(TuerPrefix), nameof(Finalizer));
            PatchOne(harmony, baumGeaendertMethod, "BaumGeaendert", nameof(BaumPrefix), nameof(Finalizer));
            PatchOne(harmony, dachGeaendertMethod, "DachGeaendert", nameof(DachPrefix), nameof(DirtyFinalizer));
            PatchOne(harmony, traufeGeaendertMethod, "TraufeGeaendert", nameof(TraufePrefix), nameof(DirtyFinalizer));
            if (bergeSetzenMethod != null && bergeRef != null)
            {
                try
                {
                    harmony.Patch(bergeSetzenMethod,
                        prefix: new HarmonyMethod(AccessTools.Method(typeof(WrFreiflaecheCompat), nameof(BergeSetzenPrefix))),
                        postfix: new HarmonyMethod(AccessTools.Method(typeof(WrFreiflaecheCompat), nameof(BergeSetzenPostfix))));
                }
                catch (Exception error)
                {
                    Log.Warning("[RimExodus.Compat] WR Freiflaeche.BergeSetzen patch failed: " + error.Message);
                }
            }
            if (vergessenMethod != null)
            {
                try
                {
                    harmony.Patch(vergessenMethod,
                        postfix: new HarmonyMethod(AccessTools.Method(typeof(WrFreiflaecheCompat), nameof(VergessenPostfix))));
                }
                catch (Exception error)
                {
                    Log.Warning("[RimExodus.Compat] WR Freiflaeche.Vergessen patch failed: " + error.Message);
                }
            }
        }

        private static void PatchOne(Harmony harmony, MethodInfo target, string label, string prefixName, string finalizerName)
        {
            try
            {
                if (target == null)
                {
                    Log.Warning("[RimExodus.Compat] WR Freiflaeche." + label + " missing; skipped.");
                    return;
                }
                harmony.Patch(target,
                    prefix: new HarmonyMethod(AccessTools.Method(typeof(WrFreiflaecheCompat), prefixName)),
                    finalizer: new HarmonyMethod(AccessTools.Method(typeof(WrFreiflaecheCompat), finalizerName)));
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] WR Freiflaeche." + label + " patch failed: " + error.Message);
            }
        }

        private static bool GetRoofMap(RoofGrid grid, out Map map)
        {
            map = null;
            if (grid == null) return false;
            if (!roofMapLookupDone)
            {
                roofMapLookupDone = true;
                try
                {
                    var field = typeof(RoofGrid).GetField("map", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    if (field != null)
                    {
                        roofMapRef = AccessTools.FieldRefAccess<RoofGrid, Map>(field);
                        roofMapAvailable = roofMapRef != null;
                    }
                }
                catch
                {
                    roofMapAvailable = false;
                }
            }
            if (!roofMapAvailable) return false;
            try { map = roofMapRef(grid); }
            catch { map = null; }
            return map != null;
        }

        // ---- Prefix / Finalizer ----
        private static bool ZeichnenPrefix(Map __0, out int __state)
        {
            __state = StateTable.DisabledState;
            if (!WrNativeFix.Enabled || __0 == null || table == null) return true;
            try
            {
                __state = table.Push(__0);
#if RIMEXODUS_DEV_PROBES
                WrMultiMapProbe.OnFreiflaecheZeichnen(__0);
#endif
            }
            catch (Exception error)
            {
                __state = StateTable.DisabledState;
                WrNativeFixLogError("Zeichnen prefix", error);
            }
            return true;
        }

        private static bool FuerPrefix(Map __0, out int __state)
        {
            __state = StateTable.DisabledState;
            if (!WrNativeFix.Enabled || __0 == null || table == null) return true;
            try
            {
                __state = table.Push(__0);
#if RIMEXODUS_DEV_PROBES
                WrMultiMapProbe.OnFreiflaecheFuer(__0);
#endif
            }
            catch (Exception error)
            {
                __state = StateTable.DisabledState;
                WrNativeFixLogError("Fuer prefix", error);
            }
            return true;
        }

        private static bool TuerPrefix(Building_Door __0, out int __state)
        {
            __state = StateTable.DisabledState;
            if (!WrNativeFix.Enabled || __0 == null || table == null) return true;
            var map = __0.Map;
            if (map == null) return true;
            try
            {
                __state = table.Push(map);
#if RIMEXODUS_DEV_PROBES
                WrMultiMapProbe.OnFreiflaecheTuer(map, __0);
#endif
            }
            catch (Exception error)
            {
                __state = StateTable.DisabledState;
                WrNativeFixLogError("TuerZeichnen prefix", error);
            }
            return true;
        }

        private static bool BaumPrefix(Plant __0, out int __state)
        {
            __state = StateTable.DisabledState;
            if (!WrNativeFix.Enabled || __0 == null || table == null) return true;
            var map = __0.Map;
            if (map == null) return true;
            try
            {
                __state = table.Push(map);
#if RIMEXODUS_DEV_PROBES
                WrMultiMapProbe.OnFreiflaecheBaum(map);
#endif
            }
            catch (Exception error)
            {
                __state = StateTable.DisabledState;
                WrNativeFixLogError("BaumGeaendert prefix", error);
            }
            return true;
        }

        private static bool DachPrefix(RoofGrid __0, out int __state)
        {
            __state = StateTable.DisabledState;
            if (!WrNativeFix.Enabled || table == null) return true;
            if (!GetRoofMap(__0, out var map))
            {
                // 取不到 map：保守把所有图标脏（原方法会改根静态 state）。
                __state = StateTable.MarkAllDirtyState;
                return true;
            }
            try
            {
                __state = table.Push(map);
#if RIMEXODUS_DEV_PROBES
                WrMultiMapProbe.OnFreiflaecheDach(map);
#endif
            }
            catch (Exception error)
            {
                __state = StateTable.DisabledState;
                WrNativeFixLogError("DachGeaendert prefix", error);
            }
            return true;
        }

        private static bool TraufePrefix(Building __0, out int __state)
        {
            __state = StateTable.DisabledState;
            if (!WrNativeFix.Enabled || table == null) return true;
            var map = __0?.Map;
            if (map == null)
            {
                __state = StateTable.MarkAllDirtyState;
                return true;
            }
            try
            {
                __state = table.Push(map);
#if RIMEXODUS_DEV_PROBES
                WrMultiMapProbe.OnFreiflaecheTraufe(map);
#endif
            }
            catch (Exception error)
            {
                __state = StateTable.DisabledState;
                WrNativeFixLogError("TraufeGeaendert prefix", error);
            }
            return true;
        }

        private static void BergeSetzenPrefix(bool __0, out bool __state)
        {
            __state = false;
            if (!WrNativeFix.Enabled || table == null || bergeRef == null) return;
            try { __state = bergeRef(); }
            catch { }
        }

        private static void BergeSetzenPostfix(bool __0, bool __state)
        {
            if (!WrNativeFix.Enabled || table == null) return;
            if (__state == __0) return;
            try
            {
                table.MarkAllDirty("veraendert", "naechste");
#if RIMEXODUS_DEV_PROBES
                WrMultiMapProbe.OnFreiflaecheBergeChanged(__0);
#endif
            }
            catch (Exception error)
            {
                WrNativeFixLogError("BergeSetzen postfix", error);
            }
        }

        private static Exception Finalizer(Exception __exception, int __state)
        {
            if (__state > 0 && table != null)
            {
                try { table.Pop(); }
                catch (Exception error) { WrNativeFixLogError("finalizer", error); }
            }
            return __exception;
        }

        private static Exception DirtyFinalizer(Exception __exception, int __state)
        {
            if (table != null)
            {
                try
                {
                    if (__state == StateTable.MarkAllDirtyState) table.MarkAllDirty("veraendert", "naechste");
                    else if (__state > 0) table.Pop();
                }
                catch (Exception error) { WrNativeFixLogError("dirty finalizer", error); }
            }
            return __exception;
        }

        private static void VergessenPostfix()
        {
            if (table == null) return;
            try
            {
                table.ReleaseAll();
#if RIMEXODUS_DEV_PROBES
                WrMultiMapProbe.OnFreiflaecheVergessen();
#endif
            }
            catch (Exception error)
            {
                WrNativeFixLogError("Vergessen postfix", error);
            }
        }

        private static void WrNativeFixLogError(string where, Exception error)
        {
            Log.Warning("[RimExodus.Compat] WR Freiflaeche " + where + " failed: " + error.Message);
        }

        // ---- 状态清理：销毁该图所有 Mask/Netz Mesh ----
        private static void DisposeState(object[] state)
        {
            if (state == null) return;
            DestroyMeshDictionary(table?.Get(state, "netze"));
            var names = new[] { "trockenNetze", "nassNetze", "obenNetze", "kronenObenNetze" };
            for (var i = 0; i < names.Length; i++)
            {
                var netze = table?.Get(state, names[i]);
                if (netze == null) continue;
                try
                {
                    if (netzeJeField != null)
                    {
                        var je = netzeJeField.GetValue(netze);
                        DestroyMeshDictionary(je);
                        if (je is IDictionary dict) dict.Clear();
                    }
                    if (netzeStandField != null) netzeStandField.SetValue(netze, -1);
                }
                catch { }
            }
        }

        private static void DestroyMeshDictionary(object dictObj)
        {
            if (dictObj is IDictionary dict)
            {
                try
                {
                    var keys = new List<object>();
                    foreach (var key in dict.Keys) keys.Add(key);
                    for (var i = 0; i < keys.Count; i++)
                    {
                        if (dict[keys[i]] is Mesh mesh && mesh != null)
                        {
                            try { UnityEngine.Object.Destroy(mesh); }
                            catch { }
                        }
                    }
                    dict.Clear();
                }
                catch { }
            }
        }
    }
}
