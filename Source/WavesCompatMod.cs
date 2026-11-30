using System;
using HarmonyLib;
using RimWorldWaves;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// RimExodus × RimWorld: Waves 兼容层（附属 mod）。
    ///
    /// 解决的问题：
    ///   RimExodus 把邻图作为“背景层”合成——只收集 Terrain / ThingsGeneral / LightingOverlay / FogOfWar
    ///   四层（见主 mod 的 SeamlessTileRenderer.CollectNeighborLayers）。Waves 的 SectionLayer_Waves
    ///   不在白名单里，于是波浪只画当前地图，地图边界处一刀切。
    ///
    /// 本包做三件事（全部在本包内，不改 RimExodus / Waves 的任何文件）：
    ///   ① 在邻图合成里补收 SectionLayer_Waves 的 submesh（带邻图平移矩阵），波浪跟着邻图地形一起出现在界外；
    ///   ② 通过 Waves 官方 API WavesApi.AddShoreBeyondMap 告诉 Waves“图外那片海也是海”，
    ///      让岸线/强度/浪行距离在边界外取得邻图的真实值（而不是默认的“干燥陆地”）；
    ///   ③ 邻图波浪层跟随 Waves 自己的重建节奏（fieldVersion / Dirty / TakeRebuild 同款节流）。
    /// </summary>
    public class WavesCompatMod : Mod
    {
        internal const string HarmonyId = "RimExodus.WavesCompat";

        internal static WavesCompatSettings Settings;

        private static bool shoreRegistered;

        public WavesCompatMod(ModContentPack content) : base(content)
        {
            Settings = GetSettings<WavesCompatSettings>();
            new Harmony(HarmonyId).PatchAll(System.Reflection.Assembly.GetExecutingAssembly());
            RegisterShoreBeyond();
            Log.Message("[RimExodus.Waves] loaded. drawNeighborWaves=" + Settings.drawNeighborWaves
                + " shoreBeyond=" + Settings.shoreBeyond
                + " wavesApi=" + SafeApiVersion());
        }

        public override string SettingsCategory() => "RimExodus × Waves";

        public override void DoSettingsWindowContents(UnityEngine.Rect inRect)
        {
            var listing = new Listing_Standard();
            listing.Begin(inRect);
            listing.CheckboxLabeled("RimExodusWaves_DrawNeighborWaves".Translate(), ref Settings.drawNeighborWaves,
                "RimExodusWaves_DrawNeighborWavesTip".Translate());
            listing.CheckboxLabeled("RimExodusWaves_ShoreBeyond".Translate(), ref Settings.shoreBeyond,
                "RimExodusWaves_ShoreBeyondTip".Translate());
            listing.CheckboxLabeled("RimExodusWaves_DebugLog".Translate(), ref Settings.debugLog,
                "RimExodusWaves_DebugLogTip".Translate());
            listing.End();
        }

        public override void WriteSettings()
        {
            base.WriteSettings();
            if (Settings.shoreBeyond) RegisterShoreBeyond();
        }

        internal static void RegisterShoreBeyond()
        {
            if (shoreRegistered) return;
            try
            {
                if (WavesApi.Version < 4)
                {
                    Log.Warning("[RimExodus.Waves] WavesApi v" + WavesApi.Version
                        + " has no AddShoreBeyondMap (needs 1.5.0+/API 4); shore beyond the map is off.");
                    return;
                }
                WavesApi.AddShoreBeyondMap(ShoreBeyond.Ask);
                shoreRegistered = true;
                Log.Message("[RimExodus.Waves] shore-beyond provider registered (WavesApi v" + WavesApi.Version + ").");
            }
            catch (Exception error)
            {
                Log.Error("[RimExodus.Waves] failed to register the shore-beyond provider: " + error);
            }
        }

        private static string SafeApiVersion()
        {
            try { return WavesApi.Version.ToString(); }
            catch { return "?"; }
        }
    }

    public class WavesCompatSettings : ModSettings
    {
        public bool drawNeighborWaves = true;
        public bool shoreBeyond = true;
        public bool debugLog = false;

        public override void ExposeData()
        {
            Scribe_Values.Look(ref drawNeighborWaves, "drawNeighborWaves", true);
            Scribe_Values.Look(ref shoreBeyond, "shoreBeyond", true);
            Scribe_Values.Look(ref debugLog, "debugLog", false);
            base.ExposeData();
        }
    }
}
