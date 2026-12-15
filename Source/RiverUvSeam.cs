using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// 把 Living Waters 的河/湖面 UV 也改成世界坐标（消除地图接缝处的纹理跳变）。
    ///
    /// LW 的 <c>SectionLayer_Rivers</c> 和 Waves 是同一个毛病：`Build(...)` 传的 UV 委托
    /// 全部按**地图本地坐标**算——`(x,z) => new Vector3(x/40, z/40)`、`LakeUv(wind,x,z,...)`、
    /// `FlowUv(field,x,z,...)` 等，接缝处纹理跳变。
    ///
    /// 做法（不改 LW 源码）：
    ///   - 在 <c>SectionLayer_Rivers.Regenerate</c> 前后设置/清除共享的
    ///     <see cref="WaveSeamContext"/>（世界原点 = RimExodus 的 tileOrigin）；
    ///   - LW 的 UV 都是 <c>(float x, float z) =&gt; Vector3</c> 的编译器 lambda（在
    ///     <c>SectionLayer_Rivers</c> 的嵌套编译器类型里），手动 Harmony 给这些 lambda 挂
    ///     Prefix，把 x,z 平移到世界坐标——因为它们内部再做 /40、/9、加偏移，所以平移输入
    ///     等价于“世界坐标 UV”，不需要知道每个层的缩放。
    ///
    /// 注意：
    ///   - LW 不存在时 TryPatch 直接返回（本包不依赖 LW）；
    ///   - LW 若在本包之后加载，PatchAll 时拿不到类型——legacy 桥接（WaveLayerBridge.Collect）每帧会再试一次
    ///     （幂等）；native 邻图渲染下桥接不可达，此重试不会触发（已知限制，确保 Waves 在 LW 之后加载）；
    ///   - <c>FloodVertex</c> 里的内联 UV（洪水/积水层，与 Body/Silt 同一个子网格）没有被改，
    ///     洪水格在接缝处仍可能有轻微跳变（临时层，先接受）；
    ///   - 部分湖泊层使用 `RiverMaterials.WindDirectionFor(map)` 的**每图风向**，风向不同时
    ///     纹理本身就不一致，世界坐标 UV 也救不了（待观察）。
    /// </summary>
    internal static class RiverUvSeam
    {
        private static bool patched;
        private static int lastLookupFrame = -100000;
        private static int patchedLambdaCount;
        private static bool failedLogged;

        private static readonly AccessTools.FieldRef<SectionLayer, Section> SectionRef =
            AccessTools.FieldRefAccess<SectionLayer, Section>("section");

        internal static void TryPatch(Harmony harmony)
        {
            if (patched || harmony == null) return;
            // LW 不存在/尚未加载时不要每帧扫程序集；5 秒后再试。
            if (Time.frameCount - lastLookupFrame < 300) return;
            lastLookupFrame = Time.frameCount;

            Type riversType = null;
            try { riversType = AccessTools.TypeByName("RimWorldRivers.SectionLayer_Rivers"); }
            catch { }
            if (riversType == null) return;

            try
            {
                var regen = AccessTools.Method(riversType, "Regenerate", Type.EmptyTypes);
                if (regen != null)
                {
                    harmony.Patch(regen,
                        prefix: new HarmonyMethod(typeof(RiverUvSeam), nameof(RegenPrefix)),
                        postfix: new HarmonyMethod(typeof(RiverUvSeam), nameof(RegenPostfix)));
                }

                var lambdas = FindUvLambdas(riversType);
                for (var i = 0; i < lambdas.Count; i++)
                {
                    try { harmony.Patch(lambdas[i], prefix: new HarmonyMethod(typeof(RiverUvSeam), nameof(UvPrefix))); }
                    catch (Exception error)
                    {
                        if (!failedLogged) { failedLogged = true; Log.Warning("[RimExodus.Compat] river UV lambda patch failed: " + error.Message); }
                    }
                }

                patchedLambdaCount = lambdas.Count;
                patched = true;
                if (lambdas.Count == 0)
                    Log.Warning("[RimExodus.Compat] river UV seam: Regenerate patched but 0 UV lambdas found (Living Waters layout changed?).");
                else
                    Log.Message("[RimExodus.Compat] river UV seam: patched Regenerate + " + lambdas.Count + " UV lambdas.");
            }
            catch (Exception error)
            {
                if (!failedLogged) { failedLogged = true; Log.Warning("[RimExodus.Compat] river UV seam patch failed: " + error.Message); }
            }
        }

        // ---- Harmony 目标（按名字绑定，由 TryPatch 手动挂） ----

        private static void RegenPrefix(SectionLayer __instance)
        {
            try
            {
                var section = SectionRef(__instance);
                WaveSeamContext.Begin(section != null ? section.map : null);
            }
            catch { WaveSeamContext.End(); }
        }

        private static void RegenPostfix()
        {
            WaveSeamContext.End();
        }

        private static void UvPrefix(ref float __0, ref float __1)
        {
            if (!WaveSeamContext.Active) return;
            __0 += WaveSeamContext.OriginX;
            __1 += WaveSeamContext.OriginZ;
        }

        // ---- 找 UV lambda：SectionLayer_Rivers 嵌套编译器类型里的 (float,float) -> Vector3 ----

        private static List<MethodBase> FindUvLambdas(Type riversType)
        {
            var result = new List<MethodBase>();
            try
            {
                var nested = riversType.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic);
                for (var i = 0; i < nested.Length; i++) CollectLambdas(nested[i], result);
            }
            catch (Exception error)
            {
                if (!failedLogged) { failedLogged = true; Log.Warning("[RimExodus.Compat] river UV lambda scan failed: " + error.Message); }
            }
            return result;
        }

        private static void CollectLambdas(Type type, List<MethodBase> result)
        {
            // 委托类型（UvAt）的 Invoke 方法签名相同但不是 lambda，Harmony 打不上（会 Stack underflow）。
            if (typeof(Delegate).IsAssignableFrom(type)) return;

            var methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic |
                                          BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
            for (var i = 0; i < methods.Length; i++)
            {
                var method = methods[i];
                if (method.ReturnType != typeof(Vector3)) continue;
                var parameters = method.GetParameters();
                if (parameters.Length != 2) continue;
                if (parameters[0].ParameterType != typeof(float) || parameters[1].ParameterType != typeof(float)) continue;
                result.Add(method);
            }

            var nested = type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic);
            for (var i = 0; i < nested.Length; i++) CollectLambdas(nested[i], result);
        }
    }
}
