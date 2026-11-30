# RimExodus × Waves — 连成一片的海

## **让 RimWorld: Waves 的波浪跨过 RimExodus 的地图边界，把相邻地图的海当成同一片海来画。**

RimExodus（Seamless World）把相邻地块的地图拼成一个连续的世界：地面、物件、雾、光照都能跨过接缝。
但 RimWorld: Waves 的浪面只画**当前地图**——地图边界就是浪的硬切边，图外那一整片海是平的。

本包只做一件事：**让 Waves 把"这张图的海和周围地图的海"当成一个整体。**
不改 RimExodus、也不改 Waves 的任何文件，只用自己的 Harmony 补丁 + Waves 官方 API（`WavesApi`，API 4）。

> 一句话：RimExodus 让**地图**连起来；本包让**海**也连起来。

![连成一片的海](docs/screenshots/02-waves-across-the-seam.jpg)
![海岸与浪](docs/screenshots/04-bay-in-the-rain.jpg)

**依赖**：Harmony（`brrainz.harmony`）→ RimExodus Framework（`RimExodus.Framework`）→
RimExodus — Seamless World（`RimExodus.SeamlessWorld`）→ RimWorld: Waves（`patrickschwarzer.waves`）→ 本包（`RimExodus.WavesCompat`）。
**支持** 1.7。

- **源码仓库**：<https://github.com/jessefjxm/RimExodusWaves>
- **Steam 创意工坊**：<https://steamcommunity.com/sharedfiles/filedetails/?id=3848620944>
- **许可证**：MIT（见 [LICENSE](LICENSE)）

---

## 一分钟看懂

| 现象 | 原因 | 本包 |
|---|---|---|
| 波浪只出现在当前地图，过缝就停 | RimExodus 的邻图合成只收地形 / 静态物 / 光照 / 战雾四层，Waves 的浪面层不在名单里 | 把邻图的 `SectionLayer_Waves` 补进同一个合成，带同一套平移矩阵与 renderQueue 排序 |
| 地图边界处浪线按"岸边"收掉 | Waves 的岸线距离场只在图内算，图外默认"干燥陆地" | 用 `WavesApi.AddShoreBeyondMap`：图外每一格按 RimExodus 的邻居偏移找回真正覆盖它的邻图，问那张图真实的距离/强度/遮挡 |
| 接缝两侧浪面对不上 | 每张图的浪面各自按自己的岸线场生成 | 邻图浪面与当前图浪面在接缝处共用同一套世界地形与岸线口径（纹理相位限制见 §六） |

---

## 一、问题定位（代码级）

`RimExodus.SeamlessTileRenderer.CollectNeighborLayers` 负责把邻图当背景合成，它只收集：

- `SectionLayer_Terrain`
- `SectionLayer_ThingsGeneral`
- `SectionLayer_LightingOverlay`（换成纯 glow 材质）
- `SectionLayer_FogOfWar`
- 外加 `CollectNeighborWaterDepth`（只收 `SectionLayer_Watergen`，走水深子相机）

Waves 的浪面是 `RimWorldWaves.SectionLayer_Waves`（每 17×17 一个 mesh），**不在这个白名单里**，
所以邻图的浪面 mesh 从来没被提交过。

Waves 自己还有第二层假设：`ShoreField` 的符号距离场只在**本图**内做 chamfer；图外的格走
`Beyond()` → `WavesApi.AskShoreBeyond`，没有提供者时按"干燥陆地"回答。于是地图边界处：

- 浪面在边界处停下（没有邻图的 mesh）；
- 边界一格的岸线强度/距离按"岸"收（没有图外数据）。

## 二、本包怎么做的

| # | 做什么 | 落点 |
|---|---|---|
| ① | 邻图浪面进合成 | Harmony Postfix `SeamlessTileRenderer.CollectNeighborLayers` → 调主 mod 自己的 `CollectLayer()` 追加 `SectionLayer_Waves`；命令进入主 mod 的 `drawCommands` 列表，平移矩阵、renderQueue 排序、framework / 即时 / 命令缓冲三条提交路径全部沿用 |
| ② | 图外岸线由邻图回答 | `WavesApi.AddShoreBeyondMap`：图外格 (x,z) 按 `NeighborInfo.offset` 落回某张活的邻图（`lx = x - offset.x`），向那张图的 `ShoreLayout` 问距离/强度/可达/遮挡/冻结/净空，填 `ShoreCell`；带递归保护，异常一律吞掉返回 false（Waves 会把抛异常的提供者永久摘掉） |
| ③ | 跟 Waves 自己的重建节奏 | `Dirty` / `fieldVersion != ShoreField.VersionOf` 才 `Regenerate()`，每帧最多 3 个 section（照抄 Waves 的 `TakeRebuild()` 节流）；glow 子网格的 `disabled` 按 `WaveMaterials.Glowing` 同步 |

改动落点（完整 patch 清单）：

| 目标 | 方式 | 文件 |
|---|---|---|
| `RimExodus.SeamlessTileRenderer.CollectNeighborLayers(Map, IntVec3, Vector3, CellRect)` | Postfix（private 方法） | `Source/WaveLayerBridge.cs` |
| `WavesApi.AddShoreBeyondMap` | 运行期注册提供者 | `Source/ShoreBeyond.cs` |
| `SectionLayer_Waves.regenerate` / `fieldVersion` / `glow` | 反射（拿不到就降级为不画） | `Source/WaveLayerBridge.cs` |
| `WaveMaterials.FrameUpdate` / `Glowing` | 反射（拿不到就跳过） | `Source/WaveLayerBridge.cs` |

所有反射目标都"找不到就降级、不抛异常"；`CollectNeighborLayers` 的补丁整体 try/catch。

## 三、设置项

| 设置 | 默认 | 说明 |
|---|---|---|
| 绘制邻图波浪（Boundless sea waves） | 开 | 把邻图的 Waves 浪面也画出来 |
| 图外岸线由邻图回答（Shore beyond the map） | 开 | 通过 `WavesApi.AddShoreBeyondMap` 回答图外每一格 |
| 诊断日志（每 300 帧一条） | 关 | `Player.log` 里记录每个邻图收集到的浪面 section 数 |

前两项可单独关闭做 A/B：关掉第一项，外海立刻恢复成"平"的（只留当前图岸边一圈浪）。

## 四、构建与安装

```text
cd src\RimExodusWaves\Source
dotnet build RimExodusWaves.csproj -c Release -p:NuGetAudit=false
```

csproj 默认引用（可 `-p:` 覆盖）：

| 项 | 默认路径 |
|---|---|
| 游戏 | `D:\program\steam\steamapps\common\RimWorld` |
| Harmony | `…\workshop\content\294100\2009463077\1.7\Assemblies\0Harmony.dll` |
| RimExodus | `…\workshop\content\294100\3790423611\1.7\Assemblies\RimExodus.dll` |
| Waves | `…\workshop\content\294100\3831078430\1.7\Assemblies\RimWorldWaves.dll` |

装机 = `About/` + `LoadFolders.xml` + `Languages/` + `LICENSE` + `1.7/Assemblies/RimExodusWaves.dll`
放进 `RimWorld\Mods\RimExodusWaves`（`Source/`、`docs/` 不需要随包分发）。

## 五、验收（Anode 座位实机，2026-11-30）

- 存档：`无名安息处1`（当前图 300×300，视角在海面）；同一视角、暂停、同缩放做 A/B。
- 关「绘制邻图波浪」：整片外海是平的，只有当前图岸边一圈浪。
- 开：同一片海面铺满 Waves 的浪线/泡沫，一直铺到屏幕边缘；接缝处没有硬切边。
- 量化：`diff>8` 的像素占 **44.2%**，水区上方四块 70–90%。
- 游戏内 mod 列表与设置页确认加载；没有 ErrorOnce（Waves 的 `AskShoreBeyond` 会把抛异常的提供者摘掉）。

## 六、已知限制

1. **纹理相位**：Waves 的 UV/噪声全部用每张图自己的局部格坐标（`BodyUv = x/40, z/40`、
   `ShoreUv u=(x*0.8+z*0.6)/54`、`Warped(x,z)` 用局部整数格做 lattice）。大尺度浪线 / 水色连续，
   细碎泡沫纹理在接缝处可能换相。这是 Waves 内部实现；要彻底连续得改它十几个 private UV/噪声函数，
   而且 RimExodus 本身有球面 holonomy（同一套全局坐标不可能让所有接缝同时对齐）。
2. **邻图只画浪面网格**：不生成浪花粒子（spray / fleck）和拍岸声（`ThrowSpray` / `SurfSound` 不跑）。
3. **只在背景合成路径下工作**：若开启 RimExodus 的 `nativeNeighborRendering`，邻图整图绘制，
   Waves 自己会画过去，本包补丁自动闲置（不冲突）。
4. **性能**：邻图浪面随主 mod 的视区裁剪；每帧最多重建 3 个 section。未做帧率对比，若卡先关诊断日志。

---

## English summary

**RimExodus × Waves — the sea, made whole: RimWorld: Waves' surf runs on across RimExodus's map borders.**

RimExodus (Seamless World) stitches adjacent tile maps into one continuous world, but RimWorld: Waves
draws its surf only on the current map: its wave layer (`SectionLayer_Waves`) is missing from RimExodus's
neighbour-composite whitelist, so the sea beyond the map border is flat and the border itself is a hard
cut. Waves also treats everything outside the map as dry land, so its shore distance field collapses at
the edge.

This pack makes Waves see the whole sea as one body, without touching either mod. It uses only its own
Harmony postfix and the official Waves API (`WavesApi`, API 4):

- **Neighbour surf**: the neighbours' `SectionLayer_Waves` is added to RimExodus's own neighbour composite,
  with the same transform and the same render-queue sort, so waves run onto the neighbouring maps and meet
  the current map's waves at the seam.
- **Shore beyond the map**: a `WavesApi.AddShoreBeyondMap` provider maps every off-map cell back to the
  neighbouring map that really covers it (through RimExodus's neighbour offset) and answers from that map's
  own shore field: distance, strength, reach, cover, frozen, blocked, clearance.
- **Rebuild rhythm**: the neighbour surf follows Waves' own rebuild rhythm (Dirty / fieldVersion / at most
  3 sections per frame); glow submeshes follow `WaveMaterials.Glowing`.

Settings: draw neighbour waves, shore beyond the map, debug log. All on by default (log off); each can be
turned off for A/B.

Known limits: wave texture noise and UVs use each map's local cell coordinates, so broad crests and water
colour run on but fine foam patterns may shift phase at a seam; neighbouring maps get the wave mesh only
(no spray flecks or surf sound); the pack idles when RimExodus's native neighbour rendering is enabled,
because Waves then draws those maps by itself. Every reflection target degrades safely when it cannot be
found.

---

## License

MIT — see [LICENSE](LICENSE). You may copy, modify and redistribute this code; keep the copyright notice.
