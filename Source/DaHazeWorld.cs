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
    /// bug235：Dynamic Atmosphere (DA) haze 世界空间化——每图按自己的 DA state haze/hazeTint 绘制，
    /// 不再参与 DaWeatherBlend 的相机权重混合（cloud/dark/precip 仍按原逻辑混合缓存）；并在本图
    /// own haze 高于邻图的边界（fade 边）绘制 24 格渐变带，消除地图六边形 footprint 的硬边。
    ///
    /// 背景（Lead 实机探针）：雾来自 DA `MapComponent_Atmosphere.Draw` 的 haze（`hazeMat` +
    /// `DA_Shaders.MapHaze` shader，均一 `_Density` 的 `MeshPool.wholeMapPlane`，被 REF
    /// `MapOverlayClipper` 按 footprint 裁切）。DaWeatherBlend 原来把 haze 也按相机权重混合写到
    /// 单一 blendState，导致雾外观依赖相机/焦点权重；而 DA 的原生整图 uniform 平面即使回到每图
    /// own state，相邻图不同 haze 时边界仍是直线硬切。
    ///
    /// 本类在 DaWeatherBlend（DA Draw swap 期间把 blendState.haze 置 0 抑制原生 haze）的 EndDraw
    /// 里、仍在 MapRenderScope 内，用 `DA_Shaders.MapHaze` 材质副本自绘：
    /// - 每图 own haze/hazeTint 取自该图 DA component 的原 state（不是 blend）；
    /// - 无 fade 边：整图 uniform own haze（复用 MeshPool.wholeMapPlane + 同样 matrix，与原生一致）；
    /// - 有 fade 边：DaHazeGeometry 按精确 Voronoi 分区 + N=96 级等距条带（0.25 格/级，bug237 由 16 级
    ///   6 倍提升以消除明显嵌套六边形）生成网格（缓存，fade 掩码/多边形/尺寸变化才重建），每级一份
    ///   Material（renderQueue 3610），每帧只更新 uniform + 提交固定 draw call；
    /// - 网格坐标与 DA 原生一致：顶点 = map-local - map.Center.ToVector3Shifted()，DrawMesh 位置
    ///   = (center.x, AltitudeFor(31)+0.012, center.z)，UV 沿用 wholeMapPlane 的 0.1/格映射；
    /// - 所有网格向外扩 4 格（ExtensionMargin），让 REF 共享接缝 footprint（1.2 格外推）裁到同一条
    ///   缝线；自动裁切依赖 REF 对大跨度平面网格的规则（必要时加零面积退化三角确保触发，不产生像素）。
    ///
    /// 门控/fail-open：绑定失败、DA MapHaze shader 缺失、MapBundleLoaded=false、DA settings 关
    /// （enabled/mapEffects/mapHaze）时 CanTakeOver=false，DaWeatherBlend 不把 blendState.haze 置 0，
    /// 退回每图 own haze 的 DA 原生路径；运行期异常置 Disabled=true 并清理缓存，下一帧同样退回原生。
    /// 反门控 %TEMP%\rex-da-weather-blend-off 由 DaWeatherBlend 处理（不 swap → 本类不接管）。
    /// 热路径零分配：缓存查询/邻居查询复用数组与列表，每帧只更新 Material uniform + DrawMesh。
    /// </summary>
    internal static partial class DaHazeWorld
    {
        private const int RenderQueue = 3610;
        private const int ShaderRetryFrames = 30;

        // Shader property ids（与 DA MapComponent_Atmosphere 一致）。
        private static readonly int IdDensity = Shader.PropertyToID("_Density");
        private static readonly int IdTint = Shader.PropertyToID("_Tint");
        private static readonly int IdWind = Shader.PropertyToID("_Wind");
        private static readonly int IdMapTime = Shader.PropertyToID("_MapTime");
        private static readonly int IdDay = Shader.PropertyToID("_Day");

        internal static bool Bound { get; private set; }
        internal static string BindFailure { get; private set; }
        internal static bool Disabled { get; private set; }

        private static bool loggedBindFailure;
        private static bool loggedRuntimeError;

        // ---- 反射/编译访问器（Bind 一次；全部软反射）----
        private static Type compType;
        private static Type daShadersType;
        private static Type daModType;
        private static Type daSettingsType;
        private static FieldInfo mapHazeShaderField;
        private static FieldInfo mapBundleLoadedField;
        private static FieldInfo settingsField;
        private static FieldInfo enabledField;
        private static FieldInfo mapEffectsField;
        private static FieldInfo mapHazeSettingField;
        private static FieldInfo mapHazeStrengthField;
        private static FieldInfo windField;
        private static MethodInfo mapClockMethod;

        private static Func<Shader> getMapHazeShader;
        private static Func<bool> getMapBundleLoaded;
        private static Func<object> getSettings;
        private static Func<object, bool> getEnabled;
        private static Func<object, bool> getMapEffects;
        private static Func<object, bool> getSettingMapHaze;
        private static Func<object, float> getMapHazeStrength;
        private static Func<object, Vector2> getWind;
        private static Func<float> callMapClock;

        // ---- 运行期懒解析缓存（非每帧反射/NameToLayer）----
        private static Shader mapHazeShader;
        private static int shaderCheckFrame = -99999;
        private static bool bundleChecked;
        private static bool bundleLoaded;
        private static int renderLayer = int.MinValue;
        private static bool altitudeChecked;
        private static float hazeAltitude;

        // ---- 每图缓存（热路径查表；零每帧分配）----
        private sealed class MeshData
        {
            internal readonly List<Vector2> points = new List<Vector2>();
            internal readonly List<int> indices = new List<int>();
        }

        private sealed class MapCache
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
            internal float[] neighborHaze;
            internal int fadeMask;
            internal bool hasGeometry;
            internal Mesh interiorMesh;
            internal Mesh edgeMesh;
            internal Mesh[] levelMeshes;
            internal Material uniformMat;
            internal Material edgeMat;
            internal Material[] levelMats;
        }

        private static readonly Dictionary<int, MapCache> caches = new Dictionary<int, MapCache>(16);
        private static readonly List<int> staleKeys = new List<int>(16);
        private static readonly List<SeamlessTileGraph.NeighborInfo> neighbors =
            new List<SeamlessTileGraph.NeighborInfo>(8);

        // ================= 绑定 =================

        // bug236：haze 与 precip 的接管各自独立；共享部分（bundle 开关/settings 对象/enabled/mapEffects/wind/MapClock）
        // 只绑定一次，任一专有字段缺失仅让对应部分回退 DA 原生每图 own 路径。
        private static bool sharedBound;
        private static string sharedBindFailure;
        private static bool disposePatchInstalled;

        internal static void Bind(Type atmosphereCompType, Harmony harmony)
        {
            try { BindShared(atmosphereCompType); }
            catch (Exception error)
            {
                sharedBound = false;
                sharedBindFailure = error.Message;
                BindFailure = sharedBindFailure;
                LogBindFailureOnce(BindFailure);
            }
            try { BindHazePart(); }
            catch (Exception error)
            {
                Bound = false;
                BindFailure = error.Message;
                LogBindFailureOnce(BindFailure);
            }
            try { BindPrecipPart(); }
            catch (Exception error)
            {
                PrecipBound = false;
                PrecipBindFailure = error.Message;
                LogPrecipBindFailureOnce(PrecipBindFailure);
            }
            if (Bound || PrecipBound) InstallDisposePatch(harmony);
        }

        private static void BindShared(Type atmosphereCompType)
        {
            compType = atmosphereCompType;
            sharedBound = false;
            if (compType == null)
            {
                sharedBindFailure = "comp type missing";
                BindFailure = sharedBindFailure;
                LogBindFailureOnce(BindFailure);
                return;
            }
            daShadersType = AccessTools.TypeByName("DynamicAtmosphere.DA_Shaders");
            if (daShadersType != null)
                mapBundleLoadedField = daShadersType.GetField("MapBundleLoaded", BindingFlags.Public | BindingFlags.Static);
            daModType = AccessTools.TypeByName("DynamicAtmosphere.DynamicAtmosphereMod");
            if (daModType != null)
            {
                settingsField = daModType.GetField("Settings", BindingFlags.Public | BindingFlags.Static);
                daSettingsType = settingsField?.FieldType;
            }
            if (daSettingsType != null)
            {
                enabledField = Field(daSettingsType, "enabled");
                mapEffectsField = Field(daSettingsType, "mapEffects");
            }
            windField = compType.GetField("wind", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            mapClockMethod = AccessTools.Method(compType, "MapClock", Type.EmptyTypes);
            if (mapBundleLoadedField == null || mapBundleLoadedField.FieldType != typeof(bool)
                || settingsField == null || daSettingsType == null
                || enabledField == null || enabledField.FieldType != typeof(bool)
                || mapEffectsField == null || mapEffectsField.FieldType != typeof(bool)
                || windField == null || windField.FieldType != typeof(Vector2)
                || mapClockMethod == null || !mapClockMethod.IsStatic || mapClockMethod.ReturnType != typeof(float))
            {
                sharedBindFailure = "DA shared bindings (bundle/settings/wind/MapClock) signature mismatch";
                BindFailure = sharedBindFailure;
                LogBindFailureOnce(BindFailure);
                return;
            }
            getMapBundleLoaded = CompileStaticFieldGetter<bool>(mapBundleLoadedField);
            getSettings = CompileStaticFieldGetter<object>(settingsField);
            getEnabled = CompileFieldGetter<bool>(daSettingsType, enabledField);
            getMapEffects = CompileFieldGetter<bool>(daSettingsType, mapEffectsField);
            getWind = CompileWindGetter();
            callMapClock = CompileMapClock();
            if (getMapBundleLoaded == null || getSettings == null || getEnabled == null
                || getMapEffects == null || getWind == null || callMapClock == null)
            {
                sharedBindFailure = "DA shared compiled accessor creation failed";
                BindFailure = sharedBindFailure;
                LogBindFailureOnce(BindFailure);
                return;
            }
            sharedBound = true;
            sharedBindFailure = null;
        }

        private static void BindHazePart()
        {
            Bound = false;
            if (!sharedBound)
            {
                BindFailure = sharedBindFailure ?? "shared binding failed";
                return;
            }
            mapHazeShaderField = daShadersType?.GetField("MapHaze", BindingFlags.Public | BindingFlags.Static);
            mapHazeSettingField = daSettingsType != null ? Field(daSettingsType, "mapHaze") : null;
            mapHazeStrengthField = daSettingsType != null ? Field(daSettingsType, "mapHazeStrength") : null;
            if (mapHazeShaderField == null || mapHazeShaderField.FieldType != typeof(Shader)
                || mapHazeSettingField == null || mapHazeSettingField.FieldType != typeof(bool)
                || mapHazeStrengthField == null || mapHazeStrengthField.FieldType != typeof(float))
            {
                BindFailure = "DA haze shader/settings signature mismatch";
                LogBindFailureOnce(BindFailure);
                return;
            }
            getMapHazeShader = CompileStaticFieldGetter<Shader>(mapHazeShaderField);
            getSettingMapHaze = CompileFieldGetter<bool>(daSettingsType, mapHazeSettingField);
            getMapHazeStrength = CompileFieldGetter<float>(daSettingsType, mapHazeStrengthField);
            if (getMapHazeShader == null || getSettingMapHaze == null || getMapHazeStrength == null)
            {
                BindFailure = "DA haze compiled accessor creation failed";
                LogBindFailureOnce(BindFailure);
                return;
            }
            Bound = true;
            BindFailure = null;
        }

        private static void LogBindFailureOnce(string reason)
        {
            if (loggedBindFailure) return;
            loggedBindFailure = true;
            Log.Warning("[RimExodus.Compat] DA haze world binding failed (" + reason
                + "); haze stays on DA's per-map native path.");
        }

        private static FieldInfo Field(Type type, string name)
        {
            return type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        }

        private static DynamicMethod NewDynamic(string name, Type returnType, Type[] args)
        {
            return new DynamicMethod(name, returnType, args, typeof(DaHazeWorld).Module, true);
        }

        private static Func<T> CompileStaticFieldGetter<T>(FieldInfo field)
        {
            var dm = NewDynamic("GetStatic_" + field.Name, typeof(T), Type.EmptyTypes);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, field);
            if (typeof(T) == typeof(object) && !field.FieldType.IsValueType)
                il.Emit(OpCodes.Castclass, typeof(object));
            il.Emit(OpCodes.Ret);
            return (Func<T>)dm.CreateDelegate(typeof(Func<T>));
        }

        private static Func<object, T> CompileFieldGetter<T>(Type owner, FieldInfo field)
        {
            var dm = NewDynamic("Get_" + field.Name, typeof(T), new[] { typeof(object) });
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, owner);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Ret);
            return (Func<object, T>)dm.CreateDelegate(typeof(Func<object, T>));
        }

        private static Func<object, Vector2> CompileWindGetter()
        {
            var dm = NewDynamic("Get_wind", typeof(Vector2), new[] { typeof(object) });
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, compType);
            il.Emit(OpCodes.Ldfld, windField);
            il.Emit(OpCodes.Ret);
            return (Func<object, Vector2>)dm.CreateDelegate(typeof(Func<object, Vector2>));
        }

        private static Func<float> CompileMapClock()
        {
            var dm = NewDynamic("Call_MapClock", typeof(float), Type.EmptyTypes);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Call, mapClockMethod);
            il.Emit(OpCodes.Ret);
            return (Func<float>)dm.CreateDelegate(typeof(Func<float>));
        }

        private static void InstallDisposePatch(Harmony harmony)
        {
            if (harmony == null || disposePatchInstalled) return;
            try
            {
                var dispose = AccessTools.Method(typeof(Map), "Dispose", Type.EmptyTypes);
                if (dispose == null) return;
                var postfix = AccessTools.Method(typeof(DaHazeWorld), nameof(OnMapDisposePostfix));
                if (postfix == null) return;
                harmony.Patch(dispose, postfix: new HarmonyMethod(postfix));
                disposePatchInstalled = true;
            }
            catch
            {
                // 清理补丁失败不影响功能：OnMapListChanged/ResetState 仍会回收缓存。
            }
        }

        private static void OnMapDisposePostfix(Map __instance)
        {
            try { ReleaseMap(__instance); } catch { }
            try { ReleasePrecipMap(__instance); } catch { }
        }

        // ================= 运行期门控/状态 =================

        private static Shader ResolveShader()
        {
            if (mapHazeShader != null) return mapHazeShader;
            var frame = -1;
            try { frame = Time.frameCount; } catch { }
            if (shaderCheckFrame >= 0 && frame - shaderCheckFrame < ShaderRetryFrames) return null;
            shaderCheckFrame = frame;
            try { mapHazeShader = getMapHazeShader != null ? getMapHazeShader() : null; }
            catch { mapHazeShader = null; }
            return mapHazeShader;
        }

        /// <summary>
        /// 能否接管 DA 原生 haze：反射绑定齐全 + MapHaze shader 可用 + MapBundleLoaded + DA settings
        /// (enabled/mapEffects/mapHaze) 开。任何条件不满足都返回 false（DaWeatherBlend 走 own haze 原生回退）。
        /// </summary>
        internal static bool CanTakeOver()
        {
            if (Disabled || !Bound) return false;
            try
            {
                if (ResolveShader() == null) return false;
                if (!bundleChecked)
                {
                    bundleLoaded = getMapBundleLoaded();
                    bundleChecked = true;
                }
                if (!bundleLoaded) return false;
                var settings = getSettings();
                if (settings == null) return false;
                if (!getEnabled(settings) || !getMapEffects(settings) || !getSettingMapHaze(settings)) return false;
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static string StatusSummary()
        {
            if (Disabled) return "disabled";
            if (!Bound) return "unbound";
            try
            {
                if (ResolveShader() == null) return "noShader";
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

        internal static void OnRuntimeError(string message)
        {
            Disabled = true;
            if (!loggedRuntimeError)
            {
                loggedRuntimeError = true;
                Log.Warning("[RimExodus.Compat] DA haze world disabled after runtime error (falling back to DA native own haze): "
                    + message);
            }
            try { ReleaseAll(); } catch { }
        }

        // ================= 缓存生命周期 =================

        private static void DestroyMesh(Mesh mesh)
        {
            if (mesh == null) return;
            try { UnityEngine.Object.Destroy(mesh); } catch { }
        }

        private static void DestroyMaterial(Material mat)
        {
            if (mat == null) return;
            try { UnityEngine.Object.Destroy(mat); } catch { }
        }

        private static void ReleaseResources(MapCache cache)
        {
            if (cache == null) return;
            DestroyMesh(cache.interiorMesh);
            cache.interiorMesh = null;
            DestroyMesh(cache.edgeMesh);
            cache.edgeMesh = null;
            if (cache.levelMeshes != null)
            {
                for (var i = 0; i < cache.levelMeshes.Length; i++)
                {
                    DestroyMesh(cache.levelMeshes[i]);
                    cache.levelMeshes[i] = null;
                }
            }
            DestroyMaterial(cache.uniformMat);
            cache.uniformMat = null;
            DestroyMaterial(cache.edgeMat);
            cache.edgeMat = null;
            if (cache.levelMats != null)
            {
                for (var i = 0; i < cache.levelMats.Length; i++)
                {
                    DestroyMaterial(cache.levelMats[i]);
                    cache.levelMats[i] = null;
                }
            }
            cache.hasGeometry = false;
            cache.fadeMask = int.MinValue;
        }

        internal static void ReleaseMap(Map map)
        {
            if (map == null) return;
            if (caches.Count == 0) { try { ReleasePrecipMap(map); } catch { } return; }
            // 按引用扫描（不依赖 Dispose 后 map.uniqueID 仍可读）；只用一次临时 key 列表。
            staleKeys.Clear();
            foreach (var pair in caches)
            {
                var cache = pair.Value;
                if (cache != null && ReferenceEquals(cache.map, map)) staleKeys.Add(pair.Key);
            }
            for (var i = 0; i < staleKeys.Count; i++)
            {
                if (caches.TryGetValue(staleKeys[i], out var stale))
                {
                    ReleaseResources(stale);
                    caches.Remove(staleKeys[i]);
                }
            }
            staleKeys.Clear();
            try { ReleasePrecipMap(map); } catch { }
        }

        internal static void ReleaseAll()
        {
            if (caches.Count > 0)
            {
                foreach (var pair in caches)
                {
                    ReleaseResources(pair.Value);
                }
                caches.Clear();
                staleKeys.Clear();
            }
            try { ReleaseAllPrecip(); } catch { }
        }

        /// <summary>地图列表签名变化（图增删）时回收已失效图的缓存；其余缓存保留复用。</summary>
        internal static void OnMapListChanged()
        {
            if (caches.Count > 0)
            {
                try
                {
                    staleKeys.Clear();
                    var maps = Find.Maps;
                    foreach (var pair in caches)
                    {
                        var cache = pair.Value;
                        var map = cache?.map;
                        var keep = map != null && !map.Disposed;
                        if (keep)
                        {
                            try { keep = maps != null && maps.Contains(map); }
                            catch { keep = false; }
                        }
                        if (!keep) staleKeys.Add(pair.Key);
                    }
                    for (var i = 0; i < staleKeys.Count; i++)
                    {
                        if (caches.TryGetValue(staleKeys[i], out var stale))
                        {
                            ReleaseResources(stale);
                            caches.Remove(staleKeys[i]);
                        }
                    }
                    staleKeys.Clear();
                }
                catch { try { staleKeys.Clear(); } catch { } }
            }
            try { PrunePrecipCaches(); } catch { }
        }

        // ================= 几何/材质缓存 =================

        private static bool EnsurePolygon(MapCache cache, int tileId, int sizeX)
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
                cache.neighborHaze = new float[count];
                for (var i = 0; i < count; i++)
                {
                    cache.edgeTile[i] = -1;
                    cache.edgeSeenFrame[i] = -1;
                }
                cache.levelMeshes = new Mesh[DaHazeGeometry.Levels];
                cache.levelMats = new Material[DaHazeGeometry.Levels];
                cache.fadeMask = int.MinValue;
                cache.hasGeometry = false;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static Material CreateMaterial(string name)
        {
            var shader = ResolveShader();
            if (shader == null) return null;
            return new Material(shader)
            {
                name = name,
                renderQueue = RenderQueue
            };
        }

        private static Mesh BuildMesh(MeshData data, Vector3 center, int sizeX, int sizeZ, string name)
        {
            if (data == null || data.indices.Count == 0 || data.points.Count == 0) return null;
            var count = data.points.Count;
            var verts = new List<Vector3>(count + 3);
            var uvs = new List<Vector2>(count + 3);
            var normals = new List<Vector3>(count + 3);
            var minX = float.MaxValue;
            var maxX = float.MinValue;
            var minZ = float.MaxValue;
            var maxZ = float.MinValue;
            for (var i = 0; i < count; i++)
            {
                var p = data.points[i];
                if (p.x < minX) minX = p.x;
                if (p.x > maxX) maxX = p.x;
                if (p.y < minZ) minZ = p.y;
                if (p.y > maxZ) maxZ = p.y;
                var ox = p.x - center.x;
                var oz = p.y - center.z;
                verts.Add(new Vector3(ox, 0f, oz));
                // 与 MeshPool.wholeMapPlane 相同的 UV 映射（(-1000,-1000)→(0,0)，(+1000,+1000)→(200,200)）。
                uvs.Add(new Vector2((ox + 1000f) * 0.1f, (oz + 1000f) * 0.1f));
                normals.Add(new Vector3(0f, 1f, 0f));
            }
            var indices = new List<int>(data.indices.Count + 3);
            indices.AddRange(data.indices);
            if (!DaHazeGeometry.TriggersAutoClip(minX, maxX, minZ, maxZ, sizeX, sizeZ))
            {
                // 窄条带/小 mesh 不会触发 REF 自动 footprint 裁切：加一个零面积退化三角把 bounds 撑满全图，
                // 让 MapOverlayGeometry.Clip 必然运行（不产生像素，避免延伸余量溢出到邻图/地图外）。
                var a = verts.Count;
                var ax = 0f - center.x;
                var az = 0f - center.z;
                var bx = sizeX - center.x;
                var bz = sizeZ - center.z;
                verts.Add(new Vector3(ax, 0f, az));
                verts.Add(new Vector3(bx, 0f, bz));
                verts.Add(new Vector3(bx, 0f, bz));
                uvs.Add(new Vector2((ax + 1000f) * 0.1f, (az + 1000f) * 0.1f));
                uvs.Add(new Vector2((bx + 1000f) * 0.1f, (bz + 1000f) * 0.1f));
                uvs.Add(new Vector2((bx + 1000f) * 0.1f, (bz + 1000f) * 0.1f));
                normals.Add(new Vector3(0f, 1f, 0f));
                normals.Add(new Vector3(0f, 1f, 0f));
                normals.Add(new Vector3(0f, 1f, 0f));
                indices.Add(a);
                indices.Add(a + 1);
                indices.Add(a + 2);
            }
            var mesh = new Mesh
            {
                name = name,
                hideFlags = HideFlags.HideAndDontSave
            };
            mesh.SetVertices(verts);
            mesh.SetUVs(0, uvs);
            mesh.SetNormals(normals);
            mesh.SetTriangles(indices, 0);
            mesh.RecalculateBounds();
            return mesh;
        }

        private static bool FailRebuild(MapCache cache)
        {
            ReleaseResources(cache);
            return false;
        }

        private static bool RebuildGeometry(MapCache cache, Map map, int mask)
        {
            try
            {
                ReleaseResources(cache);
                if (mask == 0)
                {
                    var mat = CreateMaterial("DA_MapHaze_W" + map.uniqueID);
                    if (mat == null) return false;
                    cache.uniformMat = mat;
                    cache.fadeMask = 0;
                    cache.hasGeometry = true;
                    return true;
                }
                var pieces = DaHazeGeometry.BuildPieces(cache.polygon, mask, DaHazeGeometry.Levels,
                    DaHazeGeometry.Band, DaHazeGeometry.ExtensionMargin);
                if (pieces == null || pieces.Count == 0) return false;

                MeshData interior = null;
                MeshData edge = null;
                MeshData[] buckets = null;
                for (var i = 0; i < pieces.Count; i++)
                {
                    var piece = pieces[i];
                    if (piece.vertices == null || piece.vertices.Count < 3) continue;
                    MeshData target;
                    if (piece.bucket == DaHazeGeometry.BucketInterior)
                    {
                        target = interior ?? (interior = new MeshData());
                    }
                    else if (piece.bucket == DaHazeGeometry.BucketBase)
                    {
                        target = edge ?? (edge = new MeshData());
                    }
                    else if (piece.bucket >= 0 && piece.bucket < DaHazeGeometry.Levels)
                    {
                        if (buckets == null) buckets = new MeshData[DaHazeGeometry.Levels];
                        target = buckets[piece.bucket] ?? (buckets[piece.bucket] = new MeshData());
                    }
                    else continue;
                    DaHazeGeometry.AppendFan(piece.vertices, target.points, target.indices);
                }

                var center = map.Center.ToVector3Shifted();
                var sizeX = cache.mapSizeX;
                var sizeZ = cache.mapSizeZ;
                var mapUid = map.uniqueID;
                var built = 0;
                if (interior != null && interior.indices.Count > 0)
                {
                    cache.interiorMesh = BuildMesh(interior, center, sizeX, sizeZ, "DA_MapHaze_I" + mapUid);
                    cache.uniformMat = CreateMaterial("DA_MapHaze_W" + mapUid);
                    if (cache.interiorMesh == null || cache.uniformMat == null) return FailRebuild(cache);
                    built++;
                }
                if (edge != null && edge.indices.Count > 0)
                {
                    cache.edgeMesh = BuildMesh(edge, center, sizeX, sizeZ, "DA_MapHaze_E" + mapUid);
                    cache.edgeMat = CreateMaterial("DA_MapHaze_E" + mapUid);
                    if (cache.edgeMesh == null || cache.edgeMat == null) return FailRebuild(cache);
                    built++;
                }
                if (buckets != null)
                {
                    for (var k = 0; k < DaHazeGeometry.Levels; k++)
                    {
                        var data = buckets[k];
                        if (data == null || data.indices.Count == 0) continue;
                        var mesh = BuildMesh(data, center, sizeX, sizeZ, "DA_MapHaze_L" + k + "_" + mapUid);
                        var mat = CreateMaterial("DA_MapHaze_L" + k + "_" + mapUid);
                        if (mesh == null || mat == null)
                        {
                            DestroyMesh(mesh);
                            DestroyMaterial(mat);
                            return FailRebuild(cache);
                        }
                        cache.levelMeshes[k] = mesh;
                        cache.levelMats[k] = mat;
                        built++;
                    }
                }
                if (built == 0) return FailRebuild(cache);
                cache.fadeMask = mask;
                cache.hasGeometry = true;
                return true;
            }
            catch (Exception error)
            {
                ReleaseResources(cache);
                BindFailure = "geometry rebuild failed: " + error.Message;
                return false;
            }
        }

        // ================= 每帧绘制 =================

        private static float ResolveAltitude()
        {
            if (!altitudeChecked)
            {
                altitudeChecked = true;
                try { hazeAltitude = Altitudes.AltitudeFor((AltitudeLayer)31) + 0.012f; }
                catch { hazeAltitude = 0f; }
            }
            return hazeAltitude;
        }

        private static int ResolveRenderLayer()
        {
            if (renderLayer == int.MinValue)
            {
                try { renderLayer = LayerMask.NameToLayer("GravshipExclude"); }
                catch { renderLayer = 0; }
                if (renderLayer < 0) renderLayer = 0;
            }
            return renderLayer;
        }

        private static void SetCommonUniforms(Material mat, Color tint, Vector4 wind, float mapTime, float day)
        {
            mat.SetColor(IdTint, tint);
            mat.SetVector(IdWind, wind);
            mat.SetFloat(IdMapTime, mapTime);
            mat.SetFloat(IdDay, day);
        }

        private static void SetDensity(Material mat, float density)
        {
            mat.SetFloat(IdDensity, Mathf.Clamp01(density));
        }

        /// <summary>
        /// 在 DaWeatherBlend.EndDraw() 的同一 MapRenderScope 内自绘该图的世界空间 haze。
        /// 调用前 DA Draw 已用 blendState.haze=0 跑完（原生 haze 被抑制），orig 态已恢复且含最新 Resolve 结果。
        /// </summary>
        internal static void Draw(Map map, object comp, float ownHaze, Color ownTint)
        {
            if (Disabled || map == null || map.Disposed || comp == null) return;
            if (float.IsNaN(ownHaze) || float.IsInfinity(ownHaze) || ownHaze <= 0.01f) return;
            try
            {
                if (!CanTakeOver()) return;
                MapRenderPlan plan;
                try { plan = MapRenderPlan.CurrentNativeView; }
                catch { plan = null; }
                if (plan == null || !ReferenceEquals(plan.Source, map)) return;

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
                if (!caches.TryGetValue(id, out var cache) || cache == null
                    || !ReferenceEquals(cache.map, map) || cache.tileId != tileId
                    || cache.mapSizeX != sizeX || cache.mapSizeZ != sizeZ)
                {
                    if (cache != null) ReleaseResources(cache);
                    cache = new MapCache
                    {
                        map = map,
                        tileId = tileId,
                        mapSizeX = sizeX,
                        mapSizeZ = sizeZ
                    };
                    if (!EnsurePolygon(cache, tileId, sizeX))
                    {
                        OnRuntimeError("seamless polygon unavailable for map " + id);
                        return;
                    }
                    caches[id] = cache;
                }
                if (cache.polygon == null || cache.edgeCount < 3) return;

                // --- 每帧邻居 own haze（编译 delegate 读 state；无反射 Invoke、无分配）---
                var frame = Time.frameCount;
                neighbors.Clear();
                try { SeamlessTileGraph.PopulateNeighbors(map, neighbors); }
                catch { neighbors.Clear(); }
                var edgeCount = cache.edgeCount;
                for (var i = 0; i < neighbors.Count; i++)
                {
                    var nmap = neighbors[i].map;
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
                        cache.neighborHaze[e] = 0f;
                    }
                    else
                    {
                        var edgeComp = cache.edgeComp[e];
                        DaWeatherBlend.EnsureResolved(edgeComp, frame);
                        var nh = DaWeatherBlend.HazeOfComp(edgeComp);
                        cache.neighborHaze[e] = DaHazeGeometry.SanitizeHaze(nh);
                    }
                }

                var mask = DaHazeGeometry.ComputeFadeMask(ownHaze, cache.neighborHaze, edgeCount);
                if (!cache.hasGeometry || cache.fadeMask != mask)
                {
                    if (!RebuildGeometry(cache, map, mask))
                    {
                        OnRuntimeError("haze geometry rebuild failed for map " + id);
                        return;
                    }
                }

                float strength;
                Vector2 wind;
                float mapTime;
                float day;
                try
                {
                    var settings = getSettings();
                    strength = settings != null ? getMapHazeStrength(settings) : 1f;
                }
                catch { strength = 1f; }
                if (float.IsNaN(strength) || float.IsInfinity(strength)) strength = 0f;
                try { wind = getWind(comp); } catch { wind = Vector2.zero; }
                if (float.IsNaN(wind.x) || float.IsNaN(wind.y)) wind = Vector2.zero;
                try { mapTime = callMapClock(); } catch { mapTime = 0f; }
                if (float.IsNaN(mapTime) || float.IsInfinity(mapTime)) mapTime = 0f;
                try { day = Mathf.Clamp01(map.skyManager.CurSkyGlow); } catch { day = 0f; }

                var center = map.Center.ToVector3Shifted();
                var pos = new Vector3(center.x, ResolveAltitude(), center.z);
                var layer = ResolveRenderLayer();
                var windVec = new Vector4(wind.x, wind.y, 0f, 0f);

                if (cache.fadeMask == 0)
                {
                    if (cache.uniformMat == null) return;
                    var density = ownHaze * strength;
                    if (density <= 0.0001f) return;
                    SetCommonUniforms(cache.uniformMat, ownTint, windVec, mapTime, day);
                    SetDensity(cache.uniformMat, density);
                    Graphics.DrawMesh(MeshPool.wholeMapPlane, pos, Quaternion.identity, cache.uniformMat, layer);
                    return;
                }

                var baseHaze = DaHazeGeometry.BaseHazeFromMask(cache.fadeMask, cache.neighborHaze, edgeCount, ownHaze);
                if (float.IsNaN(baseHaze) || baseHaze < 0f) baseHaze = 0f;
                else if (baseHaze > ownHaze) baseHaze = ownHaze;

                if (cache.interiorMesh != null && cache.uniformMat != null)
                {
                    var density = ownHaze * strength;
                    if (density > 0.0001f)
                    {
                        SetCommonUniforms(cache.uniformMat, ownTint, windVec, mapTime, day);
                        SetDensity(cache.uniformMat, density);
                        Graphics.DrawMesh(cache.interiorMesh, pos, Quaternion.identity, cache.uniformMat, layer);
                    }
                }
                if (cache.edgeMesh != null && cache.edgeMat != null)
                {
                    var density = baseHaze * strength;
                    if (density > 0.0001f)
                    {
                        SetCommonUniforms(cache.edgeMat, ownTint, windVec, mapTime, day);
                        SetDensity(cache.edgeMat, density);
                        Graphics.DrawMesh(cache.edgeMesh, pos, Quaternion.identity, cache.edgeMat, layer);
                    }
                }
                for (var k = 0; k < DaHazeGeometry.Levels; k++)
                {
                    var mesh = cache.levelMeshes[k];
                    var mat = cache.levelMats[k];
                    if (mesh == null || mat == null) continue;
                    var levelHaze = DaHazeGeometry.LevelHaze(ownHaze, baseHaze, k, DaHazeGeometry.Levels);
                    var density = levelHaze * strength;
                    if (density <= 0.0001f) continue;
                    SetCommonUniforms(mat, ownTint, windVec, mapTime, day);
                    SetDensity(mat, density);
                    Graphics.DrawMesh(mesh, pos, Quaternion.identity, mat, layer);
                }
            }
            catch (Exception error)
            {
                DaWeatherBlend.LogErrorOnce("haze world draw failed: " + error.Message);
                OnRuntimeError(error.Message);
            }
        }
    }
}
