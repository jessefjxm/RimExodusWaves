#if RIMEXODUS_DEV_PROBES
using HarmonyLib;
using Verse;

namespace RimExodusWaves
{
    /// <summary>dev-only：每秒把 PerfProbe 的累计值刷到文件（探针未开启时 Flush 内部立即返回）。</summary>
    [HarmonyPatch(typeof(Root), nameof(Root.Update))]
    internal static class Patch_Root_Update_PerfFlush
    {
        private static void Postfix() => PerfProbe.Flush("root");
    }
}
#endif
