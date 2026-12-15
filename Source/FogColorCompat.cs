using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// FogColorChanger（Dynamic Fog Color）性能热修，2026-12-15 由独立 local.FogColorChangerHotfix 并入
    /// RimExodus.WavesCompat（统一外部模组兼容承载；Harmony owner 仍为 RimExodus.WavesCompat）。
    ///
    /// 根因：REF native 邻图渲染把每张可见图的 Map.MapUpdate 包进 MapRenderScope，scope 内
    /// Find.CurrentMap 被改成当前正在渲染的图；FogColorChanger 的 SkyManagerUpdate Postfix 用
    /// ___map == Find.CurrentMap 判定，于是最多 5 张可见图每帧都调用 LocalRockFog.Update。LocalRockFog
    /// 用单个静态 lastMap 做“换图”判定，多图交替时每次都判为换图 → 清材质缓存 + 全图扫描（~25ms/帧）。
    ///
    /// 做法：Harmony Priority.First Prefix 挂在 FogColorChanger.LocalRockFog.Update(Map) 与 Invalidate() 上：
    ///   - 仅当设置 fogColorHotfix=true 且 RE native 邻图渲染 active 时生效（legacy 零行为）；
    ///   - 每张图首次（自上次 Invalidate 以来）被 Update 调用时记入 Seen；以后再次调用时先把静态 lastMap
    ///     对齐到该图，使原方法不把“多图交替”误判为换图；原 dirty 标志（ColorsChanged/RocksChanged/
    ///     PendingCells）仍会按原逻辑触发扫描；
    ///   - InvalidatePrefix 清空 Seen，保证设置变化后新状态正常重扫；
    ///   - FogColorChanger 缺失/签名不符只 Log.WarningOnce 并置 inactive（零行为）；Prefix 内 try/catch 绝不破坏游戏。
    ///
    /// 绑定延迟到 WeatherCompatBootstrap 首次 Game.UpdatePlay；安装后 Installed=true（缺 mod 也 true，
    /// 避免 bootstrap 卡住），Bound 表示实际补丁成功。
    /// </summary>
    internal static class FogColorCompat
    {
        private const int WarnAbsentId = 8341710;
        private const int WarnTypeId = 8341711;
        private const int WarnSignatureId = 8341712;
        private const int WarnFailedId = 8341713;

        internal static bool Installed { get; private set; }
        internal static bool Bound { get; private set; }

        private static FieldInfo lastMapField;
        private static readonly HashSet<int> Seen = new HashSet<int>();

        internal static string StatusSummary()
        {
            var setting = false;
            try { setting = WavesCompatMod.Settings != null && WavesCompatMod.Settings.fogColorHotfix; }
            catch { }
            return "fogInstalled=" + Installed + " fogBound=" + Bound + " fogSetting=" + setting;
        }

        internal static void Install(Harmony harmony)
        {
            if (Installed) return;
            Installed = true;
            try
            {
                if (harmony == null)
                {
                    Bound = false;
                    Log.WarningOnce("[RimExodus.Compat] fog color compat: absent (no Harmony instance); inactive.", WarnFailedId);
                    return;
                }
                var fcc = FindFogColorChanger();
                if (fcc == null)
                {
                    Bound = false;
                    Log.WarningOnce("[RimExodus.Compat] fog color compat: absent (FogColorChanger assembly not loaded); setting="
                        + SettingText() + " native=" + NativeActive() + "; inactive.", WarnAbsentId);
                    return;
                }
                var type = fcc.GetType("FogColorChanger.LocalRockFog");
                if (type == null)
                {
                    Bound = false;
                    Log.WarningOnce("[RimExodus.Compat] fog color compat: absent (FogColorChanger.LocalRockFog not found); setting="
                        + SettingText() + " native=" + NativeActive() + "; inactive.", WarnTypeId);
                    return;
                }
                var update = AccessTools.Method(type, "Update", new[] { typeof(Map) });
                var invalidate = AccessTools.Method(type, "Invalidate", Type.EmptyTypes);
                var lastMap = AccessTools.Field(type, "lastMap");
                if (update == null || invalidate == null || lastMap == null)
                {
                    Bound = false;
                    Log.WarningOnce("[RimExodus.Compat] fog color compat: absent (LocalRockFog.Update/Invalidate/lastMap signature mismatch: update="
                        + (update != null) + " invalidate=" + (invalidate != null) + " lastMap=" + (lastMap != null)
                        + "); setting=" + SettingText() + " native=" + NativeActive() + "; inactive.", WarnSignatureId);
                    return;
                }

                lastMapField = lastMap;
                harmony.Patch(update, prefix: new HarmonyMethod(AccessTools.Method(typeof(FogColorCompat), nameof(UpdatePrefix)))
                {
                    priority = Priority.First
                });
                harmony.Patch(invalidate, prefix: new HarmonyMethod(AccessTools.Method(typeof(FogColorCompat), nameof(InvalidatePrefix)))
                {
                    priority = Priority.First
                });
                Bound = true;
                Log.Message("[RimExodus.Compat] fog color compat: bound (owner=RimExodus.WavesCompat, Priority.First); setting="
                    + SettingText() + " native=" + NativeActive());
            }
            catch (Exception error)
            {
                Bound = false;
                Log.WarningOnce("[RimExodus.Compat] fog color compat: failed to initialise; inactive: " + error.Message, WarnFailedId);
            }
        }

        private static string SettingText()
        {
            try { return WavesCompatMod.Settings != null && WavesCompatMod.Settings.fogColorHotfix ? "true" : "false"; }
            catch { return "?"; }
        }

        private static bool NativeActive()
        {
            try { return RimExodus.SeamlessNativeRendering.Enabled; }
            catch { return false; }
        }

        private static Assembly FindFogColorChanger()
        {
            try
            {
                foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (assembly == null) continue;
                    if (assembly.GetName().Name == "FogColorChanger") return assembly;
                }
            }
            catch { }
            return null;
        }

        /// <summary>
        /// Prefix on FogColorChanger.LocalRockFog.Update(Map)。用 __args 而不是参数名绑定，避免上游改参数名失效。
        /// </summary>
        internal static void UpdatePrefix(object[] __args)
        {
            try
            {
                if (!Bound || lastMapField == null) return;
                var settings = WavesCompatMod.Settings;
                if (settings == null || !settings.fogColorHotfix) return;
                if (!NativeActive()) return;
                if (__args == null || __args.Length == 0) return;
                var map = __args[0] as Map;
                if (map == null) return;
                if (Seen.Contains(map.uniqueID))
                {
                    // 该图已至少 Update 过一次：把 lastMap 预先对齐到它，原方法不会把它误判为换图。
                    lastMapField.SetValue(null, map);
                }
                else
                {
                    Seen.Add(map.uniqueID);
                }
            }
            catch
            {
                // 热修绝不能破坏游戏
            }
        }

        /// <summary>Prefix on FogColorChanger.LocalRockFog.Invalidate()；FogColorChanger 重置状态时清空 Seen。</summary>
        internal static void InvalidatePrefix()
        {
            try { Seen.Clear(); }
            catch { }
        }
    }
}
