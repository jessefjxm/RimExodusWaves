using System;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// RimExodus 邻图视觉兼容层（附属 mod，原名 RimExodus × Waves）。
    ///
    /// 解决的问题：
    ///   legacy 邻图合成（nativeNeighborRendering=false）：RimExodus 只收集 Terrain / ThingsGeneral /
    ///   LightingOverlay / FogOfWar 四层（见主 mod 的 SeamlessTileRenderer.CollectNeighborLayers），
    ///   按地图各自维护的视觉层（Waves 浪面、Living Waters 河流、原版积雪、Weather Reimagined 的雪/阴影……）
    ///   不在白名单里。本包用邻图桥（WaveLayerBridge/WaveClip/WaveCoverage/NeighbourBandWaves）给 legacy 补齐。
    ///   native 邻图渲染（nativeNeighborRendering=true，1.7 默认）：REF 对每张可见图直接 DrawMapMesh，
    ///   所有 SectionLayer（浪/河/雪）本来就都会画 → 邻图桥在 native 下不可达，保留只为不破坏非 native 支持。
    ///
    /// 当前在 native 下仍生效的修复：WaveUvSeam / RiverUvSeam（世界坐标 UV）、VoidSeaField（void 当海）、
    /// ShoreBeyond（图外岸线）、WaveEdgeTrim（地图边界白线）、
    /// VoidWaterQuadTrim（Borderless SeamGapBake / RE 自带烘焙接管垫底时自动让位）、
    /// SnowMirrorPatch（RE native / WorldSnowField / SeamSnowOwnerFill 接管时让位，仅 legacy 回退）。
    ///
    /// 已退役（2026-12-15，bug213）：VoidShadowHide / hideVoidShadow 在 A/B 验证当前 native+Borderless
    /// 配置下开/关无可见差异后归档删除；Borderless 同名实验补丁 Patch_HideHoleShadow 保留默认关。
    ///
    /// 另外（2026-12）处理“降频地图”：RimExodus 把可见邻图降到 N% tick 后，天气/积雪/结冰这些需要
    /// 持续模拟的东西会慢 N 倍。该问题的修正（tick 白名单）已在 **2026-12-13 迁往 RimExodus Borderless**
    /// ——邻图 tick 属于模拟层，不是视觉层，归 Borderless；本包只负责把邻图已有的雪/冰画出来。
    ///
    /// dev 探针（DevCameraPin / PanSweep / SeamDiagnostics / DevLayerToggles / 完整 PerfProbe /
    /// Patch_Root_Update_PerfFlush）只在 `-p:DevProbes=true`（RIMEXODUS_DEV_PROBES）编入，生产构建不包含。
    ///
    /// 每个功能一个开关，便于逐项 A/B（判断某个效果是兼容层还是原版行为）；注意 legacy 桥专属开关在
    /// native 邻图渲染下不改变画面。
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
            // 2026-12-15（bug213 清理）：以下类已归档到 work/bug213/impl/removed/ 并移除挂载：
            //   HostOverlapClip（编译排除）、CloudShadowBridge（未挂载 + drawNeighborClouds 死设置）、
            //   WaveBackdropOverlay / SeamGapSea / VoidRingWater（legacy 钩子 + 默认关 / voidAsSea 早退的历史死路）。
            // 2026-12-15（bug213 vshadow）：VoidShadowHide / hideVoidShadow 已归档到
            //   work/bug213/vshadow/impl/removed/VoidShadowHide.cs，并从挂载、设置、界面与启动日志移除：
            //   当前 native+Borderless 下开/关无可见差异；Borderless 同名实验补丁保留默认关。
            // 保留挂载：WaveEdgeTrim（方框边界白线）、RiverUvSeam（UV 世界坐标；legacy 桥里补重试）、
            //   NeighbourBandWaves（仅 legacy 桥内生效）、VoidSeaField（void 当海）、
            //   VoidWaterQuadTrim（外部垫底 owner 接管时让位）。
            // 自动绑定（PatchAll）：SnowMirrorPatch（外部雪 owner 接管时让位）、legacy 邻图桥。
            // Waves 专属补丁（WaveUvSeam、WaveEdgeTrim、NeighbourBandWaves、VoidSeaField、DevLayerToggles）在确认 Waves 存在后手动安装。
            // RimWorld: Waves 是可选软依赖：只有 Waves 类型真的存在时才安装 Waves 专属补丁/注册；
            // 缺失时只记录一条清晰的日志，其它兼容（Living Waters / WR / DA / FogColorChanger /
            // SmoothTerrain / QW / Raven / 原版雪）照常安装。
            var wavesPresent = WavesCompatPresence.Present;
            if (wavesPresent)
            {
                WaveUvSeam.Install(HarmonyInstance, WavesCompatPresence.SectionLayerWavesType);
#if RIMEXODUS_DEV_PROBES
                DevLayerToggles.Install(HarmonyInstance);
#endif
            }
            else
            {
                Log.Warning("[RimExodus.Compat] RimWorld: Waves not installed; Waves-specific compatibility disabled.");
            }
#if RIMEXODUS_DEV_PROBES
            PerfProbe.Install(HarmonyInstance);
            DevCameraPin.Install(HarmonyInstance);
            PanSweep.Install(HarmonyInstance);
            SeamDiagnostics.Install(HarmonyInstance);
#endif
            if (wavesPresent) WaveEdgeTrim.Install(HarmonyInstance);
            RiverUvSeam.TryPatch(HarmonyInstance);
            if (wavesPresent)
            {
                NeighbourBandWaves.Install(HarmonyInstance);
                VoidSeaField.Install(HarmonyInstance);
            }
            VoidWaterQuadTrim.Install(HarmonyInstance);
            if (wavesPresent) RegisterShoreBeyond();
            // 2026-12-15/16 外部模组兼容（DA / WR / FogColorChanger / SmoothTerrain；默认开启，可关；见
            // DaCloudGlobal.cs / WrNativeFix.cs / FogColorSeamCompat.cs / SmoothTerrainSeamCompat.cs）。
            // task-12/19/23/26：构造期只挂轻量 bootstrap（Game.UpdatePlay Priority.First 首次回调时再解析/绑定
            // 外部模组类型与安装探针），SmoothTerrain 另有 [StaticConstructorOnStartup] 早期安装；避免在
            // Mod/AssetBundle 加载完成前触发 DA_Shaders 等静态构造。
            WeatherCompatBootstrap.Install(HarmonyInstance);
            Log.Message("[RimExodus.Compat] loaded. waves=" + Settings.drawNeighborWaves
                + " rivers=" + Settings.drawNeighborRivers
                + " snow=" + Settings.drawNeighborSnow
                + " eaves=" + Settings.drawNeighborEaves
                + " shadows=" + Settings.drawNeighborShadows
                + " shore=" + Settings.shoreBeyond
                + " trimVoidWater=" + Settings.trimVoidWater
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
            listing.Label("RimExodusWaves_ClipFade".Translate(Settings.clipFadeCells.ToString()));
            Settings.clipFadeCells = (int)System.Math.Round(listing.Slider(Settings.clipFadeCells, 0f, 8f));
            listing.CheckboxLabeled("RimExodusWaves_VoidAsSea".Translate(), ref Settings.voidAsSea,
                "RimExodusWaves_VoidAsSeaTip".Translate());

            listing.GapLine();
            listing.Label("RimExodusWaves_GroupWeather".Translate());
            listing.CheckboxLabeled("RimExodusWaves_DaGlobalCloud".Translate(), ref Settings.daGlobalCloud,
                "RimExodusWaves_DaGlobalCloudTip".Translate());
            listing.CheckboxLabeled("RimExodusWaves_WrNativeMultiMap".Translate(), ref Settings.wrNativeMultiMap,
                "RimExodusWaves_WrNativeMultiMapTip".Translate());
            listing.CheckboxLabeled("RimExodusWaves_FogColorSeamFix".Translate(), ref Settings.fogColorSeamFix,
                "RimExodusWaves_FogColorSeamFixTip".Translate());
            listing.CheckboxLabeled("RimExodusWaves_SmoothTerrainSeamFix".Translate(), ref Settings.smoothTerrainSeamFix,
                "RimExodusWaves_SmoothTerrainSeamFixTip".Translate());
            listing.CheckboxLabeled("RimExodusWaves_QwNativeHostOnly".Translate(), ref Settings.qwNativeHostOnly,
                "RimExodusWaves_QwNativeHostOnlyTip".Translate());
            listing.CheckboxLabeled("RimExodusWaves_QwFrostGlobal".Translate(), ref Settings.qwFrostGlobal,
                "RimExodusWaves_QwFrostGlobalTip".Translate());
            listing.CheckboxLabeled("RimExodusWaves_RavenSacredLightFade".Translate(), ref Settings.ravenSacredLightFade,
                "RimExodusWaves_RavenSacredLightFadeTip".Translate());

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
            if (!WavesCompatPresence.Present) return;
            try
            {
                var apiType = WavesCompatPresence.WavesApiType;
                if (apiType == null)
                {
                    Log.Warning("[RimExodus.Compat] WavesApi not found; shore beyond the map is off.");
                    return;
                }

                var version = ApiVersion(apiType);
                if (version < 4)
                {
                    Log.Warning("[RimExodus.Compat] WavesApi v" + version
                        + " has no AddShoreBeyondMap (needs 1.5.0+/API 4); shore beyond the map is off.");
                    return;
                }

                var addMethod = apiType.GetMethod("AddShoreBeyondMap", BindingFlags.Public | BindingFlags.Static);
                if (addMethod == null)
                {
                    Log.Warning("[RimExodus.Compat] WavesApi v" + version
                        + " has no AddShoreBeyondMap (needs 1.5.0+/API 4); shore beyond the map is off.");
                    return;
                }

                var parameters = addMethod.GetParameters();
                var provider = parameters.Length == 1
                    ? ShoreBeyond.CreateProviderDelegate(parameters[0].ParameterType)
                    : null;
                if (provider == null)
                {
                    Log.Warning("[RimExodus.Compat] shore-beyond provider type mismatch; shore beyond the map is off.");
                    return;
                }

                addMethod.Invoke(null, new object[] { provider });
                shoreRegistered = true;
                Log.Message("[RimExodus.Compat] shore-beyond provider registered (WavesApi v" + version + ").");
            }
            catch (Exception error)
            {
                Log.Error("[RimExodus.Compat] failed to register the shore-beyond provider: " + error);
            }
        }

        private static int ApiVersion(Type apiType)
        {
            var property = apiType.GetProperty("Version", BindingFlags.Public | BindingFlags.Static);
            if (property == null) return 0;
            try { return Convert.ToInt32(property.GetValue(null, null)); }
            catch { return 0; }
        }

        private static string SafeApiVersion()
        {
            try
            {
                var apiType = WavesCompatPresence.WavesApiType;
                if (apiType == null) return "?";
                var property = apiType.GetProperty("Version", BindingFlags.Public | BindingFlags.Static);
                if (property == null) return "?";
                return property.GetValue(null, null).ToString();
            }
            catch { return "?"; }
        }
    }

    public class WavesCompatSettings : ModSettings
    {
        // 邻图渲染（legacy 邻图桥专属：nativeNeighborRendering=true 时 REF 原生逐图绘制所有 SectionLayer，
        // 这些开关不再影响画面；分开开关便于 legacy A/B）
        public bool drawNeighborWaves = true;
        public bool drawNeighborRivers = true;
        public bool drawNeighborSnow = true;
        public bool drawNeighborEaves = true;
        public bool drawNeighborShadows = true;
        // 仍有效（native 下也生效）：图外岸线提供者、世界坐标 UV
        public bool shoreBeyond = true;
        // void 水裁切（2026-12-15 bug213）：native+Borderless 或 Borderless SeamGapBake / RE 自带接缝烘焙接管时
        // 整个 Postfix 让位；legacy/无 Borderless 回退也改为按 quad 只裁整格 void 的水面，不再误伤真实边界水面顶点。
        public bool trimVoidWater = true;
        public bool retintVoidWater = false;
        public bool fixVoidWaterAlpha = false;
        // legacy 邻图桥专属（native 下不可达）
        public bool neighbourBandWaves = true;
        /// <summary>2026-12-06：把「最近实例地形是海」的 void 格在 Waves 岸线场里算成海（去掉六边形边的假海岸）。</summary>
        public bool voidAsSea = true;
        public int clipFadeCells = 0;
        public bool trimWaveAtMapEdge = true;
        public bool worldSpaceWaveUv = true;
        public bool clipWaveOverlap = true;

        // 2026-12-15/16 外部模组兼容（DA 云影全局化 / WR native 多图 / FogColorChanger 自动雾色接缝 / SmoothTerrain 接缝 void）
        // 默认开启；可在此关闭或删/建 %TEMP% 门控做 A/B；legacy/native off/外部模组缺失时自动零行为。
        public bool daGlobalCloud = true;
        public bool wrNativeMultiMap = true;
        // 2026-12-16：FogColorChanger 自动雾色接缝连续（聚焦图 palette 为世界权威，按世界坐标重着色邻图 fog）。
        public bool fogColorSeamFix = true;
        // 2026-12-16：SmoothTerrain 接缝 void 修复（SectionLayer_Terrain.Regenerate Prefix Priority 900 先于
        // SmoothTerrain 800，任意 map 的接缝带 void 格临时用邻图真实地形填充，Postfix/Finalizer 立即还原）。
        public bool smoothTerrainSeamFix = true;
        // 2026-12-17（bug230-QW）：Quiet Wonders native 多图 host-only（QWLandscape.Draw / QWSky.Draw 只让
        // frame host 执行，邻图跳过，避免静态 frost/云状态被邻图覆盖导致暂停白斑 toggle）。native off/legacy 零行为。
        public bool qwNativeHostOnly = true;
        // 2026-12-17（bug231）：Quiet Wonders frost 跨图世界霜场（只做霜；QW 云雾仍 host-only）。
        // native + qwNativeHostOnly 开时，邻图 QWLandscape.Draw 只画霜（按图状态隔离 + 世界坐标霜斑 + RE 全局雪 +
        // host 环境）；关闭则完全回 2f653f7 的 host-only；qwNativeHostOnly 关时本项不接管。旧 Config 缺省 true。
        public bool qwFrostGlobal = true;
        // 2026-12-19（bug241）：RavenRace 浴日中枢 SacredLight「全图辉光」在 native 多图下的六边形边界
        // 24 格渐变（仅替换 RavenSacredLightClip 私有材质，不改 Raven 源/共享材质）。native off/legacy/Raven 缺失零行为。
        public bool ravenSacredLightFade = true;

        public bool debugLog = false;

        public override void ExposeData()
        {
            Scribe_Values.Look(ref drawNeighborWaves, "drawNeighborWaves", true);
            Scribe_Values.Look(ref drawNeighborRivers, "drawNeighborRivers", true);
            Scribe_Values.Look(ref drawNeighborSnow, "drawNeighborSnow", true);
            Scribe_Values.Look(ref drawNeighborEaves, "drawNeighborEaves", true);
            Scribe_Values.Look(ref drawNeighborShadows, "drawNeighborShadows", true);
            Scribe_Values.Look(ref shoreBeyond, "shoreBeyond", true);
            Scribe_Values.Look(ref trimVoidWater, "trimVoidWater", true);
            Scribe_Values.Look(ref retintVoidWater, "retintVoidWater", false);
            Scribe_Values.Look(ref fixVoidWaterAlpha, "fixVoidWaterAlpha", false);
            Scribe_Values.Look(ref neighbourBandWaves, "neighbourBandWaves", true);
            Scribe_Values.Look(ref voidAsSea, "voidAsSea", true);
            Scribe_Values.Look(ref clipFadeCells, "clipFadeCells", 0);
            Scribe_Values.Look(ref trimWaveAtMapEdge, "trimWaveAtMapEdge", true);
            Scribe_Values.Look(ref worldSpaceWaveUv, "worldSpaceWaveUv", true);
            Scribe_Values.Look(ref clipWaveOverlap, "clipWaveOverlap", true);
            Scribe_Values.Look(ref daGlobalCloud, "daGlobalCloud", true);
            Scribe_Values.Look(ref wrNativeMultiMap, "wrNativeMultiMap", true);
            Scribe_Values.Look(ref fogColorSeamFix, "fogColorSeamFix", true);
            Scribe_Values.Look(ref smoothTerrainSeamFix, "smoothTerrainSeamFix", true);
            Scribe_Values.Look(ref qwNativeHostOnly, "qwNativeHostOnly", true);
            Scribe_Values.Look(ref qwFrostGlobal, "qwFrostGlobal", true);
            Scribe_Values.Look(ref ravenSacredLightFade, "ravenSacredLightFade", true);
            Scribe_Values.Look(ref debugLog, "debugLog", false);
            // 2026-12-15（bug213）：seamBandWaves / seamGapSea / seamGapWater / waveInVoid / voidRingWater /
            // seamBandFadeCells / drawNeighborClouds 随死路类归档并从设置移除；
            // 同轮 VoidShadowHide 归档后 hideVoidShadow 也移除。
            // 旧 Config XML 残留同名节点安全：RimWorld 的 Scribe_Values.Look 读取时只按 label 取
            // `Scribe.loader.curXmlParent[label]`，不会被读取的多余节点直接忽略（不报错、不崩）。
            base.ExposeData();
        }
    }
}
