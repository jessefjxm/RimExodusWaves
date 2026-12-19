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
> `VoidSeaField`（void 当海）、`ShoreBeyond`（图外岸线）、`WaveEdgeTrim`（地图边界白线；native+voidAsSea 下保留接缝带海水 void 浪，见 §四）与让位后的
> `VoidWaterQuadTrim` / `SnowMirrorPatch`。详见 `docs/design/rimworldwaves-compat.md`。
> 原 `VoidShadowHide`（`hideVoidShadow`）已于 2026-12-15 测试后退役删除（当前 native+Borderless 下无可观测作用）。

> 一句话：RimExodus 让**地图**连起来；本包让**地图上的视觉层**也连起来（native 下由原生逐图渲染承接）。

**依赖**：Harmony → RimExodus Framework → RimExodus — Seamless World → 本包（`RimExodus.WavesCompat`）。
可选：RimWorld: Waves（波浪）、Living Waters（河流）、Weather Reimagined（雪檐/阴影/天气）、Dynamic Atmosphere（云影）、FogColorChanger（自动雾色接缝连续）、SmoothTerrain（接缝 void 修复）、Quiet Wonders（白霜）、RavenRace（浴日中枢）。**支持** 1.7。

> **2026-12-19**：RimWorld: Waves 已改为**可选**（不再出现在必需物品/`modDependencies`）。本包代码不再编译引用 `RimWorldWaves`，启动时按类型名探测；Waves 未安装时只打一条 warning、跳过全部 Waves 专属补丁，Living Waters/原版雪/雪檐/阴影/DA/WR/FogColorChanger/SmoothTerrain/Quiet Wonders/RavenRace 等兼容照常运行；Waves 安装后按原目标集安装全部补丁（已在无 Waves / 有 Waves 两种 profile 实机冒烟）。

> **本包同时是 RimExodus 对外部模组兼容的统一承载**：Waves / Living Waters / Weather Reimagined / Dynamic Atmosphere
> 的邻图与多图视觉兼容，以及 FogColorChanger 自动雾色接缝连续、SmoothTerrain 接缝 void 修复，均由
> `RimExodus.WavesCompat` 一个 Harmony owner 负责（保持 packageId `RimExodus.WavesCompat` 不变）。

- **源码仓库**：<https://github.com/jessefjxm/RimExodusWaves>
- **Steam 创意工坊**：<https://steamcommunity.com/sharedfiles/filedetails/?id=3848620944>
- **许可证**：MIT（见 [LICENSE](LICENSE)）

---

## 实机图库与相关宣传片

相关宣传片（**RimExodus Borderless — 无边世界**，4 分 38 秒，1080p60；展示跨图镜头、接缝/天空/雪景与 4K 全景）：<https://www.youtube.com/watch?v=XeTB0w0v5QU>

> 图片均来自工坊图库与 `workshop/screenshots/`；点击可看大图。

<table>
<tr>
<td width="50%"><img src="workshop/screenshots/01-coastal-rain.jpg" width="480"><br><sub>海岸 · 雨</sub></td>
<td width="50%"><img src="workshop/screenshots/02-coastal-hurricane.jpg" width="480"><br><sub>海岸 · 飓风</sub></td>
</tr>
<tr>
<td width="50%"><img src="workshop/screenshots/03-grassland-rain.jpg" width="480"><br><sub>草原 · 雨</sub></td>
<td width="50%"><img src="workshop/screenshots/04-grassland-snow.jpg" width="480"><br><sub>草原 · 雪</sub></td>
</tr>
<tr>
<td width="50%"><img src="workshop/screenshots/05-desert-hurricane.jpg" width="480"><br><sub>沙漠 · 飓风</sub></td>
<td width="50%"><img src="workshop/screenshots/06-forest-snow-raven-glow.jpg" width="480"><br><sub>雪林 · Raven 辉光</sub></td>
</tr>
<tr>
<td width="50%"><img src="workshop/screenshots/07-boreal-snowfall.jpg" width="480"><br><sub>针叶林 · 降雪</sub></td>
<td width="50%"><img src="workshop/screenshots/08-panorama-colony.jpg" width="480"><br><sub>全景 · 殖民地</sub></td>
</tr>
<tr>
<td width="50%"><img src="workshop/screenshots/09-panorama-full.jpg" width="480"><br><sub>全景 · 完整</sub></td>
<td width="50%"><img src="workshop/screenshots/10-aurora.jpg" width="480"><br><sub>极光</sub></td>
</tr>
<tr>
<td width="50%"><img src="workshop/screenshots/11-da-lightning.jpg" width="480"><br><sub>Dynamic Atmosphere · 闪电</sub></td>
<td width="50%"><img src="workshop/screenshots/12-da-cloud-shadows.jpg" width="480"><br><sub>DA · 云影</sub></td>
</tr>
<tr>
<td width="50%"><img src="workshop/screenshots/13-lw-river.jpg" width="480"><br><sub>Living Waters · 河流</sub></td>
<td width="50%"><img src="workshop/screenshots/14-lw-lake.jpg" width="480"><br><sub>Living Waters · 湖泊</sub></td>
</tr>
<tr>
<td width="50%"><img src="workshop/screenshots/15-weather-boundaries.jpg" width="480"><br><sub>天气渐变接缝</sub></td>
<td width="50%"><img src="workshop/screenshots/16-fogcolor-ab.jpg" width="480"><br><sub>FogColorChanger A/B</sub></td>
</tr>
<tr>
<td width="50%"><img src="workshop/screenshots/17-smoothterrain-ab.jpg" width="480"><br><sub>SmoothTerrain 接缝 A/B</sub></td>
<td width="50%"><img src="workshop/screenshots/18-qw-frost-ab.jpg" width="480"><br><sub>Quiet Wonders 白霜 A/B</sub></td>
</tr>
</table>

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
| `FogColorChanger` 自动雾色在邻图接缝被硬分成左右两半 | 每图按自己的 palette/本地坐标给 fog mesh 上色，RE `FogSeamAlign` 又共享雾格 | `FogColorSeamCompat`（`fogColorSeamFix`，默认开，native-only）：**focus-independent 世界空间多图 palette 混合**（target+直接邻图，24 格 smoothstep 边缘权重，世界坐标加权平均；无覆盖回退本图 palette、不黑）；现有 fog 层直接重着色，不标脏/不重建 |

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
| 地图边界浪 alpha 归零（`trimWaveAtMapEdge`） | 开 | 修地图方框边界细白线（native 下仍生效）；2026-12-16 起 native+`voidAsSea` 下保留「接缝带海水 void」浪顶点；task-33 起方框边 `onEdge` 顶点先映射到 in-bounds 格，仅当该格是合格接缝带海 void 才豁免（真实海/陆/未覆盖/非 void 方框边仍裁）；legacy/native off/`voidAsSea` 关仍全裁；`trimWaveAtMapEdge=false` 仍整体旁路 |
| void 水裁切（`trimVoidWater`） | 开 | 旧裁剪逻辑：**native+Borderless 下自动让位**；legacy 保留且已改为按 quad 只裁整格 void 水面（修 bug213 误伤真实边界水面） |
| DA 云影全局化（`daGlobalCloud`） | 开 | 外部模组兼容：DA 云影改用世界统一云场/世界风/单 RT；仅 native、DA 已装且 DA 相关设置开启时生效 |
| DA 天气呈现共享（A2-DA，固定开、无 UI） | 开 | 外部模组兼容（bug232+bug235+bug236）：native + Borderless 开 + DA 已装时，DA `MapComponent_Atmosphere.Draw` 临时使用按相机 24 格权重混合的 `cloudCover/cloudDarkness`（2s 缓动）；**`haze/hazeTint` 与 `precip`/ripple 不参与相机混合**，逐图 own state 世界空间自绘（雾图有雾、无雾图无雾；rain/snow 每图 own + 朝异天气邻图边界 24 格 smoothstep 渐变带；`DaHazeWorld` 复用 `DA_Shaders.MapHaze/MapPrecip/MapRipples` 材质、每图 96 级条带网格（bug237 由 16 提升））；WR Mote 天气 overlay 经 `WeatherOverlayFade` 解析式边线 fade 乘 alpha；不改 DA 模拟/存档/材质；反门控 `%TEMP%\rex-da-weather-blend-off`（off 或 shader/设置不可用回 DA 原生每图 own）；不共享 DA events |
| WR native 多图兼容（`wrNativeMultiMap`） | 开 | 外部模组兼容：WR B1/B2 每图状态（遮挡/阴影/冰盖/雪缓存/大树高度）；仅 native 且 WR 已装时生效 |
| FogColorChanger 接缝雾色连续（`fogColorSeamFix`） | 开 | 外部模组兼容：所有可见图 FogOfWar 世界空间 palette 混合（target+直接邻图、24 格 smoothstep；focus-independent）；无覆盖回退本图、不黑；保留 alpha；初始/Changed/覆盖签名/设置开启时直接重着色，换焦不重着色 clean 图；仅 native + 自动雾色模式生效 |
| SmoothTerrain 接缝 void 修复（`smoothTerrainSeamFix`） | 开 | 外部模组兼容：启动早期（StaticConstructorOnStartup）安装 patch；native 下任意地图地形 section 的 `RimExodus_Void` 接缝带临时用邻图真实地形预烘（Priority 900 先于 SmoothTerrain 800，两遍扫描，Postfix 立即还原）；仅 native + SmoothTerrain ShaderActive 生效；晚绑定回退仅定向标脏候选 section |
| Quiet Wonders native 多图 host-only（`qwNativeHostOnly`） | 开 | 外部模组兼容：QWLandscape.Draw(Map) 只在 native 逐图 scope 里对真实 frame host 执行、邻图跳过；**QWSky.Draw(Map,QWSettings) 在 native scope 下全图（含 host）禁用**（bug238：QW fogBanks 默认开会造成焦点雾图多一层/边界；cloudShadows/fogBanks native 下不画，legacy 仍原样）；QW 缺失/native off/legacy 零行为；反门控 `%TEMP%\rex-qw-native-fix-off` |
| Quiet Wonders 邻图世界霜场（`qwFrostGlobal`） | 开 | bug231+F1：native + hostOnly 开时非 host 的 QWLandscape.Draw 只画霜（状态按图隔离、世界坐标霜斑、RE 全局雪、**按图气候 env + 6h 线性渐退**；rainbow/shafts 不画，QWSky 在 native 下全图禁用）；关=回 2f653f7 host-only；反门控 `%TEMP%\rex-qw-frost-global-off` |
| RavenRace 浴日中枢全图辉光六边形边界渐变（`ravenSacredLightFade`） | 开 | 外部模组兼容（bug241；2026-12-19 世界空间多图扩展）：仅替换 `RavenSacredLightClip` 私有材质为 Waves ShaderDef `WavesRavenSacredLightFade`（复制 SacredLight 视觉公式/颜色/`_MainTex` Y 翻转 + 六边形 footprint 24 格 fade，`_WavesRavenEdge0..5`/`_WavesRavenMask`；host pass 保留原方形 `step`，邻图 pass 用 `_WavesRavenMask.w=1` 关闭方形守卫）；`RavenSacredLightWorld` 为每张可达地图维护 Raven 等价 fade 状态（1.5s 入 / 0.9s 出），从 `Find.Maps` 收集 FullLight 源，按 RE 邻接表 BFS + `NeighborViewOffset` 解析 host-local 偏移，把源地图 hub/六边形边界平移到 host 空间后渲染；host 无源而邻图有源时仍渲染源地图足迹（换焦不消失），多源多图各自出 pass；只换该 clip 自己材质副本，不动 Raven 源/共享 `ClMaterialPool`；仅 native 多图 + Raven 已装 + shader 可用 + 设置开 + 门控关才接管；legacy/native off/Raven 缺失/shader 或绑定失败 fail-open 回原材质；反门控 `%TEMP%\rex-raven-sacred-light-fade-off`（Release 实机：host 无源邻图聚焦 gate-on 出现源地图足迹辉光、gate-off 消失；换回 map0 fade 持续，probe 偏移/hub 数值精确匹配） |
| 诊断日志 | 关 | 仅 `debugLog` 时写 Player.log 统计（不再无条件写 `%TEMP%` 文件） |

> **2026-12-16 bug224 修复（接缝带海水无浪）**：`WaveEdgeTrim` 原先把所有 void 顶点浪 alpha 归零；在 native 邻图渲染下，
> 六边形接缝带里“近本图海洋、且被直接邻居海洋覆盖”的 void 格（如 host 海洋结束后的 1 格接缝带）浪被抹掉，露出原始海面
> 紫灰带（SmoothTerrain ON/OFF 同样；`trimWaveAtMapEdge=False` 时消失）。现在仅当 **native active + `voidAsSea` 开** 且
> 顶点所在 void 格满足：本图 Chebyshev ≤3 内有真实海水（`WaterOceanDeep`/`WaterOceanShallow`，不含陆地/沼泽）且被某直接邻居
> 真实海水覆盖时，**保留原 alpha**（按 cell 缓存，每 cell 最多一次 7×7+邻图检查）；陆 void、未被
> 邻图海水覆盖的 void、legacy/native off、`voidAsSea` 关仍归零；`trimWaveAtMapEdge=false` 仍整体旁路（方框边白线也会回来）。
> `WaveCoverage.Clear()` / `sub.finalized=false; FinalizeMesh(Colors)` 仅在本次有顶点 alpha 实际变化时执行；非 void 顶点不动；
> `WaveClip`/legacy 桥路径不变。
>
> **task-33 H1（onEdge 方框边豁免，2026-12-16 晚）**：原 `onEdge` 优先归零会把接缝带海水 void 在方框边上的顶点也裁掉
> （host0 x=0 z≈139-164 有 16 格 void 海带满足保留条件却被 onEdge 裁；x=0 z≈154-157 是真实 WaterOceanDeep 仍应裁）。
> 现在 native+voidAsSea+有可投影邻居时，`onEdge` 顶点先映射到 in-bounds 格（左/上→0；右/下 `v.x>=size.x-0.01`→`size.x-1`，
> z 同理），仅当该格是**合格接缝带海 void**（`CellKeepSeamVoid`，与内部 void 同一判定）才不 trim；真实海/陆/未覆盖/非 void
> 的方框边仍 trim=true。`ShouldTrimVertex` 同步（onEdge 仅 `isVoid && native && voidAsSea && nearOwnSea && covered` 才豁免）；
> 非 onEdge 行为不变。
>
> **task-33 H2（native 邻图偏移统一，2026-12-16 晚）**：RE native 渲染用 `SeamlessViewProjection.TryGetViewOffset`
> （tileOrigin 差优先，与 link.offset 差 >6 才回退 link），legacy 用 link.offset；此前 `WaveEdgeTrim` 海水覆盖、
> `SmoothTerrainSeamCompat.FindBackdrop`、`ShoreBeyond.TryMapCovering` 三处直接用 `NeighborInfo.offset`/`link.offset`，
> bug224 存档 12 对邻图 link 与 origin 差 1 格 → 非 home 焦点下保留/裁剪与预烘类别翻转（离线 13/26 格）。
> 现新增 `NeighborViewOffset`：native 调 `SeamlessViewProjection.TryProject(host, IntVec3.Zero, neighbor, out projected)`
> （host 原点投影到邻居 = -(邻居相对 host 偏移)，取负得 offset；host→neighbor 方向对休眠 link 邻居也有效），
> 成功且与 link 差 ≤6 用 view，否则回退 link；TryProject 失败/异常回退 link；legacy/native off 始终 link.offset。
> 三处统一走 `NeighborViewOffset`：WaveEdgeTrim 每次 Postfix 构建一次 `NeighborTarget` 列表；Smooth FindBackdrop
> 每个 section 首次需要 backdrop 时构建一次；ShoreBeyond 活邻居与休眠 link 邻居都走 `ResolveCached`（按 host/neighbor/link
> 缓存成功投影，失败不缓存）；不逐格投影、不改 legacy 桥/存档/terrainGrid。离线翻转：旧 link-vs-view 13（Trim）/26（Smooth）→
> 候选 view-vs-view 0。
>
> **2026-12-17 bug230-QW（Quiet Wonders native 多图 host-only）**：用户 bug230 地面白色贴片 toggle 根因是 QW frost
> 单图静态状态被 native 邻图绘制污染（`cloudShadows=False`；legacy 稳定、native 53.6↔54.9 toggle；DA 去掉仍闪、
> QW frost 关掉消失）。RE native 的 `MapRenderScope` 把 `Find.CurrentMap` 逐图改写成邻图，而 QW 的 `QWLandscape.Draw`
> （frost/rainbow/shafts）与 `QWSky.Draw`（cloudShadows/fogBanks）以 `map == Find.CurrentMap` 为守卫，导致每张邻图都
> 执行 Draw，共享静态 `frostBlocks`/`frostDraw`/双缓冲 mesh/`cacheMap` 等被邻图覆盖/交替。`QwNativeFix`（默认开启，
> 仅 native）：延迟绑定后给 `QWLandscape.Draw(Map)` 与 `QWSky.Draw(Map, QWSettings)` 挂 Harmony Prefix，native 逐图
> scope 中用 `MapRuntime.Current.Rendering.FrameHost`（失败回退 `Current.Game.CurrentMap`）判定真实 host，非 host map
> 返回 false 跳过，host 在非 host scope 也跳过；legacy/native off/无 plan/QW 缺失/设置或 `%TEMP%\rex-qw-native-fix-off`
> 关闭时零行为；**bug238 起 `QWSky.Draw` 在 native scope 下对 host/邻图全部禁用**（不再 host-only，避免焦点雾图多画 QW fogBanks/cloudShadows 造成焦点相关雾层）；不改 QW Tick/设置、不禁用 Frost。启动 summary 增 `qw=hostOnly|off|missing`（`hostOnly` 标签沿用，含义为 QW native 兼容开启）。已知：其它 QW Draw
> 入口（Puddles/Life/Extra/Classics/Floors/Stars/Icicles…）本轮未改，若后续仍共享静态状态污染再扩展；离线探针
> `work/bug230/impl/probe/QwFixProbe` 验证两入口 patch 绑定、host-only 判定真值表、设置/门控与缺失 QW 路径。
>
> **2026-12-17 bug231（Quiet Wonders frost 跨图世界霜场，只做霜）**：`qwNativeHostOnly` 下邻图无 QW 霜；用户批准方案 1：
> 新增 `QwFrostGlobal`（`Source/QwFrostGlobal.cs`，默认 `qwFrostGlobal=true` + `%TEMP%\rex-qw-frost-global-off` 门控）。
> native + `qwNativeHostOnly` 开时，非 host 的 `QWLandscape.Draw` 不调用原 Draw，而是 `DrawFrostForMap(map)` 只画霜
> （不画 rainbow/shafts/云/雾；bug238 起 `QWSky.Draw` 在 native 下全图禁用）；`qwNativeHostOnly` 关时完全不接管（按原语义原 Draw）。
> **按图状态隔离**：Harmony Prefix/Finalizer 包住私有 `QWLandscape.DrawFrost(Map, CellRect, Env)`，按 Map 交换 36 个
> frost 静态字段（`frostBlocks/BlockW/BlockMap/BlockGame`、`frostChunks/CandBuf`、`frostDraw/Vis/Stale/*Cursor`、`shadeDay/
> meltedDay/frostOnDay`、`frostDay/DayMap`、`frostMelting/WasMelting/ShadeDir`、`frostSunCover/ShadeCover`、
> `frostDefs/Ok`、`frostShown`、`frostColorStamp/ShadeStamp`、`frostMatAlpha`、`FrostShare`、`shadowDir/Len`、
> `cacheMap/lightView/lightVersion`、`glassCells/Map/Frame`）；host 与邻图互不覆盖、host 的 `FrostShare`/
> `cacheMap` 等不丢；`Map.Dispose`/`Current.Game` 清理 per-map 状态（QW 该版本无 `frostBlockH` 字段）。槽位用
> `AccessTools.StaticFieldRefAccess<T>` 强类型 ref（含 static readonly、无装箱/每帧分配）；状态对象按 Map 缓存。
> **世界坐标霜斑**：Transpiler 改私有 `QWLandscape.ScanFrostChunk`：雪条件 `SnowGrid.GetDepth` 换成
> `QwFrostGlobal.GetFrostSnowDepth`，patch 表达式换成 `QwFrostGlobal.FrostPatch`（canonical 世界格 = local +
> RE `SeamlessMapData.TileOrigin` 取整；世界种子 FNV phase + 世界格 hash；不再用 `map.uniqueID`/本地 x,z）；
> 未启用（legacy/setting off/门控）时两 helper 精确复现原公式/原 snowGrid（离线探针逐值核对），其余候选条件不变。
> **RE 全局雪**：不改 RE；软反射 `RimExodus.WorldSnowField` 的 `Active/byMap/maps/buildCount/MapRef.AuthMap/AuthIndex/
> MapRef.Map` 只读镜像 authority（共享格按 AuthMap→AuthIndex 读 authority 图 snowGrid 深度；与 `ApplySection`/
> `SeamSnowOwnerFill` 的可见雪一致）；非共享/未参与地图用本图 snowGrid；`WorldSnowField` 未绑定/未激活/异常时
> 回退本图 snowGrid 并只记一次警告；不写 snowGrid/存档。
> **按图气候 + 6h 渐退（F1，task-51）**：每张图（host 与邻图）都用**自己的** `QWEffects.Read(map)` 取 temp/hour/sun/snow/rain
> （map Env 读失败回退 frame host，warning once，探针 `envSource=host`）；每图 `FrostState` 维护 `envTemp`/`effectiveTemp`
> （游戏 tick 线性 4°C/6 游戏小时趋近实际温度：-2→2 约 6h，2→-2 约 6h；**暂停 `TicksGame` 不推进**，残霜在暂停时保持，
> 恢复游戏时间后渐退/形成）；**不克隆 Env**：`DrawFrost` 期间只临时把该图 Env 的 `temp` 换成 effectiveTemp，
> finalizer/catch 立即还原（hour/sun/snow/rain 就用该图自己的 Env 原值；不修改 QW envCache 终态）。host 原调用由
> `DrawFrostPrefix(Map __0, object __2, out FrostSwap)` 取 env 并临时换 temp；邻图 `DrawFrostForMap` 传本图 Env，
> prefix 用同一路径；**无 `object[] __args`、无 Env 克隆、无每帧分配**（Env.temp 访问器编译 delegate）。
> `Shaded` 仍按各 map 屋顶/建筑/树；**host 只保留跨图 shadowDir/Len**（取 host 太阳，每帧缓存一次）；不调用原
> `QWLandscape.Draw`，host 照常原 Draw。`Map.Dispose`/`Current.Game` 清理含 effectiveTemp 的 per-map 状态。
> 探针 `QwFrostRuntimeProbe` 的 N/D 追加 `envSource=`、`effectiveTemp=`、
> `frostFactor=`（`envTemp` 改为该图实际温度；`frostFactor=clamp01((2-effectiveTemp)/5)`，-2°C≈0.8、2°C=0），L/N/D/S/P
> 其余字段保持。
> 启动 summary 追加 `qwFrostGlobal=… qwFrost=global|hostOnly|off|missing`（missing=QW 缺失/未绑定；off=hostOnly 关闭；
> hostOnly=全局霜关/门控关/绑定失败；global=生效）。离线探针 `work/bug231/impl/probe/QwFrostProbe` 覆盖：
> 实际 QW 1.1.13 DLL 上 patch 绑定（含 ScanFrostChunk transpiler 真实 IL 栈校验通过、DrawFrost prefix+finalizer、
> Map.Dispose/Current.Game cleanup）、设置/门控/summary/native 开关、Slot 强类型读写/static readonly/隔离、
> FreshValue 35 槽+QWChunks 独立 delegate、世界 patch 同世界格跨图一致、inactive 公式逐值等同原 QW、snow
> authority 缓存镜像、QW 缺失/legacy 零行为。未验证：实机画面/接缝/性能/暂停稳定/主机温度统一/存档（Lead task-42
> 与 verify 待做）。
>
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

## 五·五、外部模组兼容：DA 云影 / WR native 多图 / FogColorChanger / SmoothTerrain（默认开启）

WavesCompat 是 **RimExodus 对外部模组兼容的统一承载**：除上方 Waves / Living Waters 的浪与河流兼容外，
还负责 Dynamic Atmosphere（云影全局化）、Weather Reimagined（native 多图 B1+B2）、FogColorChanger（自动雾色接缝连续）
与 SmoothTerrain（接缝 void 修复）。
各项都是 **native 邻图渲染**（`nativeNeighborRendering=true`）下的兼容，不改外部模组源码、不写存档；
没有安装对应模组、native 关闭或对应开关关闭时**自动零行为**。
**默认开启**（`daGlobalCloud` / `wrNativeMultiMap` / `fogColorSeamFix` / `smoothTerrainSeamFix` 均 `true`；
旧 Config 无这些节点时按 `true` 读取），可在设置页关闭恢复旧行为；DA/WR 另可用 `%TEMP%` 门控做 A/B/回退。
> 历史：2026-12-15 并入的 FogColorChanger 旧版性能热修已随上游 2026-12-16 更新（每图 `Field.HasUpdated` 自管）
> 于 2026-12-16 删除；旧 Config 中残留的对应节点由 RimWorld `Scribe_Values` 按名读取时安全忽略。
**绑定时机**：为了不在 Mod 构造期 / AssetBundle 加载完成前触发 DA_Shaders 等 `StaticConstructorOnStartup`
静态构造，`WavesCompatMod` 构造期只挂一个轻量 bootstrap；所有 DA/WR/FogColorChanger/SmoothTerrain 类型解析、
静态字段绑定与 dev 探针安装延后到首次 `Game.UpdatePlay`（Priority.First，已在所有 Mod 构造与
StaticConstructorOnStartup 之后、首张图绘制之前）执行；重复调用幂等，DA/WR 缺失时保留未安装状态并按 120 帧节流
安全重试（FogColorChanger/SmoothTerrain 缺失只 log 一次并 inactive）。`Game.UpdatePlay` 前缀同时轮询真实聚焦图
`Current.Game.CurrentMap` 不再作为 fog 颜色权威（FogColorSeamCompat 为 world-space 混合，换焦不重着色已 clean 图）。

### DA 云影全局化（`daGlobalCloud`）

- 问题：Dynamic Atmosphere 的 `MapComponent_Atmosphere.Draw()` 每张图各自调 `DA_MapCloudField.Prepare`，
  使用“本图本地 rect + 含 `map.uniqueID` 的缓存键 + 单个静态 RT”；native 逐图渲染时每张图重画一次并覆盖同一个 RT，
  云影在接缝两侧错位、切图/可见集变化时整体跳变。
- 做法（软依赖反射；`Source/DaCloudGlobal.cs`）：`MapComponent_Atmosphere.Draw` 每帧按图去重（A-P1）；
  `DA_MapCloudField.Prepare` 改成世界并集 rect（host + 直接邻图，按 `SeamlessMapData.TileOrigin` 取整锚定）+ 世界风
  + 单张 ≤2048² RT（A-P2）；`Unpublish` 不让其他图清掉已发布场（A-P3）；云影材质 `_Wind` 换世界风（A-P4）；
  WR 不存在时在 `Map.MapUpdate` Postfix 为 native scope 内每张可见图补 DA `Draw`（邻图只补云影，A-P5）；
  `Current.Game` setter 释放 RT/材质（A-P6）。
- `daGlobalCloud` 本身不改 `MapVisualState` 内容；`cloudCover/cloudDarkness` 的**共享呈现**由 A2-DA（见下）单独负责（默认开，可用 `%TEMP%\rex-da-weather-blend-off` 回退到每图自己的值）。
- 世界风速度对齐（task-39）：方向保留世界种子相位 + Perlin 角度（跨图统一/接缝连续），速度幅度取 DA **宿主地图**当前风
  `|wind|`（`Mathf.Clamp(0.1,1.25)`；旧实现 `0.9*(0.65+0.55*Perlin)` 在 t=0 为 0.882，约宿主 0.43 的 2 倍 → 云影快进）。
  仅 frame host 的 `Prepare(_, wind, ...)` 更新 `targetSpeed`；邻图不覆盖（host 未出现时用邻图 reference 兜底但不落盘，
  下一帧以 host 为准）；每帧仍最多 1 次 Blit（key 含最终 worldWind，速度变化才重画；暂停 t=0 稳定后不重画）。
- 前提：DA 自己的 `enabled / mapEffects / mapCloudShadows / mapFieldTexture` 都开；否则自动让位 DA 原逻辑。
- 坐标采样分支：云场 rect 有 **L（图本地坐标）** / **W（display 世界坐标）** 两种公式；**默认 W（`UseLocalCoords=false`）**
  （已实机 A/B：同天气跨缝阶跃 W=1.7 与关闭云影基线一致，L=2.3）。`%TEMP%\rex-da-cloud-local` 仅保留作切 L 的 A/B 门控。
- dev 门控：`%TEMP%\rex-da-global-cloud` 强制开；`%TEMP%\rex-da-cloud-global-off` 强制关（off 优先；默认开启后推荐用 `-off` 临时回退）。
- dev 探针（仅 `-p:DevProbes=true`）：`%TEMP%\rex-da-cloud-probe` 存在时写 `%TEMP%\rex-da-cloud-probe.txt`，
  记录每帧每图 Draw/Prepare/Unpublish/DrawQuad/MapUpdate/WeatherManager.DrawAllWeather 计数、inScope、scope/host、
  plan offset、TileOrigin、cover/darkness、RT 尺寸、Blit、原 DA 缓存键 WouldBlit、材质 `_Wind`/全局 field rect 等。

### A2-DA 天气呈现共享（bug232；固定开、无 UI；反门控 `%TEMP%\rex-da-weather-blend-off`）

- 问题：bug232 图1 接缝硬边实机探针确认来自 Dynamic Atmosphere 逐图 `MapComponent_Atmosphere.Draw()`：host map29
  `Overcast/Clear` 与邻图 map26 `Fog/SnowHard` 的 DA `MapVisualState` 不同（cloud/dark/haze；Fog/SnowHard 的 vanilla
  overlay 已被 DA 换成 no-op `DA_NullOverlay`；WR 另有自定义雪 overlay）。
- 做法（软反射 + 编译 delegate；`Source/DaWeatherBlend.cs`，由 `WeatherCompatBootstrap` 延后安装；不改 DA 源码/材质/模拟/存档）：
  - DA `Draw` Prefix 把组件私有 `state`（readonly 字段，DynamicMethod `stfld`）临时指向本兼容层的 `MapVisualState`
    混合对象；Postfix/Finalizer 立即还原原对象；DA Draw 每 6 帧内部调用 `Resolve()` 时，Resolve Prefix/Postfix 临时把
    `state` 换回原对象让 Resolve 正常更新原 state，再换回 blend 并重写展示字段（不丢 Resolve 结果、不污染模拟）。
  - 参与图 = frame host + 所有 native 可渲染的直接邻居（`SeamlessTileGraph.PopulateNeighbors`，跳过休眠/生成中/投影失败/无效图/层不同）；
    权重 = 相机中心在参与图 24 格多边形的权重（内 1，外 `max(0,1-d/24)`，按正权重和归一化；复用 `SeamlessPolygonGeometry`/
    `SeamlessViewProjection`/`SeamlessTileGraph`）。**相机权重 0 但可见的直接邻居仍是参与者**（如 bug232 map28：host29 直接邻居、
    被 native/WR 逐帧绘制，但相机在 24 格外 → 以 `weight=0` 进入参与集；贡献 0 到 target，仍共享呈现，task-49）。相机/多边形不可用
    或全 0 时退回 **focus 共享**（host 权重 1，其余可见邻居权重 0 并仍在参与集；探针 `fallback=1`）。**只对参与集 swap**；
    非参与图即使被 DA Draw 也跳过（探针 `K`）。
  - 混合字段（bug236 起）：实际写入 blend 的只有 `cloudCover`、`cloudDarkness`；`haze/hazeTint` 与 `precip` 已改为每图
    own state + 世界空间渐变带（见下方 bug235/bug236 小节），`target/eased` 里的 `haze`/`precip` 仅保留作探针诊断。
    `events`（DA 闪电/极光等事件）**不共享**，blend 仍指向当前图原 events 列表；DA 私有 Resolve 累加字段不使用。
  - 缓动：tint/glow 之外全部字段同一套 `k=1-exp(-dt/2.0)`（dt clamp 0.25，SnapEpsilon=0.01）；首帧/读档/地图列表变化/
    门控恢复 snap；切焦只改目标、按 2s 缓动；暂停时 WR `WetterZeichnen` 仍逐帧调 DA Draw，缓动照常推进。
  - 门控：仅 `SeamlessNativeRendering` 开 + Borderless 总开关开（软反射 `BorderlessSettings.MasterEnabled`）+
    `Current.Game` 非空/Playing/非长事件/DrawingMap + EH 未激活 + 当前 DA Draw 在 native `MapRenderPlan` scope 且
    scope.Source 是该图 + 当前图/host 为有效根地表图（非 pocket/Space/非根层/`disableSkyLighting`/有 SkyManager）；
    legacy/native off/EH/Borderless 关闭/无效图/无 scope → 不 swap，原版 DA。
  - 反向门控：`%TEMP%\rex-da-weather-blend-off`（30 帧节流；off 时零 swap，恢复/关闭丢弃缓动 snap）。
  - 失败回退：DA 类型/字段/`Resolve` 签名不匹配或 patch 失败 → `Bound=false`（零行为，DA 原样）；DA 未加载 → 延后重试。
  - 与 `DaCloudGlobal` 独立：不改其 `daGlobalCloud`/`rex-da-global-cloud-off` 云影/风语义；A2-DA 只临时替换 DA 展示 state，
    不碰 DA 材质/云场 RT。
- **bug235 世界空间 haze（2026-12-17，提交见 `src/RimExodusWaves` 历史）**：此前 haze 也写入相机权重 blend，导致
  「焦点在雾图时只有自己地图有雾 + 六边形硬边；焦点在无雾图时看邻图雾图没雾」。现 `DaWeatherBlend` 的 blend 只保留
  cloud/dark（bug236 起 precip 也移出 blend）；接管可用时把 `blendState.haze=0/tint=(0,0,0,1)` 抑制 DA 原生整图 uniform haze，并在 DA Draw
  Postfix（同一 `MapRenderScope`）由 `DaHazeWorld` 按每图 own `haze/hazeTint` 自绘：软反射 `DA_Shaders.MapHaze`、
  `MapBundleLoaded`、`DA_Settings.mapHaze/mapHazeStrength`、`wind`、`MapClock()`；无 fade 边复用 `MeshPool.wholeMapPlane`
  （与原生同 mesh/uniform/坐标相位）；有 fade 边用 `DaHazeGeometry` 生成 24 格 smoothstep 渐变带（`N=96` 级、
  `B=min(邻图 own haze)`；仅邻图 own haze < 本图−0.01 的边向本图内部淡出，同雾邻图不淡出、无雾图不新增雾）+
  内部多边形 fan；网格按 `map-local − center` 坐标、由 REF `MapOverlayClipper` 按共享 footprint 自动裁切；按图缓存
  mesh/material、`Map.Dispose`/地图列表变化/换 Game 清理；每帧零分配。接管不可用（shader/字段缺失、MapBundleLoaded=false、
  DA settings enabled/mapEffects/mapHaze 关）自动退回 `blendState.haze=own haze`（DA 原生每图 own state）；运行期异常
  禁用接管并清理缓存。门控 off/legacy/native off/EH/Borderless off 零行为。探针：`F/P/D/R/X` 保持，`D` 行 after haze=0
  表示已抑制原生 haze；启动摘要追加 `haze=world|unbound|noShader|noBundle|disabled`。
- **bug236 世界空间 precip/ripple + WR 天气 overlay alpha 渐变（2026-12-17）**：
  - DA `MapPrecip`/`MapRipples`（`Source/DaHazeWorldPrecip.cs` 扩展 `DaHazeWorld`）：`blendState.precip` 永远不再写全局混合值。
    接管可用（`DA_Shaders.MapPrecip/MapRipples`、`MapBundleLoaded`、DA settings enabled/mapEffects/mapPrecipitation、comp 的
    `EnsureRoofMask()`+`roofMask`、`DA_Settings.mapPrecipDensity/mapPrecipVisibility/mapRipples`）时写本图 own 层的
    **零强度占位**（kind/color/size/speed 保留、intensity=0，最多 2 层；保留 DA Draw 的 roofMask/`DA_MapCloudField.Prepare` 分支），
    并在 DA Draw Postfix（同 `MapRenderScope`）由 `DaHazeWorld.DrawPrecip` 按每图 own precip 层自绘：同 kind 邻居 intensity
    < 本图−0.01 的边为 fade 边（Band=24、N=96、`B=min`，rain↔snow 各自淡到 0、同 kind 同强度邻图不淡出）；无 fade 边复用
    `MeshPool.wholeMapPlane`；有 fade 边复用 `DaHazeGeometry` 几何（按 mask 缓存 mesh，材质按层/级缓存）；uniform/queue（3620+i；
    ripple 3000）/高度（`AltitudeFor(31)+0.02+i*0.002`；ripple `AltitudeFor(8)+0.01`）照 DA 原生；`_Cover/_CloudMask` 用
    own `cloudCover`。接管不可用/异常 → `blendState.precip=own precip`（真实强度），DA 原生按每图 own 画（不串图无渐变）；
    运行期异常只禁用 precip 部分并清理缓存。
  - WR/vanilla Mote 类天气 overlay（`Source/WeatherOverlayFade.cs` + `DaWeatherFadeField.cs` + `1.7/Defs/ShaderDefs/WavesWeatherFade.xml`
    + `1.7/Shaders/WavesWeatherFade.{vert,frag}.glsl`）：3 个 ShaderDef `WavesFadeMote/WavesFadeMoteTree/WavesFadeMoteGround`
    复制对应 pipeline（Mote / WR_MoteTree / WR_MoteGround，含 stencil 32）、顶点增加 world XZ；fragment 只保留与 Mote 相同的
    单一 `_MainTex` sampler（binding=1），MaterialUniforms 追加 6 条边 `vec4 _WavesEdge0..5`（单位外法线 nx,nz,c）与
    `_WavesMaskParams`（x=边数,y=band=24），解析式 `f=min(c-n·worldXZ)`、`w=smoothstep(clamp01(f/24))` 乘 alpha
    （第一版第二 sampler + mask `Texture2D` 在 Waylith 触发 GPU 设备丢失 `WriteInvalidEXT`，已放弃）。`WetterMod.WetterZeichnen`
    prefix/postfix/finalizer 包住 WR 天气绘制；Waylith `MeshDrawSubmission.Enqueue` Priority.First prefix 按
    `MapRenderPlan.CurrentNativeView.Source` 找到 field entry 后，把源材质（shader key `Mote`/`WR_MoteTree`/`WR_MoteGround`）
    换成按 sourceMat 缓存、同步了颜色/纹理/ST/Color2 + 该图 display 边线参数的 fade 材质副本（保留
    Mesh/Matrix/Pass/Instancing/Layer/Storage），随后 REF `SubmissionPatch` 正常 clip/freeze（Freeze 把材质属性冻结进
    command，同帧多图共享 sourceMat 安全）。每图 overlay 签名 = `curWeather.defName`（其 `Worker.overlays` 有非
    `DA_NullOverlay` 的 overlay）否则空；邻图同签名不淡出，异签名/无 overlay 的边向内 24 格 smoothstep 淡到 0
    （无 fade 边图原样不替换）；邻图边线按 `SeamlessViewProjection.TryProject` 的 local→display offset 做
    `c_display=c_local+n·offset`。签名/邻图/尺寸/offset 变化才重建 field；换 Game/`Map.Dispose` 清理；master 门控
    `rex-da-weather-blend-off`/shader 缺失/异常 fail-open 原样不替换。
- **bug237 渐变层密度 16 → 96（6 倍，2026-12-17）**：用户反馈 bug235 截图 `work/bug235/cand2-host29.png`
  仍明显可见 10+ 个嵌套六边形，要求 15 格渐变带 ≥50 层浓度变化。将 `DaHazeGeometry.Levels` 由 16 提到 **96**
  （`Band=24f` 不变 → **0.25 格/级**，15 格带约 **60 层** > 50；6 倍密度）；`DaHazeWorld` haze 与
  `DaHazeWorldPrecip` DA precip/ripple 共用该常量，三处同步提升（fade mask 判定、`B=min`、smoothstep 公式与
  WR overlay 解析式 fade 均未改）。代价：每图 fade 条带 mesh/material 与 draw 由 16 级升到 96 级
  （haze 每图最多 98 draw；precip 每层最多 98 + ripple 98），几何仅在 mask/天气/图变化时重建，需实机观感/稳定/perf gate。
- **bug238 焦点雾图更浓/三雾图边界（2026-12-18，最终结论）**：用户反馈有雾地图作焦点时自身雾更浓（focus 无雾图看有雾图正常）、
  三张雾图各自当焦点都更浓、边界明显。排查先否定了“scope 外重复 DA Draw”假设（DevProbes 计数 `outsideHostDraws=0`；H 行显示 map26
  当 host/neighbor 时 ownHaze/tint/day/strength/wind/mask/nh/96 级几何/材质 uniform/绘制次数/planT 平移全部一致）。决定性 A/B：
  - 用 `rex-haze-world-off` 跳过我们的自定义 haze/precip 自绘（保留 DA swap 抑制原生 haze）后，焦点雾图区域的背景仍高 +13.3，而我们的
    雾层贡献 host≈neighbor≈15 → **不是我们的 DA haze 渲染差**；
  - 关闭 WR 后 +13.3 不变（非 WR）；**关闭 Quiet Wonders（`choco.quietwonders`）后 worldoff 的 focus 差消失（雾区 +0.0）**；
  - 根因：QW `cloudShadows=False` 但 **`fogBanks` 默认 true**；QW `QWSky.Draw` 的雾堤（`FogWeight` 对 Fog 天气=1）被 `QwNativeFix`
    的 host-only prefix 只让焦点图绘制、邻图不画 → 焦点雾图多一层 QW fogBanks（三雾图各自焦点各自多一层），是 bug233/234 的**真正主因**。
  - 第二个独立真缺陷：邻图 DA own state 未 resolve（P 行 map22/24/25 等 cloud/dark/haze 全 0），`DaHazeWorld` 读到 `nh=0,0,0,0,0,0`
    → 所有雾图 `mask=0x3F`，同雾邻图之间也 fade 到 0，接缝留淡沟。
- **bug238 修复**：
  1. **QW `QWSky.Draw` 在 native 多图下全图禁用（含 host）**：`QwNativeFix` 的 `QWSky.Draw(Map,QWSettings)` Prefix 在
     native 逐图 scope 且 `Enabled`（`qwNativeHostOnly` 开 + 门控关）时对任意 map（含 host）返回 false → native 下完全不画 QW
     `cloudShadows`/`fogBanks`，避免焦点相关雾/云与边界；legacy/native off/无 plan/QW 缺失/设置关/门控关保持原样（legacy 仍画 QW）。
     `QWLandscape.Draw` 的 host-only 与 `QwFrostGlobal` 霜逻辑未改（本轮不动霜）；如需保留 cloudShadows 只能等未来世界空间化。
  2. **邻图 DA state 预热**：`DaWeatherBlend.TryBind` 编译绑定 DA 私有 `MapComponent_Atmosphere.Resolve()` 为 delegate；新增
     `DaWeatherBlend.EnsureResolved(comp, frame)`（每 comp 6 帧节流；小型引用 key Dictionary，`ResetState`/地图列表变化清理 + 超阈值 prune；
     `activeSwap`/`activeComp` 保护；异常 fail-open）。`DaHazeWorld.Draw` 邻图边循环读 `HazeOfComp` 前、`DaHazeWorldPrecip.DrawPrecip`
     邻图读 `StateOfComp/PrecipIntensityOfKind` 前调用 → 未绘制/休眠邻图也能 resolve 出 haze/cloud/precip 等 own state（`nh` 不再全 0，
     同雾邻图不假淡出，fade mask 只对低雾邻图淡出）。不改变云/暗混合语义（Resolve 只更新 own state，activeSwap=false 时 OnResolve
     Prefix/Postfix 早退）。
  3. **移除失败假设与临时诊断**：删除 v1/v2 的重复 Draw skip、`lastScopedHost*`/`wrPerMapWeatherDraw`/`ShouldSkipOutsideScopeDuplicate`/
     `outsideHostDraws`/`hostDupSkips`、`DaHazeWorldProbe.cs`（H/H2/H layout/`rex-haze-probe`/`rex-haze-world-*`）与 worldoff/plane
     门控；`Patch_DaAtmosphere_Draw_DaWeatherBlend.Prefix` 恢复 void 原状；DevProbes 恢复原 F/D/R/P/X 等探针（可用于验证邻图 resolve 后 P 状态）。
  - 用户可见影响：native 多图下 QW `fogBanks`/`cloudShadows` 不再绘制（此前 host-only 造成焦点雾图更浓）；DA 雾仍由 WavesCompat
    世界空间渐变绘制、host/neighbor 两侧一致；legacy/native off 仍按原样绘制 QW。不改 DA/RE/REF/WR、不改 haze/precip 渐变与 bug237 96 级。
  - 已知限制/待验证：native 下 QW cloudShadows/fogBanks 完全缺失（如需要应做世界空间化）；其它 QW Draw 入口（Puddles/Life/...）仍未改；
    `EnsureResolved` 直接调 DA 私有 `Resolve()`（仅更新 own state，不触发混合 swap），需实机验证 P 行 map22/24/25 有非零状态、三雾图接缝无假
    淡沟、focus29↔26 差异下降、稳定/性能；1.6 不构建。
- 覆盖边界/残留：DA Atmosphere 的 cloud/dark 仍相机权重混合（保留）；haze/precip/ripple 世界空间化；WR 天气 Mote overlay
  经 `WetterZeichnen` 路径时渐变；DA events（闪电/极光等）仍按图；WR 缺失/非 native/非 Mote overlay 不参与 fade；
  shader 缺失或 DA 字段不匹配时对应部分零行为或回退 own。
- dev 探针（仅 `-p:DevProbes=true`）：门控 `%TEMP%\rex-da-weather-blend-probe` → `%TEMP%\rex-da-weather-blend-probe.txt`；
  `F`（gateOff/daMissing/bound/active/host/participants/target/eased/swaps/restores/mismatches/resolves/resolveLeaves/snaps/fallback）、
  `P`（参与图 DA state/weight/neighbor/visible/drawn）、`D`（Draw 前原 state / swap 后 blend state/neighbor/visible/weight）、
  `R`（Draw 后 restore/afterRestore/neighbor/visible/weight）、`X`（每次 Resolve enter/leave **立即写**，`seq` 配对，
  `phase=orig|blend` + `state=` 快照，不按帧去重）、`N`（直接邻居每 30 帧：neighbor/visible/projected/eligible/participant/weight/drawn/reason）、
  `K`（非参与图被跳过）、`E` 事件。
- 报告/证据：`work/bug232-weather/impl-da/report.md`。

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

### FogColorChanger 自动雾色接缝连续（`fogColorSeamFix`）

- 问题（bug222）：FogColorChanger 的自动岩石雾色是**逐地图**计算的：每张图用自己的 `LocalRockFog.Prepare(map)` palette、
  按地图本地坐标给自己那层 `SectionLayer_FogOfWar` 顶点上色；RE native 同时画当前图+邻图 fog 层，RE `FogSeamAlign`
  又把共享格雾 bit OR 进邻图 fog mesh，于是同一世界格在两张图上分别按各自 palette 上色，在邻图 section 边界形成
  1–2px 竖直硬边（与 alpha/雾形无关，关闭 FogColorChanger 后直缝消失）。
- 做法（软依赖反射；`Source/FogColorSeamCompat.cs`，无编译期 FogColorChanger 引用）：
  - Harmony Prefix（`Priority.First`）接管 `FogColorChanger.FogMeshUpdate.Recolor(SectionLayer_FogOfWar, Palette)`：
    **世界空间混合（bug233 A，2026-12-17）**：不按 focus 矩形切。候选 = 当前可见 target + 全部可渲染直接邻图；每个 fog 顶点世界坐标对覆盖它的候选 map palette 双线性采样，权重 = 该 map footprint 内到边缘的 **24 格 smoothstep**（图外 0、中心 1），加权平均 RGB；无覆盖回退本图 palette（绝不 clamp 到 focus 边缘黑）。focus 只影响“补哪些新可见图”，不是颜色权威；
    双线性公式与 `Palette.Sample` 完全一致；保留原 alpha；仅处理 `material == MatBases.FogOfWar && !disabled && mesh != null`；
    `mesh.mesh.SetColors`；异常/反射缺失回退原方法或原 palette，绝不崩溃/白雾。
  - 失效/刷新（task-26 性能修正）：**不再调用 `FogMeshUpdate.MarkDirty` 标脏任何地图**。改为 `RecolorExistingFogLayers()`：
    遍历 `Find.Maps`（含 focus 自身，focus 的 originDelta=0）→ `MapDrawer.sections` → `Section.GetLayer(typeof(SectionLayer_FogOfWar))`
    → 对现有 `layer.subMeshes` 用与 `RecolorPrefix` 完全相同的混合 palette/世界坐标/alpha 逻辑 `SetColors` 直接重着色（不重建
    section、不改 dirtyFlags）；palette 按 map 缓存 `Prepare(map)`（bug233 7 图仅 7 次，非 26 全量；仅初始/Changed/设置开启/覆盖签名变化时重建缓存），不每帧重建；**换焦不重着色已 clean 图**，只补新进入可见集/未 clean 图；异常保留原 mesh 色。
    调用点：首次绑定 `initialDirtyPending`、`OnFogChanged`（`LocalRockFog.Changed`）、`fogColorSeamFix` 从关到开、覆盖签名变化；`PollFocus` 只补新可见图，不重着色 clean 图。日志
    `[RimExodus.Compat] fog color seam compat: recoloured existing fog meshes (maps=N layers=M sections=S)`；
    不再出现 `initial fog dirty on all maps`（此前整图标脏导致 7 图加载后 ~9s 单帧重建卡顿）。
  - 后续 section 重建仍由 `RecolorPrefix` 处理（target/直接邻图同样用世界空间混合；focus 不再放行特殊色）；
    Changed 处理器仍追加在 FogColorChanger 原 handler 之后，原 handler 自己的 focus 标脏行为不变。
  - 仅当 `fogColorSeamFix=true` + native 邻图渲染 active + FogColorChanger 自动模式（`settings.IsActive &&
    AutomaticRockColor`）时生效；legacy / Fog 缺失 / 设置关 / 手动或关闭模式零行为。
  - 预期包络（bug233 A）：所有相邻图之间通过 world-space 权重渐变连续；换焦颜色不变（symptom2 修复），沿地图边界无硬线（symptom3 修复）；
    换焦只补新可见图/新覆盖，不改变已 clean 图颜色；沿地图边界/焦点边缘由 24 格 smoothstep 渐变，无硬分界、无越界黑。

### SmoothTerrain 接缝 void 修复（`smoothTerrainSeamFix`）

- 问题（bug223 land 黑条 / bug224 ocean 深色锯齿带；SmoothTerrain ON 复现、OFF 无；legacy native off 无；
  Borderless/Waves/hideHoleShadow 无关）：**真实根因（Lead diag-smooth 实机/存档证实，2026-12-16 修正）**：
  RE native 的 `SeamlessNativeRendering.BuildSharedVertices` 取三线最远交点并 clamp 到方形边界，把接缝顶点外移
  ~2.6–2.8 格；REF `MapOverlayClipper` 按 footprint 裁剪地形子网格。vanilla `SectionLayer_Terrain` 同一材质子网格混了
  cell quad（y=0.7317）与 fan quad（y=0）→ `IsClipCandidate max.y-min.y < 0.01` 为 false，逃过裁剪，邻图地形照常盖住
  void 带；SmoothTerrain 全部顶点统一 `y=AltitudeFor(Terrain)` → planar → 被 footprint 裁掉 → 露出 owner/邻图自己的
  void 带（bug223 是 home=map4 自己的 void 带 x89..96,z~284.5..285.5；bug224 是 home=map0 沿 home/map6 缝的 void 带；
  所以不能只处理当前聚焦图 host）。legacy `SeamlessTileRenderer` 不经过 `MapShaderState/MapOverlayClipper`，故 legacy 不黑。
- 做法（软依赖反射；`Source/SmoothTerrainSeamCompat.cs`，不改 SmoothTerrain 源）：Harmony Prefix/Postfix/Finalizer
  挂在 **`Verse.SectionLayer_Terrain.Regenerate`** 上，**Prefix Priority=900**（Harmony 3 数值越大越先；高于
  SmoothTerrain 的 Priority=800 补丁，临时地形写入发生在 SmoothTerrain 读取 terrainGrid 之前）：
  - 仅在 native 邻图渲染 active + `ChaoticEnrico.SmoothTerrain.SmoothTerrainMod.ShaderActive`（反射静态属性）+
    `smoothTerrainSeamFix=true` 时生效；SmoothTerrain 缺失时不 patch（Bound=false，零行为）；否则一律放行零行为；
  - Prefix 对**任何 map**（不要求 == `Current.Game.CurrentMap`；跳过 `MapGenerator.mapBeingGenerated` 与
    `IncrementalMapGenerator.IsGenerating(map)`）的 section：遍历 `section.CellRect`，对 `topGrid[idx] == RimExodus_Void` 的格：
    * 条件 A：Chebyshev 距离 ≤3 内存在**本图**非 void / non-`dontRender` 真实地形（只补接缝带，不把整个邻图 void 环烘成地板）；
    * 条件 B：存在 neighbor（`SeamlessTileGraph.PopulateNeighbors`；map 非 null/未 disposed/未生成中；`local = cell -
      neighbor.offset` 在邻图内；`TerrainAt(local)` 非 null/非 `dontRender`/非 void；**优先非水 solid，只有水时取水**）；
    * 临时 `topGrid[idx] = backdrop` 并记录 `(idx, original)`；
  - Postfix/Finalizer 一定还原原 `topGrid` 值（Prefix 异常先自行还原再放行原方法；SmoothTerrain 800 Prefix
    `return false` 跳过原方法时 Postfix 仍执行）；仅渲染期临时修改，不改存档/持久地形/玩法网格；
  - `SectionLayer_Watergen` 继承 `SectionLayer_Terrain` 且不重写 `Regenerate`（SmoothTerrain 的 `IsVanillaTerrainLayer`
    显式接受 WatergenLayer），同一 Priority 900 patch 对 terrain 与 watergen 都先生效，ocean 的水深/Watergen 路径也读到临时地形；
  - **早期安装（task-26，正常路径不再 initial refresh）**：`[StaticConstructorOnStartup] SmoothTerrainEarlyBootstrap`
    在 mod 构造之后、地图加载之前调用 `WeatherCompatBootstrap.TryInstallEarly()`：仅在 `SmoothTerrainSeamCompat.Installed==false`、
    `WavesCompatMod.HarmonyInstance != null` 且找到 `SmoothTerrainMod`（`CanInstallEarly`）时安装 SmoothTerrain 的
    Regenerate patch；类型缺失/HarmonyInstance 为空时不置 Installed、不 warn，留给首次 `Game.UpdatePlay` 的
    `TryInitialize` 重试；不触碰 DA/WR/Fog 类型（保持延迟绑定，避免 DA_Shaders 静态构造问题）。早期安装时
    `Current.Game?.Maps` 为空 → `initialRefreshPending=false`，加载期的 terrain section 直接在 priority 900 prefix 下生成，
    不做 initial refresh；应看到 early `bound (... pendingInitialRefresh=False)` 在加载前，加载期出现 `pre-bake active`
    且 DevProbes `calls/baked>0`、`initialRefresh=0`、`sectionsMarked=0`、`residual=0`。
  - **晚绑定回退（early 未装上、首次 UpdatePlay 才安装且已有 map）**：`initialRefreshPending=true`，保留 task-25 的定向刷新：
    `SmoothTerrainSeamCompat.PollRefresh()` 每帧（含 `completed` 分支）首次满足 Bound + setting + native + `ShaderActive`
    且已有可扫描 map 时，**只读扫描**各非生成中、有接缝邻居地图的 `mapDrawer.sections`，逐 section 用与 Prefix 相同的
    `CollectCandidates` 条件判断，仅对命中的 section 执行
    `sec.dirtyFlags |= (ulong)MapMeshFlagDefOf.Terrain | (ulong)MapMeshFlagDefOf.Snow`；不再对全部地图 `WholeMapChanged`。
    条件暂不满足（map 未加载/Shader 后开）保留 pending，只做一次；日志
    `initial refresh (marked N seam sections on M maps; sections regenerate under priority 900 prefix)`（仅回退路径）。
  - 两遍扫描（task-25）：`CollectCandidates` 只读原始 topGrid/terrainGrid 收集 `(index, original, backdrop)`；
    第一遍全部完成后才统一写 topGrid 并保存 state（异常只还原已写格）；避免临时填充格被后续格的条件 A 当成
    本图真实地形、使填充链扩展出原始 ≤3 格接缝带。
  - 日志：early/late 绑定各一行 `[RimExodus.Compat] smooth terrain seam compat: bound (... pendingInitialRefresh=False/True)`；
    首次实际填充一行 `pre-bake active ...`；仅晚绑定回退有 `initial refresh (...)`。
- 边界/未包含：只处理 `section.CellRect` 内 void 格（不扩 6 格 halo）；只处理本图接缝带（不烘离接缝 >3 格的 void 内部）；
  不处理生成中的图/邻图；不改变 SmoothTerrain 源/设置。legacy / SmoothTerrain 缺失 / ShaderActive 关 / 设置关零行为。
- 状态摘要：`smooth terrain seam compat: bound/absent`，`weather compat` 摘要含 `smoothInstalled/smoothBound/smoothSetting/smoothShader`；
  DevProbes 可选探针：`%TEMP%\rex-smooth-probe` 门控存在时写 `%TEMP%\rex-smooth-probe.txt`
  （calls/prebakeCalls/sections/baked/restored/residual/sectionsMarked/initialRefresh，仅 `-p:DevProbes=true`）。

### 回退

- 设置页关闭对应开关：`daGlobalCloud` / `wrNativeMultiMap` / `fogColorSeamFix` / `smoothTerrainSeamFix`
  （默认开启，关掉即回到旧行为）；DA/WR 还可创建 `%TEMP%\rex-da-cloud-global-off` / `%TEMP%\rex-wr-native-fix-off`
  临时强制关闭（off 优先于 on/setting）；或换回旧 DLL（task-26 版 Release `23ce65c1d86663ac0a6d90326033b14c`，160768 B；
  旧版备份 `work/fogcolor-remove/old-release/`）。
- 各项均不修改 DA/WR/FogColorChanger/SmoothTerrain 源文件、不新增存档字段；旧 Config 无新节点时按默认 **true** 读取。
- 只需回退其中一项：分别用对应设置关闭；DA/WR 的 dev 门控 `rex-da-global-cloud` / `rex-wr-native-fix` 仍可强制开启用于 A/B；
  FogColorChanger / SmoothTerrain 兼容为设置开关（无 `%TEMP%` 门控）。
- 2026-12-15 并入的 FogColorChanger 旧版性能热修已于 2026-12-16 删除（上游已原生每图自管）；旧 Config 对应节点安全忽略，
  无需恢复/开关；旧独立热修 mod 已于 2026-12-15 退役，无需恢复。

## 六、构建

```powershell
cd src\RimExodusWaves\Source
dotnet build RimExodusWaves.csproj -c Release -p:NuGetAudit=false
# dev 探针（DevCameraPin / PanSweep / SeamDiagnostics / DevLayerToggles / 完整 PerfProbe）只在需要实机 A/B 或性能闸门时编入：
dotnet build RimExodusWaves.csproj -c Release -p:DevProbes=true -p:NuGetAudit=false
```

默认引用：游戏根目录（可用 `-p:RimWorldDir=` 覆盖）、工坊 Harmony `2009463077`、
RimExodus `3790423611`、RimExodus.Maps `3830299150`。**2026-12-19 起不再引用 Waves**（可选，运行时按类型名探测）。产物 `1.7/Assemblies/RimExodusWaves.dll`，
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
(map-edge wave alpha fix; since 2026-12-16 under native + `voidAsSea` it keeps wave alpha for seam-band ocean
void cells near own ocean and covered by a direct neighbour's real ocean; task-33 also maps `onEdge` vertices to
the in-bounds cell (left/top→0, right/bottom→size-1) and exempts only qualified seam-band ocean void cells, while
still trimming real ocean/land/uncovered/non-void box edges and legacy/native-off/`voidAsSea`-off keep the old
trim-all-void behaviour). Native neighbour view offsets use `SeamlessViewProjection.TryProject` (tileOrigin delta
preferred, >6 fallback to link, failure fallback) consistently in `WaveEdgeTrim`, `SmoothTerrainSeamCompat` and
`ShoreBeyond` (including dormant link neighbours), cached per neighbour; legacy/native-off keep `link.offset`.
Quiet Wonders compatibility (`qwNativeHostOnly`, default on, native only): under native per-map scopes REF's
`MapRenderScope` rewrites `Find.CurrentMap` to each neighbour, so Quiet Wonders' single-map `QWLandscape.Draw(Map)`
(frost/rainbows/shafts) and `QWSky.Draw(Map, QWSettings)` (cloud shadows/fog banks) used to run for every map and
overwrite their shared static frost/cloud state (bug230 paused white-patch toggle). `QwNativeFix` prefixes both draw
entry points: `QWLandscape.Draw` runs only for the real frame host (`MapRuntime.Current.Rendering.FrameHost`, fallback
`Current.Game.CurrentMap`), skipping non-host maps and host draws inside neighbour scopes; `QWSky.Draw` (cloud shadows/fog banks) is skipped for every map including the host under native scope (bug238); legacy/native-off/QW
missing/option or `%TEMP%\rex-qw-native-fix-off` off are zero-behaviour. Other QW draw entry points are not patched yet.
bug231 builds on this for frost only (`qwFrostGlobal`, default on, `%TEMP%\rex-qw-frost-global-off`): when the
host-only option is on, non-host `QWLandscape.Draw` draws just frost through `QwFrostGlobal.DrawFrostForMap`
(per-map isolated frost static state swapped around private `DrawFrost`, world-coordinate/world-seed frost patches
via a `ScanFrostChunk` transpiler, snow exclusion mirrored read-only from RimExodus `WorldSnowField` authority with
per-map snowGrid fallback, per-map `QWEffects` climate and a 6-game-hour linear effective-temperature fade/formation
(host only supplies the shared sun shadow direction); rainbow/light shafts/clouds/fog are not drawn and
`QWSky` draws are skipped under native, `qwNativeHostOnly` off disables the takeover entirely, legacy/native-off/QW missing or
QW frost off are zero-behaviour, and summary adds `qwFrost=global|hostOnly|off|missing`.
Since 2026-12-19 WavesCompat also carries `ravenSacredLightFade` (bug241; default on,
`%TEMP%\rex-raven-sacred-light-fade-off` gate): under native multi-map rendering the RavenRace
SunRaiser hub's "full-map glow" (`RavenSacredLightClip`) is a host-only fullscreen post-process whose
shader hard-clips to the host's 300×300 square, so the aura visibly cuts off at the square edge while
the true map seam is the hexagonal `SeamlessPolygonGeometry` footprint. A Harmony prefix on
`RavenSacredLightClip.BuildFrame` swaps only that clip's private material for the Waves ShaderDef
`WavesRavenSacredLightFade` (same SacredLight formula/colour/UV flip, single `_MainTex` sampler, with
six `_WavesRavenEdge0..5` outward-normal edges + `_WavesRavenMask=(count, band=24, magenta, squareGuard)`).
The 2026-12-19 world-space extension (`RavenSacredLightWorld`) takes over pass generation when active:
it keeps per-map fade state (1.5 s in / 0.9 s out) for all reachable loaded maps, collects Raven's
FullLight sources per map, resolves host-local map offsets via the RE neighbour table BFS +
`NeighborViewOffset`, translates each source map's hub and hex footprint, and draws each map's pass;
this keeps the glow visible when the focused host map has no FullLight source but a loaded neighbour
does. Host passes keep the original square `step`; neighbour passes carry the new flag
`_WavesRavenMask.w=1` to skip that host-square guard. Raven's source/shared material pool are untouched;
legacy/native-off/Raven missing/shader or binding failure fail-open to the original material, and the
option is on by default with no per-frame exceptions (log once). Release seat A/B (2026-12-19): focus
uid6 (no source) + gate-off -> glow gone; gate-on -> source map0 pass at offset (-255,-38), hub
(-103.5,145.5) matching 151.5-255/183.5-38; focus back map0 -> fade persisted (correlation 0.994).
Known limit: 2-hop offset composition is best-effort; dormant/generating source maps are not drawn.
bug238 also pre-resolves unrendered neighbour DA `MapComponent_Atmosphere` own state through the compiled `Resolve()`
delegate (6-frame per-component throttle, reference-key cache cleared on game/map-list change) before reading neighbour
haze/precip, so same-weather neighbours no longer produce `nh=0` fade masks/seam ditches; DA haze/precip rendering itself
was verified identical host vs neighbour.
`VoidShadowHide` was retired and removed on 2026-12-15 after A/B testing showed
no visible difference under native+Borderless; Borderless keeps its own experimental `Patch_HideHoleShadow`
off by default. `VoidWaterQuadTrim` yields to Borderless/RE seam-gap
bake under native+Borderless (and its legacy fallback now fades only full-void quads, fixing the bug213
boundary-water black band); `SnowMirrorPatch` yields to RE's native/global snow owner. Weather
SkyOverlays (rain/snowfall/fog) remain current-map-only by engine design. The throttled-map tick
whitelist that keeps neighbour weather, snowfall and lake ice running now lives in RimExodus Borderless.
Dev probes are compiled only with `-p:DevProbes=true`; release builds contain no `%TEMP%` probe IO.
2026-12-15 weather-mod compatibility (on by default since Slice3; can be disabled per setting or with the
`%TEMP%\rex-*-off` gates): `daGlobalCloud` makes Dynamic Atmosphere's cloud shadow field world-anchored
(one RT, one world wind direction, per-map published rect; default W branch verified against the cloud-shadow-off baseline,
with `%TEMP%\rex-da-cloud-local` / `%TEMP%\rex-da-global-cloud` / `%TEMP%\rex-da-cloud-global-off` gates; task-39 aligns the
world wind **speed magnitude** to the DA frame host map's current wind magnitude — clamped 0.1..1.25 — so shadows move at
roughly the old per-map DA speed instead of ~2x, while world direction/seam continuity is unchanged; only the frame-host
Prepare updates the target speed and Blit stays at most once per frame);
`wrNativeMultiMap` gives Weather Reimagined per-map state under native rendering: B1 `Freiflaeche` masks,
`Lichtquellen.WetterSetzen` shadow colour, `LiveSchatten.DachZeichnen`, `FeuerSchattenMaske`, `SchattenAtlas.Pflegen`,
and B2 `Eisdecke` mask/material, `SchneeVorrat` field cache, `SchneeMod.KarteHatSchnee/KarteHatTraufen` caches and
`GrosseBaeume.Decke` (`%TEMP%\rex-wr-native-fix` / `-off` gates). Both soft-depend on the weather mods, do nothing
when the mod is absent or native rendering is off, and add no save fields. Not included: `SchneeShader` preloading,
Panner screen overlay, HimmelNach/SunShadow colour, aurora map conditions, `Vereisung` simulation, and other
single-map caches listed above. Dev probes: `%TEMP%\rex-da-cloud-probe` and `%TEMP%\rex-wr-probe` write
`-probe.txt` reports only in `-p:DevProbes=true` builds.

WavesCompat is also the single carrier for RimExodus compatibility with external mods. The legacy FogColorChanger
performance hotfix merged on 2026-12-15 was removed on 2026-12-16 after the upstream FogColorChanger update made
per-map `Field.HasUpdated` state native; old Config nodes are safely ignored by Scribe. The retired standalone local
hotfix mod does not need to be restored.

Since 2026-12-16 WavesCompat carries two external-mod fixes (both on by default, native-only, zero effect
when the mod is absent, native rendering is off or the option is disabled):
- `fogColorSeamFix`: fixes FogColorChanger's automatic rock fog colour being split at neighbour-map seams (bug222).
  A Harmony prefix on `FogMeshUpdate.Recolor(SectionLayer_FogOfWar, Palette)` recolours fog meshes with a
  **focus-independent world-space palette blend**: the visible target map plus all renderable direct neighbours
  are candidates; each fog vertex samples every candidate map palette covering its world position and blends RGB
  with a **24-cell smoothstep edge weight** (0 outside a map's footprint, 1 near its centre); no coverage falls back
  to the section's own map palette (never clamped to a dark focus edge). Focus only decides which newly visible
  maps are populated; it is not the colour authority. Alpha is preserved; focus switches do not recolour already-clean
  maps. Initial bind, palette changes (`LocalRockFog.Changed`), setting on and coverage-signature changes directly
  recolour the **existing** fog layer meshes through `MapDrawer.sections` →
  `Section.GetLayer(typeof(SectionLayer_FogOfWar))` (`RecolorExistingFogLayers`) without marking any map dirty or
  rebuilding sections. Palettes are cached per map (bug233: 7 Prepare calls for 7 maps, not all 26). Requires
  FogColorChanger automatic mode. No whole-map fog regeneration is triggered (fixes the ~9s load hitch).
- `smoothTerrainSeamFix`: fixes void black strips / jagged dark bands when SmoothTerrain's shader terrain is active
  at RimExodus seams (bug223 land / bug224 ocean). Root cause (confirmed by Lead's diag-smooth save/A-B analysis):
  RE native `BuildSharedVertices` pushes shared-seam vertices ~2.6–2.8 cells outward; REF `MapOverlayClipper`
  clips terrain submeshes by footprint; vanilla `SectionLayer_Terrain` mixes height levels in one material submesh
  so it escapes clipping, while SmoothTerrain's planar mesh is clipped and exposes the owner/neighbour map's own
  `RimExodus_Void` band. A Harmony prefix on `Verse.SectionLayer_Terrain.Regenerate` with **priority 900** (ahead of
  SmoothTerrain's 800 prefix) temporarily fills `RimExodus_Void` cells in the seam band of **any loaded map**
  (skipping generating maps; condition A: real terrain within Chebyshev distance 3 on the same map; condition B:
  covered by a seamless neighbour's real terrain, solid preferred, water if only water) in `terrainGrid.topGrid`;
  a postfix/finalizer restores the original cells immediately after regenerate (render-only, no save changes).
  `SectionLayer_Watergen` inherits this `Regenerate` without overriding it, so the same priority-900 patch also
  covers the ocean/water-depth layer. A `[StaticConstructorOnStartup]` early bootstrap installs the SmoothTerrain
  patch before maps load (only SmoothTerrain types; DA/WR/Fog stay delayed), so sections generated during loading
  already use the priority-900 prefix and no initial refresh is needed (early install with no maps sets
  `initialRefreshPending=false`). If early install was not possible (types/Harmony not ready), the first
  `Game.UpdatePlay` retries; a late bind with maps loaded keeps an `initialRefreshPending=true` fallback that
  read-only scans all maps and marks dirty only sections containing candidate seam void cells (Terrain|Snow). Both
  paths use two-pass candidate collection (never write topGrid before all candidates are collected). Inactive when
  SmoothTerrain is absent, ShaderActive is false, native rendering is off or the option is disabled.
