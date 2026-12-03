# RimExodus Visual Compat — 邻图视觉兼容

## **让"只画当前地图"的视觉模组，在 RimExodus 的邻图上也画出来。**

RimExodus（Seamless World）把相邻地块的地图拼成一个连续的世界：地面、物件、雾、光照都能跨过接缝。
但它的邻图合成是**白名单**——只收 `SectionLayer_Terrain / ThingsGeneral / LightingOverlay / FogOfWar`
（外加 Watergen 水深）。任何"每张地图各自维护"的视觉层（波浪、河流、积雪、雪檐……）都不在名单里，
于是只画当前地图，地图边界就是一刀切。

本包按**类型名**把这些层补进 RimExodus 自己的邻图合成管线（`SeamlessTileRenderer.CollectLayer`），
平移矩阵、renderQueue 排序、深度分组全部沿用主 mod 的实现；不改任何上游 mod 的文件。

> 一句话：RimExodus 让**地图**连起来；本包让**地图上的视觉层**也连起来。

**依赖**：Harmony → RimExodus Framework → RimExodus — Seamless World → RimWorld: Waves → 本包（`RimExodus.WavesCompat`）。
可选：Living Waters（河流）、Weather Reimagined（雪檐）。**支持** 1.7。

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
| 冬天邻居地图不下雪 | ①`SectionLayer_Snow` 不在白名单；②**邻居地图不被天气 tick，`snowGrid` 是 0** | 补层 + **临时镜像雪深**：把宿主图对应格的雪深写进邻图 `snowGrid`，重建雪层后原样还原（不改存档、无副作用） |
| 雪檐 / 树上的雪在邻居上没有 | `SnowOnTrees.TraufenSchicht` 不在白名单 | 按类型名补收（装了 Weather Reimagined 才生效） |
| WR 阴影不画在邻居上 | `SchattenSchicht` / `LiveSchatten` 重写 `DrawLayer`（Graphics.DrawMesh），不在子网格里 | 用 `MapDrawCapture` 捕获绘制、乘邻图平移矩阵后交给主 mod 的 framework 命令队列 |

---

## 一、问题定位（代码级）

`RimExodus.SeamlessTileRenderer.CollectNeighborLayers` 负责把邻图当背景合成，它只收集：

- `SectionLayer_Terrain`
- `SectionLayer_ThingsGeneral`
- `SectionLayer_LightingOverlay`（只取 glow 材质）
- `SectionLayer_FogOfWar`
- 另有 `CollectNeighborWaterDepth`（Watergen）

**不在名单里的层，一律只有当前地图有。** 这是所有"只画当前地图"现象的同一个根。

## 二、怎么补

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

## 三·三、重叠地图：浪面按“实际覆盖”裁剪（2026-12，v1.7.0）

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

## 三·五、降频地图的 tick 白名单（2026-12）

RimExodus 的「降频地图 tick 比例」把可见邻图降到 N%（5% = 20 倍慢）。天气/积雪/结冰需要持续模拟，
一慢就出现"当前地图有雪/冰，邻图没有"。

本包在 `Map.MapPreTick` / `Map.MapPostTick` 上挂 **Postfix**（Harmony 里 prefix 返回 false 跳过原方法时
postfix 仍会执行），当这一 tick 确实被降频跳过时（主 mod 的 `SeamlessTickThrottle` 或 framework 的
`MapTickRates.AllowsMap`；0% 凝固与休眠图不动），只补跑白名单：

- **PreTick**：`WindManagerTick` + `MapTemperatureTick`（结冰/融雪依赖温度）
- **PostTick**：`WeatherManagerTick` + `WeatherDeciderTick`
  + **`SteadyEnvironmentEffectsTick`**（降雪/融雪的真正落点：按 `SnowRate`/温度逐格 `AddDepth`）
  + 水面结冰组件（`MapComponent` 名字含 `Vereisung` / `Freeze` / `Eis` / `Ice`，如 Weather Reimagined 的 `Vereisung`）

其余图级系统（powerNet / 野生生成 / 事件）仍按降频节奏。两个开关：「天气/温度/风全速」「水面结冰全速」。

## 四、设置

| 设置 | 默认 | 作用 |
|---|---|---|
| 邻图波浪（Waves） | 开 | Waves 浪面补到邻图 |
| 波浪 / 河流 UV 用世界坐标 | 开 | 消除接缝处浪纹/河面纹理跳变的白线（Waves + LW 本地 UV → 世界 UV） |
| 邻图河流（Living Waters） | 开 | 河流 / 湖泊水面层 |
| 邻图积雪（原版雪层） | 开 | 雪层补收 + 邻图无雪数据时临时镜像宿主雪深 |
| 邻图雪檐（WR） | 开 | `SnowOnTrees.TraufenSchicht` |
| 邻图阴影（WR） | 开 | `SchattenSchicht` / `LiveSchatten` 的 DrawLayer 捕获 |
| 图外岸线由邻图回答（Waves） | 开 | beyond-map 提供者，休眠邻图也回答 |
| 天气/温度/风 全速 tick | 开 | 降频跳过的 tick 补跑天气与 `SteadyEnvironmentEffectsTick` |
| 水面结冰 全速 tick | 开 | 降频跳过的 tick 补跑结冰组件（WR `Vereisung`） |
| 诊断日志 | 关 | 每 300 帧一条统计（注意：Waylith 的日志文件只落 WARN/ERROR，`Log.Message` 要在游戏内日志窗口看） |

## 五、已验证 / 限制（2026-12-02 实机）

**已验证**

- 1.7.5026 + 用户完整 mod 列表（134 个）+ 冬天地图进档：本包加载（设置页出现 "RimExodus Visual Compat"），
  无异常日志；邻图**地形/物件确实由主 mod 合成**（能看到邻图的树、岩石、地形）。
- 存档数据核对：当前地图 `snowGrid` 23018/62500 格有雪（最深 1.0），
  **邻图 `snowGrid` 全 0**（解压 `depthGridDeflate` 逐格统计）。

**限制（重要）**

1. **邻居地图不被天气 tick，`snowGrid` 是 0**：这是"冬天只有当前图有雪"的根。
   本包 v1.2 用**临时镜像**解决：重建邻图某个 section 的雪层之前，把宿主图对应格（按 `offset` 对齐）
   的雪深临时写进邻图 `snowGrid`，`Regenerate()` 之后**原样还原**——不改存档、不留副作用；
   每个 section 最多每 120 帧重建一次，每帧最多 8 个 section。邻图自己有真实雪（`TotalDepth > 0.5`）时不镜像。
2. **天气（下雨/下雪/雾）是 `SkyOverlay`**：`CameraDriver.Update → Find.CurrentMap.weatherManager.DrawAllWeather()`，
   只画当前地图的天空；native 渲染也救不了。这是引擎设计，不是本包能修的。
3. **Quiet Wonders 的粒子是 FleckSystem**：`Map.MapUpdate` 里 `flecks.FleckManagerDraw()`，
   旧合成器不画邻图 fleck；native 渲染（`nativeNeighborRendering=true`）会画，旧路径要自己做偏移绘制。
4. WR 的 `SchattenSchicht` / `LiveSchatten` 重写 `DrawLayer`（直接 `Graphics.DrawMesh`），
   子网格收集不到；要支持得单独绘制。

## 六、构建

```powershell
cd src\RimExodusWaves\Source
dotnet build RimExodusWaves.csproj -c Release -p:NuGetAudit=false
```

默认引用：游戏根目录（可用 `-p:RimWorldDir=` 覆盖）、工坊 Harmony `2009463077`、
RimExodus `3790423611`、Waves `3831078430`。产物 `1.7/Assemblies/RimExodusWaves.dll`，
装机目录 `RimWorld\Mods\RimExodusWaves`。

## 七、English summary

Makes per-map visual layers of neighbouring maps visible through RimExodus's neighbour composite:
waves (RimWorld: Waves), rivers (Living Waters), snow (vanilla) and snow eaves (Weather Reimagined),
plus a WavesApi.AddShoreBeyondMap provider that answers "what is beyond the map edge" from the
neighbouring map's own shore field (live or dormant). Weather SkyOverlays (rain/snowfall/fog) remain
current-map-only by engine design; neighbour maps are not weather-ticked, so their snowGrid is zero
and no layer collection can invent snow.
