using System;
using System.Collections.Generic;
using System.Reflection;
using RimExodus;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    internal struct RavenMapEdge
    {
        internal float nx;
        internal float nz;
        internal float c;
    }

    /// <summary>
    /// bug241 follow-up: world-space Raven SacredLight rendering across loaded maps.
    ///
    /// Raven's RavenSacredLightClip.BuildFrame only collects FullLight hubs on Find.CurrentMap and
    /// returns early when that map has no powered hub. In RE native multi-map rendering the camera
    /// can see adjacent loaded maps, so switching focus to a map without a hub used to make the whole
    /// glow disappear even though a powered hub existed on a neighbouring map.
    ///
    /// This helper takes over BuildFrame (called from RavenSacredLightCompat's Prefix) while the
    /// Waves fade shader / gate / native mult-map / Raven setting are active:
    /// - per-Map fade state (Dictionary&lt;Thing, float&gt; with Raven's 1.5 s in / 0.9 s out,
    ///   Mathf.MoveTowards on min(unscaledDeltaTime, 0.1f), SmoothStep weight) persists across focus
    ///   switches and updates every loaded map;
    /// - loaded maps in the current seamless view frame get their source-local offset into host-local
    ///   view coordinates by BFS over the RE neighbour link table (host offset = 0; each edge uses
    ///   NeighborViewOffset.ResolveCached, so native view offsets match RE rendering);
    /// - each active hub becomes a fullscreen pass using the same material + MaterialPropertyBlock;
    ///   its hub position is converted to host-local, the sun projection uses Raven's
    ///   WorldToViewportPoint + ground plane logic in host-local coordinates, and CoverageRadius is
    ///   evaluated in the source map's own local frame;
    /// - the pass is masked by the source map's true hexagon footprint (translated into host-local
    ///   coordinates) with the same inward edge convention as compat's host edges. Neighbour passes
    ///   set mask.w=1 (square guard off, huge _MapSize) because host-local coordinates can be
    ///   negative; host passes keep mask.w=0 and the original _MapSize square guard.
    ///
    /// Everything Raven/RimUnity-specific is soft-bound by reflection; any binding or runtime failure
    /// returns false so the caller falls back to the original Raven BuildFrame path.
    /// </summary>
    internal static class RavenSacredLightWorld
    {
        internal const int MaxEdges = 6;
        private const float HugeMapSize = 1000000f;
        private const float CullMargin = 4f;
        private const int MaxBfsMaps = 128;

        private sealed class MapState
        {
            internal Map map;
            internal readonly Dictionary<Thing, float> fades = new Dictionary<Thing, float>();
            internal readonly List<Thing> active = new List<Thing>();
            internal readonly List<Thing> tracked = new List<Thing>();
            internal readonly List<FadeSource> fadeSources = new List<FadeSource>();
            internal int updatedFrame = -1;
            internal bool geoValid;
            internal int geoTile = int.MinValue;
            internal int geoSizeX = -1;
            internal int geoSizeZ = -1;
            internal RavenMapEdge[] geoEdges;
            internal int geoEdgeCount;
            internal float geoMinX;
            internal float geoMaxX;
            internal float geoMinZ;
            internal float geoMaxZ;
        }

        private struct FadeSource
        {
            internal Thing thing;
            internal float weight;
        }

        private struct FrameMap
        {
            internal Map map;
            internal IntVec3 offset;
            internal MapState state;
            internal bool host;
            internal int passCount;
            internal int skipReason;
        }

        private struct PassSpec
        {
            internal MapState state;
            internal Map map;
            internal IntVec3 offset;
            internal bool host;
            internal Vector4 hub;
        }

        private static readonly Dictionary<Map, MapState> states = new Dictionary<Map, MapState>();
        private static readonly List<MapState> removeScratch = new List<MapState>();
        private static readonly List<Map> bfsMaps = new List<Map>();
        private static readonly List<IntVec3> bfsOffsets = new List<IntVec3>();
        private static readonly List<FrameMap> frameMaps = new List<FrameMap>();
        private static readonly List<PassSpec> passSpecs = new List<PassSpec>();

        internal static int LastPasses;
        internal static int LastFrameMaps;
        internal static int LastActiveMaps;
        internal static int LastSkippedMaps;

        private static readonly int WorldOriginId = UnityEngine.Shader.PropertyToID("_WorldOrigin");
        private static readonly int WorldAxisXId = UnityEngine.Shader.PropertyToID("_WorldAxisX");
        private static readonly int WorldAxisYId = UnityEngine.Shader.PropertyToID("_WorldAxisY");
        private static readonly int MapSizeId = UnityEngine.Shader.PropertyToID("_MapSize");
        private static readonly int StrengthId = UnityEngine.Shader.PropertyToID("_Strength");
        private static readonly int FlowTimeId = UnityEngine.Shader.PropertyToID("_FlowTime");
        private static readonly int HubId = UnityEngine.Shader.PropertyToID("_Hub");
        private static readonly int MaskId = UnityEngine.Shader.PropertyToID("_WavesRavenMask");
        private static readonly int[] EdgeIds =
        {
            UnityEngine.Shader.PropertyToID("_WavesRavenEdge0"),
            UnityEngine.Shader.PropertyToID("_WavesRavenEdge1"),
            UnityEngine.Shader.PropertyToID("_WavesRavenEdge2"),
            UnityEngine.Shader.PropertyToID("_WavesRavenEdge3"),
            UnityEngine.Shader.PropertyToID("_WavesRavenEdge4"),
            UnityEngine.Shader.PropertyToID("_WavesRavenEdge5")
        };

        // Reflection binding to RavenRace (no hard reference).
        private static bool apiChecked;
        private static bool apiReady;
        private static MethodInfo collectFullLightMethod;
        private static MethodInfo sunPositionMethod;
        private static PropertyInfo settingsProp;
        private static FieldInfo enableSacredLightField;
        private static FieldInfo sacredLightIntensityField;
        private static PropertyInfo hubCurrentProp;
        private static PropertyInfo hubLevelDefProp;
        private static readonly object[] collectArgs = new object[2];
        private static readonly object[] sunArgs = new object[1];

        // Reflection binding to RimUnity.ScreenEfx.EfxFrameBuilder.AddPass.
        private static MethodInfo addPassMethod;
        private static Type addPassBuilderType;
        private static Type addPassMaterialType;
        private static readonly object[] addPassArgs = new object[3];

        private const int SkipNone = 0;
        private const int SkipDormant = 1;
        private const int SkipGenerating = 2;
        private const int SkipGeometry = 3;
        private const int SkipOffscreen = 4;
        private const int SkipHostGeometry = 5;

        private static bool EnsureApi()
        {
            if (apiChecked) return apiReady;
            apiChecked = true;
            apiReady = false;
            try
            {
                var compType = RavenSacredLightCompat.FindLoadedType(
                    "RavenRace.Buildings.Comps.CompSunRaiserInjectorEffects");
                if (compType != null)
                {
                    var methods = compType.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    for (var i = 0; i < methods.Length; i++)
                    {
                        if (methods[i].Name != "CollectFullLightSources") continue;
                        var ps = methods[i].GetParameters();
                        if (ps.Length == 2)
                        {
                            collectFullLightMethod = methods[i];
                            break;
                        }
                    }
                }
                var modType = RavenSacredLightCompat.FindLoadedType("RavenRace.RavenRaceMod");
                settingsProp = modType?.GetProperty("Settings", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                var settingsType = settingsProp?.PropertyType;
                enableSacredLightField = settingsType?.GetField("enableSacredLight",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                sacredLightIntensityField = settingsType?.GetField("sacredLightIntensity",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                var buildingType = RavenSacredLightCompat.FindLoadedType("RavenRace.Buildings.Building_SunRaiserInjector");
                if (buildingType != null)
                {
                    var methods = buildingType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    for (var i = 0; i < methods.Length; i++)
                    {
                        if (methods[i].Name != "SunPositionFor") continue;
                        var ps = methods[i].GetParameters();
                        if (ps.Length == 1)
                        {
                            sunPositionMethod = methods[i];
                            break;
                        }
                    }
                }
                var hubType = RavenSacredLightCompat.FindLoadedType(
                    "RavenRace.Features.CentralHub.GameComponent_RavenCentralHubSystem");
                if (hubType != null)
                {
                    hubCurrentProp = hubType.GetProperty("Current", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    var currentType = hubCurrentProp?.PropertyType;
                    hubLevelDefProp = currentType?.GetProperty("CurrentLevelDef",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                }
                apiReady = compType != null && collectFullLightMethod != null
                    && settingsProp != null && enableSacredLightField != null && sacredLightIntensityField != null
                    && sunPositionMethod != null;
            }
            catch { apiReady = false; }
            return apiReady;
        }

        private static bool EnsureAddPass(Type builderType, Type materialType)
        {
            if (addPassMethod != null && addPassBuilderType == builderType && addPassMaterialType == materialType)
                return true;
            addPassMethod = null;
            addPassBuilderType = builderType;
            addPassMaterialType = materialType;
            if (builderType == null || materialType == null) return false;
            try
            {
                var methods = builderType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                for (var i = 0; i < methods.Length; i++)
                {
                    if (methods[i].Name != "AddPass") continue;
                    var ps = methods[i].GetParameters();
                    if (ps.Length != 3) continue;
                    if (ps[1].ParameterType != typeof(int)) continue;
                    if (ps[2].ParameterType != typeof(MaterialPropertyBlock)) continue;
                    if (!ps[0].ParameterType.IsAssignableFrom(materialType)) continue;
                    addPassMethod = methods[i];
                    return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// Try to build and submit the whole world-space SacredLight frame. Returns true when the
        /// caller must skip the original Raven BuildFrame (including the disabled/no-pass cases);
        /// returns false only when nothing was added and Raven's original path should run.
        /// </summary>
        internal static bool TryTakeOver(object frameBuilder, Type builderType, object material, Type materialType,
            MaterialPropertyBlock block, Map host, bool magenta, out int passesAdded)
        {
            passesAdded = 0;
            try
            {
                if (frameBuilder == null || material == null || block == null || host == null) return false;
                if (!EnsureAddPass(builderType, materialType)) return false;
                if (!EnsureApi()) return false;

                var settings = settingsProp.GetValue(null);
                if (settings == null) return false;
                var enabled = Convert.ToBoolean(enableSacredLightField.GetValue(settings));
                var intensity = Convert.ToSingle(sacredLightIntensityField.GetValue(settings));
                if (!enabled || intensity <= 0f)
                {
                    ClearAllStates();
                    return true;
                }

                Camera camera;
                try { camera = Find.Camera; } catch { camera = null; }
                if (camera == null) return false;

                Vector3 origin, axisX, axisY;
                if (!TryGetWorldFrame(camera, out origin, out axisX, out axisY)) return false;
                var vx0 = origin.x;
                var vz0 = origin.z;
                var vx1 = origin.x + axisX.x;
                var vz1 = origin.z + axisX.z;
                var vx2 = origin.x + axisY.x;
                var vz2 = origin.z + axisY.z;
                var vx3 = vx1 + axisY.x;
                var vz3 = vz1 + axisY.z;
                var viewMinX = Mathf.Min(Mathf.Min(vx0, vx1), Mathf.Min(vx2, vx3)) - CullMargin;
                var viewMaxX = Mathf.Max(Mathf.Max(vx0, vx1), Mathf.Max(vx2, vx3)) + CullMargin;
                var viewMinZ = Mathf.Min(Mathf.Min(vz0, vz1), Mathf.Min(vz2, vz3)) - CullMargin;
                var viewMaxZ = Mathf.Max(Mathf.Max(vz0, vz1), Mathf.Max(vz2, vz3)) + CullMargin;

                PruneStates(host);
                CollectFrameMaps(host);

                var frame = Time.frameCount;
                for (var i = 0; i < frameMaps.Count; i++)
                {
                    var fm = frameMaps[i];
                    UpdateState(fm.state, fm.map, frame);
                }

                var levelDef = GetHubLevelDef();
                passSpecs.Clear();
                for (var mi = 0; mi < frameMaps.Count; mi++)
                {
                    var fm = frameMaps[mi];
                    var map = fm.map;
                    if (map == null) continue;
                    var isHost = fm.host;
                    var skip = SkipNone;
                    if (!isHost)
                    {
                        if (IsDormant(map)) skip = SkipDormant;
                        else if (IsGenerating(map)) skip = SkipGenerating;
                    }
                    if (skip == SkipNone)
                    {
                        if (isHost)
                        {
                            if (!RavenSacredLightCompat.WorldHostGeometryReady) skip = SkipHostGeometry;
                        }
                        else if (!EnsureGeometry(fm.state, map))
                        {
                            skip = SkipGeometry;
                        }
                    }
                    float minX = 0f, maxX = 0f, minZ = 0f, maxZ = 0f;
                    var edgeCount = 0;
                    if (skip == SkipNone)
                    {
                        if (isHost)
                        {
                            RavenSacredLightCompat.GetWorldHostBounds(out minX, out maxX, out minZ, out maxZ);
                            edgeCount = RavenSacredLightCompat.WorldHostEdgeCount;
                        }
                        else
                        {
                            minX = fm.state.geoMinX;
                            maxX = fm.state.geoMaxX;
                            minZ = fm.state.geoMinZ;
                            maxZ = fm.state.geoMaxZ;
                            edgeCount = fm.state.geoEdgeCount;
                        }
                        minX += fm.offset.x;
                        maxX += fm.offset.x;
                        minZ += fm.offset.z;
                        maxZ += fm.offset.z;
                        if (edgeCount <= 0 || maxX < viewMinX || minX > viewMaxX || maxZ < viewMinZ || minZ > viewMaxZ)
                            skip = SkipOffscreen;
                    }
                    if (skip != SkipNone)
                    {
                        fm.skipReason = skip;
                        frameMaps[mi] = fm;
                        continue;
                    }

                    var passesForMap = 0;
                    var state = fm.state;
                    for (var si = 0; si < state.fadeSources.Count; si++)
                    {
                        var fs = state.fadeSources[si];
                        if (fs.weight <= 0f) continue;
                        var thing = fs.thing;
                        if (thing == null || !thing.Spawned || !ReferenceEquals(thing.Map, map)) continue;
                        Vector3 sunLocal;
                        if (!TryGetSunPosition(thing, levelDef, out sunLocal)) continue;
                        var sunHost = new Vector3(sunLocal.x + fm.offset.x, sunLocal.y, sunLocal.z + fm.offset.z);
                        Vector3 projected;
                        if (!TryProjectSun(camera, sunHost, out projected)) continue;
                        var centerLocal = new Vector3(projected.x - fm.offset.x, 0f, projected.z - fm.offset.z);
                        var radius = CoverageRadius(map, centerLocal);
                        if (projected.x + radius < viewMinX || projected.x - radius > viewMaxX
                            || projected.z + radius < viewMinZ || projected.z - radius > viewMaxZ)
                            continue;
                        passSpecs.Add(new PassSpec
                        {
                            state = state,
                            map = map,
                            offset = fm.offset,
                            host = isHost,
                            hub = new Vector4(projected.x, projected.z, radius, fs.weight)
                        });
                        passesForMap++;
                    }
                    fm.passCount = passesForMap;
                    frameMaps[mi] = fm;
                }

                LastPasses = passSpecs.Count;
                LastFrameMaps = frameMaps.Count;
                LastActiveMaps = 0;
                LastSkippedMaps = 0;
                for (var i = 0; i < frameMaps.Count; i++)
                {
                    if (frameMaps[i].passCount > 0) LastActiveMaps++;
                    if (frameMaps[i].skipReason != SkipNone) LastSkippedMaps++;
                }

                block.SetVector(WorldOriginId, new Vector4(origin.x, origin.z, 0f, 0f));
                block.SetVector(WorldAxisXId, new Vector4(axisX.x, axisX.z, 0f, 0f));
                block.SetVector(WorldAxisYId, new Vector4(axisY.x, axisY.z, 0f, 0f));
                block.SetFloat(StrengthId, Mathf.Clamp01(intensity));
                block.SetFloat(FlowTimeId, Time.unscaledTime);

                addPassArgs[0] = material;
                addPassArgs[1] = 0;
                addPassArgs[2] = block;
                for (var i = 0; i < passSpecs.Count; i++)
                {
                    var spec = passSpecs[i];
                    block.SetVector(HubId, spec.hub);
                    var map = spec.map;
                    if (spec.host)
                    {
                        block.SetVector(MapSizeId, new Vector4((float)map.Size.x, (float)map.Size.z, 0f, 0f));
                        var count = RavenSacredLightCompat.WorldHostEdgeCount;
                        for (var e = 0; e < count && e < MaxEdges; e++)
                        {
                            float nx, nz, c;
                            RavenSacredLightCompat.GetWorldHostEdge(e, out nx, out nz, out c);
                            block.SetVector(EdgeIds[e], new Vector4(nx, nz, c, 0f));
                        }
                        // mask.w = 0: keep Raven's original square guard for the focused map.
                        block.SetVector(MaskId, new Vector4(count, DaHazeGeometry.Band, magenta ? 1f : 0f, 0f));
                    }
                    else
                    {
                        block.SetVector(MapSizeId, new Vector4(HugeMapSize, HugeMapSize, 0f, 0f));
                        var state = spec.state;
                        var count = Math.Min(state.geoEdgeCount, MaxEdges);
                        var ox = (float)spec.offset.x;
                        var oz = (float)spec.offset.z;
                        for (var e = 0; e < count; e++)
                        {
                            var ed = state.geoEdges[e];
                            // Edge plane c' = c + dot(outward normal, offset) so
                            // f = c' - dot(n, hostLocal) == c - dot(n, sourceLocal).
                            var c = ed.c + ed.nx * ox + ed.nz * oz;
                            block.SetVector(EdgeIds[e], new Vector4(ed.nx, ed.nz, c, 0f));
                        }
                        // mask.w = 1: square guard off; the six hex edges alone mask the neighbour pass.
                        block.SetVector(MaskId, new Vector4(count, DaHazeGeometry.Band, magenta ? 1f : 0f, 1f));
                    }
                    addPassMethod.Invoke(frameBuilder, addPassArgs);
                    passesAdded++;
                }
                return true;
            }
            catch (Exception error)
            {
                RavenSacredLightCompat.NoteWorldError(error);
                return passesAdded > 0;
            }
        }

        private static bool TryGetSunPosition(Thing thing, object levelDef, out Vector3 position)
        {
            position = default;
            if (sunPositionMethod == null || thing == null) return false;
            try
            {
                if (!sunPositionMethod.DeclaringType.IsInstanceOfType(thing)) return false;
                sunArgs[0] = levelDef;
                var result = sunPositionMethod.Invoke(thing, sunArgs);
                if (!(result is Vector3 value)) return false;
                position = value;
                return true;
            }
            catch { return false; }
        }

        private static object GetHubLevelDef()
        {
            try
            {
                if (hubCurrentProp == null || hubLevelDefProp == null) return null;
                var current = hubCurrentProp.GetValue(null);
                if (current == null) return null;
                return hubLevelDefProp.GetValue(current);
            }
            catch { return null; }
        }

        private static float CoverageRadius(Map map, Vector3 center)
        {
            var num = Mathf.Max(Mathf.Abs(center.x), Mathf.Abs((float)map.Size.x - center.x));
            var num2 = Mathf.Max(Mathf.Abs(center.z), Mathf.Abs((float)map.Size.z - center.z));
            return Mathf.Max(128f, Mathf.Sqrt(num * num + num2 * num2) * 1.25f);
        }

        private static Vector3 MapPoint(Camera camera, float x, float y)
        {
            var plane = new Plane(Vector3.up, Vector3.zero);
            var ray = camera.ViewportPointToRay(new Vector3(x, y, 0f));
            float distance;
            if (!plane.Raycast(ray, out distance))
                throw new InvalidOperationException("SacredLight cannot project the camera onto the ground plane.");
            return ray.GetPoint(distance);
        }

        private static bool TryGetWorldFrame(Camera camera, out Vector3 origin, out Vector3 axisX, out Vector3 axisY)
        {
            origin = default;
            axisX = default;
            axisY = default;
            try
            {
                origin = MapPoint(camera, 0f, 0f);
                var px = MapPoint(camera, 1f, 0f);
                var py = MapPoint(camera, 0f, 1f);
                axisX = px - origin;
                axisY = py - origin;
                return true;
            }
            catch { return false; }
        }

        private static bool TryProjectSun(Camera camera, Vector3 hostLocalSunPosition, out Vector3 ground)
        {
            ground = default;
            try
            {
                var viewport = camera.WorldToViewportPoint(hostLocalSunPosition);
                ground = MapPoint(camera, viewport.x, viewport.y);
                return true;
            }
            catch { return false; }
        }

        private static void UpdateState(MapState state, Map map, int frame)
        {
            if (state.updatedFrame == frame) return;
            state.updatedFrame = frame;
            collectArgs[0] = map;
            collectArgs[1] = state.active;
            collectFullLightMethod.Invoke(null, collectArgs);
            for (var i = 0; i < state.active.Count; i++)
            {
                var thing = state.active[i];
                if (thing != null && !state.fades.ContainsKey(thing)) state.fades.Add(thing, 0f);
            }
            state.tracked.Clear();
            state.tracked.AddRange(state.fades.Keys);
            state.fadeSources.Clear();
            var dt = Mathf.Min(Time.unscaledDeltaTime, 0.1f);
            for (var i = 0; i < state.tracked.Count; i++)
            {
                var thing = state.tracked[i];
                if (thing == null)
                {
                    state.fades.Remove(thing);
                    continue;
                }
                if (!thing.Spawned || !ReferenceEquals(thing.Map, map))
                {
                    state.fades.Remove(thing);
                    continue;
                }
                var isActive = state.active.Contains(thing);
                var current = state.fades[thing];
                var next = Mathf.MoveTowards(current, isActive ? 1f : 0f, dt / (isActive ? 1.5f : 0.9f));
                if (next <= 0f && !isActive)
                {
                    state.fades.Remove(thing);
                    continue;
                }
                state.fades[thing] = next;
                var weight = Mathf.SmoothStep(0f, 1f, next);
                if (weight > 0f)
                    state.fadeSources.Add(new FadeSource { thing = thing, weight = weight });
            }
        }

        private static void ClearAllStates()
        {
            states.Clear();
            frameMaps.Clear();
            passSpecs.Clear();
            LastPasses = 0;
            LastFrameMaps = 0;
            LastActiveMaps = 0;
            LastSkippedMaps = 0;
        }

        private static MapState GetOrCreateState(Map map)
        {
            MapState state;
            if (!states.TryGetValue(map, out state))
            {
                state = new MapState { map = map };
                states.Add(map, state);
            }
            return state;
        }

        private static void PruneStates(Map host)
        {
            removeScratch.Clear();
            foreach (var pair in states)
            {
                var map = pair.Key;
                if (map == null || map.Disposed)
                {
                    removeScratch.Add(pair.Value);
                    continue;
                }
                if (ReferenceEquals(map, host)) continue;
                if (!IsLoadedMap(map)) removeScratch.Add(pair.Value);
            }
            for (var i = 0; i < removeScratch.Count; i++)
            {
                var state = removeScratch[i];
                if (state != null) states.Remove(state.map);
            }
            removeScratch.Clear();
        }

        private static bool IsLoadedMap(Map map)
        {
            try
            {
                var maps = Find.Maps;
                if (maps == null) return false;
                for (var i = 0; i < maps.Count; i++)
                    if (ReferenceEquals(maps[i], map)) return true;
            }
            catch { }
            return false;
        }

        private static int IndexOfMap(List<Map> list, Map map)
        {
            for (var i = 0; i < list.Count; i++)
                if (ReferenceEquals(list[i], map)) return i;
            return -1;
        }

        private static List<NeighborLink> LinksOf(Map map)
        {
            try
            {
                if (map.Parent is MapParent_SeamlessTile parent) return parent.neighbors;
                var manager = map.GetComponent<SeamlessTileManager>();
                return manager != null ? manager.neighbors : null;
            }
            catch { return null; }
        }

        private static void CollectFrameMaps(Map host)
        {
            frameMaps.Clear();
            bfsMaps.Clear();
            bfsOffsets.Clear();
            bfsMaps.Add(host);
            bfsOffsets.Add(IntVec3.Zero);
            for (var qi = 0; qi < bfsMaps.Count && qi < MaxBfsMaps; qi++)
            {
                var current = bfsMaps[qi];
                var currentOffset = bfsOffsets[qi];
                var links = LinksOf(current);
                if (links == null) continue;
                for (var li = 0; li < links.Count; li++)
                {
                    var link = links[li];
                    if (link == null) continue;
                    Map candidate;
                    try { candidate = link.neighbor != null ? link.neighbor.Map : null; }
                    catch { candidate = null; }
                    if (candidate == null || candidate.Disposed || ReferenceEquals(candidate, host)) continue;
                    if (IndexOfMap(bfsMaps, candidate) >= 0) continue;
                    IntVec3 edgeOffset;
                    try { edgeOffset = NeighborViewOffset.ResolveCached(current, candidate, link.offset, true); }
                    catch { edgeOffset = link.offset; }
                    bfsMaps.Add(candidate);
                    bfsOffsets.Add(new IntVec3(currentOffset.x + edgeOffset.x, 0, currentOffset.z + edgeOffset.z));
                    if (bfsMaps.Count >= MaxBfsMaps) break;
                }
            }
            var hostState = GetOrCreateState(host);
            frameMaps.Add(new FrameMap { map = host, offset = IntVec3.Zero, state = hostState, host = true });
            List<Map> maps;
            try { maps = Find.Maps; } catch { maps = null; }
            if (maps == null) return;
            for (var i = 0; i < maps.Count; i++)
            {
                var map = maps[i];
                if (map == null || map.Disposed || ReferenceEquals(map, host)) continue;
                var idx = IndexOfMap(bfsMaps, map);
                if (idx < 0) continue;
                frameMaps.Add(new FrameMap
                {
                    map = map,
                    offset = bfsOffsets[idx],
                    state = GetOrCreateState(map),
                    host = false
                });
            }
        }

        private static bool EnsureGeometry(MapState state, Map map)
        {
            if (map == null) return false;
            int tile;
            int sizeX, sizeZ;
            try
            {
                tile = map.Tile.Valid ? map.Tile.tileId : -1;
                sizeX = map.Size.x;
                sizeZ = map.Size.z;
            }
            catch { return false; }
            if (state.geoValid && state.geoTile == tile && state.geoSizeX == sizeX && state.geoSizeZ == sizeZ)
                return state.geoEdgeCount > 0;
            state.geoValid = false;
            state.geoEdgeCount = 0;
            state.geoEdges = null;
            state.geoTile = tile;
            state.geoSizeX = sizeX;
            state.geoSizeZ = sizeZ;
            if (tile < 0) return false;
            try
            {
                var polygon = SeamlessPolygonGeometry.BuildPolygonVertices(tile, sizeX);
                if (polygon == null || polygon.Count < 3 || polygon.Count > MaxEdges) return false;
                var inward = DaHazeGeometry.BuildInwardEdges(polygon);
                if (inward == null || inward.Count != polygon.Count) return false;
                var minX = polygon[0].x;
                var maxX = polygon[0].x;
                var minZ = polygon[0].y;
                var maxZ = polygon[0].y;
                for (var i = 1; i < polygon.Count; i++)
                {
                    if (polygon[i].x < minX) minX = polygon[i].x;
                    if (polygon[i].x > maxX) maxX = polygon[i].x;
                    if (polygon[i].y < minZ) minZ = polygon[i].y;
                    if (polygon[i].y > maxZ) maxZ = polygon[i].y;
                }
                var arr = new RavenMapEdge[MaxEdges];
                var count = Math.Min(inward.Count, MaxEdges);
                for (var i = 0; i < count; i++)
                {
                    var edge = inward[i];
                    arr[i] = new RavenMapEdge
                    {
                        nx = -edge.N.x,
                        nz = -edge.N.y,
                        c = -(edge.N.x * edge.A.x + edge.N.y * edge.A.y)
                    };
                }
                state.geoEdges = arr;
                state.geoEdgeCount = count;
                state.geoMinX = minX;
                state.geoMaxX = maxX;
                state.geoMinZ = minZ;
                state.geoMaxZ = maxZ;
                state.geoValid = true;
                return count > 0;
            }
            catch { return false; }
        }

        private static bool IsDormant(Map map)
        {
            try { return SeamlessDormancyManager.IsDormant(map); }
            catch { return false; }
        }

        private static bool IsGenerating(Map map)
        {
            try { return IncrementalMapGenerator.IsGenerating(map); }
            catch { return false; }
        }

#if RIMEXODUS_DEV_PROBES
        internal static string DescribeProbe()
        {
            var sb = new System.Text.StringBuilder(2048);
            try
            {
                Map host = null;
                try { host = Find.CurrentMap; } catch { }
                sb.AppendLine("world api=" + apiReady + " host=" + DescribeMap(host)
                    + " frameMaps=" + LastFrameMaps + " passes=" + LastPasses
                    + " activeMaps=" + LastActiveMaps + " skippedMaps=" + LastSkippedMaps
                    + " states=" + states.Count);
                for (var i = 0; i < frameMaps.Count; i++)
                {
                    var fm = frameMaps[i];
                    var state = fm.state;
                    sb.Append("world map uid=").Append(DescribeUid(fm.map))
                        .Append(" tile=").Append(DescribeTile(fm.map))
                        .Append(" size=").Append(DescribeSize(fm.map))
                        .Append(" offset=(").Append(fm.offset.x).Append(",").Append(fm.offset.z).Append(")")
                        .Append(" host=").Append(fm.host ? 1 : 0)
                        .Append(" active=").Append(state != null ? state.active.Count : -1)
                        .Append(" fades=").Append(state != null ? state.fades.Count : -1)
                        .Append(" fadeSources=").Append(state != null ? state.fadeSources.Count : -1)
                        .Append(" passes=").Append(fm.passCount)
                        .Append(" skip=").Append(SkipName(fm.skipReason))
                        .AppendLine();
                }
                for (var i = 0; i < passSpecs.Count && i < 16; i++)
                {
                    var p = passSpecs[i];
                    sb.Append("pass map=uid=").Append(DescribeUid(p.map))
                        .Append(" host=").Append(p.host ? 1 : 0)
                        .Append(" hub=(").Append(p.hub.x.ToString("F2")).Append(",")
                        .Append(p.hub.y.ToString("F2")).Append(",").Append(p.hub.z.ToString("F2"))
                        .Append(",").Append(p.hub.w.ToString("F3")).Append(")")
                        .AppendLine();
                }
            }
            catch (Exception error)
            {
                sb.AppendLine("world describe error: " + error.GetType().Name + ": " + error.Message);
            }
            return sb.ToString();
        }

        private static string SkipName(int skip)
        {
            switch (skip)
            {
                case SkipDormant: return "dormant";
                case SkipGenerating: return "generating";
                case SkipGeometry: return "geometry";
                case SkipOffscreen: return "offscreen";
                case SkipHostGeometry: return "host-geometry";
                default: return "none";
            }
        }

        private static string DescribeMap(Map map)
        {
            if (map == null) return "null";
            return "uid=" + DescribeUid(map) + " tile=" + DescribeTile(map) + " size=" + DescribeSize(map);
        }

        private static string DescribeUid(Map map)
        {
            try { return map != null ? map.uniqueID.ToString() : "?"; } catch { return "?"; }
        }

        private static string DescribeTile(Map map)
        {
            try { return map != null && map.Tile.Valid ? map.Tile.tileId.ToString() : "invalid"; } catch { return "?"; }
        }

        private static string DescribeSize(Map map)
        {
            try { return map != null ? map.Size.x + "x" + map.Size.z : "?"; } catch { return "?"; }
        }
#endif
    }
}
