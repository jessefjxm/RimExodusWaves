# RimExodus Visual Compat — 邻图视觉兼容

## **让"只画当前地图"的视觉模组，在 RimExodus 的邻图上也画出来。**

RimExodus（Seamless World）把相邻地块的地图拼成一个连续的世界：地面、物件、雾、光照都能跨过接缝。
但它的邻图合成是**白名单**——只收 `SectionLayer_Terrain / ThingsGeneral / LightingOverlay / FogOfWar`
（外加 Watergen 水深）。任何"每张地图各自维护"的视觉层（波浪、河流、积雪、雪檐……）都不在名单里，
于是只画当前地图，地图边界就是一刀切。

本包按**类型名**把这些层补进 RimExodus 自己的邻图合成管线（`SeamlessTileRenderer.CollectLayer`），
平移矩阵、renderQueue 排序、深度分组全部沿用主 mod 的实现；不改任何上游 mod 的文件。

> **2026-12-15 现状**：1.7 默认的 **native 邻图渲染**（`nativeNeighborRendering=true`）由
> RimExodus Framework 对每张可见图直接 `DrawMapMesh`，所有 `SectionLayer`（浪/河/雪）本来就都会画，
> 因此下面的邻图桥（`WaveLayerBridge` / `WaveClip` / `WaveCoverage` / `NeighbourBandWaves`）在 native 下
> 不再被调用，只保留为 legacy 回退；native 下真正生效的是世界坐标 UV（`WaveUvSeam` / `RiverUvSeam`）、
> `VoidSeaField`（void 当海）、`ShoreBeyond`（图外岸线）、`WaveEdgeTrim`（地图边界白线）与让位后的
> `VoidWaterQuadTrim` / `SnowMirrorPatch`。详见 `docs/design/rimworldwaves-compat.md`。
> 原 `VoidShadowHide`（`hideVoidShadow`）已于 2026-12-15 测试后退役删除（当前 native+Borderless 下无可观测作用）。

> 一句话：RimExodus 让**地图**连起来；本包让**地图上的视觉层**也连起来（native 下由原生逐图渲染承接）。

**依赖**：Harmony → RimExodus Framework → RimExodus — Seamless World → RimWorld: Waves → 本包（`RimExodus.WavesCompat`）。
可选：Living Waters（河流）、Weather Reimagined（雪檐/阴影/天气）、Dynamic Atmosphere（云影）、FogColorChanger（岩石雾色性能热修）。**支持** 1.7。

> **本包同时是 RimExodus 对外部模组兼容的统一承载**：Waves / Living Waters / Weather Reimagined / Dynamic Atmosphere
> 的邻图与多图视觉兼容，以及从独立 `local.FogColorChangerHotfix` 合并进来的 FogColorChanger 性能热修，均由
> `RimExodus.WavesCompat` 一个 Harmony owner 负责（保持 packageId `RimExodus.WavesCompat` 不变）。

- **源码仓库**：<https://github.com/jessefjxm/RimExodusWaves>
- **Steam 创意工坊**：<https://steamcommunity.com/sharedfiles/filedetails/?id=3848620944>
- **许可证**：MIT（见 [LICENSE](LICENSE)）

---

## 一分钟看懂

| 现象 | 原因 | 本包 |
|---|---|---|
| 波浪只出现在当前地图，过缝就停 | `SectionLayer_Waves` 不在邻图合成白名单 | 把邻图的浪面层补进同一个合成（带平移矩阵、renderQueue 排序） |
| 地图边界处浪线按"岸边"收掉 | Waves 的岸线距离场只在图内算，图外默认"干燥陆地" | `WavesApi.AddShoreBeyondMap`：图外每一格按邻居偏移找回真正覆盖它的邻图，问真实的距离/强度/遮挡；**休眠邻图也回答**（`MapParent_SeamlessTile.neighbors` / `SeamlessTileManager.neighbors`） |
| 河流 / 湖泊在缝另一侧消失 | `RimWorldRivers.SectionLayer_Rivers` 不在白名单 | 按类型名补收（装了 Living Waters 才生效） |
| 冬天邻居地图不下雪 | ①`SectionLayer_Snow` 不在白名单；②邻图被降频时 `snowGrid` 可能一直是 0（**全速 tick 已归 Borderless**） | 补层 + **临时镜像雪深**：把宿主图对应格的雪深写进邻图 `snowGrid`，重建雪层后原样还原（不改存档、无副作用） |
| 雪檐 / 树上的雪在邻居上没有 | `SnowOnTrees.TraufenSchicht` 不在白名单 | 按类型名补收（装了 Weather Reimagined 才生效） |
| WR 阴影不画在邻居上 | `SchattenSchicht` / `LiveSchatten` 重写 `DrawLayer`（Graphics.DrawMesh），不在子网格里 | 用 `MapDrawCapture` 捕获绘制、乘邻图平移矩阵后交给主 mod 的 framework 命令队列 |
| `FogColorChanger` 在最大缩放多图时掉到 ~29fps | native scope 下每张可见图都调 `LocalRockFog.Update`，单静态 `lastMap` 把多图交替误判为换图 → 每帧清缓存重扫全图 | `FogColorCompat`（`fogColorHotfix`，默认开，native-only）：已见图再次轮到时先对齐 `lastMap`；`Invalidate` 清 Seen；独立 `local.FogColorChangerHotfix` 并入本包并退役 |

---

## 一、问题定位（代码级）

`RimExodus.SeamlessTileRenderer.CollectNeighborLayers` 负责把邻图当背景合成，它只收集：

- `SectionLayer_Terrain`
- `SectionLayer_ThingsGeneral`
- `SectionLayer_LightingOverlay`（只取 glow 材质）
- `SectionLayer_FogOfWar`
- 另有 `CollectNeighborWaterDepth`（Watergen）

**不在名单里的层，一律只有当前地图有。** 这是所有"只画当前地图"现象的同一个根。

## 二、怎么补（legacy 邻图桥；native 邻图渲染下不可达，仅作回退）

`WaveLayerBridge`（Postfix 挂在 `CollectNeighborLayers`）对每个邻图 section：

1. 用与主 mod 完全相同的视区换算（`hostViewRect.MovedBy(-offset).ClipInsideMap(neighbour)`）和
   `Matrix4x4.TRS(offset)`；
2. 对名单里的每个类型，`section.GetLayer(type)` 取层；`Visible == false` 跳过；
3. `Dirty` 或 Waves 的 `fieldVersion` 过期就按每帧 3 个 section 的节流重建；
4. 反射调用主 mod 的 `private void CollectLayer(Section, Matrix4x4, Type, Material)`。

名单（按类型名，存在才收，拿不到就跳过）：

| 类型 | 来源 | 备注 |
|---|---|---|
| `RimWorldWaves.SectionLayer_Waves` | RimWorld: Waves | 有专属 `fieldVersion` / `glow` 处理 |
| `Verse.SectionLayer_Snow` | 原版 | 水/雪的顶点色层；只有邻图 `snowGrid > 0` 才画得出东西 |
| `RimWorldRivers.SectionLayer_Rivers` | Living Waters | 河流/湖泊水面、岸、冰 |
| `SnowOnTrees.TraufenSchicht` | Weather Reimagined | 雪檐（子网格） |
| `LivingWeather.SchattenSchicht` / `LivingWeather.LiveSchatten` | Weather Reimagined | 重写了 `DrawLayer`（直接 `Graphics.DrawMesh`），走 **② 捕获绘制**：`MapDrawCapture.Collect(layer.DrawLayer, 平移矩阵, CollectFrameworkCommand)` |

## 三、图外岸线（Waves）

Waves 只在当前地图内建距离场；图外默认"远离海的干燥陆地"，于是地图边界会按"岸边"收掉，
画出一圈假海岸/假泡沫。提供者把图外格映射到邻图格（`(x,z) - offset`），向那张图自己的
`ShoreField` 问 `Distance / Strength / Reach / Covered / Frozen / Blocked / Clearance`。

邻居来源两级：
1. `SeamlessTileGraph.PopulateNeighbors`（主 mod 语义，带休眠过滤）；
2. 没覆盖到时，读地图自己的 `NeighborLink` 表（`MapParent_SeamlessTile.neighbors` /
   `SeamlessTileManager.neighbors`，都是公开字段），**休眠图也回答**——否则边界会被当成海岸。

## 三·三、重叠地图：浪面按“实际覆盖”裁剪（2026-12，v1.7.0；仅 legacy 邻图桥）

> 2026-12-15：native 邻图渲染逐图原生绘制所有层，不再走 legacy 桥；本节保留给 legacy 回退。
> 同一轮清理已归档移除仅 legacy 钩子上、默认关或历史失败的自绘补丁
> `WaveBackdropOverlay` / `SeamGapSea` / `VoidRingWater` / `CloudShadowBridge` / `HostOverlapClip`。

RimExodus 的六边形世界里相邻地图不是边贴边，而是**大面积重叠**（实测 offset=(-119,-178)、(94,-194)…，
重叠 30–156 格）。主 mod 对不透明层无所谓，但本包补的浪面是**半透明**的：重叠区被画两遍，边界处突变 →
用户看到的白线。

1.6.0 曾用“宿主/邻图的整张地图矩形”当遮罩，实机大面积露原版水、接缝黑底（把唯一一层浪也裁了），**已回退**。
1.7.0 改成 **按实际覆盖裁剪**（`Source/WaveCoverage.cs` + `Source/WaveClip.cs`）：

- 读 `SectionLayer_Waves` 子网格，逐格判断这一格是否真的有浪（顶点颜色 alpha > 3/255）；
- 只丢弃邻图中“宿主或先画的邻图**真的画了浪**”的格子；没有任何一层画过的格子永远保留；
- quad 级裁剪（地图矩形和网格都是整数，quad 与格子一一对应），走主 mod 的 `TerrainDrawCommand`；
- 裁剪网格按 `(submesh, 覆盖掩码)` 缓存，掩码不变不重建；
- 设置项「浪面重叠裁剪」默认开，可关掉做 A/B。

**实机验证**（testdataSea = 用户 `海边.rws` 场景）：诊断输出 `hostDiag … true=263/289`、`CLIP HIT section=(0,102,16,118) covered=263/289`，
说明裁剪真的生效；同一场景截图无露底/黑缝。`seamtest` 的冬季海景因相机在宿主图外（`covered=0`），
该视角不会触发裁剪，白线是否消失需在宿主图内的海岸视角再验。

## 三·四、波浪 / 河流接缝白线：世界坐标 UV（2026-12）

用户截图里"海浪里有莫名其妙的白线 / 地图矩形边缘露出来了"，定位到 **Waves 本身**（Living Waters 同病）：

- `SectionLayer_Waves` 建网格时，13 个 UV 函数（`BodyUv`、`ShoreUv`、`LaceUv`…）直接用**地图本地坐标**
  （`BodyUv(x,z) = (x/40, z/40)`）；相邻地图本地原点不同 → 同一世界位置纹理坐标差一个地图偏移 →
  浪纹/泡沫在接缝处**跳变**，看起来是一条细白线。
- 材质 `WaveMaterials.*` 是静态单例、滚动偏移按全局时钟更新，所以只有 UV 是每图独立的。

修法：在 `SectionLayer_Waves.Regenerate` / `SectionLayer_Rivers.Regenerate` 前后设置上下文，把这些 UV 计算里的
`x,z` 平移到**世界坐标**（本地 + 该图的 `RimExodus.SeamlessMapData.TileOrigin`），接缝两侧采样同一世界坐标 →
纹理连续。几何顶点仍是本地坐标，不影响别的层。

- Waves：直接给 13 个静态 UV 函数挂 Prefix；
- Living Waters：它的 UV 全是 `(float x, float z) => Vector3` 的编译器 lambda（`SectionLayer_Rivers` 的嵌套
  编译器类型），运行时扫描这些 lambda 手动挂 Prefix；LW 晚于本包加载时桥接每 5 秒补挂一次。
  已知未覆盖：`FloodVertex` 的内联 UV（洪水层，与 Body/Silt 同子网格）和部分湖泊层的每图风向。

设置项「波浪 / 河流 UV 用世界坐标」可关掉做 A/B。

## 三·五、降频地图的 tick 白名单（2026-12-13 迁往 Borderless）

RimExodus 的「降频地图 tick 比例」把可见邻图降到 N%（5% = 20 倍慢），天气/积雪/结冰需要持续模拟，
一慢就出现"当前地图有雪/冰，邻图没有"。这属于**模拟层**、不是本包负责的视觉层，所以修正已整体迁到
**RimExodus Borderless**（`Source/TickWhitelist.cs`）：本包不再挂 `Map.MapPreTick` / `Map.MapPostTick`，
只保留雪层/结冰的**绘制**。装 Borderless 即恢复全速天气/雪/结冰。

## 四、设置

| 设置 | 默认 | 作用 |
|---|---|---|
| 邻图波浪（Waves） | 开 | **仅 legacy**：Waves 浪面补到邻图（native 下由 REF 原生绘制，开关不影响画面） |
| 波浪 / 河流 UV 用世界坐标 | 开 | 消除接缝处浪纹/河面纹理跳变的白线（Waves + LW 本地 UV → 世界 UV；native 下仍生效） |
| 邻图河流（Living Waters） | 开 | **仅 legacy**：河流 / 湖泊水面层 |
| 邻图积雪（原版雪层） | 开 | **仅 legacy**：雪层补收 + 邻图无雪数据时临时镜像宿主雪深（native+RE 全局雪下 `SnowMirrorPatch` 自动让位） |
| 邻图雪檐（WR） | 开 | **仅 legacy**：`SnowOnTrees.TraufenSchicht` |
| 邻图阴影（WR） | 开 | **仅 legacy**：`SchattenSchicht` / `LiveSchatten` 的 DrawLayer 捕获 |
| 图外岸线由邻图回答（Waves） | 开 | beyond-map 提供者，休眠邻图也回答（native 下仍生效） |
| 浪面重叠裁剪 / 重叠淡出 | 开/0 | **仅 legacy**：按实际覆盖裁剪重叠区浪面 |
| 邻图六边形补浪（`neighbourBandWaves`） | 开 | **仅 legacy**：补邻图裁切带浪面 |
| void 当海（`voidAsSea`） | 开 | 岸线场把「最近实例地形是海」的 void 当海，去掉六边形边假海岸（native 下仍生效） |
| 地图边界浪 alpha 归零（`trimWaveAtMapEdge`） | 开 | 修地图方框边界细白线（native 下仍生效） |
| void 水裁切（`trimVoidWater`） | 开 | 旧裁剪逻辑：**native+Borderless 下自动让位**；legacy 保留且已改为按 quad 只裁整格 void 水面（修 bug213 误伤真实边界水面） |
| DA 云影全局化（`daGlobalCloud`） | 开 | 外部模组兼容：DA 云影改用世界统一云场/世界风/单 RT；仅 native、DA 已装且 DA 相关设置开启时生效 |
| WR native 多图兼容（`wrNativeMultiMap`） | 开 | 外部模组兼容：WR B1/B2 每图状态（遮挡/阴影/冰盖/雪缓存/大树高度）；仅 native 且 WR 已装时生效 |
| FogColorChanger 性能热修（`fogColorHotfix`） | 开 | 外部模组兼容：对齐 `LocalRockFog.lastMap`，消除多图交替每帧重扫；仅 native 且 FogColorChanger 已装时生效；原 `local.FogColorChangerHotfix` 已并入本包并退役 |
| 诊断日志 | 关 | 仅 `debugLog` 时写 Player.log 统计（不再无条件写 `%TEMP%` 文件） |

> 2026-12-15 清理：`画邻图云影`、`接缝自绘补浪`、`void 自绘补浪` 等死设置/界面项已随对应归档移除；
> 旧 Config XML 里残留的同名节点会被 RimWorld 的 `Scribe_Values.Look` 按名读取时安全忽略。
> 同日 `隐藏空洞暗影（hideVoidShadow / VoidShadowHide）` 也已退役删除：当前 native+Borderless 全量档同机位
> A/B 测试开/关画面无可见差异（接缝暗像素均为 0），旧 Config 残留的 `<hideVoidShadow>` 节点同样被安全忽略；
> Borderless 里同名的实验补丁 `Patch_HideHoleShadow` 保留默认关。

## 五、已验证 / 限制（2026-12-02 实机；2026-12-15 bug213 更新）

**已验证**

- 1.7.5026 + 用户完整 mod 列表（134 个）+ 冬天地图进档：本包加载（设置页出现 "RimExodus Visual Compat"），
  无异常日志；邻图**地形/物件确实由主 mod 合成**（能看到邻图的树、岩石、地形）。
- 存档数据核对：当前地图 `snowGrid` 23018/62500 格有雪（最深 1.0），
  **邻图 `snowGrid` 全 0**（解压 `depthGridDeflate` 逐格统计）。

**限制（重要）**

1. **邻图可能没有自己的雪数据（`snowGrid` 是 0）**：RimExodus 降频会让邻居的天气/积雪慢 N 倍，
   全速 tick 已归 **Borderless**（`Source/TickWhitelist.cs`）；native+RE 全局雪（`SeamSnowOwnerFill` /
   `WorldSnowField`）接管雪深权威时，本包的 `SnowMirrorPatch` 会自动让位，不再用宿主镜像覆盖邻图雪深；
   只在 legacy / 无全局雪环境保留**临时镜像**兜底（重建邻图 section 雪层前临时写宿主雪深、`Regenerate()` 后
   原样还原，不改存档；每 section 最多每 120 帧重建一次，邻图自己有真实雪时不镜像）。
   **不会**再无条件写 `%TEMP%\rex-snowmirror.log`（诊断统一受 `debugLog` 门控）。
2. **天气（下雨/下雪/雾）是 `SkyOverlay`**：`CameraDriver.Update → Find.CurrentMap.weatherManager.DrawAllWeather()`，
   只画当前地图的天空；native 渲染也救不了。这是引擎设计，不是本包能修的。
3. **Quiet Wonders 的粒子是 FleckSystem**：`Map.MapUpdate` 里 `flecks.FleckManagerDraw()`，
   旧合成器不画邻图 fleck；native 渲染（`nativeNeighborRendering=true`）会画，旧路径要自己做偏移绘制。
4. WR 的 `SchattenSchicht` / `LiveSchatten` 重写 `DrawLayer`（直接 `Graphics.DrawMesh`），
   子网格收集不到；要支持得单独绘制。

## 五·五、外部模组兼容：DA 云影 / WR native 多图 / FogColorChanger 热修（默认开启）

WavesCompat 是 **RimExodus 对外部模组兼容的统一承载**：除上方 Waves / Living Waters 的浪与河流兼容外，
还负责 Dynamic Atmosphere（云影全局化）、Weather Reimagined（native 多图 B1+B2）与 FogColorChanger（性能热修）。
三项都是 **native 邻图渲染**（`nativeNeighborRendering=true`）下的兼容，不改外部模组源码、不写存档；
没有安装对应模组、native 关闭或对应开关关闭时**自动零行为**。
**默认开启**（`daGlobalCloud=true` / `wrNativeMultiMap=true` / `fogColorHotfix=true`；旧 Config 无这些节点时按 `true` 读取），
可在设置页关闭恢复旧行为；DA/WR 另可用 `%TEMP%` 门控做 A/B/回退。
**绑定时机**：为了不在 Mod 构造期 / AssetBundle 加载完成前触发 DA_Shaders 等 `StaticConstructorOnStartup`
静态构造，`WavesCompatMod` 构造期只挂一个轻量 bootstrap；所有 DA/WR/FogColorChanger 类型解析、静态字段绑定与
dev 探针安装延后到首次 `Game.UpdatePlay`（Priority.First，已在所有 Mod 构造与 StaticConstructorOnStartup 之后、
首张图绘制之前）执行；重复调用幂等，DA/WR 缺失时保留未安装状态并按 120 帧节流安全重试（FogColorChanger 缺失
只 log 一次并 inactive）。

### DA 云影全局化（`daGlobalCloud`）

- 问题：Dynamic Atmosphere 的 `MapComponent_Atmosphere.Draw()` 每张图各自调 `DA_MapCloudField.Prepare`，
  使用“本图本地 rect + 含 `map.uniqueID` 的缓存键 + 单个静态 RT”；native 逐图渲染时每张图重画一次并覆盖同一个 RT，
  云影在接缝两侧错位、切图/可见集变化时整体跳变。
- 做法（软依赖反射；`Source/DaCloudGlobal.cs`）：`MapComponent_Atmosphere.Draw` 每帧按图去重（A-P1）；
  `DA_MapCloudField.Prepare` 改成世界并集 rect（host + 直接邻图，按 `SeamlessMapData.TileOrigin` 取整锚定）+ 世界风
  + 单张 ≤2048² RT（A-P2）；`Unpublish` 不让其他图清掉已发布场（A-P3）；云影材质 `_Wind` 换世界风（A-P4）；
  WR 不存在时在 `Map.MapUpdate` Postfix 为 native scope 内每张可见图补 DA `Draw`（邻图只补云影，A-P5）；
  `Current.Game` setter 释放 RT/材质（A-P6）。
- 每图仍按自己的 `MapVisualState.cloudCover/cloudDarkness` 决定云量/暗度（同天气一致，不同天气允许差异）。
- 前提：DA 自己的 `enabled / mapEffects / mapCloudShadows / mapFieldTexture` 都开；否则自动让位 DA 原逻辑。
- 坐标采样分支：云场 rect 有 **L（图本地坐标）** / **W（display 世界坐标）** 两种公式；**默认 W（`UseLocalCoords=false`）**
  （已实机 A/B：同天气跨缝阶跃 W=1.7 与关闭云影基线一致，L=2.3）。`%TEMP%\rex-da-cloud-local` 仅保留作切 L 的 A/B 门控。
- dev 门控：`%TEMP%\rex-da-global-cloud` 强制开；`%TEMP%\rex-da-cloud-global-off` 强制关（off 优先；默认开启后推荐用 `-off` 临时回退）。
- dev 探针（仅 `-p:DevProbes=true`）：`%TEMP%\rex-da-cloud-probe` 存在时写 `%TEMP%\rex-da-cloud-probe.txt`，
  记录每帧每图 Draw/Prepare/Unpublish/DrawQuad/MapUpdate/WeatherManager.DrawAllWeather 计数、inScope、scope/host、
  plan offset、TileOrigin、cover/darkness、RT 尺寸、Blit、原 DA 缓存键 WouldBlit、材质 `_Wind`/全局 field rect 等。

### WR native 多图兼容（`wrNativeMultiMap`）

- 问题：Weather Reimagined 把每图缓存（掩码、门、屋顶影、火影等）放在静态字段里，并用“每帧只放行第一张图”的守卫；
  native 逐图渲染时非首图没有遮挡/屋顶影/火影、切图销毁重建网格、`Freiflaeche` 每次换图 `Leeren()`。
- 做法（软依赖反射 + 按 Map 的 state swap；`Source/WrNativeFix.cs` / `WrFreiflaecheCompat.cs` / `WrShadowCompat.cs` / `WrIceSnowCompat.cs`）：
  - `Freiflaeche`（B1）：29 个每图静态字段（含 readonly 容器，经 Harmony ref 委托交换）按图保存，入口
    `Zeichnen / Fuer / TuerZeichnen / BaumGeaendert / DachGeaendert / TraufeGeaendert` Prefix 压栈 + Finalizer 弹栈；
    `BergeSetzen` 变更标记所有图；`Vergessen`、`Map.Dispose`、`Current.Game` 清理并销毁 Mesh。
  - `Lichtquellen.WetterSetzen`（B1）：`_WR_Wetter` 每图一次（同图同帧跳过）。
  - `LiveSchatten.DachZeichnen`（B1）：`dachTeil / dachKarte / dachStand / dachBild / dachLeer` 每图；`Zuruecksetzen` 清状态。
  - `FeuerSchattenMaske.Zeichnen`（B1）：`bild / stand / karte / bereich / zuletzt / leer / netz` 每图；`Zuruecksetzen` 清状态。
  - `SchattenAtlas.Pflegen`（B1）：保留每帧一次后台收集，把“本帧有新图块”的返回值通知改为每图每帧一次。
  - `Eisdecke`（B2）：`maske / pixel / karte / veraltet / zuletzt / Zellen` + **每图 `material/hoch/seite` 材质副本** 按图保存；
    `Geaendert` 标记所有图 `veraltet`；不再每帧每图切换重建/串图；`Map.Dispose`/`Current.Game` 销毁每图 Texture2D + 材质。
  - `SchneeVorrat.AusFeld/InsFeld`（B2）：每图 `feldKarte / felder`；`feldStand` 保持全局失效代；`FeldVergessen` 只清已释放地图状态。
  - `SchneeMod.KarteHatSchnee / KarteHatTraufen`（B2）：每图缓存字段，消除多图交替时反复扫描雪网格/檐列表；`KartenVergessen` 清表。
  - `GrosseBaeume.Decke`（B2）：每图 `decke / deckeKarte / deckeBild / deckeLeer`；`Leeren` 清表。
- 前提：WR 已安装且 native 邻图渲染开启；legacy（native off）或 WR 缺失时所有补丁立即不激活（完全基线）。
- dev 门控：`%TEMP%\rex-wr-native-fix` 强制开；`%TEMP%\rex-wr-native-fix-off` 强制关（off 优先；默认开启后推荐用 `-off` 临时回退）。
- dev 探针（仅 `-p:DevProbes=true`）：`%TEMP%\rex-wr-probe` 存在时写 `%TEMP%\rex-wr-probe.txt`，记录每图调用/
  `Leeren`/守卫跳过/重建/`Pflegen` 通知计数，以及 B2 的 Eisdecke 重建/Zellen/mask 尺寸、`AusFeld` 命中/未命中、
  `InsFeld` 分配/数组长度、`KarteHatSchnee/Traufen` 缓存命中与返回、`GrosseBaeume.Decke` 重建/长度；基线与候选都会记录。
- **未包含 / 后续（评估项）**：
  - `SchneeShader.Pflegen` 可见图预加载（§3.11，可选，未做）；
  - `Panner.screenOverlayMat` 每图全屏 overlay 重复叠加、`HimmelNach / tagTon / MatBases.SunShadow` 共享颜色、
    极光地图级 condition（语义如此）、`Vereisung` 冻冰数据层跨图一致性（数据/模拟层，纯渲染不修）；
  - `Lichtquellen.Nahe` / `SchattenSchicht.Takt/Umschalten` 等单图缓存（仅 perf 热点再做）；
  - Quiet Wonders 云影（QW 侧，当前用户 `cloudShadows=false`）；
  - 树/灌木/物品/檐雪读取各图真实 `snowGrid` 的数据层差异；DA 坐标分支 L 不设为默认；DA `mapFieldTexture=false` /
    `mapCloudShadows=false` 时让位 DA 原路径。

### FogColorChanger 性能热修（`fogColorHotfix`，由 `local.FogColorChangerHotfix` 并入）

- 问题：REF native 邻图渲染把每张可见图的 `Map.MapUpdate` 包进 `MapRenderScope`，scope 内 `Find.CurrentMap` 变成
  当前正在渲染的图；FogColorChanger 的 `SkyManagerUpdate` Postfix 用 `___map == Find.CurrentMap` 判定，导致最大缩放时
  最多 5 张可见图每帧都调 `LocalRockFog.Update`。其 `LocalRockFog` 用单个静态 `lastMap` 判断换图，多图交替时每次都判为
  换图 → 清空岩石材质缓存并扫描全图（满视野 `bug215` 实测无热修 ~29fps / 有热修 66fps）。
- 做法（软依赖反射；`Source/FogColorCompat.cs`，无编译期 FogColorChanger 引用）：在 `LocalRockFog.Update(Map)` 与
  `Invalidate()` 上挂 Waves 的 HarmonyInstance Prefix（`Priority.First`，owner = `RimExodus.WavesCompat`）：
  仅当 `fogColorHotfix=true` 且 native 邻图渲染 active 时生效；每张图首次被 Update 调用时记入 Seen，之后再次轮到它时
  先把静态 `lastMap` 对齐到该图，使原方法不把多图交替误判为换图；原 dirty 标志（ColorsChanged/RocksChanged/
  PendingCells）仍按原逻辑触发扫描；`InvalidatePrefix` 清空 Seen，保证设置变化后新状态正常重扫；缺失/签名不符只
  `Log.WarningOnce` 并 inactive；Prefix 内 try/catch 绝不破坏游戏。
- 前提：FogColorChanger 已安装且 native 邻图渲染开启；legacy（native off）或 FogColorChanger 缺失时零行为。
- **独立 `local.FogColorChangerHotfix` 已退役**：功能已并入本包并由本包统一负责；请用户从 mod 列表移除该独立 mod
  （不要同时启用，避免重复补丁/旧 Harmony owner）。首次 `Game.UpdatePlay` 绑定完成后日志一行
  `[RimExodus.Compat] fog color compat: bound/absent ... setting=... native=...`（只记一次）。

### 回退

- 设置页关闭对应开关：`daGlobalCloud` / `wrNativeMultiMap` / `fogColorHotfix`（默认开启，关掉即回到旧行为）；
  DA/WR 还可创建 `%TEMP%\rex-da-cloud-global-off` / `%TEMP%\rex-wr-native-fix-off` 临时强制关闭（off 优先于 on/setting）；
  或换回旧 DLL。
- 三项均不修改 DA/WR/FogColorChanger 源文件、不新增存档字段；旧 Config 无新节点时按默认 **true** 读取。
- 只需回退其中一项：分别用对应设置关闭；DA/WR 的 dev 门控 `rex-da-global-cloud` / `rex-wr-native-fix` 仍可强制开启用于 A/B；
  FogColorChanger 热修为设置开关（无 `%TEMP%` 门控）。
- 若用户仍保留独立 `local.FogColorChangerHotfix`：移除它后本包的 `fogColorHotfix` 接管；也可关闭本包 `fogColorHotfix`
  以恢复原版 FogColorChanger 行为（~29fps 基线）。

## 六、构建

```powershell
cd src\RimExodusWaves\Source
dotnet build RimExodusWaves.csproj -c Release -p:NuGetAudit=false
# dev 探针（DevCameraPin / PanSweep / SeamDiagnostics / DevLayerToggles / 完整 PerfProbe）只在需要实机 A/B 或性能闸门时编入：
dotnet build RimExodusWaves.csproj -c Release -p:DevProbes=true -p:NuGetAudit=false
```

默认引用：游戏根目录（可用 `-p:RimWorldDir=` 覆盖）、工坊 Harmony `2009463077`、
RimExodus `3790423611`、Waves `3831078430`。产物 `1.7/Assemblies/RimExodusWaves.dll`，
装机目录 `RimWorld\Mods\RimExodusWaves`。

发布构建不含 `RIMEXODUS_DEV_PROBES`：无 dev 探针类型、无 `%TEMP%` 门控读写、无每帧 `File.Exists`/`rectprobe`；`PerfProbe` 在发布版里只是无副作用 stub。

### 2026-12-15 bug213 修复

- 根因：`VoidWaterQuadTrim.FadeVoidWaterAlpha` 旧实现**逐顶点**用 `(int)v.x,(int)v.z` 判 void，
  把真实边界水面最后一格 quad 的外侧顶点 alpha 归零 → native+Borderless 下接缝出现 1 格高黑色细带。
- 修法：`FadeVoidWaterAlpha` 改为**按 quad** 取最小角格判定，只对整格 void 的 quad 归零；
  同时 `VoidWaterQuadTrim` 在 RE 自带接缝烘焙 / native+Borderless / Borderless `SeamGapBake` 生效时
  整个 Postfix 让位（保留 legacy/无 Borderless 回退）。用户现有 `trimVoidWater=true` 默认配置无需修改。
- 实机验收：`bug213.rws` 全量 67 mod 同机位 1080p 接缝黑带消失（暗像素 14→0）；
  bug211 雪档回归 `snow mirror` 已让位、邻图雪正常；`%TEMP%` 不再生成 `rex-seam.txt.rectprobe` /
  `rex-snowmirror.log` / `rex-snow.log`。

## 七、English summary

Under RimExodus's 1.7 **native neighbour rendering** (`nativeNeighborRendering=true`, the default),
REF draws every visible map's own `SectionLayer`s, so the legacy neighbour-layer bridge
(`WaveLayerBridge` / `WaveClip` / `WaveCoverage` / `NeighbourBandWaves`) is kept only as a fallback.
What remains active in native mode is the Waves/Living Waters world-space UV fixes, the
`WavesApi.AddShoreBeyondMap` provider, `VoidSeaField` (void-as-sea for shore fields) and `WaveEdgeTrim`
(map-edge wave alpha fix). `VoidShadowHide` was retired and removed on 2026-12-15 after A/B testing showed
no visible difference under native+Borderless; Borderless keeps its own experimental `Patch_HideHoleShadow`
off by default. `VoidWaterQuadTrim` yields to Borderless/RE seam-gap
bake under native+Borderless (and its legacy fallback now fades only full-void quads, fixing the bug213
boundary-water black band); `SnowMirrorPatch` yields to RE's native/global snow owner. Weather
SkyOverlays (rain/snowfall/fog) remain current-map-only by engine design. The throttled-map tick
whitelist that keeps neighbour weather, snowfall and lake ice running now lives in RimExodus Borderless.
Dev probes are compiled only with `-p:DevProbes=true`; release builds contain no `%TEMP%` probe IO.
2026-12-15 weather-mod compatibility (on by default since Slice3; can be disabled per setting or with the
`%TEMP%\rex-*-off` gates): `daGlobalCloud` makes Dynamic Atmosphere's cloud shadow field world-anchored
(one RT, one world wind, per-map published rect; default W branch verified against the cloud-shadow-off baseline,
with `%TEMP%\rex-da-cloud-local` / `%TEMP%\rex-da-global-cloud` / `%TEMP%\rex-da-cloud-global-off` gates);
`wrNativeMultiMap` gives Weather Reimagined per-map state under native rendering: B1 `Freiflaeche` masks,
`Lichtquellen.WetterSetzen` shadow colour, `LiveSchatten.DachZeichnen`, `FeuerSchattenMaske`, `SchattenAtlas.Pflegen`,
and B2 `Eisdecke` mask/material, `SchneeVorrat` field cache, `SchneeMod.KarteHatSchnee/KarteHatTraufen` caches and
`GrosseBaeume.Decke` (`%TEMP%\rex-wr-native-fix` / `-off` gates). Both soft-depend on the weather mods, do nothing
when the mod is absent or native rendering is off, and add no save fields. Not included: `SchneeShader` preloading,
Panner screen overlay, HimmelNach/SunShadow colour, aurora map conditions, `Vereisung` simulation, and other
single-map caches listed above. Dev probes: `%TEMP%\rex-da-cloud-probe` and `%TEMP%\rex-wr-probe` write
`-probe.txt` reports only in `-p:DevProbes=true` builds.

WavesCompat is also the single carrier for RimExodus compatibility with external mods. Since 2026-12-15 it also
contains the FogColorChanger performance hotfix (`fogColorHotfix`, on by default; native-only; zero effect when
FogColorChanger is absent or native rendering is off; can be disabled in settings to restore original behaviour).
It aligns `LocalRockFog.lastMap` for already-seen maps so native multi-map rendering no longer rescans the whole
map every frame, and clears its seen set on `Invalidate()`. The standalone `local.FogColorChangerHotfix` mod is
retired and merged here; remove it from the mod list when using this package.
