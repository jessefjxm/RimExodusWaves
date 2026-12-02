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
    /// 本包做三件事（全部在本包内，不改任何上游 mod 的文件）：
    ///   ① 在这些视觉模组的 SectionLayer 里按类型名挑出“标准子网格层”，补收进邻图合成
    ///      （带邻图平移矩阵），让它们跟着邻图地形一起出现在界外；
    ///   ② 通过 Waves 官方 API WavesApi.AddShoreBeyondMap 告诉 Waves“图外那片海也是海”，
    ///      让岸线/强度/浪行距离在边界外取得邻图的真实值（休眠邻图也回答）；
    ///   ③ 各层跟随上游自己的重建节奏（Waves 用 fieldVersion，其余用 Dirty），每帧限量重建。
    ///
    /// 天气类 SkyOverlay（下雨/下雪/雾）由 CameraDriver 只给当前地图画（Find.CurrentMap.weatherManager），
    /// 属于引擎层，本包不处理；这一条写进 README/工坊说明。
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
            Log.Message("[RimExodus.Compat] loaded. drawNeighborWaves=" + Settings.drawNeighborWaves
                + " drawNeighborLayers=" + Settings.drawNeighborLayers
                + " shoreBeyond=" + Settings.shoreBeyond
                + " wavesApi=" + SafeApiVersion());
        }

        public override string SettingsCategory() => "RimExodus Visual Compat";

        public override void DoSettingsWindowContents(UnityEngine.Rect inRect)
        {
            var listing = new Listing_Standard();
            listing.Begin(inRect);
            listing.CheckboxLabeled("RimExodusWaves_DrawNeighborWaves".Translate(), ref Settings.drawNeighborWaves,
                "RimExodusWaves_DrawNeighborWavesTip".Translate());
            listing.CheckboxLabeled("RimExodusWaves_DrawNeighborLayers".Translate(), ref Settings.drawNeighborLayers,
                "RimExodusWaves_DrawNeighborLayersTip".Translate());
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
        public bool drawNeighborWaves = true;
        public bool drawNeighborLayers = true;
        public bool shoreBeyond = true;
        public bool debugLog = false;

        public override void ExposeData()
        {
            Scribe_Values.Look(ref drawNeighborWaves, "drawNeighborWaves", true);
            Scribe_Values.Look(ref drawNeighborLayers, "drawNeighborLayers", true);
            Scribe_Values.Look(ref shoreBeyond, "shoreBeyond", true);
            Scribe_Values.Look(ref debugLog, "debugLog", false);
            base.ExposeData();
        }
    }
}
