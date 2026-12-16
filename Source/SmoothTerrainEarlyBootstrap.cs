using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// task-26：SmoothTerrain 接缝兼容的早期引导。
    ///
    /// [StaticConstructorOnStartup] 在 mod 构造（WavesCompatMod.HarmonyInstance 已建立）之后、地图加载之前运行；
    /// 这里只尝试安装 SmoothTerrain 的 Regenerate patch，使加载期的 terrain section 直接在 priority 900 prefix 下生成，
    /// 从而正常情况下不需要“首次绑定后再标脏全部 section 重建”（避免 ~8–9s 加载期卡顿）。
    /// 只解析 SmoothTerrain 类型；DA/WR/Fog 仍留在首次 Game.UpdatePlay 的 WeatherCompatBootstrap.TryInitialize 安装。
    /// 若 HarmonyInstance 为空或 SmoothTerrain 类型暂缺，TryInstallEarly 不置 Installed，留给 bootstrap 重试。
    /// </summary>
    [StaticConstructorOnStartup]
    internal static class SmoothTerrainEarlyBootstrap
    {
        static SmoothTerrainEarlyBootstrap()
        {
            try { WeatherCompatBootstrap.TryInstallEarly(); }
            catch { }
        }
    }
}
