using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimExodus;
using RimExodus.Maps;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// bug236：Dynamic Atmosphere 降水（MapPrecip / MapRipples）世界空间化 + 24 格边界渐变带。
    /// 由 DaWeatherBlend 在 DA Draw swap 期间把 blendState.precip 写成零强度占位（抑制原生真实强度），
    /// 并在 EndDraw（同一 MapRenderScope）调用 DrawPrecip：
    /// - 每图 own state 的 precip 层（最多 2 层，读自 orig state）各自按 kind 计算 fade mask：
    ///   fade 边 = 邻图 own state 同 kind intensity &lt; 本图 intensity - 0.01；B = min 邻同 kind intensity；
    ///   f=min 内侧距离、w=smoothstep(clamp01(f/24))、level= B + (own-B)*smoothstep((k+0.5)/96)；
    /// - 无 fade 边：整图 uniform（复用 MeshPool.wholeMapPlane + 与 DA 原生相同的材质/uniform/位置）；
    /// - 有 fade 边：复用 DaHazeGeometry 的精确 Voronoi + 96 级条带几何（0.25 格/级；按 mask 缓存 mesh；
    ///   材质按层/级缓存），
    ///   每级一份 Material，renderQueue 3620+i；Ripples（Rain/Blood, settings.mapRipples）用 MapRipples
    ///   shader、queue 3000、高度 AltitudeFor(8)+0.01，共用同一 geometry/mask/强度缩放。
    /// 全部 uniform/坐标/高度/层逐项照搬 DA MapComponent_Atmosphere.Draw（decomp 行 3194-3242）。
    /// 绑定/条件/settings 任一缺失 → PrecipBound=false 或 CanTakeOverPrecip=false，DaWeatherBlend 回退
    /// 每图 own precip 的 DA 原生路径（不串图、无渐变）；运行期异常只禁用 precip 部分并清理缓存。
    /// </summary>
    internal static partial class DaHazeWorld
    {
        private const int PrecipRenderQueueBase = 3620;
        private const int RippleRenderQueue = 3000;
        private const int PrecipLayerCap = 2;
        private const int PrecipSlotCount = 2 + DaHazeGeometry.Levels; // 0=uniform/interior, 1=edge, 2+k=level k
        private const float PrecipStateThreshold = 0.005f;

        // MapPrecip / MapRipples uniforms（与 DA MapComponent_Atmosphere 同名；_Wind/_MapTime/_Day 复用主 partial 的 Id）。
        private static readonly int IdKind = Shader.PropertyToID("_Kind");
        private static readonly int IdIntensity = Shader.PropertyToID("_Intensity");
        private static readonly int IdColor = Shader.PropertyToID("_Color");
        private static readonly int IdSize = Shader.PropertyToID("_Size");
        private static readonly int IdSpeed = Shader.PropertyToID("_Speed");
        private static readonly int IdDrift = Shader.PropertyToID("_Drift");
        private static readonly int IdSeed = Shader.PropertyToID("_Seed");
        private static readonly int IdPixelCells = Shader.PropertyToID("_PixelCells");
        private static readonly int IdCover = Shader.PropertyToID("_Cover");
        private static readonly int IdScale = Shader.PropertyToID("_Scale");
        private static readonly int IdCloudMask = Shader.PropertyToID("_CloudMask");
        private static readonly int IdRoofMask = Shader.PropertyToID("_RoofMask");
        private static readonly int IdMapSize = Shader.PropertyToID("_MapSize");

        internal static bool PrecipBound { get; private set; }
        internal static string PrecipBindFailure { get; private set; }
        internal static bool PrecipDisabled { get; private set; }
        private static bool loggedPrecipBindFailure;
        private static bool loggedPrecipRuntimeError;

        private static FieldInfo mapPrecipShaderField;
        private static FieldInfo mapRipplesShaderField;
        private static FieldInfo mapPrecipitationField;
        private static FieldInfo mapRipplesField;
        private static FieldInfo mapPrecipDensityField;
        private static FieldInfo mapPrecipVisibilityField;
        private static FieldInfo roofMaskField;
        private static MethodInfo ensureRoofMaskMethod;

        private static Func<Shader> getMapPrecipShader;
        private static Func<Shader> getMapRipplesShader;
        private static Func<object, bool> getSettingMapPrecipitation;
        private static Func<object, bool> getSettingMapRipples;
        private static Func<object, float> getMapPrecipDensity;
        private static Func<object, float> getMapPrecipVisibility;
        private static Func<object, object> getRoofMask;
        private static Action<object> callEnsureRoofMask;

        private static Shader mapPrecipShader;
        private static Shader mapRipplesShader;
        private static int precipShaderCheckFrame = -99999;
        private static float precipAlt31 = float.NaN;
        private static float rippleAlt8 = float.NaN;

        private sealed class PrecipMeshSet
        {
            internal int mask;
            internal Mesh interiorMesh;
            internal Mesh edgeMesh;
            internal Mesh[] levelMeshes;
        }

        private sealed class PrecipLayerMats
        {
            internal readonly Material[] precip = new Material[PrecipSlotCount];
            internal readonly Material[] ripple = new Material[PrecipSlotCount];
        }

        private sealed class PrecipMapCache
        {
            internal Map map;
            internal int tileId;
            internal int mapSizeX;
            internal int mapSizeZ;
            internal List<Vector2> polygon;
            internal int edgeCount;
            internal int[] edgeTile;
            internal Map[] edgeMap;
            internal object[] edgeComp;
            internal int[] edgeSeenFrame;
            internal object[] edgeState;
            internal float[] neighborIntensity;
            internal readonly List<PrecipMeshSet> geoms = new List<PrecipMeshSet>(4);
            internal readonly PrecipLayerMats[] layerMats = new PrecipLayerMats[PrecipLayerCap];
        }

        private struct PrecipCommon
        {
            internal float windX;
            internal Vector4 windVec;
            internal float mapTime;
            internal float pixelCells;
            internal float cover;
            internal float cloudMask;
            internal Texture roofMask;
            internal Vector4 mapSize;
            internal float day;
        }

        private static readonly Dictionary<int, PrecipMapCache> precipCaches =
            new Dictionary<int, PrecipMapCache>(16);
        private static readonly List<int> precipStaleKeys = new List<int>(16);
        private static readonly List<SeamlessTileGraph.NeighborInfo> precipNeighbors =
            new List<SeamlessTileGraph.NeighborInfo>(8);
        [ThreadStatic] private static readonly DaWeatherBlend.PrecipLayerSnapshot[] precipLayersScratch =
            new DaWeatherBlend.PrecipLayerSnapshot[PrecipLayerCap];

        // ================= bind =================

        private static void LogPrecipBindFailureOnce(string reason)
        {
            if (loggedPrecipBindFailure) return;
            loggedPrecipBindFailure = true;
            Log.Warning("[RimExodus.Compat] DA precip world binding failed (" + reason
                + "); precip stays on DA's per-map native path.");
        }

        private static Func<object, object> CompileObjectFieldGetter(Type owner, FieldInfo field)
        {
            var dm = NewDynamic("GetObj_" + field.Name, typeof(object), new[] { typeof(object) });
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, owner);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Ret);
            return (Func<object, object>)dm.CreateDelegate(typeof(Func<object, object>));
        }

        private static Action<object> CompileEnsureRoofMask(MethodInfo method)
        {
            var dm = NewDynamic("Call_EnsureRoofMask", typeof(void), new[] { typeof(object) });
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, compType);
            il.Emit(OpCodes.Callvirt, method);
            il.Emit(OpCodes.Ret);
            return (Action<object>)dm.CreateDelegate(typeof(Action<object>));
        }

        private static void BindPrecipPart()
        {
            PrecipBound = false;
            if (!sharedBound)
            {
                PrecipBindFailure = sharedBindFailure ?? "shared binding failed";
                LogPrecipBindFailureOnce(PrecipBindFailure);
                return;
            }
            mapPrecipShaderField = daShadersType?.GetField("MapPrecip", BindingFlags.Public | BindingFlags.Static);
            mapRipplesShaderField = daShadersType?.GetField("MapRipples", BindingFlags.Public | BindingFlags.Static);
            if (daSettingsType != null)
            {
                mapPrecipitationField = Field(daSettingsType, "mapPrecipitation");
                mapRipplesField = Field(daSettingsType, "mapRipples");
                mapPrecipDensityField = Field(daSettingsType, "mapPrecipDensity");
                mapPrecipVisibilityField = Field(daSettingsType, "mapPrecipVisibility");
            }
            roofMaskField = compType?.GetField("roofMask",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            ensureRoofMaskMethod = compType != null ? AccessTools.Method(compType, "EnsureRoofMask", Type.EmptyTypes) : null;
            if (mapPrecipShaderField == null || mapPrecipShaderField.FieldType != typeof(Shader)
                || mapRipplesShaderField == null || mapRipplesShaderField.FieldType != typeof(Shader)
                || mapPrecipitationField == null || mapPrecipitationField.FieldType != typeof(bool)
                || mapRipplesField == null || mapRipplesField.FieldType != typeof(bool)
                || mapPrecipDensityField == null || mapPrecipDensityField.FieldType != typeof(float)
                || mapPrecipVisibilityField == null || mapPrecipVisibilityField.FieldType != typeof(float)
                || roofMaskField == null || !typeof(Texture).IsAssignableFrom(roofMaskField.FieldType)
                || ensureRoofMaskMethod == null || ensureRoofMaskMethod.IsStatic
                || ensureRoofMaskMethod.ReturnType != typeof(void)
                || ensureRoofMaskMethod.GetParameters().Length != 0)
            {
                PrecipBindFailure = "DA precip/ripple shader/settings/roofMask signature mismatch";
                LogPrecipBindFailureOnce(PrecipBindFailure);
                return;
            }
            getMapPrecipShader = CompileStaticFieldGetter<Shader>(mapPrecipShaderField);
            getMapRipplesShader = CompileStaticFieldGetter<Shader>(mapRipplesShaderField);
            getSettingMapPrecipitation = CompileFieldGetter<bool>(daSettingsType, mapPrecipitationField);
            getSettingMapRipples = CompileFieldGetter<bool>(daSettingsType, mapRipplesField);
            getMapPrecipDensity = CompileFieldGetter<float>(daSettingsType, mapPrecipDensityField);
            getMapPrecipVisibility = CompileFieldGetter<float>(daSettingsType, mapPrecipVisibilityField);
            getRoofMask = CompileObjectFieldGetter(compType, roofMaskField);
            callEnsureRoofMask = CompileEnsureRoofMask(ensureRoofMaskMethod);
            if (getMapPrecipShader == null || getMapRipplesShader == null || getSettingMapPrecipitation == null
                || getSettingMapRipples == null || getMapPrecipDensity == null || getMapPrecipVisibility == null
                || getRoofMask == null || callEnsureRoofMask == null)
            {
                PrecipBindFailure = "DA precip compiled accessor creation failed";
                LogPrecipBindFailureOnce(PrecipBindFailure);
                return;
            }
            PrecipBound = true;
            PrecipBindFailure = null;
        }

        // ================= runtime gate =================

        private static Shader ResolvePrecipShader()
        {
            if (mapPrecipShader != null) return mapPrecipShader;
            var frame = -1;
            try { frame = Time.frameCount; } catch { }
            if (precipShaderCheckFrame >= 0 && frame - precipShaderCheckFrame < ShaderRetryFrames) return null;
            precipShaderCheckFrame = frame;
            try { mapPrecipShader = getMapPrecipShader != null ? getMapPrecipShader() : null; }
            catch { mapPrecipShader = null; }
            return mapPrecipShader;
        }

        private static Shader ResolveRipplesShader()
        {
            if (mapRipplesShader != null) return mapRipplesShader;
            try { mapRipplesShader = getMapRipplesShader != null ? getMapRipplesShader() : null; }
            catch { mapRipplesShader = null; }
            return mapRipplesShader;
        }

        internal static bool CanTakeOverPrecip()
        {
            if (PrecipDisabled || !PrecipBound) return false;
            try
            {
                if (ResolvePrecipShader() == null) return false;
                if (!bundleChecked)
                {
                    bundleLoaded = getMapBundleLoaded();
                    bundleChecked = true;
                }
                if (!bundleLoaded) return false;
                var settings = getSettings();
                if (settings == null) return false;
                if (!getEnabled(settings) || !getMapEffects(settings) || !getSettingMapPrecipitation(settings))
                    return false;
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static string PrecipStatusSummary()
        {
            if (PrecipDisabled) return "disabled";
            if (!PrecipBound) return "unbound";
            try
            {
                if (ResolvePrecipShader() == null) return "noShader";
                if (!bundleChecked)
                {
                    bundleLoaded = getMapBundleLoaded();
                    bundleChecked = true;
                }
                if (!bundleLoaded) return "noBundle";
                return "world";
            }
            catch { return "unbound"; }
        }

        internal static void OnPrecipRuntimeError(string message)
        {
            PrecipDisabled = true;
            if (!loggedPrecipRuntimeError)
            {
                loggedPrecipRuntimeError = true;
                Log.Warning("[RimExodus.Compat] DA precip world disabled after runtime error (falling back to DA native own precip): "
                    + message);
            }
            try { ReleaseAllPrecip(); } catch { }
        }

        // ================= cache lifecycle =================

        private static void DestroyPrecipMeshSet(PrecipMeshSet set)
        {
            if (set == null) return;
            DestroyMesh(set.interiorMesh);
            set.interiorMesh = null;
            DestroyMesh(set.edgeMesh);
            set.edgeMesh = null;
            if (set.levelMeshes != null)
            {
                for (var i = 0; i < set.levelMeshes.Length; i++)
                {
                    DestroyMesh(set.levelMeshes[i]);
                    set.levelMeshes[i] = null;
                }
            }
        }

        private static void ReleasePrecipResources(PrecipMapCache cache)
        {
            if (cache == null) return;
            for (var i = 0; i < cache.geoms.Count; i++) DestroyPrecipMeshSet(cache.geoms[i]);
            cache.geoms.Clear();
            for (var i = 0; i < cache.layerMats.Length; i++)
            {
                var mats = cache.layerMats[i];
                if (mats == null) continue;
                for (var k = 0; k < mats.precip.Length; k++)
                {
                    DestroyMaterial(mats.precip[k]);
                    mats.precip[k] = null;
                    DestroyMaterial(mats.ripple[k]);
                    mats.ripple[k] = null;
                }
                cache.layerMats[i] = null;
            }
        }

        internal static void ReleasePrecipMap(Map map)
        {
            if (map == null || precipCaches.Count == 0) return;
            precipStaleKeys.Clear();
            foreach (var pair in precipCaches)
            {
                var cache = pair.Value;
                if (cache != null && ReferenceEquals(cache.map, map)) precipStaleKeys.Add(pair.Key);
            }
            for (var i = 0; i < precipStaleKeys.Count; i++)
            {
                if (precipCaches.TryGetValue(precipStaleKeys[i], out var stale))
                {
                    ReleasePrecipResources(stale);
                    precipCaches.Remove(precipStaleKeys[i]);
                }
            }
            precipStaleKeys.Clear();
        }

        internal static void ReleaseAllPrecip()
        {
            if (precipCaches.Count == 0) return;
            foreach (var pair in precipCaches)
            {
                ReleasePrecipResources(pair.Value);
            }
            precipCaches.Clear();
            precipStaleKeys.Clear();
        }

        internal static void PrunePrecipCaches()
        {
            if (precipCaches.Count == 0) return;
            try
            {
                precipStaleKeys.Clear();
                var maps = Find.Maps;
                foreach (var pair in precipCaches)
                {
                    var cache = pair.Value;
                    var map = cache?.map;
                    var keep = map != null && !map.Disposed;
                    if (keep)
                    {
                        try { keep = maps != null && maps.Contains(map); }
                        catch { keep = false; }
                    }
                    if (!keep) precipStaleKeys.Add(pair.Key);
                }
                for (var i = 0; i < precipStaleKeys.Count; i++)
                {
                    if (precipCaches.TryGetValue(precipStaleKeys[i], out var stale))
                    {
                        ReleasePrecipResources(stale);
                        precipCaches.Remove(precipStaleKeys[i]);
                    }
                }
                precipStaleKeys.Clear();
            }
            catch { try { precipStaleKeys.Clear(); } catch { } }
        }

        // ================= geometry / materials =================

        private static bool EnsurePrecipPolygon(PrecipMapCache cache, int tileId, int sizeX)
        {
            try
            {
                var polygon = SeamlessPolygonGeometry.BuildPolygonVertices(tileId, sizeX);
                if (polygon == null || polygon.Count < 3) return false;
                var count = polygon.Count;
                cache.polygon = new List<Vector2>(polygon);
                cache.edgeCount = count;
                cache.edgeTile = new int[count];
                cache.edgeMap = new Map[count];
                cache.edgeComp = new object[count];
                cache.edgeSeenFrame = new int[count];
                cache.edgeState = new object[count];
                cache.neighborIntensity = new float[count];
                for (var i = 0; i < count; i++)
                {
                    cache.edgeTile[i] = -1;
                    cache.edgeSeenFrame[i] = -1;
                }
                return true;
            }
            catch { return false; }
        }

        private static PrecipMeshSet GetOrBuildPrecipGeom(PrecipMapCache cache, Map map, int mask)
        {
            for (var i = 0; i < cache.geoms.Count; i++)
            {
                if (cache.geoms[i].mask == mask) return cache.geoms[i];
            }
            PrecipMeshSet set = null;
            try
            {
                var pieces = DaHazeGeometry.BuildPieces(cache.polygon, mask, DaHazeGeometry.Levels,
                    DaHazeGeometry.Band, DaHazeGeometry.ExtensionMargin);
                if (pieces == null || pieces.Count == 0) return null;
                MeshData interior = null;
                MeshData edge = null;
                MeshData[] buckets = null;
                for (var i = 0; i < pieces.Count; i++)
                {
                    var piece = pieces[i];
                    if (piece.vertices == null || piece.vertices.Count < 3) continue;
                    MeshData target;
                    if (piece.bucket == DaHazeGeometry.BucketInterior)
                        target = interior ?? (interior = new MeshData());
                    else if (piece.bucket == DaHazeGeometry.BucketBase)
                        target = edge ?? (edge = new MeshData());
                    else if (piece.bucket >= 0 && piece.bucket < DaHazeGeometry.Levels)
                    {
                        if (buckets == null) buckets = new MeshData[DaHazeGeometry.Levels];
                        target = buckets[piece.bucket] ?? (buckets[piece.bucket] = new MeshData());
                    }
                    else continue;
                    DaHazeGeometry.AppendFan(piece.vertices, target.points, target.indices);
                }
                var center = map.Center.ToVector3Shifted();
                set = new PrecipMeshSet { mask = mask, levelMeshes = new Mesh[DaHazeGeometry.Levels] };
                if (interior != null && interior.indices.Count > 0)
                    set.interiorMesh = BuildMesh(interior, center, cache.mapSizeX, cache.mapSizeZ, "DA_MapPrecip_I");
                if (edge != null && edge.indices.Count > 0)
                    set.edgeMesh = BuildMesh(edge, center, cache.mapSizeX, cache.mapSizeZ, "DA_MapPrecip_E");
                if (buckets != null)
                {
                    for (var k = 0; k < DaHazeGeometry.Levels; k++)
                    {
                        var data = buckets[k];
                        if (data == null || data.indices.Count == 0) continue;
                        set.levelMeshes[k] = BuildMesh(data, center, cache.mapSizeX, cache.mapSizeZ, "DA_MapPrecip_L");
                    }
                }
                cache.geoms.Add(set);
                return set;
            }
            catch
            {
                DestroyPrecipMeshSet(set);
                return null;
            }
        }

        private static Material GetPrecipMaterial(PrecipMapCache cache, int layerIndex, int slot, bool ripple)
        {
            if (slot < 0 || slot >= PrecipSlotCount) return null;
            var mats = cache.layerMats[layerIndex];
            if (mats == null)
            {
                mats = new PrecipLayerMats();
                cache.layerMats[layerIndex] = mats;
            }
            var arr = ripple ? mats.ripple : mats.precip;
            var mat = arr[slot];
            if (mat != null) return mat;
            var shader = ripple ? ResolveRipplesShader() : ResolvePrecipShader();
            if (shader == null) return null;
            mat = new Material(shader)
            {
                name = ripple ? "DA_MapRipples_W" : "DA_MapPrecip_W",
                renderQueue = ripple ? RippleRenderQueue : PrecipRenderQueueBase + layerIndex
            };
            arr[slot] = mat;
            return mat;
        }

        private static void ReleaseUnusedPrecipGeoms(PrecipMapCache cache, int maskA, int maskB)
        {
            for (var i = cache.geoms.Count - 1; i >= 0; i--)
            {
                var set = cache.geoms[i];
                if (set.mask == maskA || set.mask == maskB) continue;
                DestroyPrecipMeshSet(set);
                cache.geoms.RemoveAt(i);
            }
        }

        private static float ResolvePrecipAlt31()
        {
            if (float.IsNaN(precipAlt31))
            {
                try { precipAlt31 = Altitudes.AltitudeFor((AltitudeLayer)31); }
                catch { precipAlt31 = 0f; }
            }
            return precipAlt31;
        }

        private static float ResolveRippleAlt8()
        {
            if (float.IsNaN(rippleAlt8))
            {
                try { rippleAlt8 = Altitudes.AltitudeFor((AltitudeLayer)8); }
                catch { rippleAlt8 = 0f; }
            }
            return rippleAlt8;
        }

        private static float PrecipKindCode(int kind)
        {
            switch (kind)
            {
                case 1: // Rain
                case 5: // Blood
                    return 0f;
                case 2: // Snow
                    return 1f;
                case 3: // Sand
                    return 2f;
                case 4: // Ash
                    return 3f;
                case 6: // Petals
                    return 4f;
                default:
                    return 0f;
            }
        }

        // ================= per-frame draw =================

        private static void SetPrecipUniforms(Material mat, in PrecipCommon c, float kindCode, Color color,
            float size, float speed, float seed, float intensity)
        {
            mat.SetFloat(IdKind, kindCode);
            mat.SetFloat(IdIntensity, intensity);
            mat.SetColor(IdColor, color);
            mat.SetFloat(IdSize, size);
            mat.SetFloat(IdSpeed, speed);
            mat.SetFloat(IdDrift, c.windX);
            mat.SetFloat(IdMapTime, c.mapTime);
            mat.SetFloat(IdSeed, seed);
            mat.SetFloat(IdPixelCells, c.pixelCells);
            mat.SetFloat(IdCover, c.cover);
            mat.SetVector(IdWind, c.windVec);
            mat.SetFloat(IdScale, 230f);
            mat.SetFloat(IdCloudMask, c.cloudMask);
            mat.SetTexture(IdRoofMask, c.roofMask);
            mat.SetVector(IdMapSize, c.mapSize);
        }

        private static void DrawPrecipQuad(Material mat, Mesh mesh, Vector3 pos, in PrecipCommon c,
            float kindCode, Color color, float size, float speed, float seed, float intensity, int layer)
        {
            if (mat == null || mesh == null) return;
            if (float.IsNaN(intensity) || intensity <= 0.0001f) return;
            SetPrecipUniforms(mat, in c, kindCode, color, size, speed, seed, intensity);
            Graphics.DrawMesh(mesh, pos, Quaternion.identity, mat, layer);
        }

        private static void SetRippleUniforms(Material mat, in PrecipCommon c, Color rippleColor, float intensity)
        {
            mat.SetFloat(IdIntensity, intensity);
            mat.SetFloat(IdMapTime, c.mapTime);
            mat.SetVector(IdMapSize, c.mapSize);
            mat.SetTexture(IdRoofMask, c.roofMask);
            mat.SetFloat(IdCover, c.cover);
            mat.SetVector(IdWind, c.windVec);
            mat.SetFloat(IdScale, 230f);
            mat.SetFloat(IdCloudMask, c.cloudMask);
            mat.SetColor(IdColor, rippleColor);
            mat.SetFloat(IdDay, c.day);
        }

        private static void DrawRippleQuad(Material mat, Mesh mesh, Vector3 pos, in PrecipCommon c,
            Color rippleColor, float intensity, int layer)
        {
            if (mat == null || mesh == null) return;
            if (float.IsNaN(intensity) || intensity <= 0.0001f) return;
            SetRippleUniforms(mat, in c, rippleColor, intensity);
            Graphics.DrawMesh(mesh, pos, Quaternion.identity, mat, layer);
        }

        internal static void DrawPrecip(Map map, object comp, object origState)
        {
            if (PrecipDisabled || !PrecipBound || map == null || map.Disposed || comp == null || origState == null)
                return;
            try
            {
                if (!CanTakeOverPrecip()) return;
                MapRenderPlan plan;
                try { plan = MapRenderPlan.CurrentNativeView; }
                catch { plan = null; }
                if (plan == null || !ReferenceEquals(plan.Source, map)) return;

                var layerCount = DaWeatherBlend.CopyPrecipLayers(origState, precipLayersScratch, PrecipLayerCap);
                if (layerCount <= 0) return;

                int tileId;
                int sizeX;
                int sizeZ;
                try
                {
                    var tile = map.Tile;
                    if (!tile.Valid) return;
                    tileId = tile.tileId;
                    sizeX = map.Size.x;
                    sizeZ = map.Size.z;
                }
                catch { return; }
                if (sizeX <= 0 || sizeZ <= 0) return;

                var id = map.uniqueID;
                if (!precipCaches.TryGetValue(id, out var cache) || cache == null
                    || !ReferenceEquals(cache.map, map) || cache.tileId != tileId
                    || cache.mapSizeX != sizeX || cache.mapSizeZ != sizeZ)
                {
                    if (cache != null) ReleasePrecipResources(cache);
                    cache = new PrecipMapCache
                    {
                        map = map,
                        tileId = tileId,
                        mapSizeX = sizeX,
                        mapSizeZ = sizeZ
                    };
                    if (!EnsurePrecipPolygon(cache, tileId, sizeX))
                    {
                        OnPrecipRuntimeError("seamless polygon unavailable for precip map " + id);
                        return;
                    }
                    precipCaches[id] = cache;
                }
                if (cache.polygon == null || cache.edgeCount < 3) return;

                // ---- per-frame neighbor own states ----
                var frame = Time.frameCount;
                precipNeighbors.Clear();
                try { SeamlessTileGraph.PopulateNeighbors(map, precipNeighbors); }
                catch { precipNeighbors.Clear(); }
                var edgeCount = cache.edgeCount;
                for (var i = 0; i < precipNeighbors.Count; i++)
                {
                    var nmap = precipNeighbors[i].map;
                    if (nmap == null || nmap.Disposed) continue;
                    int ntile;
                    try
                    {
                        if (!nmap.Tile.Valid) continue;
                        ntile = nmap.Tile.tileId;
                    }
                    catch { continue; }
                    var e = -1;
                    for (var j = 0; j < edgeCount; j++)
                    {
                        if (cache.edgeTile[j] == ntile) { e = j; break; }
                    }
                    if (e < 0)
                    {
                        try { e = WorldTileGeometry.FindNeighborIndex(tileId, ntile); }
                        catch { e = -1; }
                        if (e < 0 || e >= edgeCount) continue;
                        if (cache.edgeTile[e] != -1 && cache.edgeTile[e] != ntile) continue;
                        cache.edgeTile[e] = ntile;
                    }
                    cache.edgeSeenFrame[e] = frame;
                    if (!ReferenceEquals(cache.edgeMap[e], nmap))
                    {
                        cache.edgeMap[e] = nmap;
                        cache.edgeComp[e] = DaWeatherBlend.GetCompOf(nmap);
                    }
                    else if (cache.edgeComp[e] == null)
                    {
                        cache.edgeComp[e] = DaWeatherBlend.GetCompOf(nmap);
                    }
                }
                for (var e = 0; e < edgeCount; e++)
                {
                    if (cache.edgeSeenFrame[e] != frame)
                    {
                        cache.edgeMap[e] = null;
                        cache.edgeComp[e] = null;
                        cache.edgeState[e] = null;
                    }
                    else
                    {
                        var edgeComp = cache.edgeComp[e];
                        DaWeatherBlend.EnsureResolved(edgeComp, frame);
                        cache.edgeState[e] = DaWeatherBlend.StateOfComp(edgeComp);
                    }
                }

                // ---- roof mask + shared uniforms ----
                try { if (callEnsureRoofMask != null) callEnsureRoofMask(comp); } catch { }
                Texture roofMask = null;
                try { roofMask = getRoofMask != null ? getRoofMask(comp) as Texture : null; } catch { roofMask = null; }

                float density = 0.75f;
                float visibility = 0.5f;
                var ripplesEnabled = false;
                try
                {
                    var settings = getSettings();
                    if (settings != null)
                    {
                        density = getMapPrecipDensity(settings);
                        visibility = getMapPrecipVisibility(settings);
                        ripplesEnabled = getSettingMapRipples(settings);
                    }
                }
                catch { }
                if (float.IsNaN(density) || float.IsInfinity(density)) density = 0f;
                if (float.IsNaN(visibility) || float.IsInfinity(visibility)) visibility = 0f;

                var wind = Vector2.zero;
                try { if (getWind != null) wind = getWind(comp); } catch { wind = Vector2.zero; }
                if (float.IsNaN(wind.x) || float.IsNaN(wind.y)) wind = Vector2.zero;
                var mapTime = 0f;
                try { if (callMapClock != null) mapTime = callMapClock(); } catch { mapTime = 0f; }
                if (float.IsNaN(mapTime) || float.IsInfinity(mapTime)) mapTime = 0f;
                var day = 0f;
                try { day = Mathf.Clamp01(map.skyManager.CurSkyGlow); } catch { day = 0f; }
                var cellPixels = 1f;
                try
                {
                    var driver = Find.CameraDriver;
                    if (driver != null) cellPixels = driver.CellSizePixels;
                }
                catch { cellPixels = 1f; }
                if (float.IsNaN(cellPixels) || cellPixels < 1f) cellPixels = 1f;
                var cover = DaWeatherBlend.CloudCoverOfState(origState);
                var cloudMask = Mathf.InverseLerp(0.03f, 0.15f, cover);
                var common = new PrecipCommon
                {
                    windX = wind.x,
                    windVec = new Vector4(wind.x, wind.y, 0f, 0f),
                    mapTime = mapTime,
                    pixelCells = 1f / cellPixels,
                    cover = cover,
                    cloudMask = cloudMask,
                    roofMask = roofMask,
                    mapSize = new Vector4(map.Size.x, map.Size.z, 0f, 0f),
                    day = day
                };
                var center = map.Center.ToVector3Shifted();
                var renderLayer = ResolveRenderLayer();
                var maskA = -1;
                var maskB = -1;
                var rippleShaderReady = ripplesEnabled && ResolveRipplesShader() != null;

                for (var i = 0; i < layerCount; i++)
                {
                    var layer = precipLayersScratch[i];
                    var own = layer.intensity;
                    if (float.IsNaN(own) || float.IsInfinity(own) || own < 0f) own = 0f;
                    else if (own > 1f) own = 1f;
                    if (own <= PrecipStateThreshold) continue;

                    for (var e = 0; e < edgeCount; e++)
                    {
                        var state = cache.edgeState[e];
                        var nh = state != null ? DaWeatherBlend.PrecipIntensityOfKind(state, layer.kind) : 0f;
                        cache.neighborIntensity[e] = DaHazeGeometry.SanitizeHaze(nh);
                    }
                    var mask = DaHazeGeometry.ComputeFadeMask(own, cache.neighborIntensity, edgeCount);
                    var baseIntensity = DaHazeGeometry.BaseHazeFromMask(mask, cache.neighborIntensity, edgeCount, own);
                    PrecipMeshSet geom = null;
                    if (mask != 0)
                    {
                        geom = GetOrBuildPrecipGeom(cache, map, mask);
                        if (geom == null)
                        {
                            OnPrecipRuntimeError("precip geometry build failed for map " + id);
                            return;
                        }
                        if (maskA < 0) maskA = mask;
                        else maskB = mask;
                    }
                    var kindCode = PrecipKindCode(layer.kind);
                    var color = layer.color;
                    color.a *= visibility;
                    var seed = (float)(map.uniqueID % 97 + i * 13);
                    var precipPos = new Vector3(center.x, ResolvePrecipAlt31() + 0.02f + i * 0.002f, center.z);

                    if (mask == 0)
                    {
                        var mat = GetPrecipMaterial(cache, i, 0, false);
                        DrawPrecipQuad(mat, MeshPool.wholeMapPlane, precipPos, in common, kindCode, color,
                            layer.size, layer.speed, seed, own * density, renderLayer);
                    }
                    else
                    {
                        if (geom.interiorMesh != null)
                        {
                            var mat = GetPrecipMaterial(cache, i, 0, false);
                            DrawPrecipQuad(mat, geom.interiorMesh, precipPos, in common, kindCode, color,
                                layer.size, layer.speed, seed, own * density, renderLayer);
                        }
                        if (geom.edgeMesh != null)
                        {
                            var mat = GetPrecipMaterial(cache, i, 1, false);
                            DrawPrecipQuad(mat, geom.edgeMesh, precipPos, in common, kindCode, color,
                                layer.size, layer.speed, seed, baseIntensity * density, renderLayer);
                        }
                        for (var k = 0; k < DaHazeGeometry.Levels; k++)
                        {
                            var mesh = geom.levelMeshes[k];
                            if (mesh == null) continue;
                            var mat = GetPrecipMaterial(cache, i, 2 + k, false);
                            var levelHaze = DaHazeGeometry.LevelHaze(own, baseIntensity, k, DaHazeGeometry.Levels);
                            DrawPrecipQuad(mat, mesh, precipPos, in common, kindCode, color,
                                layer.size, layer.speed, seed, levelHaze * density, renderLayer);
                        }
                    }

                    // Ripples: only Rain / Blood, settings.mapRipples, shader available.
                    if (rippleShaderReady && (layer.kind == 1 || layer.kind == 5))
                    {
                        var rippleColor = layer.kind == 5
                            ? new Color(0.55f, 0.12f, 0.12f, 0.45f)
                            : new Color(0.82f, 0.88f, 1f, 0.32f);
                        rippleColor.a = Mathf.Clamp01(rippleColor.a * visibility);
                        var ripplePos = new Vector3(center.x, ResolveRippleAlt8() + 0.01f, center.z);
                        if (mask == 0)
                        {
                            var rmat = GetPrecipMaterial(cache, i, 0, true);
                            DrawRippleQuad(rmat, MeshPool.wholeMapPlane, ripplePos, in common, rippleColor,
                                own * density, renderLayer);
                        }
                        else
                        {
                            if (geom.interiorMesh != null)
                            {
                                var rmat = GetPrecipMaterial(cache, i, 0, true);
                                DrawRippleQuad(rmat, geom.interiorMesh, ripplePos, in common, rippleColor,
                                    own * density, renderLayer);
                            }
                            if (geom.edgeMesh != null)
                            {
                                var rmat = GetPrecipMaterial(cache, i, 1, true);
                                DrawRippleQuad(rmat, geom.edgeMesh, ripplePos, in common, rippleColor,
                                    baseIntensity * density, renderLayer);
                            }
                            for (var k = 0; k < DaHazeGeometry.Levels; k++)
                            {
                                var mesh = geom.levelMeshes[k];
                                if (mesh == null) continue;
                                var rmat = GetPrecipMaterial(cache, i, 2 + k, true);
                                var levelHaze = DaHazeGeometry.LevelHaze(own, baseIntensity, k, DaHazeGeometry.Levels);
                                DrawRippleQuad(rmat, mesh, ripplePos, in common, rippleColor,
                                    levelHaze * density, renderLayer);
                            }
                        }
                    }
                }
                ReleaseUnusedPrecipGeoms(cache, maskA, maskB);
            }
            catch (Exception error)
            {
                OnPrecipRuntimeError("precip world draw failed: " + error.Message);
            }
        }
    }
}
