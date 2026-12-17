using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimExodus;
using RimExodus.Maps;
using UnityEngine;
using Verse;
using WaylithMat = Waylith.Rendering.Material;
using WaylithShader = Waylith.Rendering.Shader;
using WaylithDrawRange = Waylith.Rendering.DrawPropertyRange;
using Vector4N = System.Numerics.Vector4;

namespace RimExodusWaves
{
    /// <summary>
    /// bug236：WR/vanilla 天气 overlay（Mote 类 shader：WR_MoteTree / WR_MoteGround / Core Mote）
    /// 的世界空间 alpha 渐变带（解析式，无第二 sampler / 无 mask Texture2D）。
    ///
    /// 背景：第一版用第二张 mask Texture2D + binding=2 sampler 在 Waylith 上触发 GPU 设备丢失
    /// （WriteInvalidEXT，强制 Rain 4–7s 必崩；无第二 sampler/单 sampler 稳定）。现改为解析式：
    /// - 1.7/Shaders/WavesWeatherFade.{vert,frag}.glsl：vertex 仍输出 host-display XZ `vWorldXZ`；
    ///   fragment 仅保留与 Mote 相同的单一 `_MainTex` sampler（binding=1），MaterialUniforms 追加
    ///   6 条边 `vec4 _WavesEdge0..5`（nx,nz,c,0；单位外法线）与 `_WavesMaskParams`（x=边数,y=band）。
    ///   片元用 `f = min_e (c_e - n_e·worldXZ)`、`w = smoothstep(clamp01(f/band))` 乘 alpha。
    /// - 1.7/Defs/ShaderDefs/WavesWeatherFade.xml 仍定义 3 个 ShaderDef（pipeline 同 Core Mote /
    ///   WR_MoteTree / WR_MoteGround）。
    /// - `DaWeatherFadeField` 计算每张有签名图的 fade 边（邻图签名不同）与本地 (nx,nz,c)；
    ///   邻图本地→host display 的 offset 来自 `SeamlessViewProjection.TryProject`，
    ///   `c_display = c_local + n·offset`。
    /// - `WetterMod.WetterZeichnen` prefix/postfix/finalizer 包住 WR weather 绘制；Waylith
    ///   `MeshDrawSubmission.Enqueue` Priority.First prefix 按当前 `MapRenderPlan.CurrentNativeView.Source`
    ///   找到 field entry（有 fade 边时），把源材质（shader key `Mote`/`WR_MoteTree`/`WR_MoteGround`）
    ///   换成按 sourceMat 缓存的 fade 材质副本，并每帧写入该图 display 坐标下的边线与 mask 参数；
    ///   随后 REF `SubmissionPatch` 做 clip/freeze（Freeze 把材质属性冻结进 command，故按 sourceMat
    ///   共享的 fade 材质对同帧多图多 command 安全）。保留 Mesh/Matrix/Pass/Instancing/Layer/Storage。
    /// - 软绑定：`ShaderRegistry.TryResolve` 反射 + `DefDatabase&lt;ShaderDef&gt;` 校验；缺失/不支持/异常
    ///   全部 fail-open 原样返回 command；复用 master 反门控 `rex-da-weather-blend-off`（30 帧节流）。
    ///   每帧零分配；换 Game / Map.Dispose 失效 field 并释放 fade 材质缓存。
    /// </summary>
    internal static class WeatherOverlayFade
    {
        private const int ShaderRetryFrames = 30;
        private const int MaxFieldMaps = 16;
        private const int MaxNeighborsScratch = 16;
        private const int MaxEdgeSlots = 6;
        private const int GateCheckFrames = 30;

        internal static bool Installed { get; private set; }
        internal static bool Bound { get; private set; }
        internal static string BindFailure { get; private set; }

        private static bool loggedBindFailure;
        private static bool loggedMissingShader;
        private static bool loggedRuntimeError;
        private static bool loggedFieldError;
        private static bool loggedEnqueueError;
        private static int gateCheckedFrame = -99999;
        private static bool gateOff;

        // ---- shader resolution (soft) ----
        private static bool shadersReady;
        private static int shaderAttemptFrame = -99999;
        private static bool tryResolveLookedUp;
        private static MethodInfo tryResolveMethod;
        private static WaylithShader fadeMoteShader;
        private static WaylithShader fadeMoteTreeShader;
        private static WaylithShader fadeMoteGroundShader;

        // ---- property ids ----
        private static readonly int IdColor = Shader.PropertyToID("_Color");
        private static readonly int IdColor2 = Shader.PropertyToID("_Color2");
        private static readonly int IdMainTex = Shader.PropertyToID("_MainTex");
        private static readonly int IdMaskParams = Shader.PropertyToID("_WavesMaskParams");
        private static readonly int[] EdgeIds =
        {
            Shader.PropertyToID("_WavesEdge0"),
            Shader.PropertyToID("_WavesEdge1"),
            Shader.PropertyToID("_WavesEdge2"),
            Shader.PropertyToID("_WavesEdge3"),
            Shader.PropertyToID("_WavesEdge4"),
            Shader.PropertyToID("_WavesEdge5")
        };

        // ---- WetterZeichnen scope ----
        [ThreadStatic] private static bool weatherDrawActive;

        // ---- field state (host + visible neighbors, local fade edge lines) ----
        private static bool fieldBuilt;
        private static int fieldFrame = -1;

        private struct MapDesc
        {
            internal Map map;
            internal float offX;
            internal float offZ;
        }

        private sealed class FieldEntry
        {
            internal Map map;
            internal int tileId;
            internal int sizeX;
            internal int sizeZ;
            internal float offsetX;
            internal float offsetZ;
            internal string overlaySig;
            internal List<Vector2> polygonLocal;
            internal int polygonEdgeCount;
            internal int[] edgeTile;
            internal int fadeEdgeCount;
            internal readonly DaWeatherFadeField.FadeEdge[] edges =
                new DaWeatherFadeField.FadeEdge[MaxEdgeSlots];
            internal ulong neighborHash;
        }

        private static readonly List<FieldEntry> fieldEntries = new List<FieldEntry>(MaxFieldMaps);
        private static readonly List<SeamlessTileGraph.NeighborInfo> neighborScratch =
            new List<SeamlessTileGraph.NeighborInfo>(MaxNeighborsScratch);
        private static readonly MapDesc[] descScratch = new MapDesc[MaxFieldMaps];
        private static int descCount;
        private static Type daNullOverlayType;
        private static bool daNullOverlayLookedUp;
        private static bool wrWeatherTypeFound;

        // ---- fade material cache (per source Waylith Material) ----
        private sealed class FadeMatEntry
        {
            internal WaylithMat material;
            internal int variant;
        }

        private static readonly Dictionary<WaylithMat, FadeMatEntry> fadeMaterials =
            new Dictionary<WaylithMat, FadeMatEntry>(64);

        // ================= install / bind =================

        internal static void Install(Harmony harmony)
        {
            if (Installed) return;
            Installed = true;
            try
            {
                daNullOverlayType = AccessTools.TypeByName("DynamicAtmosphere.DA_NullOverlay");
            }
            catch { daNullOverlayType = null; }
            try
            {
                var enqueue = AccessTools.Method(typeof(Waylith.Rendering.MeshDrawSubmission), "Enqueue",
                    new[] { typeof(Waylith.Rendering.MeshDrawCommand).MakeByRefType() });
                var prefix = AccessTools.Method(typeof(WeatherOverlayFade), nameof(EnqueuePrefix));
                if (enqueue != null && prefix != null)
                {
                    harmony.Patch(enqueue, prefix: new HarmonyMethod(prefix) { priority = Priority.First });
                    Bound = true;
                }
                else
                {
                    BindFailure = "Waylith MeshDrawSubmission.Enqueue(ref MeshDrawCommand) not found";
                    LogBindFailureOnce(BindFailure);
                }
            }
            catch (Exception error)
            {
                Bound = false;
                BindFailure = error.Message;
                LogBindFailureOnce(BindFailure);
            }
            try
            {
                var wt = AccessTools.TypeByName("LivingWeather.WetterMod");
                var method = wt?.GetMethod("WetterZeichnen", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (method != null)
                {
                    wrWeatherTypeFound = true;
                    var prefix = AccessTools.Method(typeof(WeatherOverlayFade), nameof(WetterPrefix));
                    var postfix = AccessTools.Method(typeof(WeatherOverlayFade), nameof(WetterPostfix));
                    var finalizer = AccessTools.Method(typeof(WeatherOverlayFade), nameof(WetterFinalizer));
                    harmony.Patch(method,
                        prefix: prefix != null ? new HarmonyMethod(prefix) : null,
                        postfix: postfix != null ? new HarmonyMethod(postfix) : null,
                        finalizer: finalizer != null ? new HarmonyMethod(finalizer) : null);
                }
            }
            catch (Exception error)
            {
                LogWarningOnce("weather overlay fade: WetterZeichnen patch failed: " + error.Message);
            }
            try
            {
                var dispose = AccessTools.Method(typeof(Map), "Dispose", Type.EmptyTypes);
                if (dispose != null)
                {
                    var postfix = AccessTools.Method(typeof(WeatherOverlayFade), nameof(OnMapDisposePostfix));
                    if (postfix != null) harmony.Patch(dispose, postfix: new HarmonyMethod(postfix));
                }
            }
            catch { }
            try
            {
                var gameSetter = AccessTools.Method(typeof(Current), "set_Game")
                    ?? AccessTools.PropertySetter(typeof(Current), nameof(Current.Game));
                if (gameSetter != null)
                {
                    var prefix = AccessTools.Method(typeof(WeatherOverlayFade), nameof(OnGameChangingPrefix));
                    if (prefix != null) harmony.Patch(gameSetter, prefix: new HarmonyMethod(prefix));
                }
            }
            catch { }
        }

        private static void LogBindFailureOnce(string reason)
        {
            if (loggedBindFailure) return;
            loggedBindFailure = true;
            Log.Warning("[RimExodus.Compat] weather overlay fade binding failed (" + reason + "); overlay alpha stays unfaded.");
        }

        private static void LogWarningOnce(string message)
        {
            if (loggedRuntimeError) return;
            loggedRuntimeError = true;
            Log.Warning("[RimExodus.Compat] " + message);
        }

        internal static string StatusSummary()
        {
            if (!Installed) return "deferred";
            if (!Bound) return "unbound";
            if (!shadersReady) return "noShaders";
            if (!wrWeatherTypeFound) return "noWR";
            if (gateOff) return "gateOff";
            return fieldBuilt ? "world" : "idle";
        }

        private static void ResetField()
        {
            fieldFrame = -1;
            fieldBuilt = false;
            fieldEntries.Clear();
            descCount = 0;
        }

        private static void ClearFadeMaterials()
        {
            if (fadeMaterials.Count == 0) return;
            foreach (var pair in fadeMaterials)
            {
                var entry = pair.Value;
                if (entry?.material == null) continue;
                try { entry.material.Dispose(); } catch { }
            }
            fadeMaterials.Clear();
        }

        private static void ReleaseAll()
        {
            ResetField();
            ClearFadeMaterials();
        }

        private static void OnGameChangingPrefix()
        {
            try { ReleaseAll(); } catch { }
        }

        private static void OnMapDisposePostfix(Map __instance)
        {
            try
            {
                ResetField();
                ClearFadeMaterials();
            }
            catch { }
        }

        // ================= gate / WetterZeichnen scope =================

        private static bool RefreshGate(int frame)
        {
            if (gateCheckedFrame >= 0 && frame - gateCheckedFrame < GateCheckFrames) return gateOff;
            gateCheckedFrame = frame;
            var off = false;
            try
            {
                off = System.IO.File.Exists(System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                    DaWeatherBlend.GateOffName));
            }
            catch { off = false; }
            if (off && !gateOff)
            {
                ResetField();
            }
            gateOff = off;
            return gateOff;
        }

        internal static void WetterPrefix(Map __0)
        {
            try
            {
                weatherDrawActive = true;
                if (!Bound) return;
                var frame = Time.frameCount;
                if (RefreshGate(frame)) return;
                MapRenderPlan plan;
                try { plan = MapRenderPlan.CurrentNativeView; }
                catch { plan = null; }
                if (plan == null) return;
                if (fieldFrame != frame) EnsureFieldForFrame(frame);
            }
            catch (Exception error)
            {
                ResetField();
                fieldFrame = Time.frameCount;
                if (!loggedFieldError)
                {
                    loggedFieldError = true;
                    Log.Warning("[RimExodus.Compat] weather overlay fade field error (" + error.Message
                        + "); overlay commands stay unchanged this frame.");
                }
            }
        }

        internal static void WetterPostfix()
        {
            weatherDrawActive = false;
        }

        internal static Exception WetterFinalizer(Exception __exception)
        {
            weatherDrawActive = false;
            return __exception;
        }

        // ================= shaders =================

        private static bool EnsureShaders()
        {
            if (shadersReady) return true;
            if (!UnityEngine.Shader.EngineRegistryReady) return false;
            var frame = -1;
            try { frame = Time.frameCount; } catch { }
            if (shaderAttemptFrame >= 0 && frame - shaderAttemptFrame < ShaderRetryFrames) return false;
            shaderAttemptFrame = frame;
            if (!tryResolveLookedUp)
            {
                tryResolveLookedUp = true;
                try
                {
                    var regType = AccessTools.TypeByName("Waylith.Rendering.ShaderRegistry");
                    if (regType != null)
                    {
                        tryResolveMethod = regType.GetMethod("TryResolve",
                            BindingFlags.Public | BindingFlags.Static, null,
                            new[] { typeof(string), typeof(WaylithShader).MakeByRefType() }, null);
                    }
                }
                catch { tryResolveMethod = null; }
            }
            if (tryResolveMethod == null) return false;
            if (!TryResolveFadeShader("WavesFadeMote", out fadeMoteShader)
                || !TryResolveFadeShader("WavesFadeMoteTree", out fadeMoteTreeShader)
                || !TryResolveFadeShader("WavesFadeMoteGround", out fadeMoteGroundShader))
            {
                if (!loggedMissingShader)
                {
                    loggedMissingShader = true;
                    Log.Warning("[RimExodus.Compat] weather overlay fade disabled: required shader defs "
                        + "(WavesFadeMote/WavesFadeMoteTree/WavesFadeMoteGround) are missing or unsupported.");
                }
                return false;
            }
            shadersReady = true;
            return true;
        }

        private static bool TryResolveFadeShader(string defName, out WaylithShader shader)
        {
            shader = null;
            try
            {
                if (DefDatabase<ShaderDef>.GetNamedSilentFail(defName) == null) return false;
                if (tryResolveMethod == null) return false;
                var args = new object[] { defName, null };
                var ok = tryResolveMethod.Invoke(null, args);
                if (!(ok is bool) || !(bool)ok) return false;
                shader = args[1] as WaylithShader;
                if (shader == null || shader.HasErrors) { shader = null; return false; }
                return true;
            }
            catch
            {
                shader = null;
                return false;
            }
        }

        private static WaylithShader FadeShaderForVariant(int variant)
        {
            switch (variant)
            {
                case 0: return fadeMoteShader;
                case 1: return fadeMoteTreeShader;
                case 2: return fadeMoteGroundShader;
                default: return null;
            }
        }

        // ================= overlay signature / field =================

        private static string OverlaySignatureOfMap(Map map)
        {
            try
            {
                if (map == null || map.Disposed) return string.Empty;
                var wm = map.weatherManager;
                if (wm == null) return string.Empty;
                var def = wm.curWeather;
                if (def == null) return string.Empty;
                var worker = def.Worker;
                if (worker == null) return string.Empty;
                var overlays = worker.overlays;
                if (overlays == null || overlays.Count == 0) return string.Empty;
                if (!daNullOverlayLookedUp)
                {
                    daNullOverlayLookedUp = true;
                    try { daNullOverlayType = AccessTools.TypeByName("DynamicAtmosphere.DA_NullOverlay"); }
                    catch { daNullOverlayType = null; }
                }
                for (var i = 0; i < overlays.Count; i++)
                {
                    var ov = overlays[i];
                    if (ov == null) continue;
                    if (daNullOverlayType != null && daNullOverlayType.IsInstanceOfType(ov)) continue;
                    return def.defName ?? string.Empty;
                }
                return string.Empty;
            }
            catch { return string.Empty; }
        }

        private static bool AddDesc(Map map, float offX, float offZ)
        {
            if (descCount >= descScratch.Length) return false;
            descScratch[descCount++] = new MapDesc { map = map, offX = offX, offZ = offZ };
            return true;
        }

        private static void CollectVisibleMaps()
        {
            descCount = 0;
            Map host = DaWeatherBlend.ResolveFrameHost(null);
            if (!DaWeatherBlend.IsEligibleMap(host)) return;
            AddDesc(host, 0f, 0f);
            neighborScratch.Clear();
            try { SeamlessTileGraph.PopulateNeighbors(host, neighborScratch); }
            catch { neighborScratch.Clear(); }
            for (var i = 0; i < neighborScratch.Count && descCount < descScratch.Length; i++)
            {
                var nmap = neighborScratch[i].map;
                if (nmap == null || nmap.Disposed) continue;
                try
                {
                    if (SeamlessDormancyManager.IsDormant(nmap)) continue;
                    if (IncrementalMapGenerator.IsGenerating(nmap)) continue;
                }
                catch { continue; }
                // 与 REF CollectViews 的可见图过滤保持一致（null/disposed/generating/dormant/投影）。
                if (!SeamlessViewProjection.TryProject(nmap, Vector3.zero, host, out var projected)) continue;
                AddDesc(nmap, projected.x, projected.z);
            }
        }

        private static void EnsureFieldForFrame(int frame)
        {
            fieldFrame = frame;
            if (!Bound) return;
            if (!EnsureShaders())
            {
                fieldBuilt = false;
                return;
            }
            CollectVisibleMaps();
            if (descCount == 0)
            {
                fieldEntries.Clear();
                fieldBuilt = false;
                return;
            }
            var dirty = !fieldBuilt || fieldEntries.Count != descCount;
            if (!dirty)
            {
                for (var i = 0; i < descCount; i++)
                {
                    var e = fieldEntries[i];
                    var d = descScratch[i];
                    if (!ReferenceEquals(e.map, d.map) || e.offsetX != d.offX || e.offsetZ != d.offZ)
                    {
                        dirty = true;
                        break;
                    }
                    try
                    {
                        if (e.tileId != d.map.Tile.tileId || e.sizeX != d.map.Size.x || e.sizeZ != d.map.Size.z)
                        {
                            dirty = true;
                            break;
                        }
                    }
                    catch { dirty = true; break; }
                    var sig = OverlaySignatureOfMap(e.map);
                    if (!string.Equals(sig, e.overlaySig, StringComparison.Ordinal))
                    {
                        dirty = true;
                        break;
                    }
                    if (ComputeNeighborHash(e) != e.neighborHash)
                    {
                        dirty = true;
                        break;
                    }
                }
            }
            if (dirty) RebuildFieldEntries();
        }

        private static void FailField()
        {
            fieldEntries.Clear();
            fieldBuilt = false;
        }

        private static void RebuildFieldEntries()
        {
            fieldEntries.Clear();
            for (var i = 0; i < descCount; i++)
            {
                var d = descScratch[i];
                var entry = new FieldEntry
                {
                    map = d.map,
                    offsetX = d.offX,
                    offsetZ = d.offZ
                };
                try
                {
                    var tile = d.map.Tile;
                    if (!tile.Valid)
                    {
                        FailField();
                        return;
                    }
                    entry.tileId = tile.tileId;
                    entry.sizeX = d.map.Size.x;
                    entry.sizeZ = d.map.Size.z;
                    var polygon = SeamlessPolygonGeometry.BuildPolygonVertices(entry.tileId, entry.sizeX);
                    if (polygon == null || polygon.Count < 3)
                    {
                        FailField();
                        return;
                    }
                    entry.polygonLocal = new List<Vector2>(polygon);
                    entry.polygonEdgeCount = polygon.Count;
                    entry.edgeTile = new int[entry.polygonEdgeCount];
                    for (var k = 0; k < entry.edgeTile.Length; k++) entry.edgeTile[k] = -1;
                    entry.overlaySig = OverlaySignatureOfMap(d.map);

                    var neighborSigs = new string[entry.polygonEdgeCount];
                    for (var k = 0; k < neighborSigs.Length; k++) neighborSigs[k] = string.Empty;
                    neighborScratch.Clear();
                    try { SeamlessTileGraph.PopulateNeighbors(entry.map, neighborScratch); }
                    catch { neighborScratch.Clear(); }
                    for (var n = 0; n < neighborScratch.Count; n++)
                    {
                        var nmap = neighborScratch[n].map;
                        if (nmap == null || nmap.Disposed) continue;
                        int ntile;
                        try
                        {
                            if (!nmap.Tile.Valid) continue;
                            ntile = nmap.Tile.tileId;
                        }
                        catch { continue; }
                        var edge = ResolveEdgeForNeighbor(entry, ntile);
                        if (edge < 0) continue;
                        neighborSigs[edge] = OverlaySignatureOfMap(nmap);
                    }
                    entry.neighborHash = ComputeNeighborHash(entry);
                    var mask = DaWeatherFadeField.ComputeFadeMask(entry.overlaySig, neighborSigs, entry.polygonEdgeCount);
                    entry.fadeEdgeCount = DaWeatherFadeField.BuildFadeEdges(entry.polygonLocal, mask, entry.edges);
                    fieldEntries.Add(entry);
                }
                catch
                {
                    FailField();
                    return;
                }
            }
            fieldBuilt = true;
        }

        private static int ResolveEdgeForNeighbor(FieldEntry entry, int neighborTileId)
        {
            if (entry.edgeTile == null) return -1;
            for (var e = 0; e < entry.edgeTile.Length; e++)
            {
                if (entry.edgeTile[e] == neighborTileId) return e;
            }
            int edge;
            try { edge = WorldTileGeometry.FindNeighborIndex(entry.tileId, neighborTileId); }
            catch { edge = -1; }
            if (edge < 0 || edge >= entry.edgeTile.Length) return -1;
            if (entry.edgeTile[edge] != -1 && entry.edgeTile[edge] != neighborTileId) return -1;
            entry.edgeTile[edge] = neighborTileId;
            return edge;
        }

        private static ulong MixHash(ulong hash, int value)
        {
            unchecked
            {
                hash ^= (uint)value;
                hash *= 1099511628211UL;
                return hash;
            }
        }

        private static ulong ComputeNeighborHash(FieldEntry entry)
        {
            var hash = 1469598103934665603UL;
            neighborScratch.Clear();
            try { SeamlessTileGraph.PopulateNeighbors(entry.map, neighborScratch); }
            catch { neighborScratch.Clear(); }
            var count = 0;
            for (var i = 0; i < neighborScratch.Count; i++)
            {
                var nmap = neighborScratch[i].map;
                if (nmap == null || nmap.Disposed) continue;
                int ntile;
                try
                {
                    if (!nmap.Tile.Valid) continue;
                    ntile = nmap.Tile.tileId;
                }
                catch { continue; }
                var edge = ResolveEdgeForNeighbor(entry, ntile);
                if (edge < 0) continue;
                var nsig = OverlaySignatureOfMap(nmap);
                hash = MixHash(hash, edge);
                hash = MixHash(hash, nsig != null ? nsig.GetHashCode() : 0);
                count++;
            }
            hash = MixHash(hash, count);
            return hash;
        }

        private static FieldEntry FindEntry(Map map)
        {
            if (map == null) return null;
            for (var i = 0; i < fieldEntries.Count; i++)
            {
                if (ReferenceEquals(fieldEntries[i].map, map)) return fieldEntries[i];
            }
            return null;
        }

        // ================= Enqueue patch =================

        internal static bool EnqueuePrefix(ref Waylith.Rendering.MeshDrawCommand command)
        {
            try
            {
                if (!weatherDrawActive || !Bound || gateOff || !shadersReady) return true;
                MapRenderPlan plan;
                try { plan = MapRenderPlan.CurrentNativeView; }
                catch { plan = null; }
                if (plan == null) return true;
                var map = plan.Source;
                if (map == null) return true;
                var entry = FindEntry(map);
                if (entry == null || entry.fadeEdgeCount <= 0) return true;
                var sourceMat = command.Material;
                if (sourceMat == null) return true;
                var shader = sourceMat.Shader;
                if (shader == null) return true;
                var key = shader.Key;
                int variant;
                if (string.Equals(key, "WR_MoteTree", StringComparison.Ordinal)) variant = 1;
                else if (string.Equals(key, "WR_MoteGround", StringComparison.Ordinal)) variant = 2;
                else if (string.Equals(key, "Mote", StringComparison.Ordinal)) variant = 0;
                else return true;
                var fadeShader = FadeShaderForVariant(variant);
                if (fadeShader == null) return true;
                if (!fadeMaterials.TryGetValue(sourceMat, out var matEntry) || matEntry == null)
                {
                    matEntry = new FadeMatEntry();
                    fadeMaterials[sourceMat] = matEntry;
                }
                if (matEntry.material == null || matEntry.variant != variant)
                {
                    if (matEntry.material != null)
                    {
                        try { matEntry.material.Dispose(); } catch { }
                        matEntry.material = null;
                    }
                    matEntry.material = new WaylithMat(fadeShader, "WavesWeatherFade");
                    matEntry.variant = variant;
                }
                var dst = matEntry.material;
                var srcQueue = sourceMat.RenderQueue;
                if (dst.RenderQueue != srcQueue) dst.RenderQueue = srcQueue;
                var colour = sourceMat.Color;
                dst.SetColor(IdColor, new Vector4N(colour.r, colour.g, colour.b, colour.a));
                if (sourceMat.TryGetColor(IdColor2, out var c2))
                    dst.SetColor(IdColor2, c2);
                else
                    dst.SetColor(IdColor2, new Vector4N(1f, 1f, 1f, 1f));
                dst.SetTexture(IdMainTex, sourceMat.MainTexture);
                dst.MainTextureScale = sourceMat.MainTextureScale;
                dst.MainTextureOffset = sourceMat.MainTextureOffset;

                // 写入该图在 host-display 坐标下的 fade 边线：
                // local 边 (n, c_local) → display c = c_local + n·offset（offset: local → display）。
                for (var i = 0; i < MaxEdgeSlots; i++)
                {
                    if (i < entry.fadeEdgeCount)
                    {
                        var e = entry.edges[i];
                        var cDisplay = e.c + e.nx * entry.offsetX + e.nz * entry.offsetZ;
                        dst.SetVector(EdgeIds[i], new Vector4N(e.nx, e.nz, cDisplay, 0f));
                    }
                    else
                    {
                        dst.SetVector(EdgeIds[i], new Vector4N(0f, 0f, 0f, 0f));
                    }
                }
                dst.SetVector(IdMaskParams, new Vector4N(entry.fadeEdgeCount, DaWeatherFadeField.Band, 0f, 0f));

                command = new Waylith.Rendering.MeshDrawCommand(
                    command.Mesh, dst, default(WaylithDrawRange), command.Matrix, command.SubmeshIndex,
                    command.PassId, command.Instancing, command.RenderQueueOverride, command.Layer,
                    command.Storage);
                return true;
            }
            catch (Exception error)
            {
                if (!loggedEnqueueError)
                {
                    loggedEnqueueError = true;
                    Log.Warning("[RimExodus.Compat] weather overlay fade Enqueue error (" + error.Message
                        + "); command kept unchanged.");
                }
                return true;
            }
        }
    }
}
