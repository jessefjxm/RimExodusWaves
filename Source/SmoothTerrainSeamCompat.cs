using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimExodus;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// SmoothTerrain 接缝 void 修复（bug223 land / bug224 ocean，2026-12-16 由 WavesCompat 软依赖承接）。
    ///
    /// 真实根因（Lead diag-smooth 实机/存档证实，2026-12-16 修正）：
    ///   RE native 的 SeamlessNativeRendering.BuildSharedVertices 取三线最远交点并 clamp 到方形边界，把接缝顶点外移
    ///   ~2.6–2.8 格；REF MapOverlayClipper 按 footprint 裁剪地形子网格。vanilla SectionLayer_Terrain 的同一材质子网格
    ///   混了 cell quad(y=0.7317) 与 fan quad(y=0) → IsClipCandidate max.y-min.y<0.01 为 false，逃过裁剪，邻图地形
    ///   照常盖住 void 带；SmoothTerrain 全部顶点统一 y=AltitudeFor(Terrain)，网格成为 planar → 被 footprint 裁掉 →
    ///   露出 owner/邻图自己的 void 带（bug223 是 home=map4 自己的 void 带，bug224 是 home=map0 沿 home/map6 缝的
    ///   void 带；所以不能只处理 host 当前图）。legacy SeamlessTileRenderer 不经过 MapShaderState/MapOverlayClipper，
    ///   故 legacy 不黑；Borderless/Waves/ShadowMask 无关。
    ///
    /// 修复方式：Harmony Prefix/Postfix/Finalizer 挂在 Verse.SectionLayer_Terrain.Regenerate 上，Prefix Priority=900
    /// （高于 SmoothTerrain 的 Priority=800，确保临时地形写入发生在 SmoothTerrain 读取 terrainGrid 之前）：
    ///   - 仅 native 邻图渲染 active + SmoothTerrainMod.ShaderActive + smoothTerrainSeamFix=true 时生效；否则放行零行为；
    ///     SmoothTerrain 缺失时不 patch（Bound=false，零行为）；
    ///   - 对**任何 map**（不要求 == Current.Game.CurrentMap）的非生成中（跳过 MapGenerator.mapBeingGenerated 与
    ///     IncrementalMapGenerator.IsGenerating）section：遍历 section.CellRect，对 topGrid[idx] == RimExodus_Void 的格：
    ///       条件 A：Chebyshev 距离 ≤3 内存在本图非 void/non-dontRender 真实地形（只补接缝带，不烘整个邻图 void 环）；
    ///       条件 B：存在非 disposed/未生成中的邻图（SeamlessTileGraph.PopulateNeighbors；local = cell - neighbor.offset
    ///         在邻图内；TerrainAt(local) 非 null/非 dontRender/非 void；优先非水 solid，否则水）；
    ///     临时 topGrid[idx] = backdrop 并记录 (idx, original)；
    ///   - Postfix/Finalizer 一定还原（Prefix 异常先自行还原再放行；SmoothTerrain 的 Priority 800 Prefix return false
    ///     跳过原方法时 Postfix 仍会执行）；_state 记录 map/changes，不触碰其它地形数据/存档；
    ///   - SectionLayer_Watergen 继承 SectionLayer_Terrain 且不重写 Regenerate，SmoothTerrain 的 Regenerate patch 同样覆盖
    ///     Watergen（其 IsVanillaTerrainLayer 显式接受 WatergenLayer）；同一 Priority 900 patch 对二者都先生效，
    ///     因此 ocean 的水深/Watergen 路径也读到临时地形。
    ///
    /// 绑定时机（task-26）：由 [StaticConstructorOnStartup] SmoothTerrainEarlyBootstrap 在地图加载前尝试早期安装
    /// （WavesCompatMod 构造之后；只解析 SmoothTerrain 类型，不碰 DA/WR）；早期安装时无 map → initialRefreshPending=false，
    /// 加载期 terrain section 直接在 priority 900 prefix 下生成，不做整图/接缝标脏刷新（避免 ~8–9s 加载卡顿）。
    /// 若早期未装上（类型暂缺/HarmonyInstance 未就绪），首次 Game.UpdatePlay 的 WeatherCompatBootstrap.TryInitialize
    /// 重试；此时若已有 map 则 initialRefreshPending=true，保留只标脏候选接缝 section 的定向回退。
    /// </summary>
    internal static class SmoothTerrainSeamCompat
    {
        private const int WarnBindId = 8341730;
        private const int WarnFailedId = 8341731;
        private const int PriorityBeforeSmoothTerrain = 900; // SmoothTerrain 是 800；数值越大越先执行（Harmony 3）
        private static bool loggedPrebake;
        private static bool loggedError;
        private static bool loggedInitialRefresh;
        // 首次绑定/启用发生在加载期 section 已 Regenerate 之后：首次条件满足且已有地图时，只对含候选 void 格的
        // section 标脏 Terrain|Snow（只读扫描，与 Prefix 同条件），让旧 mesh 在 priority 900 prefix 下重新生成；
        // 不再 WholeMapChanged 整图（task-25 性能修正）；条件暂不满足则保留 pending。
        private static bool initialRefreshPending;

        internal static bool Installed { get; private set; }
        internal static bool Bound { get; private set; }

        private static MethodInfo shaderActiveGetter;
        private static MethodInfo regenerateMethod;
        private static FieldInfo drawerSectionsField;

        private static readonly AccessTools.FieldRef<SectionLayer, Section> SectionRef =
            AccessTools.FieldRefAccess<SectionLayer, Section>("section");

        [ThreadStatic] private static List<SeamlessTileGraph.NeighborInfo> neighbors;
        [ThreadStatic] private static List<NeighborTarget> neighborTargetsScratch;
        // 两遍扫描 / PollRefresh 共用的只读候选缓冲（避免每个 section 分配；Prefix 命中后复制到 state）。
        [ThreadStatic] private static List<Change> scratchCandidates;

        private struct Change
        {
            public int Index;
            public TerrainDef Original;
            public TerrainDef Backdrop;
        }

        private sealed class ChangeState
        {
            public Map Map;
            public List<Change> Changes;
        }

#if RIMEXODUS_DEV_PROBES
        private static int probeCalls;
        private static int probePrebakeCalls;
        private static int probeBaked;
        private static int probeRestored;
        private static int probeResidual;
        private static int probeSections;
        private static int probeSectionsMarked;
        private static int probeInitialRefresh;
#endif

        /// <summary>供离线探针/诊断：晚绑定回退是否还需要首次定向 section 刷新（早期安装且无 map 时为 false）。</summary>
        internal static bool InitialRefreshPending => initialRefreshPending;

        /// <summary>
        /// [StaticConstructorOnStartup] 早期引导（地图加载前）用：只检查 SmoothTerrain 类型/ShaderActive 属性是否存在，
        /// 不置 Installed、不打日志、不触碰 DA/WR；缺失时返回 false 留给首次 UpdatePlay bootstrap 重试。
        /// </summary>
        internal static bool CanInstallEarly()
        {
            try
            {
                var modType = FindTypeInLoadedAssemblies("ChaoticEnrico.SmoothTerrain.SmoothTerrainMod");
                var prop = modType?.GetProperty("ShaderActive", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                return prop?.GetGetMethod(true) != null;
            }
            catch { return false; }
        }

        private static bool HasLoadedMaps()
        {
            try
            {
                var game = Current.Game;
                return game != null && game.Maps != null && game.Maps.Count > 0;
            }
            catch { return false; }
        }

        internal static string StatusSummary()
        {
            var probe = "";
#if RIMEXODUS_DEV_PROBES
            probe = " smoothProbeCalls=" + probeCalls + " smoothProbePrebakeCalls=" + probePrebakeCalls
                + " smoothProbeBaked=" + probeBaked + " smoothProbeRestored=" + probeRestored
                + " smoothProbeResidual=" + probeResidual + " smoothProbeSectionsMarked=" + probeSectionsMarked
                + " smoothProbeInitialRefresh=" + probeInitialRefresh;
#endif
            return "smoothInstalled=" + Installed + " smoothBound=" + Bound
                + " smoothSetting=" + SettingText() + " smoothShader=" + ShaderActive() + probe;
        }

        /// <summary>
        /// 由 WeatherCompatBootstrap.GameUpdatePlayPrefix 每帧调用（含 completed 分支）：
        /// 首次满足 Bound + setting + native + ShaderActive 且已有可扫描 map 时，只对“含候选 void 格”的 section
        /// 标脏 Terrain|Snow（只读扫描，使用与 Prefix 相同的候选条件），让加载期已生成的 SmoothTerrain section
        /// 在我们的 priority 900 prefix 下重新生成；不再 WholeMapChanged 全部地图（避免 7 图加载后单帧数秒卡顿）。
        /// 条件暂不满足（map 未加载/Shader 后开/设置后开）时保留 pending；完成后只做一次。
        /// </summary>
        internal static void PollRefresh()
        {
            try
            {
                if (!initialRefreshPending || !Bound) return;
                var settings = WavesCompatMod.Settings;
                if (settings == null || !settings.smoothTerrainSeamFix) return;
                if (!NativeActive() || !ShaderActive()) return;
                var maps = Find.Maps;
                if (maps == null || maps.Count == 0) return;
                var voidDef = DefDatabase<TerrainDef>.GetNamedSilentFail("RimExodus_Void");
                if (voidDef == null) return;
                var list = neighbors ?? (neighbors = new List<SeamlessTileGraph.NeighborInfo>());
                var scratch = scratchCandidates ?? (scratchCandidates = new List<Change>());
                var marked = 0;
                var mapsSeen = 0;
                for (var i = 0; i < maps.Count; i++)
                {
                    var map = maps[i];
                    if (map == null || map.Disposed || map.mapDrawer == null) continue;
                    if (ReferenceEquals(MapGenerator.mapBeingGenerated, map)) continue;
                    try { if (IncrementalMapGenerator.IsGenerating(map)) continue; }
                    catch { }
                    var grid = map.terrainGrid;
                    if (grid == null || grid.topGrid == null) continue;
                    mapsSeen++;
                    var top = grid.topGrid;
                    list.Clear();
                    try { SeamlessTileGraph.PopulateNeighbors(map, list); }
                    catch { list.Clear(); }
                    if (list.Count == 0) continue;
                    var sections = drawerSectionsField.GetValue(map.mapDrawer) as Section[,];
                    if (sections == null) continue;
                    var len0 = sections.GetLength(0);
                    var len1 = sections.GetLength(1);
                    for (var sx = 0; sx < len0; sx++)
                    {
                        for (var sz = 0; sz < len1; sz++)
                        {
                            var sec = sections[sx, sz];
                            if (sec == null) continue;
                            scratch.Clear();
                            if (CollectCandidates(map, sec, voidDef, grid, top, list, scratch) <= 0) continue;
                            sec.dirtyFlags |= (ulong)MapMeshFlagDefOf.Terrain | (ulong)MapMeshFlagDefOf.Snow;
                            marked++;
                        }
                    }
                }
                if (mapsSeen == 0) return; // 还没有可用 map（加载中/生成中），保留 pending
                initialRefreshPending = false;
#if RIMEXODUS_DEV_PROBES
                probeInitialRefresh++;
                probeSectionsMarked += marked;
                WriteProbe();
#endif
                if (!loggedInitialRefresh)
                {
                    loggedInitialRefresh = true;
                    Log.Message("[RimExodus.Compat] smooth terrain seam compat: initial refresh (marked " + marked
                        + " seam sections on " + mapsSeen + " maps; sections regenerate under priority "
                        + PriorityBeforeSmoothTerrain + " prefix)");
                }
            }
            catch { }
        }

        internal static void Install(Harmony harmony)
        {
            if (Installed) return;
            Installed = true;
            initialRefreshPending = false;
            try
            {
                if (harmony == null)
                {
                    Bound = false;
                    Log.WarningOnce("[RimExodus.Compat] smooth terrain seam compat: inactive (no Harmony instance).", WarnFailedId);
                    return;
                }
                var modType = FindTypeInLoadedAssemblies("ChaoticEnrico.SmoothTerrain.SmoothTerrainMod");
                var prop = modType?.GetProperty("ShaderActive", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                shaderActiveGetter = prop?.GetGetMethod(true);
                if (shaderActiveGetter == null)
                {
                    Bound = false;
                    Log.Message("[RimExodus.Compat] smooth terrain seam compat: inactive (SmoothTerrain not loaded or ShaderActive missing); setting="
                        + SettingText() + " native=" + NativeActive());
                    return;
                }
                regenerateMethod = AccessTools.Method(typeof(SectionLayer_Terrain), "Regenerate", Type.EmptyTypes);
                drawerSectionsField = AccessTools.Field(typeof(MapDrawer), "sections");
                if (regenerateMethod == null || drawerSectionsField == null)
                {
                    Bound = false;
                    Log.WarningOnce("[RimExodus.Compat] smooth terrain seam compat: inactive (SectionLayer_Terrain.Regenerate="
                        + (regenerateMethod != null) + " MapDrawer.sections=" + (drawerSectionsField != null) + ").", WarnBindId);
                    return;
                }
                harmony.Patch(regenerateMethod,
                    prefix: new HarmonyMethod(AccessTools.Method(typeof(SmoothTerrainSeamCompat), nameof(Prefix)))
                    {
                        priority = PriorityBeforeSmoothTerrain
                    },
                    postfix: new HarmonyMethod(AccessTools.Method(typeof(SmoothTerrainSeamCompat), nameof(Postfix))),
                    finalizer: new HarmonyMethod(AccessTools.Method(typeof(SmoothTerrainSeamCompat), nameof(Finalizer))));
                Bound = true;
                // task-26：早期安装（地图加载前，Current.Game.Maps 为空）→ 不做 initial refresh（后续 section 生成时直接走 900 prefix）；
                // 只有晚绑定且已有 map（early 未装上、首次 UpdatePlay 才安装的回退路径）才保留定向标脏回退。
                initialRefreshPending = HasLoadedMaps();
                Log.Message("[RimExodus.Compat] smooth terrain seam compat: bound (owner=RimExodus.WavesCompat, SectionLayer_Terrain.Regenerate priority="
                    + PriorityBeforeSmoothTerrain + " > SmoothTerrain 800, host+neighbour maps); setting="
                    + SettingText() + " native=" + NativeActive() + " pendingInitialRefresh=" + initialRefreshPending);
            }
            catch (Exception error)
            {
                Bound = false;
                Log.WarningOnce("[RimExodus.Compat] smooth terrain seam compat: failed to initialise; inactive: " + error.Message, WarnFailedId);
            }
        }

        private static Type FindTypeInLoadedAssemblies(string fullName)
        {
            try
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm == null) continue;
                    try
                    {
                        var t = asm.GetType(fullName, false);
                        if (t != null) return t;
                    }
                    catch { }
                }
            }
            catch { }
            try { return AccessTools.TypeByName(fullName); }
            catch { return null; }
        }

        private static string SettingText()
        {
            try { return WavesCompatMod.Settings != null && WavesCompatMod.Settings.smoothTerrainSeamFix ? "true" : "false"; }
            catch { return "?"; }
        }

        private static bool NativeActive()
        {
            try { return RimExodus.SeamlessNativeRendering.Enabled; }
            catch { return false; }
        }

        private static bool ShaderActive()
        {
            try
            {
                if (shaderActiveGetter == null) return false;
                return (bool)shaderActiveGetter.Invoke(null, null);
            }
            catch { return false; }
        }

        private static bool IsRealTerrain(TerrainDef terrain, TerrainDef voidDef)
        {
            return terrain != null && !ReferenceEquals(terrain, voidDef) && !terrain.dontRender;
        }

        private static bool HasRealTerrainWithin3(TerrainGrid grid, Map map, int x, int z, TerrainDef voidDef)
        {
            var minX = Math.Max(0, x - 3);
            var maxX = Math.Min(map.Size.x - 1, x + 3);
            var minZ = Math.Max(0, z - 3);
            var maxZ = Math.Min(map.Size.z - 1, z + 3);
            for (var cz = minZ; cz <= maxZ; cz++)
            {
                for (var cx = minX; cx <= maxX; cx++)
                {
                    if (IsRealTerrain(grid.TerrainAt(new IntVec3(cx, 0, cz)), voidDef)) return true;
                }
            }
            return false;
        }

        /// <summary>条件 B：在邻图中找该格的替代地形（优先非水 solid，只有水时取水；只读）。</summary>
        private static TerrainDef FindBackdrop(int x, int z, List<NeighborTarget> targets, TerrainDef voidDef)
        {
            TerrainDef water = null;
            if (targets == null) return null;
            for (var i = 0; i < targets.Count; i++)
            {
                var t = targets[i];
                var nm = t.Map;
                if (nm == null || nm.Disposed || t.Grid == null) continue;
                // H2：offset 已由 NeighborViewOffset 按 native view 规则预解析（tileOrigin 差优先、>6 回退 link；
                // legacy 时等于 link.offset），每邻图只解析一次（缓存），不在此逐格投影。
                var lx = x - t.Offset.x;
                var lz = z - t.Offset.z;
                if (lx < 0 || lz < 0 || lx >= nm.Size.x || lz >= nm.Size.z) continue;
                var terrain = t.Grid.TerrainAt(new IntVec3(lx, 0, lz));
                if (!IsRealTerrain(terrain, voidDef)) continue;
                if (!terrain.IsWater) return terrain;
                if (water == null) water = terrain;
            }
            return water;
        }

        /// <summary>
        /// 只读候选收集（task-25 两遍扫描的“第一遍”，也是 PollRefresh 的 section 判定）：
        /// 对 section.CellRect 内 topGrid == RimExodus_Void 的格，按条件 A（本图 Chebyshev ≤3 有真实地形，
        /// 读未修改的 grid/topGrid）与条件 B（邻图真实地形，FindBackdrop）收集 (index, original, backdrop)。
        /// 不写 topGrid/terrainGrid；返回本次追加到 candidates 的数量。
        /// </summary>
        private static int CollectCandidates(Map map, Section section, TerrainDef voidDef, TerrainGrid grid,
            TerrainDef[] top, List<SeamlessTileGraph.NeighborInfo> list, List<Change> candidates)
        {
            if (map == null || section == null || voidDef == null || grid == null || top == null
                || list == null || list.Count == 0 || candidates == null) return 0;
            var rect = section.CellRect;
            // 先只检查 section 内是否有 void 格（大多数 section 直接跳过，PollRefresh 全图扫描更快）。
            var hasVoid = false;
            for (var z = rect.minZ; z <= rect.maxZ && !hasVoid; z++)
            {
                for (var x = rect.minX; x <= rect.maxX; x++)
                {
                    if (x < 0 || z < 0 || x >= map.Size.x || z >= map.Size.z) continue;
                    var idx = map.cellIndices.CellToIndex(x, z);
                    if (idx < 0 || idx >= top.Length) continue;
                    if (ReferenceEquals(top[idx], voidDef)) { hasVoid = true; break; }
                }
            }
            if (!hasVoid) return 0;

            // 条件 A 的快速剪枝：section 外扩 3 格内没有任何本图真实地形 → 该 section 不可能满足条件 A。
            var anyReal = false;
            var scanMinX = Math.Max(0, rect.minX - 3);
            var scanMaxX = Math.Min(map.Size.x - 1, rect.maxX + 3);
            var scanMinZ = Math.Max(0, rect.minZ - 3);
            var scanMaxZ = Math.Min(map.Size.z - 1, rect.maxZ + 3);
            for (var cz = scanMinZ; cz <= scanMaxZ && !anyReal; cz++)
            {
                for (var cx = scanMinX; cx <= scanMaxX; cx++)
                {
                    if (IsRealTerrain(grid.TerrainAt(new IntVec3(cx, 0, cz)), voidDef))
                    {
                        anyReal = true;
                        break;
                    }
                }
            }
            if (!anyReal) return 0;

            var start = candidates.Count;
            List<NeighborTarget> targets = null;
            for (var z = rect.minZ; z <= rect.maxZ; z++)
            {
                for (var x = rect.minX; x <= rect.maxX; x++)
                {
                    if (x < 0 || z < 0 || x >= map.Size.x || z >= map.Size.z) continue;
                    var idx = map.cellIndices.CellToIndex(x, z);
                    if (idx < 0 || idx >= top.Length) continue;
                    if (!ReferenceEquals(top[idx], voidDef)) continue;
                    // 条件 A：本图 Chebyshev ≤3 内有真实地形（只补接缝带，避免把整个邻图 void 环烘成地板）。
                    if (!HasRealTerrainWithin3(grid, map, x, z, voidDef)) continue;
                    // 条件 B：邻图覆盖该格的真实地形（优先非水 solid，否则水）。
                    // H2：第一次真正需要 backdrop 时才构建预解析目标（native view offset 缓存；每个 section 至多一次）。
                    if (targets == null)
                    {
                        targets = neighborTargetsScratch ?? (neighborTargetsScratch = new List<NeighborTarget>());
                        NeighborViewOffset.BuildTargets(map, list, NeighborViewOffset.NativeActive(), true, targets);
                    }
                    if (targets.Count == 0) continue;
                    var backdrop = FindBackdrop(x, z, targets, voidDef);
                    if (backdrop == null) continue;
                    candidates.Add(new Change { Index = idx, Original = top[idx], Backdrop = backdrop });
                }
            }
            return candidates.Count - start;
        }

        /// <summary>
        /// Prefix on Verse.SectionLayer_Terrain.Regenerate，Priority 900（先于 SmoothTerrain 的 800）。
        /// 对任意非生成中 map 的 section：仅补“接缝带”void 格（本图 3 格内有真实地形 + 邻图有真实地形）。
        /// </summary>
        private static bool Prefix(SectionLayer_Terrain __instance, out object __state)
        {
            __state = null;
            try
            {
                if (!Bound) return true;
                var settings = WavesCompatMod.Settings;
                if (settings == null || !settings.smoothTerrainSeamFix) return true;
                if (!NativeActive()) return true;
                if (!ShaderActive()) return true;
                if (__instance == null) return true;
                var section = SectionRef(__instance);
                var map = section != null ? section.map : null;
                if (map == null || map.Disposed) return true;
                if (ReferenceEquals(MapGenerator.mapBeingGenerated, map)) return true;
                try { if (IncrementalMapGenerator.IsGenerating(map)) return true; }
                catch { }
                var voidDef = DefDatabase<TerrainDef>.GetNamedSilentFail("RimExodus_Void");
                if (voidDef == null) return true;
                var grid = map.terrainGrid;
                if (grid == null || grid.topGrid == null) return true;
#if RIMEXODUS_DEV_PROBES
                probeCalls++;
                WriteProbe();
#endif

                var list = neighbors ?? (neighbors = new List<SeamlessTileGraph.NeighborInfo>());
                list.Clear();
                try { SeamlessTileGraph.PopulateNeighbors(map, list); }
                catch { list.Clear(); }
                if (list.Count == 0) return true;

                var top = grid.topGrid;
                // 两遍扫描（task-25）：第一遍只读原始 topGrid/terrainGrid 收集候选 (index, original, backdrop)，
                // 不写 topGrid —— 避免先前临时填充的格被后续格的 HasRealTerrainWithin3 当成“本图真实地形”，
                // 使填充链沿扫描方向扩展出原始 ≤3 格接缝带。CollectCandidates 与 PollRefresh 共用同一套只读条件。
                var scratch = scratchCandidates ?? (scratchCandidates = new List<Change>());
                scratch.Clear();
                var count = CollectCandidates(map, section, voidDef, grid, top, list, scratch);
                // 第二遍：第一遍全部完成后（无异常）复制候选、统一写入 topGrid 并保存 state；
                // 异常时 catch 里按 state 还原已写格（未写则 state 为空、无副作用）。
                ChangeState state = null;
                if (count > 0)
                {
                    var candidates = new List<Change>(scratch);
                    state = new ChangeState { Map = map, Changes = candidates };
                    __state = state;
                    for (var i = 0; i < candidates.Count; i++)
                    {
                        var c = candidates[i];
                        if (c.Index >= 0 && c.Index < top.Length && c.Backdrop != null) top[c.Index] = c.Backdrop;
                    }
                }
                if (state != null)
                {
#if RIMEXODUS_DEV_PROBES
                    probePrebakeCalls++;
                    probeSections++;
                    probeBaked += state.Changes.Count;
                    WriteProbe();
#endif
                    if (!loggedPrebake)
                    {
                        loggedPrebake = true;
                        Log.Message("[RimExodus.Compat] smooth terrain seam compat: pre-bake active (seam-band RimExodus_Void cells filled from neighbours; restored after Regenerate)");
                    }
                }
                return true;
            }
            catch (Exception error)
            {
                RestoreState(__state);
                __state = null;
                if (!loggedError)
                {
                    loggedError = true;
                    Log.Warning("[RimExodus.Compat] smooth terrain seam compat: prefix failed (restored, continuing original): " + error.Message);
                }
                return true;
            }
        }

        private static void Postfix(object __state)
        {
            RestoreState(__state);
        }

        private static Exception Finalizer(Exception __exception, object __state)
        {
            RestoreState(__state);
            return __exception;
        }

        private static void RestoreState(object stateObj)
        {
            try
            {
                var state = stateObj as ChangeState;
                if (state == null || state.Map == null) return;
                var grid = state.Map.terrainGrid;
                var top = grid != null ? grid.topGrid : null;
                if (top == null || state.Changes == null) return;
                for (var i = 0; i < state.Changes.Count; i++)
                {
                    var c = state.Changes[i];
                    if (c.Index >= 0 && c.Index < top.Length) top[c.Index] = c.Original;
                }
#if RIMEXODUS_DEV_PROBES
                for (var i = 0; i < state.Changes.Count; i++)
                {
                    var c = state.Changes[i];
                    if (c.Index >= 0 && c.Index < top.Length && ReferenceEquals(top[c.Index], c.Original)) probeRestored++;
                    else probeResidual++;
                }
#endif
                state.Changes.Clear();
#if RIMEXODUS_DEV_PROBES
                WriteProbe();
#endif
            }
            catch { }
        }

#if RIMEXODUS_DEV_PROBES
        private static void WriteProbe()
        {
            try
            {
                var dir = Environment.GetEnvironmentVariable("TEMP");
                if (string.IsNullOrEmpty(dir)) return;
                if (!System.IO.File.Exists(System.IO.Path.Combine(dir, "rex-smooth-probe"))) return;
                System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "rex-smooth-probe.txt"),
                    "calls=" + probeCalls + " prebakeCalls=" + probePrebakeCalls + " sections=" + probeSections
                    + " baked=" + probeBaked + " restored=" + probeRestored + " residual=" + probeResidual
                    + " sectionsMarked=" + probeSectionsMarked + " initialRefresh=" + probeInitialRefresh + "\n");
            }
            catch { }
        }
#endif
    }
}
