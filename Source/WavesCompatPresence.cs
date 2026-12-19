using System;
using HarmonyLib;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// Optional RimWorld: Waves detection.
    ///
    /// RimWorld: Waves is an optional soft dependency: this assembly must load and run when Waves is
    /// not installed. Nothing in this type references Waves types at compile time; every entry point
    /// is discovered by name only when the type actually exists. When <see cref="Present"/> is false
    /// all Waves-specific patches, settings hooks and registrations stay disabled, while the rest of
    /// the compatibility pack (Living Waters, Weather Reimagined, Dynamic Atmosphere, FogColorChanger,
    /// SmoothTerrain, Quiet Wonders, RavenRace, vanilla snow) keeps working.
    /// </summary>
    internal static class WavesCompatPresence
    {
        internal static readonly Type SectionLayerWavesType;
        internal static readonly Type WavesApiType;
        internal static readonly Type ShoreFieldType;
        internal static readonly bool Present;

        static WavesCompatPresence()
        {
            try { SectionLayerWavesType = AccessTools.TypeByName("RimWorldWaves.SectionLayer_Waves"); }
            catch { SectionLayerWavesType = null; }
            try { WavesApiType = AccessTools.TypeByName("RimWorldWaves.WavesApi"); }
            catch { WavesApiType = null; }
            try { ShoreFieldType = AccessTools.TypeByName("RimWorldWaves.ShoreField"); }
            catch { ShoreFieldType = null; }
            Present = SectionLayerWavesType != null;
        }

        /// <summary>True when the layer is a Waves <c>SectionLayer_Waves</c> (safe when Waves is absent).</summary>
        internal static bool IsWavesLayer(SectionLayer layer)
        {
            var type = SectionLayerWavesType;
            return layer != null && type != null && type.IsInstanceOfType(layer);
        }
    }
}
