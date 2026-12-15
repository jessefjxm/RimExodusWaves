#if RIMEXODUS_DEV_PROBES
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimExodus.Maps;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// dev-only DA 云影探针：%TEMP%\rex-da-cloud-probe 存在时写 %TEMP%\rex-da-cloud-probe.txt。
    /// 记录每帧每图 Draw/Prepare/Unpublish/DrawQuad/MapUpdate/WeatherManager.DrawAllWeather 计数，
    /// 以及 inScope / scopeMap / host / plan offset / TileOrigin / cover / darkness / wind / RT 尺寸 /
    /// 字段 rect / 原 DA 缓存键 WouldBlit 等；配合 %TEMP%\rex-da-cloud-local 分支 A/B 判定坐标语义。
    /// 只编进 -p:DevProbes=true 的构建；门控不存在时零文件写入。
    /// </summary>
    internal static class DaCloudProbe
    {
        private const string GateName = "rex-da-cloud-probe";
        private const string OutName = "rex-da-cloud-probe.txt";
        private const int GateCheckFrames = 30;
        private const int FlushFrames = 30;
        private const long MaxBytes = 4L * 1024L * 1024L;

        private sealed class MapStat
        {
            public int id;
            public int draw, drawManaged, drawUnmanaged, drawDuplicate;
            public int prepare, prepareOk, unpublish, shadowQuad, otherQuad;
            public int weatherDraw, mapUpdate, ap5Draw;
            public bool inScope;
            public float cover, darkness;
            public Vector2 wind;
            public float windAngle;
            public string prepareDetail = "";
            public string quadDetail = "";
            public string scopeDetail = "";
        }

        private static bool installed;
        internal static bool Installed => installed;
        private static bool gatePresent;
        private static int lastGateFrame = -99999;
        private static int lastFlushFrame = -99999;
        private static string headerLine;
        private static readonly StringBuilder buffer = new StringBuilder();
        private static readonly List<MapStat> stats = new List<MapStat>();
        private static int curFrame = -1;
        private static int curHostId = -1;
        private static int curScopeId = -1;
        private static int curDrawAllWeather;
        private static int curMapUpdate;

        // DA / 组件反射缓存
        private static Type compType;
        private static Type fieldType;
        private static FieldInfo windField, windAngleField, lastResolveFrameField;
        private static FieldInfo keyMapIdField, keyTField, keyWindField, keyScaleField, keyRectField, rtField, publishedField;

        private static string GatePath => Path.Combine(Path.GetTempPath(), GateName);
        private static string OutPath => Path.Combine(Path.GetTempPath(), OutName);

        internal static void Install(Harmony harmony)
        {
            if (installed) return;
            installed = true;
            try
            {
                compType = AccessTools.TypeByName("DynamicAtmosphere.MapComponent_Atmosphere");
                fieldType = AccessTools.TypeByName("DynamicAtmosphere.DA_MapCloudField");
                if (compType != null)
                {
                    windField = compType.GetField("wind", BindingFlags.Instance | BindingFlags.NonPublic);
                    windAngleField = compType.GetField("windAngle", BindingFlags.Instance | BindingFlags.NonPublic);
                    lastResolveFrameField = compType.GetField("lastResolveFrame", BindingFlags.Instance | BindingFlags.NonPublic);
                }
                if (fieldType != null)
                {
                    const BindingFlags sf = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
                    keyMapIdField = fieldType.GetField("keyMapId", sf);
                    keyTField = fieldType.GetField("keyT", sf);
                    keyWindField = fieldType.GetField("keyWind", sf);
                    keyScaleField = fieldType.GetField("keyScale", sf);
                    keyRectField = fieldType.GetField("keyRect", sf);
                    rtField = fieldType.GetField("rt", sf);
                    publishedField = fieldType.GetField("published", sf);
                }

                TryPatch(harmony, AccessTools.Method(typeof(WeatherManager), nameof(WeatherManager.DrawAllWeather)),
                    "WeatherManager.DrawAllWeather", postfix: nameof(DrawAllWeatherPostfix));
                TryPatch(harmony, AccessTools.Method(typeof(Map), nameof(Map.MapUpdate)),
                    "Map.MapUpdate", postfix: nameof(MapUpdatePostfix));
                CheckGate(Time.frameCount, true);
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] DaCloudProbe install failed: " + error.Message);
            }
        }

        private static void TryPatch(Harmony harmony, MethodBase target, string label, string postfix = null)
        {
            try
            {
                if (target == null) return;
                HarmonyMethod post = null;
                if (postfix != null)
                {
                    var mi = AccessTools.Method(typeof(DaCloudProbe), postfix);
                    if (mi != null) post = new HarmonyMethod(mi);
                }
                if (post != null) harmony.Patch(target, postfix: post);
            }
            catch (Exception error)
            {
                Log.Warning("[RimExodus.Compat] DaCloudProbe patch " + label + " failed: " + error.Message);
            }
        }

        private static void CheckGate(int frame, bool force = false)
        {
            if (!force && lastGateFrame >= 0 && frame - lastGateFrame < GateCheckFrames) return;
            lastGateFrame = frame;
            var present = false;
            try { present = File.Exists(GatePath); }
            catch { present = false; }
            gatePresent = present;
            if (!present)
            {
                buffer.Clear();
                headerLine = null;
                return;
            }
            if (headerLine == null)
            {
                headerLine = BuildHeader(frame);
                AppendLine(headerLine);
                Flush(true);
            }
        }

        private static string BuildHeader(int frame)
        {
            var sb = new StringBuilder();
            sb.Append("# DaCloudProbe frame=").Append(frame);
            sb.Append(" daType=").Append(DaCloudCompat.DaTypeExists);
            sb.Append(" bound=").Append(DaCloudCompat.Bound);
            sb.Append(" wrType=").Append(DaCloudCompat.WrTypeExists);
            sb.Append(" gate=").Append(DaCloudCompat.GateOff ? "off" : DaCloudCompat.GateOn ? "on" : "setting");
            sb.Append(" local=").Append(DaCloudCompat.UseLocalCoords);
            sb.Append(" enabled=").Append(DaCloudCompat.Enabled);
            sb.Append(" shadowShader=").Append(DaCloudCompat.MapCloudShadowShader() != null);
            sb.Append(" fieldShader=").Append(DaCloudCompat.MapCloudFieldShader() != null);
            sb.Append(" mapBundle=").Append(DaCloudCompat.MapBundleLoaded());
            sb.Append(" set(enabled=").Append(DaCloudCompat.SettingsEnabled)
              .Append(",mapEffects=").Append(DaCloudCompat.SettingsMapEffects)
              .Append(",mapCloudShadows=").Append(DaCloudCompat.GetMapCloudShadows())
              .Append(",mapFieldTexture=").Append(DaCloudCompat.SettingsMapFieldTexture)
              .Append(",mapPrecip=").Append(DaCloudCompat.IsMapPrecipitation)
              .Append(",mapHaze=").Append(DaCloudCompat.IsMapHaze)
              .Append(",mapEvents=").Append(DaCloudCompat.IsMapEvents).Append(')');
            return sb.ToString();
        }

        private static void ScopeInfo(out int scopeId, out int hostId, out float offX, out float offZ)
        {
            scopeId = -1;
            hostId = -1;
            offX = 0f;
            offZ = 0f;
            try
            {
                var plan = MapRenderPlan.CurrentNativeView;
                if (plan != null)
                {
                    scopeId = plan.Source != null ? plan.Source.uniqueID : -1;
                    var m = plan.Transform.Matrix;
                    offX = m.m03;
                    offZ = m.m23;
                }
                var host = MapRuntime.Current?.Rendering?.FrameHost;
                if (host != null) hostId = host.uniqueID;
            }
            catch { }
        }

        internal static void BeginFrame()
        {
            if (installed) Stamp();
        }

        private static void Stamp()
        {
            var frame = Time.frameCount;
            if (frame == curFrame) return;
            if (curFrame >= 0) FlushSummary();
            curFrame = frame;
            stats.Clear();
            curDrawAllWeather = 0;
            curMapUpdate = 0;
            curHostId = -1;
            curScopeId = -1;
            CheckGate(frame);
        }

        private static MapStat Stat(int id)
        {
            for (var i = 0; i < stats.Count; i++)
                if (stats[i].id == id) return stats[i];
            var s = new MapStat { id = id };
            stats.Add(s);
            return s;
        }

        private static void ReadComp(object comp, MapStat s)
        {
            if (comp == null) return;
            try
            {
                if (windField != null) s.wind = (Vector2)windField.GetValue(comp);
                if (windAngleField != null) s.windAngle = (float)windAngleField.GetValue(comp);
            }
            catch { }
            try { DaCloudCompat.ReadCloudState(comp, out s.cover, out s.darkness); }
            catch { }
        }

        private static Vector2 OriginOf(Map map)
        {
            try { return GlobalCloudField.RoundVec(WaveSeamContext.OriginOf(map) ?? Vector2.zero); }
            catch { return Vector2.zero; }
        }

        internal static void OnDrawManaged(object comp, Map map, bool inScope)
        {
            if (!installed || map == null) return;
            try
            {
                Stamp();
                ScopeInfo(out curScopeId, out curHostId, out var ox, out var oz);
                var s = Stat(map.uniqueID);
                s.draw++;
                s.drawManaged++;
                s.inScope = inScope;
                ReadComp(comp, s);
                var o = OriginOf(map);
                s.scopeDetail = "scope=" + curScopeId + ",host=" + curHostId + ",ow=" + F(o.x) + "/" + F(o.y)
                    + ",off=" + F(ox) + "/" + F(oz);
            }
            catch { }
        }

        internal static void OnDrawUnmanaged(object comp, Map map, bool inScope)
        {
            if (!installed || map == null) return;
            try
            {
                Stamp();
                ScopeInfo(out curScopeId, out curHostId, out var ox, out var oz);
                var s = Stat(map.uniqueID);
                s.draw++;
                s.drawUnmanaged++;
                s.inScope = inScope;
                ReadComp(comp, s);
                s.scopeDetail = "scope=" + curScopeId + ",host=" + curHostId + ",ow=" + F(OriginOf(map).x)
                    + "/" + F(OriginOf(map).y) + ",off=" + F(ox) + "/" + F(oz);
            }
            catch { }
        }

        internal static void OnDrawDuplicate(Map map, bool wrType)
        {
            if (!installed || map == null) return;
            try
            {
                Stamp();
                var s = Stat(map.uniqueID);
                s.drawDuplicate++;
            }
            catch { }
        }

        internal static void OnPrepare(Map map, Vector2 wind, float t, float scale, bool candidateOk)
        {
            if (!installed || map == null) return;
            try
            {
                Stamp();
                var s = Stat(map.uniqueID);
                s.prepare++;
                if (candidateOk) s.prepareOk++;
                var localRect = new Rect(-128f, -128f, map.Size.x + 256f, map.Size.z + 256f);
                var keyMapId = ReadInt(keyMapIdField, int.MinValue);
                var keyT = ReadFloat(keyTField, float.NaN);
                var keyWind = ReadVector2(keyWindField);
                var keyScale = ReadFloat(keyScaleField, 0f);
                var keyRect = ReadRect(keyRectField);
                var wouldBlit = keyMapId != map.uniqueID || keyT != t || keyWind != wind || keyScale != scale || keyRect != localRect;
                var rt = rtField?.GetValue(null) as RenderTexture;
                s.prepareDetail = "rt=" + (rt != null ? rt.width + "x" + rt.height : "null")
                    + ",keyMap=" + keyMapId + ",wouldBlit=" + wouldBlit + ",candOk=" + candidateOk
                    + ",t=" + F(t) + ",scale=" + F(scale) + ",wind=" + F(wind.x) + "/" + F(wind.y)
                    + ",published=" + (publishedField != null ? publishedField.GetValue(null) : null);
            }
            catch { }
        }

        internal static void OnUnpublish(Map map)
        {
            if (!installed) return;
            try
            {
                Stamp();
                if (map == null)
                {
                    ScopeInfo(out curScopeId, out curHostId, out _, out _);
                    if (curScopeId >= 0)
                    {
                        Stat(curScopeId).unpublish++;
                        return;
                    }
                }
                if (map != null) Stat(map.uniqueID).unpublish++;
            }
            catch { }
        }

        internal static void OnDrawQuad(Material mat, Vector3 center, float altitude, bool shadow, Map map)
        {
            if (!installed) return;
            try
            {
                Stamp();
                if (map == null) ScopeInfo(out curScopeId, out curHostId, out _, out _);
                var id = map != null ? map.uniqueID : curScopeId;
                var s = Stat(id);
                if (shadow) s.shadowQuad++; else s.otherQuad++;
                string name = null;
                try { name = mat != null ? mat.name : "null"; } catch { name = "?"; }
                if (shadow && mat != null)
                {
                    var wind = mat.GetVector(GlobalCloudField.ID_Wind);
                    var mapTime = mat.GetFloat(GlobalCloudField.ID_MapTime);
                    var fieldRect = Shader.GetGlobalVector(GlobalCloudField.ID_Rect);
                    var ready = Shader.GetGlobalFloat(GlobalCloudField.ID_Ready);
                    var tex = Shader.GetGlobalTexture(GlobalCloudField.ID_Field);
                    s.quadDetail = "mat=" + name + ",center=" + F(center.x) + "/" + F(center.z) + ",alt=" + F(altitude)
                        + ",mWind=" + F(wind.x) + "/" + F(wind.y) + ",mTime=" + F(mapTime)
                        + ",gRect=" + F(fieldRect.x) + "/" + F(fieldRect.y) + "/" + F(fieldRect.z) + "/" + F(fieldRect.w)
                        + ",ready=" + F(ready) + ",tex=" + (tex != null ? tex.GetInstanceID() : 0);
                }
                else
                {
                    s.quadDetail = "mat=" + name + ",center=" + F(center.x) + "/" + F(center.z) + ",alt=" + F(altitude);
                }
            }
            catch { }
        }

        internal static void OnMapUpdate(Map map, Map host, bool isHost)
        {
            if (!installed || map == null) return;
            try
            {
                Stamp();
                var s = Stat(map.uniqueID);
                s.ap5Draw++;
                s.scopeDetail = "via=ap5,isHost=" + isHost + ",host=" + (host != null ? host.uniqueID : -1);
            }
            catch { }
        }

        private static void MapUpdatePostfix(Map __instance)
        {
            if (!installed || __instance == null) return;
            try
            {
                Stamp();
                ScopeInfo(out var scopeId, out var hostId, out _, out _);
                if (scopeId < 0) return;
                curMapUpdate++;
                var s = Stat(__instance.uniqueID);
                s.mapUpdate++;
                s.scopeDetail = "via=probe,scope=" + scopeId + ",host=" + hostId
                    + ",isHost=" + (hostId == __instance.uniqueID);
            }
            catch { }
        }

        private static void DrawAllWeatherPostfix(WeatherManager __instance)
        {
            if (!installed) return;
            try
            {
                var map = __instance != null ? __instance.map : null;
                if (map == null) return;
                Stamp();
                ScopeInfo(out curScopeId, out curHostId, out var ox, out var oz);
                curDrawAllWeather++;
                var s = Stat(map.uniqueID);
                s.weatherDraw++;
                if (s.scopeDetail.Length == 0)
                    s.scopeDetail = "scope=" + curScopeId + ",host=" + curHostId + ",off=" + F(ox) + "/" + F(oz);
            }
            catch { }
        }

        private static void FlushSummary()
        {
            if (!installed || !gatePresent) return;
            try
            {
                var sb = new StringBuilder();
                sb.Append("F ").Append(curFrame);
                sb.Append("|host=").Append(curHostId);
                sb.Append("|scope=").Append(curScopeId);
                sb.Append("|rt=").Append(GlobalCloudField.RtWidth).Append('x').Append(GlobalCloudField.RtHeight);
                sb.Append("|blitF=").Append(GlobalCloudField.BlitCountFrame);
                sb.Append("|blitAll=").Append(GlobalCloudField.BlitCount);
                sb.Append("|R=").Append(F(GlobalCloudField.WorldRect.xMin)).Append('/')
                    .Append(F(GlobalCloudField.WorldRect.yMin)).Append('/')
                    .Append(F(GlobalCloudField.WorldRect.width)).Append('/')
                    .Append(F(GlobalCloudField.WorldRect.height));
                sb.Append("|WW=").Append(F(GlobalCloudField.WorldWind.x)).Append('/')
                    .Append(F(GlobalCloudField.WorldWind.y));
                sb.Append("|local=").Append(DaCloudCompat.UseLocalCoords ? 1 : 0);
                sb.Append("|enabled=").Append(DaCloudCompat.Enabled ? 1 : 0);
                sb.Append("|daw=").Append(curDrawAllWeather);
                sb.Append("|mu=").Append(curMapUpdate);
                for (var i = 0; i < stats.Count; i++)
                {
                    var s = stats[i];
                    sb.Append("|m").Append(s.id);
                    sb.Append("[draw=").Append(s.draw)
                      .Append(",mgd=").Append(s.drawManaged)
                      .Append(",unm=").Append(s.drawUnmanaged)
                      .Append(",dup=").Append(s.drawDuplicate)
                      .Append(",po=").Append(s.prepareOk).Append('/').Append(s.prepare)
                      .Append(",unp=").Append(s.unpublish)
                      .Append(",sh=").Append(s.shadowQuad).Append(",ot=").Append(s.otherQuad)
                      .Append(",w=").Append(s.weatherDraw).Append(",mu=").Append(s.mapUpdate).Append(",ap5=").Append(s.ap5Draw)
                      .Append(",in=").Append(s.inScope ? 1 : 0)
                      .Append(",cov=").Append(F(s.cover)).Append(",dark=").Append(F(s.darkness))
                      .Append(",wind=").Append(F(s.wind.x)).Append('/').Append(F(s.wind.y))
                      .Append(",wa=").Append(F(s.windAngle));
                    if (s.scopeDetail.Length != 0) sb.Append(',').Append(s.scopeDetail);
                    if (s.prepareDetail.Length != 0) sb.Append(",prep{").Append(s.prepareDetail).Append('}');
                    if (s.quadDetail.Length != 0) sb.Append(",q{").Append(s.quadDetail).Append('}');
                    sb.Append(']');
                }
                AppendLine(sb.ToString());
            }
            catch { }
        }

        private static string F(float v)
        {
            return v.ToString("0.###", CultureInfo.InvariantCulture);
        }

        private static int ReadInt(FieldInfo field, int fallback)
        {
            try { return field != null ? (int)field.GetValue(null) : fallback; }
            catch { return fallback; }
        }

        private static float ReadFloat(FieldInfo field, float fallback)
        {
            try { return field != null ? (float)field.GetValue(null) : fallback; }
            catch { return fallback; }
        }

        private static Vector2 ReadVector2(FieldInfo field)
        {
            try { return field != null ? (Vector2)field.GetValue(null) : default; }
            catch { return default; }
        }

        private static Rect ReadRect(FieldInfo field)
        {
            try { return field != null ? (Rect)field.GetValue(null) : default; }
            catch { return default; }
        }

        private static void AppendLine(string line)
        {
            if (!gatePresent || line == null) return;
            if (buffer.Length > 0) buffer.Append('\n');
            buffer.Append(line);
            if (buffer.Length >= 65536 || Time.frameCount - lastFlushFrame >= FlushFrames)
                Flush();
        }

        private static void Flush(bool force = false)
        {
            if (!gatePresent || buffer.Length == 0) return;
            try
            {
                var path = OutPath;
                var length = File.Exists(path) ? new FileInfo(path).Length : 0L;
                if (length >= MaxBytes)
                {
                    File.WriteAllText(path, (headerLine ?? "# DaCloudProbe rolled") + "\n");
                }
                File.AppendAllText(path, buffer.ToString() + "\n");
                buffer.Clear();
                lastFlushFrame = Time.frameCount;
            }
            catch
            {
                buffer.Clear();
            }
        }
    }
}
#endif
