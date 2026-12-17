#if RIMEXODUS_DEV_PROBES
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// bug232-weather A2-DA dev-only 探针：
    /// 门控 `%TEMP%\rex-da-weather-blend-probe` → `%TEMP%\rex-da-weather-blend-probe.txt`
    /// （30 帧检查；无门控不创建/不写；只编进 -p:DevProbes=true；Release 无类/字符串）。
    ///
    /// 行：
    ///   F 每帧：gateOff/daMissing/bound/active/hasState/host/participants/target/eased/计数/fallback
    ///   P 参与图 DA state：map/role/weight/state/neighbor/visible/drawn（每图每帧）
    ///   D 每次 DA Draw 的 state swap：before(原 state)/after(blend state)/neighbor/visible/weight
    ///   R Draw 返回后还原：restored/afterRestore/neighbor/visible/weight
    ///   X Resolve 每次 enter/leave 立即写（不按帧去重；seq 配对）：enter=state 换回原；leave=state 换回 blend
    ///   N 直接邻居证据（每 30 帧）：neighbor/visible/projected/eligible/participant/weight/drawn/reason
    ///   K 非参与图 Draw 被跳过（每 30 帧）：role/neighbor/visible/participant=0/reason
    ///   E 生命周期/门控事件
    /// </summary>
    internal static class DaWeatherBlendProbe
    {
        private const string GateName = "rex-da-weather-blend-probe";
        private const string OutName = "rex-da-weather-blend-probe.txt";
        private const int GateCheckFrames = 30;
        private const int FlushFrames = 5;
        private const int OtherMapFrames = 30;
        private const int BufferChars = 65536;
        private const long MaxBytes = 8L * 1024L * 1024L;

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static readonly StringBuilder line = new StringBuilder(512);
        private static readonly StringBuilder buffer = new StringBuilder(BufferChars);
        private static readonly Dictionary<int, int> lastD = new Dictionary<int, int>();
        private static readonly Dictionary<int, int> lastR = new Dictionary<int, int>();
        private static readonly Dictionary<int, int> lastP = new Dictionary<int, int>();
        private static readonly Dictionary<int, int> lastN = new Dictionary<int, int>();
        private static readonly Dictionary<int, int> lastK = new Dictionary<int, int>();
        private static readonly Dictionary<int, int> resolveSeq = new Dictionary<int, int>();

        private static bool gatePresent;
        private static bool capped;
        private static long bytesWritten;
        private static int lastSeenFrame = -1;
        private static int lastGateCheckFrame = -99999;
        private static int lastFlushFrame = -99999;
        private static bool lastGateOff;

        internal static bool Installed { get; private set; }
        internal static bool Enabled => gatePresent && !capped;

        private static string GatePath => Path.Combine(Path.GetTempPath(), GateName);
        private static string OutPath => Path.Combine(Path.GetTempPath(), OutName);

        internal static void Install(Harmony harmony)
        {
            if (Installed) return;
            Installed = true;
            try
            {
                var target = AccessTools.Method(typeof(Game), nameof(Game.UpdatePlay));
                var tick = AccessTools.Method(typeof(DaWeatherBlendProbe), nameof(Tick));
                if (target != null && tick != null)
                    harmony.Patch(target, postfix: new HarmonyMethod(tick));
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] DaWeatherBlendProbe install failed: " + error.Message);
            }
        }

        private static bool Ensure()
        {
            try
            {
                var f = Time.frameCount;
                if (f != lastSeenFrame)
                {
                    lastSeenFrame = f;
                    if (lastGateCheckFrame < 0 || f - lastGateCheckFrame >= GateCheckFrames)
                    {
                        lastGateCheckFrame = f;
                        var now = false;
                        try { now = File.Exists(GatePath); }
                        catch { now = false; }
                        if (now && !gatePresent)
                        {
                            if (StartFile()) gatePresent = true;
                        }
                        else if (!now && gatePresent)
                        {
                            Flush();
                            gatePresent = false;
                        }
                    }
                    if (gatePresent && !capped && f - lastFlushFrame >= FlushFrames)
                    {
                        Flush();
                        lastFlushFrame = f;
                    }
                }
            }
            catch { }
            return gatePresent && !capped;
        }

        private static bool StartFile()
        {
            try
            {
                capped = false;
                buffer.Clear();
                bytesWritten = 0;
                lastFlushFrame = -99999;
                lastD.Clear();
                lastR.Clear();
                lastP.Clear();
                lastN.Clear();
                lastK.Clear();
                resolveSeq.Clear();
                lastGateOff = false;
                var header = "# DaWeatherBlendProbe (DevProbes only) format=1 assembly="
                    + typeof(DaWeatherBlendProbe).Assembly.GetName().Version + "\n"
                    + "# F frame/state; P participant; D swap; R restore; X Resolve enter/leave; N neighbor; K skipped; E events\n"
                    + "# state=cloud/dark/haze/tint/precip; role=host|participant|other; X phase=orig|blend; gate=rex-da-weather-blend-off\n";
                File.WriteAllText(OutPath, header, new UTF8Encoding(false));
                bytesWritten = header.Length;
                return true;
            }
            catch { return false; }
        }

        private static void Flush()
        {
            if (buffer.Length == 0) return;
            try
            {
                bytesWritten += buffer.Length;
                File.AppendAllText(OutPath, buffer.ToString(), new UTF8Encoding(false));
                buffer.Clear();
            }
            catch { buffer.Clear(); }
        }

        private static void Emit()
        {
            if (!gatePresent || capped) return;
            try
            {
                var text = line.ToString();
                buffer.Append(text).Append('\n');
                if (buffer.Length >= BufferChars) Flush();
                if (bytesWritten + buffer.Length >= MaxBytes)
                {
                    buffer.Append("# cap reached\n");
                    Flush();
                    capped = true;
                }
            }
            catch { buffer.Clear(); gatePresent = false; }
        }

        private static bool ShouldLog(Dictionary<int, int> dict, Map map)
        {
            if (map == null) return false;
            var f = Time.frameCount;
            var uid = map.uniqueID;
            var isHostPart = false;
            try { isHostPart = DaWeatherBlend.DebugRoleOf(map) != "other"; }
            catch { }
            var last = dict.TryGetValue(uid, out var v) ? v : -99999;
            if (isHostPart)
            {
                if (last == f) return false;
            }
            else if (f - last < OtherMapFrames) return false;
            dict[uid] = f;
            return true;
        }

        private static void WriteFrame(int f)
        {
            try
            {
                line.Clear();
                line.Append("F frame=").Append(f.ToString(Inv));
                line.Append(" gateOff=").Append(B(DaWeatherBlend.DebugGateOff));
                line.Append(" daMissing=").Append(B(!DaWeatherBlend.DebugDaTypeExists));
                line.Append(" bound=").Append(B(DaWeatherBlend.DebugBound));
                line.Append(" installed=").Append(B(DaWeatherBlend.DebugInstalled));
                line.Append(" native=").Append(B(DaWeatherBlend.DebugNative));
                line.Append(" borderless=").Append(B(DaWeatherBlend.DebugBorderless));
                line.Append(" eh=").Append(B(DaWeatherBlend.DebugEh));
                line.Append(" active=").Append(B(DaWeatherBlend.DebugFrameActive));
                line.Append(" hasState=").Append(B(DaWeatherBlend.DebugHasState));
                line.Append(" host=").Append(DaWeatherBlend.DebugHostUid.ToString(Inv));
                line.Append(" parts=").Append(DaWeatherBlend.DebugParticipantCount.ToString(Inv));
                line.Append(" participants=").Append(DaWeatherBlend.DebugParticipants());
                line.Append(" fallback=").Append(B(DaWeatherBlend.DebugFallbackFocus));
                line.Append(" target=").Append(DaWeatherBlend.DebugTargetSummary());
                line.Append(" eased=").Append(DaWeatherBlend.DebugEasedSummary());
                line.Append(" swaps=").Append(DaWeatherBlend.DebugSwaps.ToString(Inv));
                line.Append(" restores=").Append(DaWeatherBlend.DebugRestores.ToString(Inv));
                line.Append(" mismatches=").Append(DaWeatherBlend.DebugMismatches.ToString(Inv));
                line.Append(" resolves=").Append(DaWeatherBlend.DebugResolveSwaps.ToString(Inv));
                line.Append(" resolveLeaves=").Append(DaWeatherBlend.DebugResolveLeaves.ToString(Inv));
                line.Append(" snaps=").Append(DaWeatherBlend.DebugSnaps.ToString(Inv));
                line.Append(" activeSwap=").Append(B(DaWeatherBlend.DebugActiveSwap));
                Emit();
            }
            catch { }
        }

        private static void WriteParticipants(int f)
        {
            try
            {
                var host = DaWeatherBlend.DebugHostMapForProbe();
                // 通过 product debug 的 participant 列表读取（avoid allocation in product? probe can allocate）。
                var count = DaWeatherBlend.DebugParticipantCount;
                for (var i = 0; i < count; i++)
                {
                    var map = DaWeatherBlend.DebugParticipantMap(i);
                    var weight = DaWeatherBlend.DebugParticipantWeight(i);
                    if (map == null) continue;
                    if (!ShouldLog(lastP, map)) continue;
                    line.Clear();
                    line.Append("P frame=").Append(f.ToString(Inv));
                    line.Append(" map=").Append(map.uniqueID.ToString(Inv));
                    line.Append(" role=").Append(DaWeatherBlend.DebugRoleOf(map));
                    line.Append(" weight=").Append(weight.ToString("0.###", Inv));
                    line.Append(" state=").Append(DaWeatherBlend.DebugStateOfMap(map));
                    line.Append(" neighbor=").Append(B(DaWeatherBlend.DebugDirectOf(map)));
                    line.Append(" visible=").Append(B(DaWeatherBlend.DebugVisibleOf(map)));
                    line.Append(" drawn=").Append(B(DaWeatherBlend.DebugDrawnThisFrame(map)));
                    Emit();
                }
            }
            catch { }
        }

        internal static void Tick()
        {
            try
            {
                if (!Ensure()) return;
                var f = Time.frameCount;
                DaWeatherBlend.DebugRefreshGate();
                var gateOff = DaWeatherBlend.DebugGateOff;
                if (gateOff != lastGateOff)
                {
                    lastGateOff = gateOff;
                    emitEvent(f, "gate", gateOff ? "off" : "on");
                }
                WriteFrame(f);
                if (DaWeatherBlend.DebugFrameActive)
                {
                    WriteParticipants(f);
                    WriteNeighbors(f);
                }
            }
            catch { }
        }

        private static void WriteNeighbors(int f)
        {
            try
            {
                var count = DaWeatherBlend.DebugNeighborCount;
                for (var i = 0; i < count; i++)
                {
                    var map = DaWeatherBlend.DebugNeighborMap(i);
                    if (map == null) continue;
                    var uid = map.uniqueID;
                    var last = lastN.TryGetValue(uid, out var v) ? v : -99999;
                    if (f - last < OtherMapFrames) continue;
                    lastN[uid] = f;
                    line.Clear();
                    line.Append("N frame=").Append(f.ToString(Inv));
                    line.Append(" map=").Append(uid.ToString(Inv));
                    line.Append(" neighbor=1");
                    line.Append(" visible=").Append(B(DaWeatherBlend.DebugNeighborVisible(i)));
                    line.Append(" projected=").Append(B(DaWeatherBlend.DebugNeighborProjected(i)));
                    line.Append(" eligible=").Append(B(DaWeatherBlend.DebugNeighborEligible(i)));
                    line.Append(" participant=").Append(B(DaWeatherBlend.DebugNeighborParticipant(i)));
                    line.Append(" weight=").Append(DaWeatherBlend.DebugNeighborWeight(i).ToString("0.###", Inv));
                    line.Append(" drawn=").Append(B(DaWeatherBlend.DebugDrawnThisFrame(map)));
                    line.Append(" reason=").Append(DaWeatherBlend.DebugNeighborReasonName(i));
                    Emit();
                }
            }
            catch { }
        }

        internal static void OnSwap(object comp, Map map, object origState)
        {
            try
            {
                if (!Ensure() || map == null) return;
                if (!ShouldLog(lastD, map)) return;
                var f = Time.frameCount;
                line.Clear();
                line.Append("D frame=").Append(f.ToString(Inv));
                line.Append(" map=").Append(map.uniqueID.ToString(Inv));
                line.Append(" role=").Append(DaWeatherBlend.DebugRoleOf(map));
                line.Append(" before=").Append(DaWeatherBlend.DebugSnapshotState(origState));
                line.Append(" after=").Append(DaWeatherBlend.DebugSnapshotState(DaWeatherBlend.DebugCurrentState(comp)));
                line.Append(" neighbor=").Append(B(DaWeatherBlend.DebugDirectOf(map)));
                line.Append(" visible=").Append(B(DaWeatherBlend.DebugVisibleOf(map)));
                line.Append(" weight=").Append(DaWeatherBlend.DebugWeightOf(map).ToString("0.###", Inv));
                Emit();
            }
            catch { }
        }

        internal static void OnRestore(object comp, Map map, bool restored)
        {
            try
            {
                if (!Ensure()) return;
                if (map == null) return;
                if (!ShouldLog(lastR, map)) return;
                var f = Time.frameCount;
                line.Clear();
                line.Append("R frame=").Append(f.ToString(Inv));
                line.Append(" map=").Append(map.uniqueID.ToString(Inv));
                line.Append(" role=").Append(DaWeatherBlend.DebugRoleOf(map));
                line.Append(" restored=").Append(B(restored));
                line.Append(" afterRestore=").Append(DaWeatherBlend.DebugSnapshotState(DaWeatherBlend.DebugCurrentState(comp)));
                line.Append(" neighbor=").Append(B(DaWeatherBlend.DebugDirectOf(map)));
                line.Append(" visible=").Append(B(DaWeatherBlend.DebugVisibleOf(map)));
                line.Append(" weight=").Append(DaWeatherBlend.DebugWeightOf(map).ToString("0.###", Inv));
                Emit();
            }
            catch { }
        }

        internal static void OnResolve(object comp, Map map, bool entering)
        {
            try
            {
                if (!Ensure() || map == null) return;
                var f = Time.frameCount;
                var uid = map.uniqueID;
                resolveSeq.TryGetValue(uid, out var seq);
                if (entering)
                {
                    seq++;
                    resolveSeq[uid] = seq;
                }
                line.Clear();
                line.Append("X seq=").Append(seq.ToString(Inv));
                line.Append(" frame=").Append(f.ToString(Inv));
                line.Append(" map=").Append(uid.ToString(Inv));
                line.Append(" role=").Append(DaWeatherBlend.DebugRoleOf(map));
                line.Append(" neighbor=").Append(B(DaWeatherBlend.DebugDirectOf(map)));
                line.Append(" visible=").Append(B(DaWeatherBlend.DebugVisibleOf(map)));
                line.Append(" weight=").Append(DaWeatherBlend.DebugWeightOf(map).ToString("0.###", Inv));
                line.Append(" resolve=").Append(entering ? "enter" : "leave");
                line.Append(" phase=").Append(entering ? "orig" : "blend");
                line.Append(" state=").Append(DaWeatherBlend.DebugSnapshotState(DaWeatherBlend.DebugCurrentState(comp)));
                Emit();
            }
            catch { }
        }

        internal static void OnSkip(object comp, Map map)
        {
            try
            {
                if (!Ensure() || map == null) return;
                if (!ShouldLog(lastK, map)) return;
                var f = Time.frameCount;
                DaWeatherBlend.DebugNeighborInfo(map, out var direct, out var visible, out var reason);
                line.Clear();
                line.Append("K frame=").Append(f.ToString(Inv));
                line.Append(" map=").Append(map.uniqueID.ToString(Inv));
                line.Append(" role=").Append(DaWeatherBlend.DebugRoleOf(map));
                line.Append(" neighbor=").Append(B(direct));
                line.Append(" visible=").Append(B(visible));
                line.Append(" participant=0");
                line.Append(" reason=skip-not-participant");
                line.Append(" neighborReason=").Append(DaWeatherBlend.DebugReasonName(reason));
                line.Append(" weight=0.000");
                Emit();
            }
            catch { }
        }

        internal static void OnReset(string reason)
        {
            try
            {
                if (!Ensure()) return;
                emitEvent(Time.frameCount, "reset", reason);
            }
            catch { }
        }

        internal static void OnBind(string status)
        {
            try
            {
                if (!Ensure()) return;
                emitEvent(Time.frameCount, "bind", status);
            }
            catch { }
        }

        private static void emitEvent(int f, string kind, string detail)
        {
            line.Clear();
            line.Append("E frame=").Append(f.ToString(Inv));
            line.Append(" event=").Append(kind);
            line.Append(" detail=").Append(detail);
            Emit();
        }

        private static string B(bool v) => v ? "1" : "0";
    }
}
#endif
