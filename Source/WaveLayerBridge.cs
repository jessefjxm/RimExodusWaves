using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimExodus;
using RimExodus.Maps;
using Unity.Collections;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// 把邻图上“按地图各自维护的视觉层”交给 RimExodus 自己的 **legacy** 邻图合成管线，让只在当前地图
    /// 渲染的视觉模组也能出现在邻图上。
    ///
    /// 【适用范围】仅在 legacy 邻图合成（nativeNeighborRendering=false）时由
    /// SeamlessTileRenderer.CollectNeighborLayers 调用；native 邻图渲染（1.7 默认）下该函数入口直接 return，
    /// REF 对每张可见图直接 DrawMapMesh（所有 SectionLayer 都会画），本类不可达。保留是为了不破坏
    /// 非 native/旧版支持；drawNeighbor* / clipWaveOverlap / clipFadeCells / neighbourBandWaves 等设置仅在
    /// legacy 路径下生效。
    ///
    /// 三种接法：
    ///   ① 标准子网格层（SectionLayer + subMeshes）：反射调用主 mod 的
    ///      private CollectLayer(Section, Matrix4x4, Type, Material)，跟地形一样进 drawCommands。
    ///   ② 自己重写 DrawLayer 的层（Graphics.DrawMesh 型，如 Weather Reimagined 的阴影）：
    ///      用 RimExodus.Maps.MapDrawCapture 捕获它的绘制调用，乘上邻图平移矩阵后交给
    ///      SeamlessTileRenderer.CollectFrameworkCommand（主 mod 的 framework 命令队列）。
    ///   ③ 雪：邻图不被天气 tick，snowGrid 恒为 0，所以光收 SectionLayer_Snow 画不出雪；
    ///      先把“宿主地图对应格的雪深”临时写进邻图 snowGrid（按 offset 对齐），重建该 section 的
    ///      雪层子网格，再原样还原邻图数据（不改存档、不留副作用）。
    ///
    /// 名单（按类型名，存在才收；拿不到就跳过）：
    ///   - Waves:             RimWorldWaves.SectionLayer_Waves（有 fieldVersion / glow 处理）
    ///   - Living Waters:     RimWorldRivers.SectionLayer_Rivers
    ///   - 原版积雪:          Verse.SectionLayer_Snow（③ 临时镜像雪深）
    ///   - Weather Reimagined: SnowOnTrees.TraufenSchicht（子网格）
    ///                         LivingWeather.SchattenSchicht / LivingWeather.LiveSchatten（② 捕获绘制）
    /// </summary>
    internal static class WaveLayerBridge
    {
        private static AccessTools.FieldRef<MapDrawer, Section[,]> SectionsRef;
        private static MethodInfo CollectLayerMethod;
        private static AccessTools.FieldRef<object, int> FieldVersionRef;
        private static AccessTools.FieldRef<object, List<LayerSubMesh>> GlowRef;
        private static MethodInfo FrameUpdateMethod;
        private static PropertyInfo GlowingProperty;
        private static MethodInfo VersionOfMethod;

        /// <summary>SnowGrid.depthGrid（private NativeArray&lt;float&gt;），用于临时镜像雪深。</summary>
        private static AccessTools.FieldRef<SnowGrid, NativeArray<float>> SnowDepthRef;

        private static readonly Type WavesLayerType = WavesCompatPresence.SectionLayerWavesType;

        /// <summary>标准子网格层（反射 CollectLayer）。</summary>
        private static readonly List<Type> SubmeshLayerTypes = new List<Type>();

        /// <summary>DrawLayer 型（MapDrawCapture 捕获）。</summary>
        private static readonly List<Type> CaptureLayerTypes = new List<Type>();

        private static readonly Type SnowLayerType = typeof(SectionLayer_Snow);
        private static Type RiversLayerType;
        private static Type EavesLayerType;

        // ---- 捕获绘制 ----
        private static MethodInfo CollectFrameworkCommandMethod;
        private static Type FrameworkType;
        private static PropertyInfo FrameworkEnabledProperty;
        private static readonly ConditionalWeakTable<SeamlessTileRenderer, StrongBox<Action<MapDrawCommand>>> Collectors =
            new ConditionalWeakTable<SeamlessTileRenderer, StrongBox<Action<MapDrawCommand>>>();

        // ---- 雪镜像 ----
        private sealed class SnowState
        {
            public int LastFrame = -1000000;
        }

        private static readonly ConditionalWeakTable<SectionLayer, SnowState> SnowStates =
            new ConditionalWeakTable<SectionLayer, SnowState>();

        private const int SnowRefreshFrames = 120;   // 每个 section 最多每 120 帧重建一次
        private static int snowBudget;
        private static readonly Dictionary<int, bool> loggedSnowNeighbours = new Dictionary<int, bool>();
        private static readonly HashSet<int> loggedGeneratingNeighbours = new HashSet<int>();
        private sealed class SnowDiag { public int Sections, Tried, Ok, Visible; }
        private static readonly Dictionary<int, SnowDiag> snowDiag = new Dictionary<int, SnowDiag>();
        private static void SnowCount(int id, int field)
        {
            if (!snowDiag.TryGetValue(id, out var d)) { d = new SnowDiag(); snowDiag[id] = d; }
            if (field == 0) d.Sections++;
            else if (field == 1) d.Tried++;
            else if (field == 2) d.Ok++;
            else d.Visible++;
        }

        // ---- 通用 ----
        private static readonly HashSet<int> snowSeeded = new HashSet<int>();
        private static int frame = -1;
        private static int snowDiagFrame = -100000;
        private static int rebuilds;
        private static bool errorLogged;
        private static int lastLogFrame = -100000;
        private static int neighborDraws;
        private static bool loggedCollect;
        private static bool loggedSnow;
        private static bool loggedSkipNoHostSnow;

        internal static bool Available => SectionsRef != null && CollectLayerMethod != null;

        static WaveLayerBridge()
        {
            try { SectionsRef = AccessTools.FieldRefAccess<MapDrawer, Section[,]>("sections"); }
            catch (Exception error) { Log.Error("[RimExodus.Compat] MapDrawer.sections not found: " + error.Message); }

            try
            {
                CollectLayerMethod = AccessTools.Method(typeof(SeamlessTileRenderer), "CollectLayer",
                    new[] { typeof(Section), typeof(Matrix4x4), typeof(Type), typeof(Material) });
            }
            catch (Exception error) { Log.Error("[RimExodus.Compat] CollectLayer lookup failed: " + error.Message); }

            if (WavesLayerType != null)
            {
                try { FieldVersionRef = AccessTools.FieldRefAccess<int>(WavesLayerType, "fieldVersion"); }
                catch (Exception error) { Log.Warning("[RimExodus.Compat] SectionLayer_Waves.fieldVersion not found: " + error.Message); }

                try { GlowRef = AccessTools.FieldRefAccess<List<LayerSubMesh>>(WavesLayerType, "glow"); }
                catch (Exception error) { Log.Warning("[RimExodus.Compat] SectionLayer_Waves.glow not found: " + error.Message); }
            }

            try
            {
                var waveMaterials = AccessTools.TypeByName("RimWorldWaves.WaveMaterials");
                if (waveMaterials != null)
                {
                    FrameUpdateMethod = AccessTools.Method(waveMaterials, "FrameUpdate", new[] { typeof(Map) });
                    GlowingProperty = AccessTools.Property(waveMaterials, "Glowing");
                }
            }
            catch (Exception error) { Log.Warning("[RimExodus.Compat] WaveMaterials lookup failed: " + error.Message); }

            try
            {
                var shoreField = AccessTools.TypeByName("RimWorldWaves.ShoreField");
                if (shoreField != null)
                    VersionOfMethod = AccessTools.Method(shoreField, "VersionOf", new[] { typeof(Map) });
            }
            catch (Exception error) { Log.Warning("[RimExodus.Compat] ShoreField.VersionOf lookup failed: " + error.Message); }

            try { SnowDepthRef = AccessTools.FieldRefAccess<SnowGrid, NativeArray<float>>("depthGrid"); }
            catch (Exception error) { Log.Warning("[RimExodus.Compat] SnowGrid.depthGrid not found: " + error.Message); }

            try
            {
                CollectFrameworkCommandMethod = AccessTools.Method(typeof(SeamlessTileRenderer), "CollectFrameworkCommand",
                    new[] { typeof(MapDrawCommand) });
            }
            catch (Exception error) { Log.Warning("[RimExodus.Compat] CollectFrameworkCommand lookup failed: " + error.Message); }

            try
            {
                FrameworkType = AccessTools.TypeByName("RimExodus.SeamlessFramework");
                if (FrameworkType != null)
                    FrameworkEnabledProperty = AccessTools.Property(FrameworkType, "Enabled");
            }
            catch { }

            try
            {
                // 试验：确保邻图雪层排在地形之后（renderQueue 排序在同一 drawCommands 列表里）。
                if (MatBases.Snow != null && MatBases.Snow.renderQueue < 3200) MatBases.Snow.renderQueue = 3200;
            }
            catch (Exception error) { Log.Warning("[RimExodus.Compat] could not raise snow renderQueue: " + error.Message); }

            AddSubmesh(typeof(SectionLayer_Snow), "Verse.SectionLayer_Snow");
            AddSubmesh(null, "RimWorldRivers.SectionLayer_Rivers");
            AddSubmesh(null, "SnowOnTrees.TraufenSchicht");
            RiversLayerType = AccessTools.TypeByName("RimWorldRivers.SectionLayer_Rivers");
            EavesLayerType = AccessTools.TypeByName("SnowOnTrees.TraufenSchicht");
            AddCapture("LivingWeather.SchattenSchicht");
            AddCapture("LivingWeather.LiveSchatten");

            if (!Available)
                Log.Error("[RimExodus.Compat] bridge unavailable (RimExodus internals moved?); neighbour layers are off.");
            else
                Log.Message("[RimExodus.Compat] neighbour layers: submesh=[" + Names(SubmeshLayerTypes) + "] capture=[" + Names(CaptureLayerTypes)
                    + "] snowMirror=" + (SnowDepthRef != null) + " framework=" + FrameworkEnabled);
        }

        private static string Names(List<Type> types)
        {
            if (types.Count == 0) return "";
            var names = new string[types.Count];
            for (var i = 0; i < types.Count; i++) names[i] = types[i].Name;
            return string.Join(", ", names);
        }

        private static void AddSubmesh(Type known, string typeName)
        {
            try
            {
                var type = known ?? AccessTools.TypeByName(typeName);
                if (type != null && type != WavesLayerType && !SubmeshLayerTypes.Contains(type) && typeof(SectionLayer).IsAssignableFrom(type))
                    SubmeshLayerTypes.Add(type);
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] optional layer " + typeName + " not found: " + error.Message);
            }
        }

        private static void AddCapture(string typeName)
        {
            try
            {
                var type = AccessTools.TypeByName(typeName);
                if (type != null && !CaptureLayerTypes.Contains(type) && typeof(SectionLayer).IsAssignableFrom(type))
                    CaptureLayerTypes.Add(type);
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] optional draw-layer " + typeName + " not found: " + error.Message);
            }
        }

        private static bool FrameworkEnabled
        {
            get
            {
                if (FrameworkEnabledProperty == null) return false;
                try { return (bool)FrameworkEnabledProperty.GetValue(null); }
                catch { return false; }
            }
        }

        internal static void Collect(SeamlessTileRenderer renderer, Map neighbour, IntVec3 offsetInt,
            Vector3 offsetVec, CellRect hostViewRect)
        {
            if (!Available || renderer == null || neighbour == null || neighbour.Disposed) return;

            if (IncrementalMapGenerator.IsGenerating(neighbour))
            {
                if (!loggedGeneratingNeighbours.Contains(neighbour.uniqueID))
                {
                    loggedGeneratingNeighbours.Add(neighbour.uniqueID);
                    Log.Warning("[RimExodus.Compat] skip generating neighbour=" + neighbour.uniqueID);
                }
                return;
            }

            // LW 若晚于本包加载，PatchAll 时拿不到 SectionLayer_Rivers；每帧补一次（幂等、已挂则直接返回）。
            RiverUvSeam.TryPatch(WavesCompatMod.HarmonyInstance);

            var settings = WavesCompatMod.Settings;
            var wantWaves = settings == null || settings.drawNeighborWaves;
#if RIMEXODUS_DEV_PROBES
            wantWaves = wantWaves && !DevLayerToggles.NeighbourWavesOff;
#endif
            var wantShadows = settings == null || settings.drawNeighborShadows;
            var wantAnyLayer = settings == null
                || settings.drawNeighborRivers || settings.drawNeighborSnow
                || settings.drawNeighborEaves || settings.drawNeighborShadows;
            if (!wantWaves && !wantAnyLayer) return;

            FrameUpdate();

            var sections = SectionsRef(neighbour.mapDrawer);
            if (sections == null) return;

            // 与主 mod CollectNeighborLayers 完全相同的视区换算：宿主视区平移到邻图坐标系。
            var view = hostViewRect.MovedBy(-offsetInt).ClipInsideMap(neighbour);
            var matrix = Matrix4x4.TRS(offsetVec, Quaternion.identity, Vector3.one);

            var host = Find.CurrentMap;
            TrySeedSnow(host, neighbour, offsetInt);
            WaveClip.BeginFrame(host);
            var shoreVersion = VersionOf(neighbour);
            var glowing = Glowing;
            var captureEnabled = CaptureLayerTypes.Count > 0 && CollectFrameworkCommandMethod != null && FrameworkEnabled;
            Action<MapDrawCommand> collector = captureEnabled ? GetCollector(renderer) : null;

            // 每张邻图每帧给 6 个 section 的雪层重建预算（跨邻图公平，避免第一张邻图吃光）。
            snowBudget = 32;
            var snowRefreshed = 0;
            var snowCollected = 0;
            var drawn = 0;
            var tLoop = PerfProbe.Stamp();
            for (var sx = 0; sx < sections.GetLength(0); sx++)
            {
                for (var sz = 0; sz < sections.GetLength(1); sz++)
                {
                    var section = sections[sx, sz];
                    if (section == null) continue;
                    if (!view.Overlaps(section.Bounds)) continue;

                    if (wantWaves)
                    {
                        var tWave = PerfProbe.Stamp();
                        drawn += CollectWaves(renderer, neighbour, offsetInt, section, matrix, shoreVersion, glowing);
                        PerfProbe.Add("waveCall", tWave);
                    }

                    var tLayers = PerfProbe.Stamp();
                    for (var i = 0; i < SubmeshLayerTypes.Count; i++)
                    {
                        var type = SubmeshLayerTypes[i];
                        if (!IsLayerEnabled(type)) continue;
                        var layer = section.GetLayer(type) as SectionLayer;
                        if (layer == null || !layer.Visible) continue;

                        if (type == SnowLayerType)
                        {
                            SnowCount(neighbour.uniqueID, 0);
                            SnowCount(neighbour.uniqueID, 1);
                            // v1.7.2：直接强制重建“没有可见雪”的雪层，由 SnowMirrorPatch 在 Regenerate 里
                            // 临时写入宿主雪深。旧的 RefreshSnow 有预算/节流，部分邻图（如 map 6）永远轮不到。
                            //
                            // 2026-12-06 性能：补上**每段节流**。没有雪/雪很薄的段 HasVisibleSubmesh 恒为 false，
                            // 原实现会每帧重建（预算只限制“每邻图 32 段”，夏天地图里 6 邻图 × 32 段/帧空转，
                            // 每帧几十次 Regenerate）。120 帧一次足够（雪出现后 2 秒内可见）。
                            if (host != null && !HasVisibleSubmesh(layer) && snowBudget > 0)
                            {
                                var state = SnowStates.GetValue(layer, _ => new SnowState());
                                if (Time.frameCount - state.LastFrame >= SnowRefreshFrames)
                                {
                                    state.LastFrame = Time.frameCount;
                                    snowBudget--;
                                    var tSnow = PerfProbe.Stamp();
                                    try { layer.Regenerate(); snowRefreshed++; SnowCount(neighbour.uniqueID, 2); }
                                    catch { }
                                    PerfProbe.Add("snowRegen", tSnow);
                                }
                            }
                            if (HasVisibleSubmesh(layer)) { snowCollected++; SnowCount(neighbour.uniqueID, 3); }
                        }
                        else if (layer.Dirty && TakeRebuild())
                        {
                            var tRegen = PerfProbe.Stamp();
                            layer.Regenerate();
                            PerfProbe.Add("layerRegen", tRegen);
                        }

                        // 雪层走 DrawLayer 捕获（与 WR 阴影同一条路）：CollectLayer 的 renderQueue 排序
                        // 会把雪排在邻图地形之前/同层，实际被地形盖住；DrawLayer 捕获走 framework 命令，
                        // 顺序和材质都由主 mod 的提交路径处理。
                        // 雪层和地形同高度：framework 后端的深度测试会导致“同深度后画的被丢弃”，
                        // 所以给雪层整体抬高 1 cm（视觉上看不出来），让它真正盖在地形上。
                        var drawMatrix = type == SnowLayerType
                            ? matrix * Matrix4x4.Translate(new Vector3(0f, 0.01f, 0f))
                            : matrix;

                        if (type == SnowLayerType && collector != null)
                        {
                            if (EmitCapture(layer, drawMatrix, collector)) drawn++;
                            continue;
                        }

                        if (CollectLayer(renderer, section, layer, drawMatrix)) drawn++;
                    }
                    PerfProbe.Add("layerSync", tLayers);

                    if (collector != null && wantShadows)
                    {
                        for (var i = 0; i < CaptureLayerTypes.Count; i++)
                        {
                            var layer = section.GetLayer(CaptureLayerTypes[i]) as SectionLayer;
                            if (layer == null || !layer.Visible) continue;
                            if (EmitCapture(layer, matrix, collector)) drawn++;
                        }
                    }
                }
            }
            PerfProbe.Add("collectLoop", tLoop);

            if (Time.frameCount - snowDiagFrame > 300)
            {
                snowDiagFrame = Time.frameCount;
                try
                {
                    if (WavesCompatMod.Settings != null && WavesCompatMod.Settings.debugLog)
                    {
                        var sb = new System.Text.StringBuilder("snow:");
                        foreach (var kv in snowDiag)
                            sb.Append(' ').Append(kv.Key).Append(':').Append(kv.Value.Sections).Append('/').Append(kv.Value.Tried)
                              .Append('/').Append(kv.Value.Ok).Append('/').Append(kv.Value.Visible);
                        // 2026-12-15（bug213）：不再无条件写 %TEMP%\rex-snow.log；改为 debugLog 门控写 Player.log。
                        Log.Warning("[RimExodus.Compat] " + sb);
                    }
                    snowDiag.Clear();
                }
                catch { }
            }

            if (!loggedSnowNeighbours.ContainsKey(neighbour.uniqueID))
            {
                loggedSnowNeighbours[neighbour.uniqueID] = true;
                var overlapW = 0;
                var overlapH = 0;
                if (host != null)
                {
                    overlapW = Math.Min(host.Size.x, neighbour.Size.x + offsetInt.x) - Math.Max(0, offsetInt.x);
                    overlapH = Math.Min(host.Size.z, neighbour.Size.z + offsetInt.z) - Math.Max(0, offsetInt.z);
                    if (overlapW < 0) overlapW = 0;
                    if (overlapH < 0) overlapH = 0;
                }
                var hostOrigin = host == null ? "?" : WaveSeamContext.OriginOf(host)?.ToString() ?? "?";
                var nbOrigin = WaveSeamContext.OriginOf(neighbour)?.ToString() ?? "?";
                Log.Warning("[RimExodus.Compat] seam pass: neighbour=" + neighbour.uniqueID
                    + " offset=(" + offsetInt.x + "," + offsetInt.z + ")"
                    + " hostSize=" + (host == null ? "?" : host.Size.x + "x" + host.Size.z)
                    + " nbSize=" + neighbour.Size.x + "x" + neighbour.Size.z
                    + " overlap=" + overlapW + "x" + overlapH
                    + " snowRefreshed=" + snowRefreshed + " snowCollected=" + snowCollected
                    + " drawn=" + drawn
                    + " origins=" + hostOrigin + "/" + nbOrigin
                    + " uvRegens=" + WaveSeamContext.BeginCount
                    + " shoreAsks=" + ShoreBeyond.CountersText());
            }

            if (!loggedCollect)
            {
                loggedCollect = true;
                Log.Warning("[RimExodus.Compat] collector active: neighbour=" + neighbour.uniqueID
                    + " hostSnow=" + (host == null ? -1f : host.snowGrid.TotalDepth)
                    + " neighbourSnow=" + neighbour.snowGrid.TotalDepth
                    + " drawn=" + drawn);
            }

            neighborDraws += drawn;
            LogStats(neighbour, drawn);
        }

        private static bool IsLayerEnabled(Type type)
        {
            var settings = WavesCompatMod.Settings;
            if (settings == null) return true;
            if (type == SnowLayerType) return settings.drawNeighborSnow;
            if (RiversLayerType != null && type == RiversLayerType) return settings.drawNeighborRivers;
            if (EavesLayerType != null && type == EavesLayerType) return settings.drawNeighborEaves;
            return true;
        }

        // ------------------------------------------------------------------ Waves
        private static int CollectWaves(SeamlessTileRenderer renderer, Map neighbour, IntVec3 offset, Section section,
            Matrix4x4 matrix, int shoreVersion, bool glowing)
        {
            var wavesType = WavesLayerType;
            if (wavesType == null) return 0;
            var layer = section.GetLayer(wavesType) as SectionLayer;
            if (layer == null || !layer.Visible) return 0;

            if (layer.Dirty || (shoreVersion >= 0 && FieldVersionRef != null && FieldVersionRef(layer) != shoreVersion))
            {
                // 与 Waves 自己的 DrawLayer 同款节流：每帧最多重建 3 个 section 的浪面。
                if (TakeRebuild())
                {
                    var tRegen = PerfProbe.Stamp();
                    layer.Regenerate();
                    PerfProbe.Add("waveRegen", tRegen);
                }
            }

            List<LayerSubMesh> glow = null;
            if (GlowRef != null) glow = GlowRef(layer);
            if (glow != null)
            {
                for (var i = 0; i < glow.Count; i++)
                    if (glow[i] != null) glow[i].disabled = !glowing;
            }

            if (WaveClip.DrawSection(renderer, neighbour, offset, section, layer, matrix)) return 1;
            return CollectLayer(renderer, section, layer, matrix) ? 1 : 0;
        }

        // ------------------------------------------------------------------ 雪镜像
        /// <summary>
        /// legacy 邻图雪镜像回退（仅在 native 关闭、未走 RE 全局雪时由本桥调用；native 下本桥不可达）：
        /// 邻图不被天气 tick 时 snowGrid 可能为 0；把宿主图对应格的雪深临时写进邻图 snowGrid（按 offset 对齐），
        /// 重建这个 section 的雪层子网格，再原样还原——不动存档、不改邻图的实际数据。
        /// （2026-12-13 起 Borderless TickWhitelist 负责邻图天气/降雪 tick；2026-12-15 起 SnowMirrorPatch
        /// 在 RE native/全局雪接管时让位，本方法随 legacy 桥保留。）
        /// </summary>
        /// <summary>
        /// 一次性把宿主雪深播种到还没有雪的邻图（含宿主覆盖范围之外的格，用宿主边缘值延伸）。
        /// 休眠/降频邻图在存档里雪深为 0，靠 tick 积累要游戏内好几天；用户切到邻图边缘会看到一块棕色“无雪地图”。
        /// 播种后邻图雪层按自己的数据重建，之后由天气 tick 正常增减。只在邻图雪深明显低于宿主时执行一次。
        /// </summary>
        private static void TrySeedSnow(Map host, Map neighbour, IntVec3 offset)
        {
            if (host == null || neighbour == null || host == neighbour || host.Disposed || neighbour.Disposed) return;
            if (!snowSeeded.Add(neighbour.uniqueID)) return;
            if (SnowDepthRef == null) return;
            if (WavesCompatMod.Settings != null && !WavesCompatMod.Settings.drawNeighborSnow) return;
            try
            {
                ref var hostGrid = ref SnowDepthRef(host.snowGrid);
                ref var nbGrid = ref SnowDepthRef(neighbour.snowGrid);
                if (!hostGrid.IsCreated || !nbGrid.IsCreated) return;
                var hostMax = 0f;
                for (var i = 0; i < hostGrid.Length; i++) if (hostGrid[i] > hostMax) hostMax = hostGrid[i];
                if (hostMax < 0.05f) { snowSeeded.Remove(neighbour.uniqueID); return; }
                var nbMax = 0f;
                for (var i = 0; i < nbGrid.Length; i++) if (nbGrid[i] > nbMax) nbMax = nbGrid[i];
                if (nbMax > hostMax * 0.5f) return;

                var nbIndices = neighbour.cellIndices;
                var hostIndices = host.cellIndices;
                var size = neighbour.Size;
                var hostSize = host.Size;
                for (var z = 0; z < size.z; z++)
                {
                    for (var x = 0; x < size.x; x++)
                    {
                        var hx = x + offset.x;
                        var hz = z + offset.z;
                        if (hx < 0) hx = 0; else if (hx >= hostSize.x) hx = hostSize.x - 1;
                        if (hz < 0) hz = 0; else if (hz >= hostSize.z) hz = hostSize.z - 1;
                        nbGrid[nbIndices.CellToIndex(x, z)] = hostGrid[hostIndices.CellToIndex(hx, hz)];
                    }
                }
                Log.Warning("[RimExodus.Compat] snow seed: neighbour=" + neighbour.uniqueID + " offset=(" + offset.x + "," + offset.z
                    + ") hostMax=" + hostMax + " nbMaxBefore=" + nbMax + " cells=" + (size.x * size.z));
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] snow seed failed: " + error.Message);
            }
        }

        private static bool RefreshSnow(Map host, Map neighbour, Section section, SectionLayer snowLayer, IntVec3 offset)
        {
            if (SnowDepthRef == null || host == null || host == neighbour || host.Disposed) return false;

            var state = SnowStates.GetValue(snowLayer, _ => new SnowState());
            if (Time.frameCount - state.LastFrame < SnowRefreshFrames) return false;

            // 注意：SnowGrid.TotalDepth 是“自加载以来累计的增量”，读档后并不可靠（ExposeData 不重算它）。
            // 判定“宿主有没有雪”必须直接扫 depthGrid；每秒最多扫一次整张图（250x250 = 62500 次 float 读）。
            var hostMaxDepth = MaxDepth(host);
            if (hostMaxDepth < 0.02f)
            {
                if (!loggedSkipNoHostSnow) { loggedSkipNoHostSnow = true; Log.Warning("[RimExodus.Compat] snow mirror skipped: host max depth=" + hostMaxDepth); }
                return false;
            }

            if (snowBudget <= 0) return false;
            snowBudget--;

            ref var hostGrid = ref SnowDepthRef(host.snowGrid);
            ref var nbGrid = ref SnowDepthRef(neighbour.snowGrid);
            if (!hostGrid.IsCreated || !nbGrid.IsCreated) return false;

            state.LastFrame = Time.frameCount;

            var rect = section.CellRect;
            int minX = rect.minX - 1, maxX = rect.maxX + 1, minZ = rect.minZ - 1, maxZ = rect.maxZ + 1;
            var savedCells = new List<int>(rect.Width * rect.Height + 64);
            var savedValues = new List<float>(savedCells.Capacity);
            var nbIndices = neighbour.cellIndices;
            var hostIndices = host.cellIndices;

            for (int z = minZ; z <= maxZ; z++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    if (x < 0 || z < 0 || x >= neighbour.Size.x || z >= neighbour.Size.z) continue;
                    int hx = x + offset.x, hz = z + offset.z;
                    if (hx < 0 || hz < 0 || hx >= host.Size.x || hz >= host.Size.z) continue;

                    int ni = nbIndices.CellToIndex(x, z);
                    int hi = hostIndices.CellToIndex(hx, hz);
                    savedCells.Add(ni);
                    savedValues.Add(nbGrid[ni]);
                    nbGrid[ni] = hostGrid[hi];
                }
            }

            try
            {
                snowLayer.Regenerate();
                snowLayer.RefreshSubMeshBounds();
                if (!loggedSnow)
                {
                    loggedSnow = true;
                    var sm = snowLayer.subMeshes.Count > 0 ? snowLayer.subMeshes[0] : null;
                    var terrainQueue = -1;
                    var terrainLayer = section.GetLayer(typeof(SectionLayer_Terrain)) as SectionLayer;
                    if (terrainLayer != null && terrainLayer.subMeshes.Count > 0 && terrainLayer.subMeshes[0].material != null)
                        terrainQueue = terrainLayer.subMeshes[0].material.renderQueue;
                    Log.Warning("[RimExodus.Compat] snow mirror active: cells=" + savedCells.Count
                        + " hostMaxDepth=" + maxDepthValue + " neighbour=" + neighbour.uniqueID
                        + " subMeshes=" + snowLayer.subMeshes.Count
                        + " visible=" + HasVisibleSubmesh(snowLayer)
                        + " snowQueue=" + (MatBases.Snow == null ? -1 : MatBases.Snow.renderQueue)
                        + " terrainQueue=" + terrainQueue
                        + " verts=" + (sm == null ? -1 : sm.mesh.vertexCount)
                        + " final=" + (sm != null && sm.finalized) + " disabled=" + (sm != null && sm.disabled));
                }
            }
            finally
            {
                for (var i = 0; i < savedCells.Count; i++) nbGrid[savedCells[i]] = savedValues[i];
            }
            return true;
        }

        private static int maxDepthFrame = -1;
        private static Map maxDepthMap;
        private static float maxDepthValue;

        /// <summary>宿主图 depthGrid 的最大雪深（缓存 60 帧）。TotalDepth 读档后不可靠，不能用来判“有没有雪”。</summary>
        private static float MaxDepth(Map map)
        {
            if (map == null || SnowDepthRef == null) return 0f;
            if (map != maxDepthMap || Time.frameCount - maxDepthFrame > 60)
            {
                maxDepthMap = map;
                maxDepthFrame = Time.frameCount;
                ref var grid = ref SnowDepthRef(map.snowGrid);
                var max = 0f;
                if (grid.IsCreated)
                {
                    var n = grid.Length;
                    for (var i = 0; i < n; i++)
                    {
                        var v = grid[i];
                        if (v > max) max = v;
                    }
                }
                maxDepthValue = max;
            }
            return maxDepthValue;
        }

        private static bool HasVisibleSubmesh(SectionLayer layer)
        {
            for (var i = 0; i < layer.subMeshes.Count; i++)
            {
                var subMesh = layer.subMeshes[i];
                if (subMesh != null && subMesh.finalized && !subMesh.disabled) return true;
            }
            return false;
        }

        // ------------------------------------------------------------------ 捕获绘制
        private static Action<MapDrawCommand> GetCollector(SeamlessTileRenderer renderer)
        {
            if (Collectors.TryGetValue(renderer, out var box)) return box.Value;
            try
            {
                var del = (Action<MapDrawCommand>)Delegate.CreateDelegate(typeof(Action<MapDrawCommand>), renderer, CollectFrameworkCommandMethod);
                Collectors.Add(renderer, new StrongBox<Action<MapDrawCommand>>(del));
                return del;
            }
            catch (Exception error)
            {
                if (!errorLogged) { errorLogged = true; Log.Warning("[RimExodus.Compat] could not bind CollectFrameworkCommand: " + error.Message); }
                return null;
            }
        }

        private static bool EmitCapture(SectionLayer layer, Matrix4x4 matrix, Action<MapDrawCommand> collector)
        {
            if (MapDrawCapture.Active) return false;
            try
            {
                MapDrawCapture.Collect(layer.DrawLayer, matrix, collector);
                return true;
            }
            catch (Exception error)
            {
                if (!errorLogged) { errorLogged = true; Log.Error("[RimExodus.Compat] draw-layer capture failed for " + layer.GetType().Name + ": " + error); }
                return false;
            }
        }

        // ------------------------------------------------------------------ 子网格收集
        /// <summary>调用主 mod 的 private bool? CollectLayer(Section, Matrix4x4, Type, Material)。</summary>
        private static bool CollectLayer(SeamlessTileRenderer renderer, Section section, SectionLayer layer, Matrix4x4 matrix)
        {
            try
            {
                CollectLayerMethod.Invoke(renderer, new object[] { section, matrix, layer.GetType(), null });
                return true;
            }
            catch (Exception error)
            {
                if (!errorLogged)
                {
                    errorLogged = true;
                    Log.Error("[RimExodus.Compat] CollectLayer invoke failed: " + error);
                }
                return false;
            }
        }

        // ------------------------------------------------------------------ 杂项
        private static bool TakeRebuild()
        {
            if (frame != Time.frameCount)
            {
                frame = Time.frameCount;
                rebuilds = 0;
            }
            return rebuilds++ < 3;
        }

        private static int frameUpdateFrame = -1;

        private static void FrameUpdate()
        {
            if (FrameUpdateMethod == null) return;
            // 2026-12-06：这个方法按邻图调用（6 个邻图 = 每帧 6 次反射 Invoke + 6 次 new object[]），
            // 但它更新的是**宿主地图**的浪材质，每帧一次就够。
            if (frameUpdateFrame == Time.frameCount) return;
            frameUpdateFrame = Time.frameCount;
            var host = Find.CurrentMap;
            if (host == null) return;
            try { FrameUpdateMethod.Invoke(null, new object[] { host }); }
            catch (Exception error)
            {
                if (!errorLogged)
                {
                    errorLogged = true;
                    Log.ErrorOnce("[RimExodus.Compat] WaveMaterials.FrameUpdate failed: " + error, 0x5EA0BE03);
                }
            }
        }

        private static bool Glowing
        {
            get
            {
                if (GlowingProperty == null) return false;
                try { return (bool)GlowingProperty.GetValue(null); }
                catch { return false; }
            }
        }

        private static int VersionOf(Map map)
        {
            if (VersionOfMethod == null) return -1;
            try { return (int)VersionOfMethod.Invoke(null, new object[] { map }); }
            catch { return -1; }
        }

        private static void LogStats(Map neighbour, int drawn)
        {
            if (WavesCompatMod.Settings == null || !WavesCompatMod.Settings.debugLog) return;
            if (Time.frameCount - lastLogFrame < 300) return;
            lastLogFrame = Time.frameCount;
            // 用 Warning 落盘（Waylith 的 Player.log 不落 Log.Message），排查期专用。
            Log.Warning("[RimExodus.Compat] neighbour " + neighbour.uniqueID + " layers drawn=" + drawn
                + " total=" + neighborDraws + " frame=" + Time.frameCount
                + " hostMaxDepth=" + (Find.CurrentMap == null ? -1f : MaxDepth(Find.CurrentMap))
                + " neighbourMaxDepth=" + MaxDepth(neighbour)
                + " neighbourSnow=" + neighbour.snowGrid.TotalDepth);
        }
    }

    [HarmonyPatch(typeof(SeamlessTileRenderer), "CollectNeighborLayers")]
    internal static class Patch_SeamlessTileRenderer_CollectNeighborLayers
    {
        // 与原方法同签名（private void CollectNeighborLayers(Map, IntVec3, Vector3, CellRect)）。
        private static void Postfix(SeamlessTileRenderer __instance, Map neighborMap, IntVec3 offsetInt,
            Vector3 offsetVec, CellRect hostViewRect)
        {
            try
            {
                WaveLayerBridge.Collect(__instance, neighborMap, offsetInt, offsetVec, hostViewRect);
            }
            catch (Exception error)
            {
                Log.ErrorOnce("[RimExodus.Compat] neighbour layer collection failed: " + error, 0x5EA0BE04);
            }
        }
    }
}
