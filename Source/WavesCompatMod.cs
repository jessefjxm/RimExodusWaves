using System;
using HarmonyLib;
using RimWorldWaves;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// RimExodus 邻图视觉兼容层（附属 mod，原名 RimExodus × Waves）。
    ///
    /// 解决的问题：
    ///   RimExodus 把邻图作为“背景层”合成——只收集 Terrain / ThingsGeneral / LightingOverlay / FogOfWar
    ///   四层（见主 mod 的 SeamlessTileRenderer.CollectNeighborLayers）。任何按地图各自维护的视觉层
    ///   （Waves 浪面、Living Waters 河流、原版积雪、Weather Reimagined 的雪/阴影……）都不在白名单里，
    ///   于是只画当前地图，地图边界处一刀切。
    ///
    /// 另外（2026-12）处理“降频地图”：RimExodus 把可见邻图降到 N% tick 后，天气/积雪/结冰这些需要
    /// 持续模拟的东西会慢 N 倍。本包给它们开一条 **tick 白名单**：被降频跳过的 tick 里，只补跑
    /// 天气、温度、风、以及水面结冰组件（见 TickWhitelist）。
    ///
    /// 每个功能一个开关，便于逐项 A/B（判断某个效果是兼容层还是原版行为）。
    /// </summary>
    public class WavesCompatMod : Mod
    {
        internal const string HarmonyId = "RimExodus.WavesCompat";

        internal static WavesCompatSettings Settings;

        /// <summary>本包的 Harmony 实例（RiverUvSeam 需要在 LW 晚加载时手动补挂）。</summary>
        internal static Harmony HarmonyInstance;

        private static bool shoreRegistered;

        public WavesCompatMod(ModContentPack content) : base(content)
        {
            Settings = GetSettings<WavesCompatSettings>();
            HarmonyInstance = new Harmony(HarmonyId);
            HarmonyInstance.PatchAll(System.Reflection.Assembly.GetExecutingAssembly());
            RiverUvSeam.TryPatch(HarmonyInstance);
            RegisterShoreBeyond();
            Log.Message("[RimExodus.Compat] loaded. waves=" + Settings.drawNeighborWaves
                + " rivers=" + Settings.drawNeighborRivers
                + " snow=" + Settings.drawNeighborSnow
                + " eaves=" + Settings.drawNeighborEaves
                + " shadows=" + Settings.drawNeighborShadows
                + " shore=" + Settings.shoreBeyond
                + " tickWeather=" + Settings.whitelistWeather
                + " tickWater=" + Settings.whitelistWater
                + " wavesApi=" + SafeApiVersion());
        }

        public override string SettingsCategory() => "RimExodus Visual Compat";

        public override void DoSettingsWindowContents(UnityEngine.Rect inRect)
        {
            var listing = new Listing_Standard();
            listing.Begin(inRect);

            listing.Label("RimExodusWaves_GroupRender".Translate());
            listing.CheckboxLabeled("RimExodusWaves_DrawNeighborWaves".Translate(), ref Settings.drawNeighborWaves,
                "RimExodusWaves_DrawNeighborWavesTip".Translate());
            listing.CheckboxLabeled("RimExodusWaves_WorldSpaceWaveUv".Translate(), ref Settings.worldSpaceWaveUv,
                "RimExodusWaves_WorldSpaceWaveUvTip".Translate());
            listing.CheckboxLabeled("RimExodusWaves_ClipWaveOverlap".Translate(), ref Settings.clipWaveOverlap,
                "RimExodusWaves_ClipWaveOverlapTip".Translate());
            listing.CheckboxLabeled("RimExodusWaves_DrawNeighborRivers".Translate(), ref Settings.drawNeighborRivers,
                "RimExodusWaves_DrawNeighborRiversTip".Translate());
            listing.CheckboxLabeled("RimExodusWaves_DrawNeighborSnow".Translate(), ref Settings.drawNeighborSnow,
                "RimExodusWaves_DrawNeighborSnowTip".Translate());
            listing.CheckboxLabeled("RimExodusWaves_DrawNeighborEaves".Translate(), ref Settings.drawNeighborEaves,
                "RimExodusWaves_DrawNeighborEavesTip".Translate());
            listing.CheckboxLabeled("RimExodusWaves_DrawNeighborShadows".Translate(), ref Settings.drawNeighborShadows,
                "RimExodusWaves_DrawNeighborShadowsTip".Translate());
            listing.CheckboxLabeled("RimExodusWaves_ShoreBeyond".Translate(), ref Settings.shoreBeyond,
                "RimExodusWaves_ShoreBeyondTip".Translate());

            listing.GapLine();
            listing.Label("RimExodusWaves_GroupTick".Translate());
            listing.CheckboxLabeled("RimExodusWaves_WhitelistWeather".Translate(), ref Settings.whitelistWeather,
                "RimExodusWaves_WhitelistWeatherTip".Translate());
            listing.CheckboxLabeled("RimExodusWaves_WhitelistWater".Translate(), ref Settings.whitelistWater,
                "RimExodusWaves_WhitelistWaterTip".Translate());

            listing.GapLine();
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
                    Log.Warning("[RimExodus.Compat] WavesApi v" + WavesApi.Version
                        + " has no AddShoreBeyondMap (needs 1.5.0+/API 4); shore beyond the map is off.");
                    return;
                }
                WavesApi.AddShoreBeyondMap(ShoreBeyond.Ask);
                shoreRegistered = true;
                Log.Message("[RimExodus.Compat] shore-beyond provider registered (WavesApi v" + WavesApi.Version + ").");
            }
            catch (Exception error)
            {
                Log.Error("[RimExodus.Compat] failed to register the shore-beyond provider: " + error);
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
        // 邻图渲染（每个模组一层，分开开关便于 A/B）
        public bool drawNeighborWaves = true;
        public bool drawNeighborRivers = true;
        public bool drawNeighborSnow = true;
        public bool drawNeighborEaves = true;
        public bool drawNeighborShadows = true;
        public bool shoreBeyond = true;
        public bool worldSpaceWaveUv = true;
        public bool clipWaveOverlap = true;

        // 降频地图的 tick 白名单
        public bool whitelistWeather = true;
        public bool whitelistWater = true;

        public bool debugLog = false;

        public override void ExposeData()
        {
            Scribe_Values.Look(ref drawNeighborWaves, "drawNeighborWaves", true);
            Scribe_Values.Look(ref drawNeighborRivers, "drawNeighborRivers", true);
            Scribe_Values.Look(ref drawNeighborSnow, "drawNeighborSnow", true);
            Scribe_Values.Look(ref drawNeighborEaves, "drawNeighborEaves", true);
            Scribe_Values.Look(ref drawNeighborShadows, "drawNeighborShadows", true);
            Scribe_Values.Look(ref shoreBeyond, "shoreBeyond", true);
            Scribe_Values.Look(ref worldSpaceWaveUv, "worldSpaceWaveUv", true);
            Scribe_Values.Look(ref clipWaveOverlap, "clipWaveOverlap", true);
            Scribe_Values.Look(ref whitelistWeather, "whitelistWeather", true);
            Scribe_Values.Look(ref whitelistWater, "whitelistWater", true);
            Scribe_Values.Look(ref debugLog, "debugLog", false);
            base.ExposeData();
        }
    }
}
