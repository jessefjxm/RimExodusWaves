using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// 消除 Waves 在地图接缝处的“白线”。
    ///
    /// 原因（反编译确认）：<c>SectionLayer_Waves</c> 生成浪面网格时，UV 直接用**地图本地坐标**
    /// ——<c>BodyUv(x,z) = (x/40, z/40)</c>、<c>ShoreUv</c>、<c>LaceUv</c> 等 13 个函数都是如此。
    /// 相邻两张地图的本地原点不同，于是同一世界位置在两边的纹理坐标差了一个地图偏移，
    /// 浪纹/泡沫在接缝处**跳变**，看起来就是一条细白线（用户 2026-12-02 截图）。
    /// 材质 <c>WaveMaterials.*</c> 是静态单例、滚动偏移按全局时钟更新，所以只有 UV 是每图独立的。
    ///
    /// 修法：把这些 UV 函数在“建网格”期间整体平移到**世界坐标**（本地 + 该图的世界原点），
    /// 两张地图在接缝处就采样同一世界坐标 → 纹理连续。世界原点用
    /// <c>RimExodus.SeamlessMapData.TileOrigin(map)</c>（内部方法，反射；没有该父物件时为 0）。
    ///
    /// 只在 <c>SectionLayer_Waves.Regenerate</c> 前后设置/清除上下文；几何体顶点仍是本地坐标，
    /// 只是 UV 计算被平移，不影响别的层。设置项「波浪 UV 世界坐标」可关掉做 A/B。
    /// </summary>
    internal static class WaveSeamContext
    {
        [ThreadStatic] private static bool active;
        [ThreadStatic] private static float originX;
        [ThreadStatic] private static float originZ;

        private static Type mapDataType;
        private static MethodInfo tileOriginMethod;
        private static bool lookupLogged;

        internal static bool Active => active;
        internal static float OriginX => originX;
        internal static float OriginZ => originZ;

        static WaveSeamContext()
        {
            try
            {
                mapDataType = AccessTools.TypeByName("RimExodus.SeamlessMapData");
                if (mapDataType != null)
                    tileOriginMethod = AccessTools.Method(mapDataType, "TileOrigin", new[] { typeof(Map) });
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] wave UV seam: TileOrigin lookup failed: " + error.Message);
            }

            if (tileOriginMethod == null && !lookupLogged)
            {
                lookupLogged = true;
                Log.Warning("[RimExodus.Compat] wave UV seam: RimExodus.SeamlessMapData.TileOrigin not found; wave UVs stay map-local.");
            }
        }

        internal static void Begin(Map map)
        {
            active = false;
            if (map == null || tileOriginMethod == null) return;
            var settings = WavesCompatMod.Settings;
            if (settings != null && !settings.worldSpaceWaveUv) return;

            try
            {
                var origin = (Vector2)tileOriginMethod.Invoke(null, new object[] { map });
                if (Mathf.Abs(origin.x) < 0.001f && Mathf.Abs(origin.y) < 0.001f) return;
                originX = origin.x;
                originZ = origin.y;
                active = true;
                BeginCount++;
            }
            catch (Exception error)
            {
                if (!lookupLogged)
                {
                    lookupLogged = true;
                    Log.Warning("[RimExodus.Compat] wave UV seam: TileOrigin invoke failed: " + error.Message);
                }
            }
        }

        internal static void End()
        {
            active = false;
        }

        internal static int BeginCount;

        /// <summary>诊断用：读某图的 tileOrigin（找不到返回 null）。</summary>
        internal static Vector2? OriginOf(Map map)
        {
            if (map == null || tileOriginMethod == null) return null;
            try { return (Vector2)tileOriginMethod.Invoke(null, new object[] { map }); }
            catch { return null; }
        }
    }

    /// <summary>
    /// 手动安装 Waves 相关的 UV 补丁（仅当 Waves 类型存在时由 WavesCompatMod 调用）。
    /// 不能用 [HarmonyPatch(typeof(SectionLayer_Waves), ...)]：Waves 是可选的，PatchAll 扫描属性时
    /// 解析不到 Waves 类型会直接抛异常。
    /// </summary>
    internal static class WaveUvSeam
    {
        internal static void Install(Harmony harmony, Type wavesType)
        {
            if (harmony == null || wavesType == null) return;
            Patch_Waves_Regenerate_WorldUv.Install(harmony, wavesType);
            Patch_Waves_Uv_WorldSpace.Install(harmony, wavesType);
        }
    }

    internal static class Patch_Waves_Regenerate_WorldUv
    {
        private static readonly AccessTools.FieldRef<SectionLayer, Section> SectionRef =
            AccessTools.FieldRefAccess<SectionLayer, Section>("section");

        internal static void Install(Harmony harmony, Type wavesType)
        {
            try
            {
                var target = AccessTools.Method(wavesType, "Regenerate");
                if (target == null) return;
                harmony.Patch(target,
                    prefix: new HarmonyMethod(AccessTools.Method(typeof(Patch_Waves_Regenerate_WorldUv), nameof(Prefix))),
                    postfix: new HarmonyMethod(AccessTools.Method(typeof(Patch_Waves_Regenerate_WorldUv), nameof(Postfix))));
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] wave UV seam: Regenerate patch failed: " + error.Message);
            }
        }

        private static void Prefix(SectionLayer __instance)
        {
            try
            {
                var section = SectionRef(__instance);
                WaveSeamContext.Begin(section != null ? section.map : null);
            }
            catch
            {
                WaveSeamContext.End();
            }
        }

        private static void Postfix()
        {
            WaveSeamContext.End();
        }
    }

    /// <summary>把 13 个私有静态 UV 函数（float x, float z, float distance → Vector3）改成世界坐标。</summary>
    internal static class Patch_Waves_Uv_WorldSpace
    {
        private static readonly string[] UvMethodNames =
        {
            "ShoreUv", "ShoreTurnedUv", "LaceUv", "BodyUv", "LaceTurnedUv",
            "WebOneUv", "WebTwoUv", "BandUv",
            "DotsOneUv", "DotsTwoUv", "DotsThreeUv",
            "SwashUv", "SwashTurnedUv"
        };

        internal static void Install(Harmony harmony, Type wavesType)
        {
            var found = 0;
            var prefix = new HarmonyMethod(AccessTools.Method(typeof(Patch_Waves_Uv_WorldSpace), nameof(Prefix)));
            for (var i = 0; i < UvMethodNames.Length; i++)
            {
                MethodInfo method = null;
                try { method = AccessTools.Method(wavesType, UvMethodNames[i], new[] { typeof(float), typeof(float), typeof(float) }); }
                catch { }
                if (method == null) continue;
                found++;
                try { harmony.Patch(method, prefix: prefix); }
                catch (Exception error) { Log.Warning("[RimExodus.Compat] wave UV seam: patch " + UvMethodNames[i] + " failed: " + error.Message); }
            }
            Log.Warning("[RimExodus.Compat] wave UV seam: patched " + found + "/" + UvMethodNames.Length + " UV functions.");
        }

        private static void Prefix(ref float x, ref float z)
        {
            if (!WaveSeamContext.Active) return;
            x += WaveSeamContext.OriginX;
            z += WaveSeamContext.OriginZ;
        }
    }
}
