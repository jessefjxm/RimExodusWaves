using System.Collections.Generic;
using HarmonyLib;
using RimExodus;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// 让「空洞地形」（`RimExodus_Void` 这类 `dontRender` 地形）不再画那块 `MatBases.ShadowMask` 占位暗影。
    ///
    /// 【现象（用户 2026-12-05 第三次报）】六边形裁切边界上总有 1–2 格「浪被压住」的暗带：原版
    /// `SectionLayer_Terrain.Regenerate` 会给每个 `dontRender` 格提交一块半透明近黑的 `MatBases.ShadowMask`，
    /// 而那一格其实已经被主 mod 的视野补画填成了海水、浪层也画上去了（或邻图在下面画了水），
    /// 这块暗影就压在两者之上，看起来像"浪的贴图被盖掉 + 一条暗边"。
    ///
    /// 【做法】`SectionLayer_Terrain.Regenerate` 之后，把材质属于「空洞地形」的子网格整块禁用。
    /// 只处理无缝地块图（`MapParent_SeamlessTile`）；原生图/派系基地不碰。
    ///
    /// 【与 Borderless 的关系（2026-12-15 校正）】Borderless 里有个同名的 `Patch_HideHoleShadow`，但默认关
    /// （hideHoleShadow=false），且只处理 `MapParent_SeamlessTile`（家园图是原生 MapParent，会漏）。
    /// 用户现网配置持久化 `hideVoidShadow=True`，本包这一份是当前唯一生效 owner，暂不让位/不删除；
    /// 不要再按旧注释以为用户没装 Borderless。
    /// </summary>
    internal static class VoidShadowHide
    {
        private static readonly AccessTools.FieldRef<MapDrawLayer, Map> mapRef =
            AccessTools.FieldRefAccess<MapDrawLayer, Map>("map");

        private static readonly HashSet<Material> holeMaterials = new HashSet<Material>();
        private static bool probeLogged;
        private static bool broken;

        internal static bool Active
        {
            get
            {
                if (WavesCompatMod.Settings == null) return true;
                return WavesCompatMod.Settings.hideVoidShadow;
            }
        }

        internal static void Install(Harmony harmony)
        {
            try
            {
                // 不再"检测到 Borderless 的同名补丁就让位"：Borderless 的那一份默认是关的
                // （hideHoleShadow=false），让位的结果是两边都不画、暗带照旧（2026-12-05 实测）。
                // 两份同时生效也无害——都只把同一批子网格的 disabled 置 true。
                var target = AccessTools.Method(typeof(SectionLayer_Terrain), nameof(SectionLayer_Terrain.Regenerate));
                if (target == null)
                {
                    Log.Warning("[RimExodus.Compat] SectionLayer_Terrain.Regenerate not found; void shadow hide off.");
                    return;
                }

                harmony.Patch(target, postfix: new HarmonyMethod(AccessTools.Method(typeof(VoidShadowHide), nameof(Postfix))));
                Log.Warning("[RimExodus.Compat] void shadow hide bound.");
            }
            catch (System.Exception error)
            {
                Log.Warning("[RimExodus.Compat] void shadow hide binding failed: " + error.Message);
            }
        }

        private static void Postfix(SectionLayer_Terrain __instance)
        {
            if (broken || !Active) return;
            try
            {
                var subMeshes = __instance?.subMeshes;
                if (subMeshes == null || subMeshes.Count == 0) return;
                var map = mapRef(__instance);
                // 家园图是原生 MapParent（不是 MapParent_SeamlessTile），所以不能用 parent 类型判断，
                // 否则玩家自己殖民地这一圈裁切带永远不生效（2026-12-05 实测：用户截图就是家园图）。
                if (!IsSeamlessMap(map)) return;

                EnsureMaterials();
                var killed = 0;
                for (var i = 0; i < subMeshes.Count; i++)
                {
                    var subMesh = subMeshes[i];
                    if (subMesh?.material == null || subMesh.disabled) continue;
                    if (!holeMaterials.Contains(subMesh.material)) continue;
                    subMesh.disabled = true;
                    killed++;
                }

                if (killed > 0 && !probeLogged && WavesCompatMod.Settings != null && WavesCompatMod.Settings.debugLog)
                {
                    probeLogged = true;
                    Log.Warning("[RimExodus.Compat] void shadow hide: disabled=" + killed + "/" + subMeshes.Count
                                + " map=" + map.uniqueID);
                }
            }
            catch (System.Exception error)
            {
                broken = true;
                Log.WarningOnce("[RimExodus.Compat] void shadow hide disabled: " + error, 0x0B0D5B01);
            }
        }

        private static bool IsSeamlessMap(Map map)
        {
            if (map == null || map.Disposed) return false;
            if (map.Parent is MapParent_SeamlessTile) return true;
            try { return map.GetComponent<SeamlessTileManager>() != null; }
            catch { return false; }
        }

        /// <summary>所有 `dontRender` 地形的绘制材质，外加原版给它们用的 ShadowMask 占位材质。</summary>
        private static void EnsureMaterials()
        {
            if (holeMaterials.Count > 0) return;
            foreach (var terrainDef in DefDatabase<TerrainDef>.AllDefsListForReading)
            {
                if (terrainDef == null || !terrainDef.dontRender) continue;
                if (terrainDef.DrawMatSingle != null) holeMaterials.Add(terrainDef.DrawMatSingle);
                if (terrainDef.DrawMatPolluted != null) holeMaterials.Add(terrainDef.DrawMatPolluted);
            }

            if (MatBases.ShadowMask != null) holeMaterials.Add(MatBases.ShadowMask);
        }
    }
}
