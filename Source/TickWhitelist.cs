using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// 降频地图的 tick 白名单。
    ///
    /// RimExodus 有两条降频路径：
    ///   ① 主 mod（无 framework 后端）：<c>SeamlessTickThrottle</c> 把 MapPre/PostTick 按相位跳过；
    ///   ② RimExodus.Maps 框架后端：<c>MapPreTickPatch / MapPostTickPatch</c> 用
    ///      <c>MapTickRates.AllowsMap</c> 门控（用户滑条"降频地图 tick 比例"就是它）。
    ///
    /// 无论哪条，只要这一 tick 被跳过，天气/温度/积雪/结冰就慢 N 倍。本类在
    /// MapPreTick / MapPostTick 上挂 Postfix（prefix 返回 false 跳过原方法时 postfix 仍执行），
    /// 当这一 tick 确实被降频跳过（且图不是休眠/0% 凝固）时，只补跑白名单子系统：
    ///   PreTick : 风 + 温度（结冰/融雪依赖温度）
    ///   PostTick: WeatherManagerTick + WeatherDeciderTick（降雪/融雪/天气推进）
    ///             + 水面结冰组件（MapComponent 名字含 Vereisung / Freeze / Eis / Ice）
    /// 其余图级系统（powerNet/野生生成/事件）仍按降频节奏走。
    /// </summary>
    internal static class TickWhitelist
    {
        // ---- 主 mod 路径 ----
        private static MethodInfo isThrottledMethod;
        private static MethodInfo mapSimulatesMethod;
        private static MethodInfo isDormantMethod;

        // ---- framework 路径 ----
        private static PropertyInfo runtimeCurrentProperty;
        private static FieldInfo tickRatesField;
        private static MethodInfo ratesContainsMethod;
        private static MethodInfo ratesAllowsMapMethod;
        private static MethodInfo ratesIsStoppedMethod;

        private static readonly string[] WaterComponentTokens =
        {
            "Vereisung", "Freeze", "Freezing", "Eisdecke", "IceSheet", "IceFormation"
        };

        private static bool errorLogged;
        private static int tickedWeather;
        private static int tickedWater;

        internal static bool Available =>
            (isThrottledMethod != null && mapSimulatesMethod != null)
            || (tickRatesField != null && ratesAllowsMapMethod != null);

        static TickWhitelist()
        {
            try
            {
                var throttleType = AccessTools.TypeByName("RimExodus.SeamlessTickThrottle");
                if (throttleType != null)
                {
                    isThrottledMethod = AccessTools.Method(throttleType, "IsThrottled", new[] { typeof(Map) });
                    mapSimulatesMethod = AccessTools.Method(throttleType, "MapSimulatesThisTick", new[] { typeof(Map) });
                }
                var dormancy = AccessTools.TypeByName("RimExodus.SeamlessDormancyManager");
                if (dormancy != null) isDormantMethod = AccessTools.Method(dormancy, "IsDormant", new[] { typeof(Map) });
            }
            catch (Exception error) { Log.Warning("[RimExodus.Compat] throttle lookup failed: " + error.Message); }

            try
            {
                var runtimeType = AccessTools.TypeByName("RimExodus.Maps.MapRuntime");
                var ratesType = AccessTools.TypeByName("RimExodus.Maps.MapTickRates");
                if (runtimeType != null && ratesType != null)
                {
                    runtimeCurrentProperty = AccessTools.Property(runtimeType, "Current");
                    tickRatesField = AccessTools.Field(runtimeType, "TickRates");
                    ratesContainsMethod = AccessTools.Method(ratesType, "Contains", new[] { typeof(Map) });
                    ratesAllowsMapMethod = AccessTools.Method(ratesType, "AllowsMap", new[] { typeof(Map), typeof(bool) });
                    ratesIsStoppedMethod = AccessTools.Method(ratesType, "IsStopped", new[] { typeof(Map) });
                }
            }
            catch (Exception error) { Log.Warning("[RimExodus.Compat] framework tick-rate lookup failed: " + error.Message); }

            if (Available)
                Log.Message("[RimExodus.Compat] tick whitelist ready (weather=" + WavesCompatMod.Settings.whitelistWeather
                    + " water=" + WavesCompatMod.Settings.whitelistWater
                    + " framework=" + (tickRatesField != null) + ").");
            else
                Log.Warning("[RimExodus.Compat] tick whitelist unavailable: no RimExodus throttle found.");
        }

        /// <summary>这一 tick 该图的 MapPre/PostTick 是否被降频跳过、且该图符合白名单条件。preTick 决定查哪个机会位。</summary>
        internal static bool ShouldRun(Map map, bool preTick)
        {
            if (map == null || map.Disposed) return false;
            var settings = WavesCompatMod.Settings;
            if (settings == null || (!settings.whitelistWeather && !settings.whitelistWater)) return false;
            if (!Available) return false;

            try
            {
                if (isDormantMethod != null && (bool)isDormantMethod.Invoke(null, new object[] { map })) return false;

                // framework 路径（用户滑条"降频地图 tick 比例"实际走这条）
                if (tickRatesField != null && ratesAllowsMapMethod != null)
                {
                    var runtime = runtimeCurrentProperty != null ? runtimeCurrentProperty.GetValue(null) : null;
                    var rates = runtime != null ? tickRatesField.GetValue(runtime) : null;
                    if (rates != null)
                    {
                        var contains = ratesContainsMethod == null || (bool)ratesContainsMethod.Invoke(rates, new object[] { map });
                        if (contains)
                        {
                            if (ratesIsStoppedMethod != null && (bool)ratesIsStoppedMethod.Invoke(rates, new object[] { map })) return false; // 0% 凝固尊重原意
                            var allows = (bool)ratesAllowsMapMethod.Invoke(rates, new object[] { map, preTick });
                            return !allows;
                        }
                    }
                }

                // 主 mod 路径
                if (isThrottledMethod != null && mapSimulatesMethod != null)
                {
                    if (!(bool)isThrottledMethod.Invoke(null, new object[] { map })) return false;
                    if ((bool)mapSimulatesMethod.Invoke(null, new object[] { map })) return false; // 这一 tick 原版跑了
                    return true;
                }

                return false;
            }
            catch (Exception error)
            {
                if (!errorLogged) { errorLogged = true; Log.Warning("[RimExodus.Compat] tick whitelist predicate failed: " + error); }
                return false;
            }
        }

        internal static void TickPre(Map map)
        {
            var settings = WavesCompatMod.Settings;
            if (settings == null || !settings.whitelistWeather) return;
            try
            {
                map.windManager.WindManagerTick();
                map.mapTemperature.MapTemperatureTick();
            }
            catch (Exception error)
            {
                if (!errorLogged) { errorLogged = true; Log.Warning("[RimExodus.Compat] weather pre-tick failed: " + error); }
            }
        }

        internal static void TickPost(Map map)
        {
            var settings = WavesCompatMod.Settings;
            if (settings == null) return;

            if (settings.whitelistWeather)
            {
                try
                {
                    map.weatherManager.WeatherManagerTick();
                    map.weatherDecider.WeatherDeciderTick();
                    // 降雪 / 融雪真正的落点：SteadyEnvironmentEffectsTick 里按 SnowRate / 温度逐格 AddDepth。
                    // 不补这一条，天气 tick 再快邻图雪深也不动（2026-12-02 实测 neighbourMaxDepth 恒 0 的原因）。
                    if (map.steadyEnvironmentEffects != null) map.steadyEnvironmentEffects.SteadyEnvironmentEffectsTick();
                    tickedWeather++;
                }
                catch (Exception error)
                {
                    if (!errorLogged) { errorLogged = true; Log.Warning("[RimExodus.Compat] weather tick failed: " + error); }
                }
            }

            if (settings.whitelistWater)
                TickWaterComponents(map);

            if (settings.debugLog && Time.frameCount % 600 == 0)
                Log.Warning("[RimExodus.Compat] tick whitelist: map=" + map.uniqueID + " weatherTicks=" + tickedWeather + " waterTicks=" + tickedWater);
        }

        private static void TickWaterComponents(Map map)
        {
            var components = map.components;
            if (components == null) return;
            for (var i = 0; i < components.Count; i++)
            {
                var component = components[i];
                if (component == null) continue;
                if (!IsWaterComponent(component.GetType())) continue;
                try
                {
                    component.MapComponentTick();
                    tickedWater++;
                }
                catch (Exception error)
                {
                    if (!errorLogged) { errorLogged = true; Log.Warning("[RimExodus.Compat] water component tick failed: " + error); }
                }
            }
        }

        private static bool IsWaterComponent(Type type)
        {
            var name = type.FullName ?? type.Name;
            for (var i = 0; i < WaterComponentTokens.Length; i++)
                if (name.IndexOf(WaterComponentTokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            return false;
        }
    }

    [HarmonyPatch(typeof(Map), nameof(Map.MapPreTick))]
    internal static class Patch_Map_MapPreTick_TickWhitelist
    {
        private static void Postfix(Map __instance)
        {
            try
            {
                if (TickWhitelist.ShouldRun(__instance, true)) TickWhitelist.TickPre(__instance);
            }
            catch (Exception error)
            {
                Log.ErrorOnce("[RimExodus.Compat] whitelist pre-tick failed: " + error, 0x5EA0BE10);
            }
        }
    }

    [HarmonyPatch(typeof(Map), nameof(Map.MapPostTick))]
    internal static class Patch_Map_MapPostTick_TickWhitelist
    {
        private static void Postfix(Map __instance)
        {
            try
            {
                if (TickWhitelist.ShouldRun(__instance, false)) TickWhitelist.TickPost(__instance);
            }
            catch (Exception error)
            {
                Log.ErrorOnce("[RimExodus.Compat] whitelist post-tick failed: " + error, 0x5EA0BE11);
            }
        }
    }
}
