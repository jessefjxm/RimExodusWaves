#if RIMEXODUS_DEV_PROBES
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// bug231（task-43）dev-only 运行时探针：证明 QwFrostGlobal 的邻图霜真实绘制、per-map 状态隔离、
    /// host 状态/FrostShare 不被邻图覆盖、世界 patch/雪在邻图/宿主一致。
    ///
    /// 门控：%TEMP%\rex-qw-frost-probe 存在时写 %TEMP%\rex-qw-frost-probe.txt（30 帧节流检查；文件句柄
    /// 只在门控开时存在；门控移除后 flush+关闭，恢复后重新截断写）。只编进 -p:DevProbes=true 构建；
    /// Release 无此类/字符串/IO；无门控时不写文件。
    ///
    /// 行格式（空格分隔 key=value）：
    ///   F frame= native= active= hostUid= stateCount= curState= snowBound= status=
    ///   L frame= map= role=host|neighbor|unknown call=pass|frost|skip|off|legacy host= plan= scope=
    ///   N frame= map= host= result=draw|skip:&lt;reason&gt; view=x,z,w,h envTemp= envHour= envSource= effectiveTemp= frostFactor= stateUid= stateMap= calls= drawFrostCalls=
    ///   D frame= phase=prefix|prefix-inactive|finalizer|finalizer-inactive|prefix-failed map= role= host=
    ///           stateBefore= stateAfter= stateNow= stateCount= swapped= slots= frostShare= frostBlocks= envTemp= envHour= envSource= effectiveTemp= frostFactor=
    ///   S frame= event=create|remove|clear|initfail map= state= count= cur= detail=
    ///   P frame= neighbor= host= nCell=x,z hCell=x,z world=wx,wz pN= pH= match= snowN= snowH= snowSame=
    /// 行数：F 最多 500 行；事件行持续写直到 MaxBytes=8MB（到达后写 # cap 并停）。
    ///
    /// 调用点（均在 #if RIMEXODUS_DEV_PROBES 内；Release 零改动/零调用）：
    ///   QwNativeFix.LandscapePrefix → Landscape(...)
    ///   QwFrostGlobal.DrawFrostForMap → Neighbor(...)
    ///   QwFrostGlobal.DrawFrostPrefix/Finalizer → Draw(...)
    ///   QwFrostGlobal.GetOrCreateState/RemoveState/ClearAllStates → State(...)
    /// </summary>
    internal static class QwFrostRuntimeProbe
    {
        private const string GateName = "rex-qw-frost-probe";
        private const string OutName = "rex-qw-frost-probe.txt";
        private const int GateCheckFrames = 30;
        private const int FlushFrames = 5;
        private const int MaxFrameLines = 500;
        private const int SampleFrames = 60;
        private const long MaxBytes = 8L * 1024L * 1024L;

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static readonly StringBuilder line = new StringBuilder(256);
        private static readonly Dictionary<int, int> nCalls = new Dictionary<int, int>();
        private static readonly Dictionary<int, int> nDraws = new Dictionary<int, int>();
        private static readonly Dictionary<int, int> lastSampleFrame = new Dictionary<int, int>();

        private static bool gatePresent;
        private static bool capped;
        private static int lastSeenFrame = -1;
        private static int lastGateCheckFrame = -99999;
        private static int lastFlushFrame = -99999;
        private static int lastFrameWritten = -1;
        private static int frameLineCount;
        private static long bytes;
        private static FileStream stream;
        private static StreamWriter writer;

        // QW 反射字段（读 FrostShare/frostBlocks/Env.temp/hour；QW 缺失时安全为空）。
        private static bool qwBindTried;
        private static FieldInfo frostShareField;
        private static FieldInfo frostBlocksField;
        private static FieldInfo envTempField;
        private static FieldInfo envHourField;

        // DrawFrost 当前调用的 context（prefix 设置，finalizer 使用）。
        private static Map lastPrefixMap;
        private static bool lastPrefixActive;

        private static string GatePath => Path.Combine(Path.GetTempPath(), GateName);
        private static string OutPath => Path.Combine(Path.GetTempPath(), OutName);

        private static void BindQW()
        {
            if (qwBindTried) return;
            qwBindTried = true;
            try
            {
                var landscape = AccessTools.TypeByName("QuietWonders.QWLandscape");
                if (landscape != null)
                {
                    frostShareField = landscape.GetField("FrostShare", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    frostBlocksField = landscape.GetField("frostBlocks", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                }
                var effects = AccessTools.TypeByName("QuietWonders.QWEffects");
                var envType = effects?.GetNestedType("Env", BindingFlags.Public | BindingFlags.NonPublic);
                if (envType != null)
                {
                    envTempField = envType.GetField("temp", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    envHourField = envType.GetField("hour", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                }
            }
            catch { }
        }

        private static float ReadFrostShare()
        {
            BindQW();
            try { return frostShareField != null ? (float)frostShareField.GetValue(null) : float.NaN; }
            catch { return float.NaN; }
        }

        private static int ReadFrostBlocks()
        {
            BindQW();
            try
            {
                var arr = frostBlocksField?.GetValue(null) as Array;
                return arr != null ? arr.Length : -1;
            }
            catch { return -1; }
        }

        private static float ReadEnvFloat(object env, FieldInfo field)
        {
            try
            {
                if (env == null || field == null) return float.NaN;
                return (float)field.GetValue(env);
            }
            catch { return float.NaN; }
        }

        private static string Num(float value)
        {
            return float.IsNaN(value) ? "?" : value.ToString("0.###", Inv);
        }

        private static string Uid(Map map)
        {
            try { return map == null ? "-1" : map.uniqueID.ToString(Inv); }
            catch { return "-1"; }
        }

        private static string Bool(bool value) => value ? "1" : "0";

        private static bool Ensure()
        {
            var frame = Time.frameCount;
            if (frame != lastSeenFrame)
            {
                lastSeenFrame = frame;
                if (lastGateCheckFrame < 0 || frame - lastGateCheckFrame >= GateCheckFrames)
                {
                    lastGateCheckFrame = frame;
                    var now = false;
                    try { now = File.Exists(GatePath); }
                    catch { now = false; }
                    if (now != gatePresent)
                    {
                        if (now)
                        {
                            if (OpenFile()) gatePresent = true;
                        }
                        else
                        {
                            CloseFile();
                            gatePresent = false;
                        }
                    }
                    if (!now && gatePresent)
                    {
                        CloseFile();
                        gatePresent = false;
                    }
                }
                if (gatePresent && !capped && writer != null && frame - lastFlushFrame >= FlushFrames)
                {
                    Flush();
                    lastFlushFrame = frame;
                }
            }
            return gatePresent && !capped && writer != null;
        }

        private static bool OpenFile()
        {
            try
            {
                capped = false;
                bytes = 0;
                frameLineCount = 0;
                lastFrameWritten = -1;
                lastFlushFrame = -99999;
                nCalls.Clear();
                nDraws.Clear();
                lastSampleFrame.Clear();
                lastPrefixMap = null;
                lastPrefixActive = false;
                stream = new FileStream(OutPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
                writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = false };
                writer.WriteLine("# QwFrostRuntimeProbe (DevProbes only) format=1 assembly=" + typeof(QwFrostRuntimeProbe).Assembly.GetName().Version);
                writer.WriteLine("# fields: F frame; L landscape; N neighbor; D drawfrost prefix/finalizer; S state; P world patch/snow");
                writer.WriteLine("# max: F lines=" + MaxFrameLines + " bytes=" + MaxBytes + " sample every " + SampleFrames + " frames");
                writer.Flush();
                return true;
            }
            catch
            {
                try { writer?.Dispose(); } catch { }
                try { stream?.Dispose(); } catch { }
                writer = null;
                stream = null;
                return false;
            }
        }

        private static void CloseFile()
        {
            try { writer?.Flush(); } catch { }
            try { writer?.Dispose(); } catch { }
            try { stream?.Dispose(); } catch { }
            writer = null;
            stream = null;
            capped = false;
        }

        private static void Flush()
        {
            try { writer?.Flush(); } catch { }
        }

        private static void Emit()
        {
            if (!gatePresent || capped || writer == null) return;
            try
            {
                var text = line.ToString();
                writer.WriteLine(text);
                bytes += text.Length + 1;
                if (bytes >= MaxBytes)
                {
                    writer.WriteLine("# cap reached bytes=" + bytes.ToString(Inv));
                    writer.Flush();
                    writer.Dispose();
                    writer = null;
                    try { stream?.Dispose(); } catch { }
                    stream = null;
                    capped = true;
                }
            }
            catch
            {
                CloseFile();
                gatePresent = false;
            }
        }

        private static void WriteFrameIfNeeded(int frame)
        {
            if (frame == lastFrameWritten || frameLineCount >= MaxFrameLines) return;
            lastFrameWritten = frame;
            frameLineCount++;
            line.Clear();
            line.Append("F frame=").Append(frame.ToString(Inv));
            line.Append(" native=").Append(Bool(QwFrostGlobal.ProbeNativeActive));
            line.Append(" active=").Append(Bool(QwFrostGlobal.ProbeActive));
            line.Append(" hostUid=").Append(Uid(QwFrostGlobal.ProbeFrameHost()));
            line.Append(" stateCount=").Append(QwFrostGlobal.ProbeStateCountNow.ToString(Inv));
            line.Append(" curState=").Append(QwFrostGlobal.ProbeCurrentStateId.ToString(Inv));
            line.Append(" snowBound=").Append(Bool(QwFrostGlobal.ProbeSnowBound));
            line.Append(" status=").Append(QwFrostGlobal.ProbeStatus ?? "?");
            Emit();
        }

        internal static void Landscape(Map map, string role, string call, Map host, Map plan, bool inScope)
        {
            try
            {
                if (!Ensure()) return;
                var frame = Time.frameCount;
                WriteFrameIfNeeded(frame);
                line.Clear();
                line.Append("L frame=").Append(frame.ToString(Inv));
                line.Append(" map=").Append(Uid(map));
                line.Append(" role=").Append(role ?? "?");
                line.Append(" call=").Append(call ?? "?");
                line.Append(" host=").Append(Uid(host));
                line.Append(" plan=").Append(Uid(plan));
                line.Append(" scope=").Append(Bool(inScope));
                Emit();
            }
            catch { }
        }

        internal static void Neighbor(Map map, string result, CellRect view, object env)
        {
            try
            {
                if (!Ensure()) return;
                var frame = Time.frameCount;
                WriteFrameIfNeeded(frame);
                var uid = 0;
                try { uid = map != null ? map.uniqueID : -1; } catch { uid = -1; }
                nCalls.TryGetValue(uid, out var calls);
                calls++;
                nCalls[uid] = calls;
                nDraws.TryGetValue(uid, out var draws);
                var isDraw = result == "draw";
                if (isDraw)
                {
                    draws++;
                    nDraws[uid] = draws;
                }
                var host = map != null ? QwFrostGlobal.ProbeHost(map) : null;
                BindQW();
                // F1：不要在此调用 QWEffects.Read（那是 QW 共享 envCache，会在原 DrawFrost 前覆盖 Env.temp）；
                // 全部从 QwFrostGlobal 的 per-map 状态读取。
                var envTemp = map != null ? QwFrostGlobal.ProbeEnvTempFor(map) : float.NaN;
                if (float.IsNaN(envTemp)) envTemp = ReadEnvFloat(env, envTempField);
                var envHour = map != null ? QwFrostGlobal.ProbeEnvHourFor(map) : float.NaN;
                if (float.IsNaN(envHour)) envHour = ReadEnvFloat(env, envHourField);
                var stateId = map != null ? QwFrostGlobal.ProbeStateIdFor(map) : -1;
                var stateMap = map != null ? QwFrostGlobal.ProbeStateMapUidFor(map) : -1;
                line.Clear();
                line.Append("N frame=").Append(frame.ToString(Inv));
                line.Append(" map=").Append(uid.ToString(Inv));
                line.Append(" host=").Append(Uid(host));
                line.Append(" result=").Append(result ?? "?");
                line.Append(" view=");
                if (isDraw)
                    line.Append(view.minX.ToString(Inv)).Append(',').Append(view.minZ.ToString(Inv)).Append(',')
                        .Append(view.Width.ToString(Inv)).Append(',').Append(view.Height.ToString(Inv));
                else
                    line.Append('-');
                line.Append(" envTemp=").Append(Num(envTemp));
                line.Append(" envHour=").Append(Num(envHour));
                line.Append(" envSource=").Append(map != null ? QwFrostGlobal.ProbeEnvSourceFor(map) : "?");
                line.Append(" effectiveTemp=").Append(Num(map != null ? QwFrostGlobal.ProbeEffectiveTempFor(map) : float.NaN));
                line.Append(" frostFactor=").Append(Num(map != null ? QwFrostGlobal.ProbeFrostFactorFor(map) : float.NaN));
                line.Append(" stateUid=").Append(stateId.ToString(Inv));
                line.Append(" stateMap=").Append(stateMap.ToString(Inv));
                line.Append(" calls=").Append(calls.ToString(Inv));
                line.Append(" drawFrostCalls=").Append(draws.ToString(Inv));
                Emit();
                if (isDraw) SampleSeam(map, host, view, frame);
            }
            catch { }
        }

        internal static void Draw(string phase, Map map, int beforeState, int afterState, bool swapped)
        {
            try
            {
                if (!Ensure()) return;
                var frame = Time.frameCount;
                WriteFrameIfNeeded(frame);
                var isPrefix = phase == "prefix" || phase == "prefix-inactive" || phase == "prefix-failed";
                if (map == null) map = lastPrefixMap;
                else lastPrefixMap = map;
                if (isPrefix) lastPrefixActive = phase == "prefix";
                var finalPhase = phase;
                if (phase == "finalizer" && !lastPrefixActive) finalPhase = "finalizer-inactive";
                var host = map != null ? QwFrostGlobal.ProbeHost(map) : null;
                var role = host == null || map == null ? "?" : (ReferenceEquals(map, host) ? "host" : "neighbor");
                BindQW();
                // F1：禁止在 prefix 内调用 QWEffects.Read（会覆盖共享 envCache.temp）；从 per-map 状态读。
                var envTemp = map != null ? QwFrostGlobal.ProbeEnvTempFor(map) : float.NaN;
                var envHour = map != null ? QwFrostGlobal.ProbeEnvHourFor(map) : float.NaN;
                line.Clear();
                line.Append("D frame=").Append(frame.ToString(Inv));
                line.Append(" phase=").Append(finalPhase ?? "?");
                line.Append(" map=").Append(Uid(map));
                line.Append(" role=").Append(role);
                line.Append(" host=").Append(Uid(host));
                line.Append(" stateBefore=").Append(beforeState.ToString(Inv));
                line.Append(" stateAfter=").Append(afterState.ToString(Inv));
                line.Append(" stateNow=").Append(QwFrostGlobal.ProbeCurrentStateId.ToString(Inv));
                line.Append(" stateCount=").Append(QwFrostGlobal.ProbeStateCountNow.ToString(Inv));
                line.Append(" swapped=").Append(Bool(swapped));
                line.Append(" slots=").Append(QwFrostGlobal.ProbeSlotCount.ToString(Inv));
                line.Append(" frostShare=").Append(Num(ReadFrostShare()));
                line.Append(" frostBlocks=").Append(ReadFrostBlocks().ToString(Inv));
                line.Append(" envTemp=").Append(Num(envTemp));
                line.Append(" envHour=").Append(Num(envHour));
                line.Append(" envSource=").Append(map != null ? QwFrostGlobal.ProbeEnvSourceFor(map) : "?");
                line.Append(" effectiveTemp=").Append(Num(map != null ? QwFrostGlobal.ProbeEffectiveTempFor(map) : float.NaN));
                line.Append(" frostFactor=").Append(Num(map != null ? QwFrostGlobal.ProbeFrostFactorFor(map) : float.NaN));
                Emit();
                if (phase == "finalizer") lastPrefixMap = null;
            }
            catch { }
        }

        internal static void State(string evt, Map map, int stateId, int count, int cur, string detail)
        {
            try
            {
                if (!Ensure()) return;
                var frame = Time.frameCount;
                WriteFrameIfNeeded(frame);
                line.Clear();
                line.Append("S frame=").Append(frame.ToString(Inv));
                line.Append(" event=").Append(evt ?? "?");
                line.Append(" map=").Append(Uid(map));
                line.Append(" state=").Append(stateId.ToString(Inv));
                line.Append(" count=").Append(count.ToString(Inv));
                line.Append(" cur=").Append(cur.ToString(Inv));
                if (!string.IsNullOrEmpty(detail)) line.Append(" detail=").Append(detail.Replace(' ', '_'));
                Emit();
            }
            catch { }
        }

        private static void SampleSeam(Map neighbor, Map host, CellRect view, int frame)
        {
            try
            {
                if (neighbor == null || host == null || ReferenceEquals(neighbor, host)) return;
                if (view.Width <= 0 || view.Height <= 0) return;
                var uid = neighbor.uniqueID;
                if (lastSampleFrame.TryGetValue(uid, out var last) && frame - last < SampleFrames) return;
                lastSampleFrame[uid] = frame;
                var on = WaveSeamContext.OriginOf(neighbor);
                var oh = WaveSeamContext.OriginOf(host);
                if (!on.HasValue || !oh.HasValue) return;
                var oxn = Mathf.RoundToInt(on.Value.x);
                var ozn = Mathf.RoundToInt(on.Value.y);
                var oxh = Mathf.RoundToInt(oh.Value.x);
                var ozh = Mathf.RoundToInt(oh.Value.y);
                var nsx = neighbor.Size.x;
                var nsz = neighbor.Size.z;
                var hsx = host.Size.x;
                var hsz = host.Size.z;
                for (var iz = 0; iz < 5; iz++)
                {
                    var nz = view.minZ + (view.Height - 1) * iz / 4;
                    for (var ix = 0; ix < 5; ix++)
                    {
                        var nx = view.minX + (view.Width - 1) * ix / 4;
                        if (nx < 0 || nz < 0 || nx >= nsx || nz >= nsz) continue;
                        var wx = nx + oxn;
                        var wz = nz + ozn;
                        var hx = wx - oxh;
                        var hz = wz - ozh;
                        if (hx < 0 || hz < 0 || hx >= hsx || hz >= hsz) continue;
                        var nCell = new IntVec3(nx, 0, nz);
                        var hCell = new IntVec3(hx, 0, hz);
                        var pN = QwFrostGlobal.FrostPatch(neighbor, nCell);
                        var pH = QwFrostGlobal.FrostPatch(host, hCell);
                        var sN = QwFrostGlobal.GetFrostSnowDepth(neighbor, nCell);
                        var sH = QwFrostGlobal.GetFrostSnowDepth(host, hCell);
                        line.Clear();
                        line.Append("P frame=").Append(frame.ToString(Inv));
                        line.Append(" neighbor=").Append(uid.ToString(Inv));
                        line.Append(" host=").Append(Uid(host));
                        line.Append(" nCell=").Append(nx.ToString(Inv)).Append(',').Append(nz.ToString(Inv));
                        line.Append(" hCell=").Append(hx.ToString(Inv)).Append(',').Append(hz.ToString(Inv));
                        line.Append(" world=").Append(wx.ToString(Inv)).Append(',').Append(wz.ToString(Inv));
                        line.Append(" pN=").Append(Num(pN));
                        line.Append(" pH=").Append(Num(pH));
                        line.Append(" match=").Append(Bool(Math.Abs(pN - pH) <= 1e-5f));
                        line.Append(" snowN=").Append(Num(sN));
                        line.Append(" snowH=").Append(Num(sH));
                        line.Append(" snowSame=").Append(Bool(Math.Abs(sN - sH) <= 1e-4f));
                        Emit();
                        return;
                    }
                }
            }
            catch { }
        }
    }
}
#endif
