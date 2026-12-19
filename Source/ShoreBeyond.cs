using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimExodus;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// Waves 的 “the sea beyond the map edge” 提供者（WavesApi.AddShoreBeyondMap，API 4）。
    ///
    /// Waves 只在当前地图内建距离场；地图以外它默认当作“远离海的干燥陆地”，于是浪线在地图边界处
    /// 会按“岸边”收掉（在地图边缘画出一圈假海岸/假泡沫）。RimExodus 的邻图是真实地形，所以图外一格
    /// 可以直接落到某张邻图上，向那张图自己的 ShoreField 问距离/强度/遮挡等值。
    ///
    /// 邻居来源：
    ///   1) 主 mod 的 SeamlessTileGraph.PopulateNeighbors（活的直接邻居，带休眠过滤）；
    ///   2) 若 1 没覆盖到（例如外侧邻图正在休眠、被主 mod 从渲染/邻接里过滤掉），退回读地图自己的
    ///      NeighborLink 表（MapParent_SeamlessTile.neighbors / SeamlessTileManager.neighbors，都是公开字段），
    ///      休眠的图也照样回答——否则边界会被 Waves 当成海岸，画出那条白线。
    ///
    /// 约定：宿主格 (x,z) 对应邻图格 (x - offset.x, z - offset.z)。
    /// task-33 H2：显示的邻图偏移在 native 邻图渲染下用 RE 的 `SeamlessViewProjection.TryProject`（tileOrigin 差
    /// 优先、与 link 差 >6 回退 link；见 NeighborViewOffset）；legacy（native off）仍用 NeighborInfo.offset /
    /// NeighborLink.offset。活邻居与休眠 link 邻居（host→neighbor 投影方向对休眠邻居也有效）在 native 下都走
    /// view offset；TryProject 失败回退原 link.offset；offset 按 (host, neighbor, link) 缓存，不在每格查询中投影。
    ///
    /// RimWorld: Waves 是可选依赖：本文件不编译期引用任何 RimWorldWaves 类型。Waves 存在时用反射绑定
    /// WavesApi.Shore / ShoreLayout / ShoreCell，并在注册时用 DynamicMethod 生成签名匹配
    /// <c>RimWorldWaves.ShoreBeyondMap</c> 的委托；Waves 缺失时这些入口全部不安装/直接返回 false。
    /// </summary>
    public static class ShoreBeyond
    {
        /// <summary>递归保护：邻图的 ShoreField 在图边上也会回头问“图外”，一层就够，第二层直接按无海回答。</summary>
        [ThreadStatic]
        private static int depth;

        // 诊断：每个 map 被问了多少次 beyond、多少次没答上来（答案=false 会让 Waves 当成干燥陆地 → 岸边泡沫）。
        private static readonly Dictionary<int, int[]> counters = new Dictionary<int, int[]>();

        internal static void CountAsk(Map map, bool answered)
        {
            if (map == null) return;
            var id = map.uniqueID;
            if (!counters.TryGetValue(id, out var c)) { c = new int[2]; counters[id] = c; }
            c[0]++;
            if (!answered) c[1]++;
        }

        internal static string CountersText()
        {
            var sb = new System.Text.StringBuilder();
            foreach (var kv in counters)
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(kv.Key).Append(':').Append(kv.Value[0]).Append('/').Append(kv.Value[1]);
            }
            return sb.ToString();
        }

        [ThreadStatic]
        private static List<SeamlessTileGraph.NeighborInfo> scratch;

        // ---- optional Waves reflection bindings (resolved only when Waves is installed) ----
        private static readonly MethodInfo shoreMethod;
        private static readonly PropertyInfo isValidProperty;
        private static readonly MethodInfo distanceMethod;
        private static readonly MethodInfo strengthMethod;
        private static readonly MethodInfo reachMethod;
        private static readonly MethodInfo coveredMethod;
        private static readonly MethodInfo frozenMethod;
        private static readonly MethodInfo blockedMethod;
        private static readonly MethodInfo clearanceMethod;
        private static readonly ConstructorInfo shoreCellCtor;
        private static readonly ParameterInfo[] shoreCellParameters;
        private static readonly bool reflectionReady;

        static ShoreBeyond()
        {
            try
            {
                if (!WavesCompatPresence.Present) return;
                var apiType = WavesCompatPresence.WavesApiType;
                if (apiType == null) return;

                shoreMethod = AccessTools.Method(apiType, "Shore", new[] { typeof(Map) });
                if (shoreMethod == null) return;
                var layoutType = shoreMethod.ReturnType;

                isValidProperty = AccessTools.Property(layoutType, "IsValid");
                distanceMethod = AccessTools.Method(layoutType, "Distance", new[] { typeof(IntVec3) });
                strengthMethod = AccessTools.Method(layoutType, "Strength", new[] { typeof(int), typeof(int) });
                reachMethod = AccessTools.Method(layoutType, "Reach", new[] { typeof(int), typeof(int) });
                coveredMethod = AccessTools.Method(layoutType, "Covered", new[] { typeof(int), typeof(int) });
                frozenMethod = AccessTools.Method(layoutType, "Frozen", new[] { typeof(int), typeof(int) });
                blockedMethod = AccessTools.Method(layoutType, "Blocked", new[] { typeof(int), typeof(int) });
                clearanceMethod = AccessTools.Method(layoutType, "Clearance", new[] { typeof(int), typeof(int) });

                var cellType = AccessTools.TypeByName("RimWorldWaves.ShoreCell");
                if (cellType != null)
                {
                    var ctors = cellType.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
                    for (var i = 0; i < ctors.Length; i++)
                    {
                        if (ctors[i].GetParameters().Length == 8) { shoreCellCtor = ctors[i]; break; }
                    }
                    if (shoreCellCtor == null && ctors.Length > 0) shoreCellCtor = ctors[0];
                    if (shoreCellCtor != null) shoreCellParameters = shoreCellCtor.GetParameters();
                }

                reflectionReady = isValidProperty != null && distanceMethod != null && strengthMethod != null
                    && reachMethod != null && coveredMethod != null && frozenMethod != null
                    && blockedMethod != null && clearanceMethod != null
                    && shoreCellCtor != null && shoreCellParameters != null;
            }
            catch (Exception error)
            {
                Log.WarningOnce("[RimExodus.Compat] shore-beyond reflection binding failed: " + error.Message, 0x5EA0BE06);
            }
        }

        /// <summary>
        /// 生成与 Waves <c>ShoreBeyondMap</c> 委托同签名的委托，内部调用 <see cref="AskBoxed"/>。
        /// 用 DynamicMethod 避免编译期引用 ShoreCell/ShoreBeyondMap 类型；Waves 缺失时返回 null。
        /// </summary>
        internal static Delegate CreateProviderDelegate(Type delegateType)
        {
            try
            {
                if (delegateType == null || !WavesCompatPresence.Present) return null;
                var invoke = delegateType.GetMethod("Invoke");
                if (invoke == null) return null;
                var parameters = invoke.GetParameters();
                if (parameters.Length != 4 || invoke.ReturnType != typeof(bool)) return null;
                if (parameters[0].ParameterType != typeof(Map)
                    || parameters[1].ParameterType != typeof(int)
                    || parameters[2].ParameterType != typeof(int)) return null;
                if (!parameters[3].ParameterType.IsByRef) return null;
                var cellType = parameters[3].ParameterType.GetElementType();
                if (cellType == null) return null;

                var ask = typeof(ShoreBeyond).GetMethod(nameof(AskBoxed), BindingFlags.NonPublic | BindingFlags.Static);
                if (ask == null) return null;

                var dynamicMethod = new DynamicMethod(
                    "RimExodusWaves_ShoreBeyondProvider",
                    typeof(bool),
                    new[] { typeof(Map), typeof(int), typeof(int), parameters[3].ParameterType },
                    typeof(ShoreBeyond).Module,
                    true);
                var il = dynamicMethod.GetILGenerator();
                var boxed = il.DeclareLocal(typeof(object));
                var result = il.DeclareLocal(typeof(bool));

                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldloca_S, boxed);
                il.Emit(OpCodes.Call, ask);
                il.Emit(OpCodes.Stloc, result);

                var skip = il.DefineLabel();
                il.Emit(OpCodes.Ldloc, boxed);
                il.Emit(OpCodes.Brfalse, skip);
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Ldloc, boxed);
                il.Emit(OpCodes.Unbox_Any, cellType);
                il.Emit(OpCodes.Stobj, cellType);
                il.MarkLabel(skip);
                il.Emit(OpCodes.Ldloc, result);
                il.Emit(OpCodes.Ret);

                return dynamicMethod.CreateDelegate(delegateType);
            }
            catch (Exception error)
            {
                Log.WarningOnce("[RimExodus.Compat] shore-beyond provider delegate failed: " + error.Message, 0x5EA0BE07);
                return null;
            }
        }

        /// <summary>
        /// 返回 boxed <c>RimWorldWaves.ShoreCell</c>（成功后 cell 非 null）；Waves 缺失/类型不匹配时返回 false。
        /// 逻辑与原 <c>Ask(Map,int,int,out ShoreCell)</c> 相同，只是把 Waves 类型换成了反射。
        /// </summary>
        private static bool AskBoxed(Map map, int x, int z, out object cell)
        {
            cell = null;
            if (map == null || map.Disposed) return false;
            // Waves 只会问图外的格；图内格由它自己的距离场回答。
            if (x >= 0 && z >= 0 && x < map.Size.x && z < map.Size.z) return false;
            if (WavesCompatMod.Settings != null && !WavesCompatMod.Settings.shoreBeyond) return false;
            if (depth > 0) return false;

            depth++;
            try
            {
                if (!reflectionReady) return false;
                if (!TryMapCovering(map, x, z, out var neighbour, out var localX, out var localZ))
                    return AskNearestEdge(map, x, z, out cell);

                if (neighbour == null || neighbour.Disposed)
                    return AskNearestEdge(map, x, z, out cell);
                if (IncrementalMapGenerator.IsGenerating(neighbour))
                    return AskNearestEdge(map, x, z, out cell);

                if (!TryShore(neighbour, out var shore)) return false;

                var at = new IntVec3(localX, 0, localZ);
                var distance = InvokeFloat(distanceMethod, shore, at);
                cell = CreateShoreCell(
                    distance: distance,
                    strength: InvokeFloat2(strengthMethod, shore, localX, localZ),
                    reach: InvokeFloat2(reachMethod, shore, localX, localZ),
                    calmDistance: distance,
                    covered: InvokeBool2(coveredMethod, shore, localX, localZ),
                    frozen: InvokeBool2(frozenMethod, shore, localX, localZ),
                    blocked: InvokeBool2(blockedMethod, shore, localX, localZ),
                    clearance: InvokeFloat2(clearanceMethod, shore, localX, localZ));
                CountAsk(map, true);
                return cell != null;
            }
            catch (Exception error)
            {
                // 绝不能把异常抛回 Waves：它会把提供者永久摘掉。
                Log.ErrorOnce("[RimExodus.Compat] shore-beyond query failed: " + error, 0x5EA0BE01);
                CountAsk(map, false);
                return false;
            }
            finally
            {
                depth--;
            }
        }

        private static bool TryShore(Map map, out object layout)
        {
            layout = null;
            try
            {
                if (!reflectionReady || shoreMethod == null || isValidProperty == null) return false;
                layout = shoreMethod.Invoke(null, new object[] { map });
                if (layout == null) return false;
                if (!(bool)isValidProperty.GetValue(layout, null))
                {
                    layout = null;
                    return false;
                }
                return true;
            }
            catch
            {
                layout = null;
                return false;
            }
        }

        private static float InvokeFloat(MethodInfo method, object layout, IntVec3 cell)
        {
            return (float)method.Invoke(layout, new object[] { cell });
        }

        private static float InvokeFloat2(MethodInfo method, object layout, int x, int z)
        {
            return (float)method.Invoke(layout, new object[] { x, z });
        }

        private static bool InvokeBool2(MethodInfo method, object layout, int x, int z)
        {
            return (bool)method.Invoke(layout, new object[] { x, z });
        }

        private static object CreateShoreCell(float distance, float strength, float reach, float calmDistance,
            bool covered, bool frozen, bool blocked, float clearance)
        {
            var ctor = shoreCellCtor;
            var parameters = shoreCellParameters;
            if (ctor == null || parameters == null) return null;
            var args = new object[parameters.Length];
            for (var i = 0; i < parameters.Length; i++)
            {
                var parameter = parameters[i];
                switch ((parameter.Name ?? "").ToLowerInvariant())
                {
                    case "distance": args[i] = distance; break;
                    case "strength": args[i] = strength; break;
                    case "reach": args[i] = reach; break;
                    case "calmdistance": args[i] = calmDistance; break;
                    case "covered": args[i] = covered; break;
                    case "frozen": args[i] = frozen; break;
                    case "blocked": args[i] = blocked; break;
                    case "clearance": args[i] = clearance; break;
                    default:
                        args[i] = parameter.HasDefaultValue
                            ? parameter.DefaultValue
                            : (parameter.ParameterType.IsValueType ? Activator.CreateInstance(parameter.ParameterType) : null);
                        break;
                }
            }
            return ctor.Invoke(args);
        }

        /// <summary>
        /// 最后兜底：**没有任何地图覆盖**这一格时，按最近的地图边缘格回答。
        ///
        /// 返回 false 的语义是"图外是远离海的干燥陆地"——Waves 会据此在地图边缘收出海岸（浪线收掉、假泡沫），
        /// 而 RimExodus 的图外通常还是同一片连续的海（邻图方框之间的投影缝只有几格宽）。于是这里改成：
        /// 边缘格是水 → 报"更靠外的深水海面"，让浪面在图边自然延续；边缘格是陆地 → 维持原来的不回答。
        /// 只在"谁都没覆盖"时进入，正常接缝仍由 <see cref="TryMapCovering"/> 用邻图自己的距离场回答。
        /// </summary>
        private static bool AskNearestEdge(Map map, int x, int z, out object cell)
        {
            cell = null;
            if (!TryNearestEdgeCell(map, x, z, out var edgeX, out var edgeZ, out var steps)) return false;

            if (!TryShore(map, out var shore)) return false;

            var terrain = map.terrainGrid.TerrainAt(new IntVec3(edgeX, 0, edgeZ));
            if (terrain == null || !terrain.IsWater) return false;

            var distance = InvokeFloat(distanceMethod, shore, new IntVec3(edgeX, 0, edgeZ)) + steps;
            cell = CreateShoreCell(
                distance: distance,
                strength: InvokeFloat2(strengthMethod, shore, edgeX, edgeZ),
                reach: 1f,
                calmDistance: distance,
                covered: false,
                frozen: false,
                blocked: false,
                clearance: 64f);
            if (cell == null) return false;
            CountAsk(map, true);
            return true;
        }

        /// <summary>(x,z) 外面最近的、属于 map 的格子（切比雪夫环，半径 ≤8，够覆盖投影缝的宽度）。</summary>
        private static bool TryNearestEdgeCell(Map map, int x, int z, out int edgeX, out int edgeZ, out int steps)
        {
            edgeX = edgeZ = x;
            steps = 0;
            var size = map.Size;
            for (var r = 1; r <= 8; r++)
            {
                for (var dx = -r; dx <= r; dx++)
                for (var dz = -r; dz <= r; dz++)
                {
                    if (Math.Abs(dx) != r && Math.Abs(dz) != r) continue;
                    var cx = x + dx;
                    var cz = z + dz;
                    if (cx < 0 || cz < 0 || cx >= size.x || cz >= size.z) continue;
                    edgeX = cx;
                    edgeZ = cz;
                    steps = r;
                    return true;
                }
            }

            return false;
        }

        private static bool TryMapCovering(Map host, int x, int z, out Map neighbour, out int localX, out int localZ)
        {
            neighbour = null;
            localX = localZ = 0;
            // H2：native 用 RE view offset（tileOrigin 差优先、>6 回退 link；缓存）；legacy/native off 用 link.offset。
            var nativeActive = NeighborViewOffset.NativeActive();

            // 1) 活着的直接邻居（主 mod 语义，带休眠过滤）
            var list = scratch ?? (scratch = new List<SeamlessTileGraph.NeighborInfo>());
            list.Clear();
            try { SeamlessTileGraph.PopulateNeighbors(host, list); }
            catch (Exception error)
            {
                Log.ErrorOnce("[RimExodus.Compat] neighbour lookup failed: " + error, 0x5EA0BE02);
            }

            for (var i = 0; i < list.Count; i++)
            {
                var info = list[i];
                var offset = NeighborViewOffset.ResolveCached(host, info.map, info.offset, nativeActive);
                if (TryTake(info.map, x - offset.x, z - offset.z, out neighbour, out localX, out localZ))
                    return true;
            }

            // 2) 地图自己的邻居表（含休眠图）——避免边界被当成海岸画出白线；
            //    native 下休眠 link 邻居也用 view offset（host→neighbor 方向的 TryProject 对休眠邻居也有效）。
            var links = LinksOf(host);
            if (links == null) return false;
            for (var i = 0; i < links.Count; i++)
            {
                var link = links[i];
                var candidate = link?.neighbor?.Map;
                if (candidate == null) continue;
                var offset = NeighborViewOffset.ResolveCached(host, candidate, link.offset, nativeActive);
                if (TryTake(candidate, x - offset.x, z - offset.z, out neighbour, out localX, out localZ))
                    return true;
            }

            return false;
        }

        private static bool TryTake(Map candidate, int lx, int lz, out Map neighbour, out int localX, out int localZ)
        {
            neighbour = null;
            localX = localZ = 0;
            if (candidate == null || candidate.Disposed) return false;
            if (lx < 0 || lz < 0 || lx >= candidate.Size.x || lz >= candidate.Size.z) return false;
            neighbour = candidate;
            localX = lx;
            localZ = lz;
            return true;
        }

        private static List<NeighborLink> LinksOf(Map map)
        {
            try
            {
                if (map.Parent is MapParent_SeamlessTile parent) return parent.neighbors;
                var manager = map.GetComponent<SeamlessTileManager>();
                return manager != null ? manager.neighbors : null;
            }
            catch (Exception error)
            {
                Log.ErrorOnce("[RimExodus.Compat] neighbour link table failed: " + error, 0x5EA0BE05);
                return null;
            }
        }
    }
}
