#if RIMEXODUS_DEV_PROBES
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// bug241 DevProbes-only diagnostics (Release contains no code from this file).
    /// Always writes a status snapshot to %TEMP%\rex-raven-sacred-light-probe.txt every
    /// 30 frames (silence with %TEMP%\rex-raven-sacred-light-probe-off).
    /// It is self-mounted via [StaticConstructorOnStartup] and its own Game.UpdatePlay prefix,
    /// so it does not depend on WeatherCompatBootstrap install order.
    /// Gates (DevProbes only):
    ///   rex-raven-sacred-light-probe-off  -> stop writing the snapshot file
    ///   rex-raven-sacred-light-magenta    -> tint the compat material magenta and set
    ///                                        _WavesRavenMask.z=1 (shader adds a magenta tint);
    ///                                        proves the custom pass + property delivery run.
    /// </summary>
    [StaticConstructorOnStartup]
    internal static class RavenSacredLightProbe
    {
        private const string ProbeFileName = "rex-raven-sacred-light-probe.txt";
        private const string ProbeOffGate = "rex-raven-sacred-light-probe-off";
        private const int WriteEveryFrames = 30;

        private static Harmony probeHarmony;
        private static bool postfixTried;
        private static int postfixAttemptFrame = -99999;
        private static int lastWriteFrame = -99999;
        private static int lastTickFrame = -99999;
        private static int postfixCalls;
        private static int postfixLastFrame = -1;
        private static object clipInstance;

        // Reflection cache for Raven types/fields (no Raven assembly reference).
        private static bool ravenLookedUp;
        private static Type compEffectsType;
        private static MethodInfo collectFullLight;
        private static FieldInfo activeInstancesField;
        private static PropertyInfo ravenSettingsProp;
        private static FieldInfo enableSacredLightField;
        private static FieldInfo sacredLightIntensityField;
        private static Type hubSystemType;
        private static PropertyInfo hubSystemCurrentProp;
        private static FieldInfo hubLevelField;
        private static bool efxLookedUp;
        private static Type efxPlayerType;

        static RavenSacredLightProbe()
        {
            try
            {
                probeHarmony = new Harmony("RimExodus.WavesCompat.RavenProbe");
                var target = AccessTools.Method(typeof(Game), nameof(Game.UpdatePlay));
                var prefix = AccessTools.Method(typeof(RavenSacredLightProbe), nameof(UpdatePlayPrefix));
                if (target != null && prefix != null)
                {
                    probeHarmony.Patch(target, prefix: new HarmonyMethod(prefix) { priority = Priority.First });
                }
            }
            catch { }
        }

        private static void UpdatePlayPrefix()
        {
            try
            {
                TryInstallBuildFramePostfix();
                Tick();
            }
            catch { }
        }

        private static void Tick()
        {
            int frame;
            try { frame = Time.frameCount; } catch { frame = -1; }
            if (frame == lastTickFrame) return;
            lastTickFrame = frame;
            if (GateExists(ProbeOffGate)) return;
            if (lastWriteFrame >= 0 && frame - lastWriteFrame < WriteEveryFrames) return;
            lastWriteFrame = frame;
            WriteSnapshot(frame);
        }

        private static void TryInstallBuildFramePostfix()
        {
            if (postfixTried) return;
            int frame;
            try { frame = Time.frameCount; } catch { frame = 0; }
            if (postfixAttemptFrame >= 0 && frame - postfixAttemptFrame < 30) return;
            postfixAttemptFrame = frame;
            try
            {
                var clipType = FindTypeByFullName("RavenRace.Features.PostProcessing.SacredLight.RavenSacredLightClip");
                if (clipType == null) { postfixTried = true; return; }
                MethodInfo method = null;
                try
                {
                    foreach (var mi in clipType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                        if (mi.Name == "BuildFrame") { method = mi; break; }
                }
                catch { }
                if (method == null) method = AccessTools.Method(clipType, "BuildFrame");
                if (method == null) { postfixTried = true; return; }
                var postfix = AccessTools.Method(typeof(RavenSacredLightProbe), nameof(BuildFramePostfix));
                if (postfix == null) { postfixTried = true; return; }
                probeHarmony.Patch(method, postfix: new HarmonyMethod(postfix));
                postfixTried = true;
            }
            catch { postfixTried = true; }
        }

        private static void BuildFramePostfix(object __instance)
        {
            try
            {
                clipInstance = __instance;
                postfixCalls++;
                postfixLastFrame = Time.frameCount;
            }
            catch { }
        }

        private static Type FindTypeByFullName(string fullName)
        {
            try
            {
                var assemblies = AppDomain.CurrentDomain.GetAssemblies();
                for (var i = 0; i < assemblies.Length; i++)
                {
                    var asm = assemblies[i];
                    if (asm == null || asm.IsDynamic) continue;
                    try
                    {
                        var type = asm.GetType(fullName, false);
                        if (type != null) return type;
                    }
                    catch { }
                }
            }
            catch { }
            try
            {
                var all = GenTypes.AllTypes;
                if (all != null)
                    for (var i = 0; i < all.Count; i++)
                        if (all[i] != null && all[i].FullName == fullName) return all[i];
            }
            catch { }
            try { return AccessTools.TypeByName(fullName); } catch { return null; }
        }

        private static bool GateExists(string fileName)
        {
            try
            {
                return System.IO.File.Exists(System.IO.Path.Combine(System.IO.Path.GetTempPath(), fileName));
            }
            catch { return false; }
        }

        private static string GatePath(string fileName)
        {
            try { return System.IO.Path.Combine(System.IO.Path.GetTempPath(), fileName); }
            catch { return fileName; }
        }

        private static void WriteSnapshot(int frame)
        {
            var sb = new StringBuilder(8192);
            try
            {
                sb.AppendLine("=== bug241 raven sacred light probe ===");
                sb.AppendLine("time=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff")
                    + " frame=" + frame
                    + " tick=" + SafeTick()
                    + " unscaledTime=" + SafeUnscaledTime());
                sb.AppendLine("tempPath=" + SafeTempPath()
                    + " envTEMP=" + (Environment.GetEnvironmentVariable("TEMP") ?? "")
                    + " envTMP=" + (Environment.GetEnvironmentVariable("TMP") ?? ""));
                sb.AppendLine("fadeGatePath=" + GatePath("rex-raven-sacred-light-fade-off")
                    + " exists=" + GateExists("rex-raven-sacred-light-fade-off"));
                sb.AppendLine("magentaGatePath=" + GatePath("rex-raven-sacred-light-magenta")
                    + " exists=" + GateExists("rex-raven-sacred-light-magenta")
                    + " probeOffGate=" + GateExists(ProbeOffGate));

                var settings = WavesCompatMod.Settings;
                sb.AppendLine("settings ravenSacredLightFade=" + (settings != null ? settings.ravenSacredLightFade.ToString() : "null")
                    + " debugLog=" + (settings != null ? settings.debugLog.ToString() : "null"));

                Map host = null;
                int mapsCount = -1;
                try
                {
                    host = Find.CurrentMap;
                    mapsCount = Find.Maps != null ? Find.Maps.Count : -1;
                }
                catch { }
                sb.AppendLine("host=" + DescribeMap(host) + " maps=" + mapsCount
                    + " otherMaps=" + CountOtherMaps(host));
                sb.AppendLine("native=" + SafeNative());

                // compat state
                bool active = false;
                try { active = RavenSacredLightCompat.ProbeIsActiveNow(); } catch { }
                sb.AppendLine("compat installed=" + SafeBool(() => RavenSacredLightCompat.ProbeInstalled)
                    + " clipFound=" + SafeBool(() => RavenSacredLightCompat.ProbeClipFound)
                    + " bound=" + SafeBool(() => RavenSacredLightCompat.ProbeBound)
                    + " bindFailure=" + (RavenSacredLightCompat.ProbeBindFailure ?? "")
                    + " active=" + active
                    + " gateOff=" + SafeBool(() => RavenSacredLightCompat.ProbeGateOff)
                    + " edgeCount=" + SafeInt(() => RavenSacredLightCompat.ProbeEdgeCount)
                    + " cachedTile=" + SafeInt(() => RavenSacredLightCompat.ProbeCachedTile));
                sb.AppendLine("compat shadersReady=" + SafeBool(() => RavenSacredLightCompat.ProbeShadersReady)
                    + " shaderFailed=" + SafeBool(() => RavenSacredLightCompat.ProbeShaderFailed)
                    + " shadersResolved=" + SafeBool(() => RavenSacredLightCompat.ProbeShadersResolved)
                    + " shaderHasErrors=" + SafeBool(() => RavenSacredLightCompat.ProbeShaderHasErrors));
                sb.AppendLine("compat counters buildFrameCalls=" + SafeInt(() => RavenSacredLightCompat.ProbeBuildFrameCalls)
                    + " activeCalls=" + SafeInt(() => RavenSacredLightCompat.ProbeActiveCalls)
                    + " swapAttempts=" + SafeInt(() => RavenSacredLightCompat.ProbeSwapAttempts)
                    + " swapSuccesses=" + SafeInt(() => RavenSacredLightCompat.ProbeSwapSuccesses)
                    + " restoreAttempts=" + SafeInt(() => RavenSacredLightCompat.ProbeRestoreAttempts)
                    + " restoreSuccesses=" + SafeInt(() => RavenSacredLightCompat.ProbeRestoreSuccesses)
                    + " lastError=" + (RavenSacredLightCompat.ProbeLastError ?? ""));
                sb.AppendLine("probe postfixTried=" + postfixTried + " postfixCalls=" + postfixCalls
                    + " postfixLastFrame=" + postfixLastFrame);

                // resolved shader metadata
                sb.AppendLine("shaderDef=" + DescribeShaderDef());

                // Efx playing list
                sb.AppendLine("efx=" + DescribeEfxPlaying());

                // Raven settings/sources
                LookupRaven();
                sb.AppendLine("raven " + DescribeRavenSettings() + " " + DescribeRavenHub() + " " + DescribeSources(host));

                // clip/material/properties (after original BuildFrame postfix, values are last frame's)
                var clip = clipInstance ?? RavenSacredLightCompat.ProbeClip;
                sb.AppendLine("clip=" + DescribeClip(clip));
            }
            catch (Exception error)
            {
                sb.AppendLine("probe exception: " + error.GetType().Name + ": " + error.Message);
            }
            try
            {
                System.IO.File.WriteAllText(GatePath(ProbeFileName), sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }

        private static string SafeTempPath()
        {
            try { return System.IO.Path.GetTempPath(); } catch { return "?"; }
        }

        private static string SafeTick()
        {
            try { return Find.TickManager != null ? Find.TickManager.TicksGame.ToString() : "null"; }
            catch { return "?"; }
        }

        private static string SafeUnscaledTime()
        {
            try { return Time.unscaledTime.ToString("F3"); } catch { return "?"; }
        }

        private static string SafeNative()
        {
            try { return RimExodus.SeamlessNativeRendering.Enabled.ToString(); } catch { return "?"; }
        }

        private static string SafeBool(Func<bool> getter)
        {
            try { return getter().ToString(); } catch { return "?"; }
        }

        private static string SafeInt(Func<int> getter)
        {
            try { return getter().ToString(); } catch { return "?"; }
        }

        private static int CountOtherMaps(Map host)
        {
            try
            {
                int n = 0;
                var maps = Find.Maps;
                if (maps == null) return 0;
                for (var i = 0; i < maps.Count; i++)
                {
                    var m = maps[i];
                    if (m != null && m != host && !m.Disposed) n++;
                }
                return n;
            }
            catch { return -1; }
        }

        private static string DescribeMap(Map map)
        {
            if (map == null) return "null";
            try
            {
                return "uid=" + map.uniqueID
                    + " tile=" + (map.Tile.Valid ? map.Tile.tileId.ToString() : "invalid")
                    + " size=" + map.Size.x + "x" + map.Size.z
                    + " disposed=" + map.Disposed;
            }
            catch { return "error"; }
        }

        private static string DescribeShaderDef()
        {
            try
            {
                var def = DefDatabase<ShaderDef>.GetNamedSilentFail("WavesRavenSacredLightFade");
                if (def == null) return "def=null";
                if (!Waylith.Rendering.ShaderRegistry.TryResolve("WavesRavenSacredLightFade", out var shader) || shader == null)
                    return "def=present registry=missing";
                var layout = shader.MaterialLayout;
                var text = new StringBuilder();
                text.Append("registry=present hasErrors=").Append(shader.HasErrors)
                    .Append(" uniformSlots=").Append(layout != null ? layout.UniformSlots.Length : -1)
                    .Append(" textureSlots=").Append(layout != null ? layout.TextureSlots.Length : -1);
                if (layout != null)
                {
                    foreach (var s in layout.UniformSlots)
                    {
                        if (s.PropertyName == "_Hub" || s.PropertyName == "_Strength"
                            || s.PropertyName == "_WavesRavenMask" || s.PropertyName == "_MainTex_TexelSize"
                            || s.PropertyName == "_WorldOrigin")
                        {
                            text.Append(" ").Append(s.PropertyName).Append("@").Append(s.Offset)
                                .Append("(id=").Append(s.PropertyId).Append(",t=").Append(s.Type).Append(")");
                        }
                    }
                    foreach (var t in layout.TextureSlots)
                        text.Append(" tex:").Append(t.PropertyName).Append("(id=").Append(t.PropertyId)
                            .Append(",slot=").Append(t.ResourceSlot).Append(")");
                }
                return text.ToString();
            }
            catch (Exception error) { return "error " + error.GetType().Name + ": " + error.Message; }
        }

        private static string DescribeEfxPlaying()
        {
            try
            {
                if (!efxLookedUp)
                {
                    efxLookedUp = true;
                    efxPlayerType = FindTypeByName("EfxPlayer");
                }
                var playerType = efxPlayerType;
                if (playerType == null) return "EfxPlayer=missing";
                var playingField = AccessTools.Field(playerType, "playing");
                var list = playingField?.GetValue(null) as IList;
                var sb = new StringBuilder();
                sb.Append("playing=").Append(list != null ? list.Count : -1);
                if (list != null)
                {
                    int shown = 0;
                    foreach (var lease in list)
                    {
                        if (lease == null) continue;
                        var clipProp = lease.GetType().GetProperty("Clip", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        var stoppedProp = lease.GetType().GetProperty("Stopped", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        var clip = clipProp?.GetValue(lease);
                        if (shown < 8)
                        {
                            sb.Append(" [").Append(clip != null ? clip.GetType().FullName : "null")
                                .Append(" stopped=").Append(stoppedProp != null ? stoppedProp.GetValue(lease) : "?")
                                .Append("]");
                            shown++;
                        }
                    }
                }
                return sb.ToString();
            }
            catch (Exception error) { return "error " + error.GetType().Name + ": " + error.Message; }
        }

        private static void LookupRaven()
        {
            if (ravenLookedUp) return;
            ravenLookedUp = true;
            try
            {
                compEffectsType = FindTypeByName("CompSunRaiserInjectorEffects");
                if (compEffectsType != null)
                {
                    collectFullLight = compEffectsType.GetMethod("CollectFullLightSources",
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    activeInstancesField = compEffectsType.GetField("ActiveInstances",
                        BindingFlags.Static | BindingFlags.NonPublic);
                }
                var modType = FindTypeByName("RavenRaceMod");
                if (modType != null)
                {
                    ravenSettingsProp = modType.GetProperty("Settings",
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    var settingsType = ravenSettingsProp?.PropertyType;
                    if (settingsType != null)
                    {
                        enableSacredLightField = settingsType.GetField("enableSacredLight",
                            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        sacredLightIntensityField = settingsType.GetField("sacredLightIntensity",
                            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    }
                }
                hubSystemType = FindTypeByName("GameComponent_RavenCentralHubSystem");
                if (hubSystemType != null)
                {
                    hubSystemCurrentProp = hubSystemType.GetProperty("Current",
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    hubLevelField = hubSystemType.GetField("ravenCentralHubLevel",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                }
            }
            catch { }
        }

        private static Type FindTypeByName(string simpleName)
        {
            try
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type[] types;
                    try { types = asm.GetTypes(); } catch { continue; }
                    for (var i = 0; i < types.Length; i++)
                        if (types[i].Name == simpleName) return types[i];
                }
            }
            catch { }
            return null;
        }

        private static string DescribeRavenSettings()
        {
            try
            {
                var settings = ravenSettingsProp?.GetValue(null);
                if (settings == null) return "settings=null";
                return "enableSacredLight=" + (enableSacredLightField != null ? enableSacredLightField.GetValue(settings) : "?")
                    + " intensity=" + (sacredLightIntensityField != null ? sacredLightIntensityField.GetValue(settings) : "?");
            }
            catch (Exception error) { return "settingsError=" + error.GetType().Name; }
        }

        private static string DescribeRavenHub()
        {
            try
            {
                if (hubSystemType == null) return "hubSystem=missing";
                var current = hubSystemCurrentProp?.GetValue(null);
                if (current == null) return "hubSystem=null";
                return "hubLevel=" + (hubLevelField != null ? hubLevelField.GetValue(current) : "?");
            }
            catch { return "hubError"; }
        }

        private static string DescribeSources(Map host)
        {
            try
            {
                if (compEffectsType == null) return "compEffects=missing";
                var sb = new StringBuilder();
                if (collectFullLight != null && host != null)
                {
                    var list = new List<Thing>();
                    try
                    {
                        collectFullLight.Invoke(null, new object[] { host, list });
                        sb.Append("collectFullLight=").Append(list.Count);
                        for (var i = 0; i < list.Count && i < 4; i++)
                            sb.Append(" [").Append(list[i] != null ? list[i].ToString() : "null").Append("]");
                    }
                    catch (Exception error) { sb.Append("collectError=").Append(error.GetType().Name); }
                }
                var active = activeInstancesField?.GetValue(null) as IEnumerable;
                if (active != null)
                {
                    int total = 0, full = 0, powered = 0, canUse = 0, inHost = 0;
                    foreach (var comp in active)
                    {
                        if (comp == null) continue;
                        total++;
                        var t = comp.GetType();
                        var fullField = t.GetField("FullLightMode", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        var canProp = t.GetProperty("CanUseFullLight", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        var powerField = t.GetField("powerComp", BindingFlags.Instance | BindingFlags.NonPublic);
                        var parentProp = t.GetProperty("parent", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        var isFull = fullField != null && (bool)fullField.GetValue(comp);
                        var isCan = canProp != null && (bool)canProp.GetValue(comp);
                        if (isFull) full++;
                        if (isCan) canUse++;
                        var power = powerField?.GetValue(comp);
                        var on = power != null;
                        if (on)
                        {
                            var pOn = power.GetType().GetProperty("PowerOn", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                            on = pOn != null && (bool)pOn.GetValue(power);
                        }
                        if (on) powered++;
                        try
                        {
                            var parent = parentProp?.GetValue(comp) as Thing;
                            if (parent != null && parent.Map == host) inHost++;
                        }
                        catch { }
                    }
                    sb.Append(" activeInstances=").Append(total)
                        .Append(" fullLight=").Append(full)
                        .Append(" canUse=").Append(canUse)
                        .Append(" powered=").Append(powered)
                        .Append(" inHost=").Append(inHost);
                }
                return sb.ToString();
            }
            catch (Exception error) { return "sourcesError=" + error.GetType().Name + ": " + error.Message; }
        }

        private static string DescribeClip(object clip)
        {
            if (clip == null) return "null";
            try
            {
                var sb = new StringBuilder();
                var t = clip.GetType();
                sb.Append("type=").Append(t.FullName);
                var materialField = AccessTools.Field(t, "material");
                var propsField = AccessTools.Field(t, "properties");
                var mapField = AccessTools.Field(t, "map");
                var sourcesField = AccessTools.Field(t, "sources");
                var material = materialField?.GetValue(clip);
                sb.Append(" material=").Append(DescribeMaterial(material));
                var map = mapField?.GetValue(clip) as Map;
                sb.Append(" map=").Append(DescribeMap(map));
                if (sourcesField != null)
                {
                    var sources = sourcesField.GetValue(clip);
                    if (sources != null)
                    {
                        var paramsField = AccessTools.Field(sources.GetType(), "Parameters");
                        var parameters = paramsField?.GetValue(sources) as ICollection;
                        sb.Append(" parameters=").Append(parameters != null ? parameters.Count : -1);
                    }
                }
                sb.AppendLine();
                var block = propsField?.GetValue(clip) as MaterialPropertyBlock;
                if (block == null)
                {
                    sb.Append(" block=null");
                    return sb.ToString();
                }
                sb.Append(" block=");
                AppendVector(sb, block, "_WorldOrigin");
                AppendVector(sb, block, "_WorldAxisX");
                AppendVector(sb, block, "_WorldAxisY");
                AppendVector(sb, block, "_MapSize");
                AppendFloat(sb, block, "_Strength");
                AppendFloat(sb, block, "_FlowTime");
                AppendVector(sb, block, "_Hub");
                AppendVector(sb, block, "_WavesRavenMask");
                for (var i = 0; i < 6; i++) AppendVector(sb, block, "_WavesRavenEdge" + i);
                return sb.ToString();
            }
            catch (Exception error) { return "error " + error.GetType().Name + ": " + error.Message; }
        }

        private static string DescribeMaterial(object material)
        {
            if (material == null) return "null";
            try
            {
                var t = material.GetType();
                var sb = new StringBuilder();
                sb.Append(t.FullName).Append("(name=");
                var nameProp = t.GetProperty("name", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                sb.Append(nameProp != null ? (nameProp.GetValue(material) as string ?? "?") : "?");
                sb.Append(",shader=");
                try
                {
                    var shaderProp = t.GetProperty("shader", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    var shader = shaderProp?.GetValue(material);
                    if (shader != null)
                    {
                        var sn = shader.GetType().GetProperty("name", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        sb.Append(sn != null ? (sn.GetValue(shader) as string ?? "?") : shader.GetType().FullName);
                        var pc = shader.GetType().GetProperty("passCount", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (pc != null) sb.Append(",passCount=").Append(pc.GetValue(shader));
                        var hc = shader.GetType().GetMethod("GetPropertyCount", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (hc != null) sb.Append(",propCount=").Append(hc.Invoke(shader, null));
                    }
                    else sb.Append("null");
                }
                catch (Exception e) { sb.Append("shaderErr:").Append(e.GetType().Name); }
                sb.Append(",color=");
                try
                {
                    var colorProp = t.GetProperty("color", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    sb.Append(colorProp != null ? colorProp.GetValue(material).ToString() : "?");
                }
                catch { sb.Append("?"); }
                sb.Append(",renderQueue=");
                try
                {
                    var rq = t.GetProperty("renderQueue", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    sb.Append(rq != null ? rq.GetValue(material).ToString() : "?");
                }
                catch { sb.Append("?"); }
                sb.Append(")");
                return sb.ToString();
            }
            catch (Exception error) { return "error " + error.GetType().Name; }
        }

        private static void AppendVector(StringBuilder sb, MaterialPropertyBlock block, string name)
        {
            try
            {
                var v = block.GetVector(name);
                sb.Append(" ").Append(name).Append("=(").Append(v.x.ToString("F3")).Append(",")
                    .Append(v.y.ToString("F3")).Append(",").Append(v.z.ToString("F3")).Append(",")
                    .Append(v.w.ToString("F3")).Append(")");
            }
            catch (Exception e) { sb.Append(" ").Append(name).Append("=<").Append(e.GetType().Name).Append(">"); }
        }

        private static void AppendFloat(StringBuilder sb, MaterialPropertyBlock block, string name)
        {
            try
            {
                var v = block.GetFloat(name);
                sb.Append(" ").Append(name).Append("=").Append(v.ToString("F3"));
            }
            catch (Exception e) { sb.Append(" ").Append(name).Append("=<").Append(e.GetType().Name).Append(">"); }
        }
    }
}
#endif
