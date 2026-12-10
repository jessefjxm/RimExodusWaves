using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimExodus;
using RimWorld.Planet;
using RimWorldWaves;
using UnityEngine;
using Verse;

namespace RimExodusWaves
{
    /// <summary>
    /// 邻图视觉兼容：视野空洞/缝隙/六边形裁切带的浪面补画（世界坐标几何）。
    /// ⚠ 2026-12-05 19:2x 这份文件曾因脚本化编辑损坏，已按部署 DLL 反编译结果重建（ilspycmd），
    /// 行为与损坏前的构建一致；后续改动请**整块替换**，不要再用按行号切割的脚本。
    /// </summary>
    internal static class WaveBackdropOverlay
    {
	private sealed class Layer
	{
		public Material material;

		public Func<float, float, float> alpha;

		public Func<float, float, float, Vector3> uv;

		public bool tinted;

		public int turned;

		public bool stopsAtStones;

		public bool needsSlope;

		public Func<float, float, float> patch;

		public float altitudeOffset;

		public bool notFrozenPatch;
	}

	private sealed class Bucket
	{
		public Material material;

		public Mesh mesh;

		public readonly List<Vector3> verts = new List<Vector3>();

		public readonly List<Color32> colors = new List<Color32>();

		public readonly List<Vector3> uvs = new List<Vector3>();

		public readonly List<int> tris = new List<int>();
	}

	private struct CornerResult
	{
		public byte alpha;

		public Color32 tint;

		public float waveDistance;
	}

	private struct SampledCorner
	{
		public byte alpha;

		public Color32 color;

		public bool valid;
	}

	private struct EdgeSample
	{
		public float distance;

		public float strength;

		public float reach;

		public float alongFirst;

		public float waveDistance;

		public float waveSlope;

		public bool blocked;

		public bool frozen;
	}

	private static bool resolved;

	private static bool ready;

	private static string resolveError;

	private static Material matWet;

	private static Material matWetTurned;

	private static Material matBody;

	private static Material matWebOne;

	private static Material matWebTwo;

	private static Material matLace;

	private static Material matLaceTurned;

	private static Material matVeil;

	private static Material matVeilTurned;

	private static Material matRoller;

	private static Material matRollerTurned;

	private static Material matSwash;

	private static Material matSwashTurned;

	private static Func<float, float, float> wetAlpha;

	private static Func<float, float, float> bodyAlpha;

	private static Func<float, float, float> openLaceAlpha;

	private static Func<float, float, float> laceAlpha;

	private static Func<float, float, float> veilAlpha;

	private static Func<float, float, float> rollerAlpha;

	private static Func<float, float, float> swashAlpha;

	private static Func<float, float, float> patchWebOne;

	private static Func<float, float, float> patchWebTwo;

	private static Func<float, float, float> patchLace;

	private static Func<float, float, float, Vector3> swashUv;

	private static Func<float, float, float, Vector3> swashTurnedUv;

	private static Func<float, float, float, Vector3> bodyUv;

	private static Func<float, float, float, Vector3> webOneUv;

	private static Func<float, float, float, Vector3> webTwoUv;

	private static Func<float, float, float, Vector3> laceUv;

	private static Func<float, float, float, Vector3> laceTurnedUv;

	private static Func<float, float, float, Vector3> shoreUv;

	private static Func<float, float, float, Vector3> shoreTurnedUv;

	private static Func<float, float, float, Color32> waterColor;

	private static PropertyInfo backdropVersionProp;

	private static PropertyInfo backdropCellsProp;

	private static IList drawCommands;

	private static Type commandType;

	private static FieldInfo meshField;

	private static FieldInfo materialField;

	private static FieldInfo matrixField;

	private static FieldInfo renderQueueField;

	private static FieldInfo renderLayerField;

	private static FieldInfo sequenceField;

	private static SeamlessTileRenderer ownerRenderer;

	private static readonly List<Layer> layers = new List<Layer>();

	private static readonly Dictionary<Material, Bucket> buckets = new Dictionary<Material, Bucket>();

	private static readonly List<Bucket> bucketOrder = new List<Bucket>();

	private static readonly List<object> commands = new List<object>();

	private static readonly Dictionary<long, CornerResult> cornerCache = new Dictionary<long, CornerResult>();

	private static readonly Dictionary<long, EdgeSample> sampleCache = new Dictionary<long, EdgeSample>();

	private static readonly List<IntVec3> cells = new List<IntVec3>();

	private static readonly Dictionary<long, SampledCorner[]> cornerSamples = new Dictionary<long, SampledCorner[]>();

	private static readonly Dictionary<int, HashSet<IntVec3>> seamBandByMap = new Dictionary<int, HashSet<IntVec3>>();

	private static readonly HashSet<long> bandCellKeys = new HashSet<long>();

	private static readonly List<Section> bandSections = new List<Section>();

	private static int sampleMapId = int.MinValue;

	private static int sampleSignature = int.MinValue;

	private static int builtVersion = int.MinValue;

	private static int builtShoreVersion = int.MinValue;

	private static Map builtMap;

	private static float builtCold = float.NaN;

	private static float currentCold;

	private static float lastShoreCheck;

	private static float lastLogAt;

	private static bool warnedNoCommands;

	private static bool loggedFirstPaint;

	private static readonly HashSet<long> cellSet = new HashSet<long>();

	private static readonly List<object> bandCommands = new List<object>();

	private static int bandBuiltMap = int.MinValue;

	private static int bandBuiltSignature = int.MinValue;

	private static bool DebugLog
	{
		get
		{
			if (WavesCompatMod.Settings != null)
			{
				return WavesCompatMod.Settings.debugLog;
			}
			return false;
		}
	}

	internal static bool Active
	{
		get
		{
			if (WavesCompatMod.Settings != null && !WavesCompatMod.Settings.waveInVoid)
			{
				return WavesCompatMod.Settings.seamBandWaves;
			}
			return true;
		}
	}

	private static int BandFadeCells
	{
		get
		{
			if (WavesCompatMod.Settings != null)
			{
				return WavesCompatMod.Settings.seamBandFadeCells;
			}
			return 3;
		}
	}

	private static HashSet<IntVec3> SeamBandCells(Map map)
	{
		//IL_002a: Unknown result type (might be due to invalid IL or missing references)
		//IL_002f: Unknown result type (might be due to invalid IL or missing references)
		//IL_0087: Unknown result type (might be due to invalid IL or missing references)
		//IL_0077: Unknown result type (might be due to invalid IL or missing references)
		//IL_0045: Unknown result type (might be due to invalid IL or missing references)
		//IL_0064: Unknown result type (might be due to invalid IL or missing references)
		int uniqueID = map.uniqueID;
		if (seamBandByMap.TryGetValue(uniqueID, out var value))
		{
			if (value.Count <= 0)
			{
				return null;
			}
			return value;
		}
		HashSet<IntVec3> hashSet = new HashSet<IntVec3>();
		IntVec3 size = map.Size;
		var tCells = PerfProbe.Stamp();
		for (int i = 0; i < size.z; i++)
		{
			for (int j = 0; j < size.x; j++)
			{
				TerrainDef val = map.terrainGrid.TerrainAt(new IntVec3(j, 0, i));
				if (val != null && val.dontRender)
				{
					hashSet.Add(new IntVec3(j, 0, i));
				}
			}
		}
		seamBandByMap[uniqueID] = hashSet;
		PerfProbe.Add("seamBandCells", tCells);
		if (hashSet.Count <= 0)
		{
			return null;
		}
		return hashSet;
	}

	private static void EnsureBandSections(Map map, HashSet<IntVec3> band)
	{
		//IL_001b: Unknown result type (might be due to invalid IL or missing references)
		//IL_0020: Unknown result type (might be due to invalid IL or missing references)
		//IL_002e: Unknown result type (might be due to invalid IL or missing references)
		bandSections.Clear();
		HashSet<Section> hashSet = new HashSet<Section>();
		foreach (IntVec3 item in band)
		{
			MapDrawer mapDrawer = map.mapDrawer;
			Section val = ((mapDrawer != null) ? mapDrawer.SectionAt(item) : null);
			if (val != null && hashSet.Add(val))
			{
				bandSections.Add(val);
			}
		}
	}

	private static int BandSignature()
	{
		int num = 17 + bandSections.Count;
		foreach (Section bandSection in bandSections)
		{
			SectionLayer layer = bandSection.GetLayer(typeof(SectionLayer_Waves));
			if (layer?.subMeshes == null)
			{
				continue;
			}
			foreach (LayerSubMesh subMesh in ((MapDrawLayer)layer).subMeshes)
			{
				if (subMesh != null)
				{
					num = num * 31 + subMesh.verts.Count;
					num = num * 31 + (subMesh.finalized ? 1 : 0);
				}
			}
		}
		return num;
	}

	private static void SampleOwnWaveLayerCached(Map map, HashSet<IntVec3> band)
	{
		//IL_0120: Unknown result type (might be due to invalid IL or missing references)
		//IL_0125: Unknown result type (might be due to invalid IL or missing references)
		//IL_0127: Unknown result type (might be due to invalid IL or missing references)
		//IL_0137: Unknown result type (might be due to invalid IL or missing references)
		//IL_017a: Unknown result type (might be due to invalid IL or missing references)
		//IL_017f: Unknown result type (might be due to invalid IL or missing references)
		//IL_01b6: Unknown result type (might be due to invalid IL or missing references)
		//IL_01c4: Unknown result type (might be due to invalid IL or missing references)
		//IL_01c6: Unknown result type (might be due to invalid IL or missing references)
		//IL_019f: Unknown result type (might be due to invalid IL or missing references)
		if (sampleMapId != map.uniqueID)
		{
			bandSections.Clear();
			sampleMapId = map.uniqueID;
			sampleSignature = int.MinValue;
		}
		if (bandSections.Count == 0)
		{
			EnsureBandSections(map, band);
		}
		int num = BandSignature();
		if (num == sampleSignature)
		{
			return;
		}
		sampleSignature = num;
		cornerSamples.Clear();
		try
		{
			foreach (Section bandSection in bandSections)
			{
				SectionLayer layer = bandSection.GetLayer(typeof(SectionLayer_Waves));
				if (layer?.subMeshes == null || !((MapDrawLayer)layer).Visible)
				{
					continue;
				}
				foreach (LayerSubMesh subMesh in ((MapDrawLayer)layer).subMeshes)
				{
					if ((object)subMesh?.material == (object)null || subMesh.verts == null || subMesh.colors == null)
					{
						continue;
					}
					int num2 = IndexOfMaterial(subMesh.material);
					if (num2 < 0)
					{
						continue;
					}
					List<Vector3> verts = subMesh.verts;
					List<Color32> colors = subMesh.colors;
					for (int i = 0; i < verts.Count && i < colors.Count; i++)
					{
						Vector3 val = verts[i];
						long key = ((long)Mathf.RoundToInt(val.x) << 32) ^ (uint)Mathf.RoundToInt(val.z);
						if (!cornerSamples.TryGetValue(key, out var value))
						{
							value = new SampledCorner[layers.Count];
							cornerSamples[key] = value;
						}
						Color32 val2 = colors[i];
						if (!value[num2].valid || value[num2].alpha < val2.a)
						{
							value[num2] = new SampledCorner
							{
								alpha = val2.a,
								color = val2,
								valid = true
							};
						}
					}
				}
			}
		}
		catch (Exception ex)
		{
			if (DebugLog)
			{
				Log.Warning("[RimExodus.Compat] seam band sample failed: " + ex.Message);
			}
		}
	}

	private static bool TrySampleOwnCorner(int layerIndex, int x, int z, out SampledCorner sampled)
	{
		sampled = default(SampledCorner);
		// 2026-12-05 23:0x：void 格上的浪 alpha 被裁成 0 之后，最近的“有浪”样点可能超过 4 格。
		for (int i = 0; i <= 8; i++)
		{
			SampledCorner sampledCorner = default(SampledCorner);
			for (int j = -i; j <= i; j++)
			{
				for (int k = -i; k <= i; k++)
				{
					if (Math.Abs(j) != i && Math.Abs(k) != i)
					{
						continue;
					}
					long key = ((long)(x + j) << 32) ^ (uint)(z + k);
					if (cornerSamples.TryGetValue(key, out var value))
					{
						SampledCorner sampledCorner2 = value[layerIndex];
						if (sampledCorner2.valid && sampledCorner2.alpha != 0 && sampledCorner.alpha < sampledCorner2.alpha)
						{
							sampledCorner = sampledCorner2;
						}
					}
				}
			}
			if (sampledCorner.valid)
			{
				sampled = sampledCorner;
				return true;
			}
		}
		return false;
	}

	internal static void Install(Harmony harmony)
	{
		//IL_0045: Unknown result type (might be due to invalid IL or missing references)
		//IL_0051: Expected O, but got Unknown
		try
		{
			MethodInfo methodInfo = AccessTools.Method(typeof(SeamlessTileRenderer), "CollectSkyTintRects", (Type[])null, (Type[])null);
			if (methodInfo == null)
			{
				Log.Warning("[RimExodus.Compat] CollectSkyTintRects not found; void wave overlay off.");
				return;
			}
			harmony.Patch((MethodBase)methodInfo, (HarmonyMethod)null, new HarmonyMethod(AccessTools.Method(typeof(WaveBackdropOverlay), "Postfix", (Type[])null, (Type[])null)), (HarmonyMethod)null, (HarmonyMethod)null);
			Log.Warning("[RimExodus.Compat] void wave overlay bound.");
		}
		catch (Exception ex)
		{
			Log.Warning("[RimExodus.Compat] void wave overlay binding failed: " + ex.Message);
		}
	}

	private static void Postfix(SeamlessTileRenderer __instance)
	{
		Paint(__instance);
	}

	private static void Paint(SeamlessTileRenderer renderer)
	{
		//IL_010c: Unknown result type (might be due to invalid IL or missing references)
		//IL_0111: Unknown result type (might be due to invalid IL or missing references)
		//IL_01d1: Unknown result type (might be due to invalid IL or missing references)
		if (!Active || renderer == null || !Resolve())
		{
			return;
		}
		// 2026-12-06：`voidAsSea` 开启后，Waves 自己的岸线场已经把 void 圈算成海，宿主/邻图的浪层会
		// 自然铺到方框边；这层自绘的"缝里补浪"就成了重复劳动（还会和真浪叠出亮斑），直接让位。
		if (WavesCompatMod.Settings != null && WavesCompatMod.Settings.voidAsSea)
		{
			return;
		}
		Map map = ((MapComponent)renderer).map;
		if (map == null || map.Disposed || map != Find.CurrentMap || !WorldRendererUtility.DrawingMap)
		{
			return;
		}
		try
		{
			if (drawCommands == null || ownerRenderer != renderer)
			{
				drawCommands = AccessTools.Field(typeof(SeamlessTileRenderer), "drawCommands")?.GetValue(renderer) as IList;
				ownerRenderer = renderer;
				builtVersion = int.MinValue;
				if (drawCommands == null && !warnedNoCommands)
				{
					warnedNoCommands = true;
					Log.Warning("[RimExodus.Compat] void wave overlay: RimExodus drawCommands field not reachable; overlay off.");
				}
			}
			if (drawCommands == null)
			{
				return;
			}
			if (!loggedFirstPaint)
			{
				loggedFirstPaint = true;
				if (DebugLog)
				{
					Log.Warning("[RimExodus.Compat] void wave overlay active (drawCommands=" + drawCommands.Count + ", map=" + map.uniqueID + ").");
				}
			}
			ShoreLayout shore = WavesApi.Shore(map);
			if (!shore.IsValid)
			{
				return;
			}
			int num = (int)backdropVersionProp.GetValue(null);
			currentCold = 1f - Mathf.Clamp01((map.TileInfo.temperature + 6f) / 24f);
			float realtimeSinceStartup = Time.realtimeSinceStartup;
			if (num == builtVersion && builtMap == map && realtimeSinceStartup - lastShoreCheck > 2f)
			{
				lastShoreCheck = realtimeSinceStartup;
				if (shore.Version != builtShoreVersion)
				{
					builtVersion = int.MinValue;
				}
			}
			if (num == builtVersion && builtMap == map && builtShoreVersion == shore.Version && Mathf.Approximately(builtCold, currentCold))
			{
				Append();
				return;
			}
			var tRebuild = PerfProbe.Stamp();
			Rebuild(map, shore, num);
			PerfProbe.Add("overlayRebuild", tRebuild);
			Append();
		}
		catch (Exception ex)
		{
			ready = false;
			Log.WarningOnce("[RimExodus.Compat] void wave overlay disabled after failure: " + ex, 185424401);
		}
	}

	private static void Append()
	{
		for (int i = 0; i < commands.Count; i++)
		{
			drawCommands.Add(commands[i]);
		}
	}

	private static bool Resolve()
	{
		if (resolved)
		{
			return ready;
		}
		resolved = true;
		try
		{
			Type type = AccessTools.TypeByName("RimExodusBorderless.SeamlessViewBackdrop") ?? AccessTools.TypeByName("RimExodus.SeamlessViewBackdrop");
			backdropVersionProp = ((type != null) ? AccessTools.Property(type, "Version") : null);
			backdropCellsProp = ((type != null) ? AccessTools.Property(type, "Cells") : null);
			if (backdropVersionProp == null || backdropCellsProp == null)
			{
				resolveError = "SeamlessViewBackdrop not found (Borderless missing / RE build too old)";
				return false;
			}
			commandType = typeof(SeamlessTileRenderer).GetNestedType("TerrainDrawCommand", BindingFlags.NonPublic);
			if (commandType == null)
			{
				resolveError = "SeamlessTileRenderer.TerrainDrawCommand not found";
				return false;
			}
			meshField = commandType.GetField("mesh");
			materialField = commandType.GetField("material");
			matrixField = commandType.GetField("matrix");
			renderQueueField = commandType.GetField("renderQueue");
			renderLayerField = commandType.GetField("renderLayer");
			sequenceField = commandType.GetField("sequence");
			if (meshField == null || materialField == null || matrixField == null || renderQueueField == null || renderLayerField == null || sequenceField == null)
			{
				resolveError = "TerrainDrawCommand fields not found";
				return false;
			}
			Type type2 = AccessTools.TypeByName("RimWorldWaves.WaveMaterials");
			if (type2 == null)
			{
				resolveError = "RimWorldWaves.WaveMaterials not found";
				return false;
			}
			matWet = WaveMaterial(type2, "Wet");
			matWetTurned = WaveMaterial(type2, "WetTurned");
			matBody = WaveMaterial(type2, "Body");
			matWebOne = WaveMaterial(type2, "WebOne");
			matWebTwo = WaveMaterial(type2, "WebTwo");
			matLace = WaveMaterial(type2, "Lace");
			matLaceTurned = WaveMaterial(type2, "LaceTurned");
			matVeil = WaveMaterial(type2, "Veil");
			matVeilTurned = WaveMaterial(type2, "VeilTurned");
			matRoller = WaveMaterial(type2, "Roller");
			matRollerTurned = WaveMaterial(type2, "RollerTurned");
			matSwash = WaveMaterial(type2, "Swash");
			matSwashTurned = WaveMaterial(type2, "SwashTurned");
			wetAlpha = Alpha("WetAlpha");
			bodyAlpha = Alpha("BodyAlpha");
			openLaceAlpha = Alpha("OpenLaceAlpha");
			laceAlpha = Alpha("LaceAlpha");
			veilAlpha = Alpha("VeilAlpha");
			rollerAlpha = Alpha("RollerAlpha");
			swashAlpha = Alpha("SwashAlpha");
			patchWebOne = Alpha("PatchWebOne");
			patchWebTwo = Alpha("PatchWebTwo");
			patchLace = Alpha("PatchLace");
			swashUv = Uv("SwashUv");
			swashTurnedUv = Uv("SwashTurnedUv");
			bodyUv = Uv("BodyUv");
			webOneUv = Uv("WebOneUv");
			webTwoUv = Uv("WebTwoUv");
			laceUv = Uv("LaceUv");
			laceTurnedUv = Uv("LaceTurnedUv");
			shoreUv = Uv("ShoreUv");
			shoreTurnedUv = Uv("ShoreTurnedUv");
			waterColor = Color32At("WaterColor");
			if ((object)matLace == (object)null || laceAlpha == null || laceUv == null || waterColor == null)
			{
				resolveError = "required Waves members missing";
				return false;
			}
			BuildLayerTable();
			ready = layers.Count > 0;
			if (!ready)
			{
				resolveError = "empty layer table";
			}
			return ready;
		}
		catch (Exception ex)
		{
			resolveError = ex.Message;
			return false;
		}
		finally
		{
			if (!ready && resolveError != null)
			{
				Log.WarningOnce("[RimExodus.Compat] void wave overlay unavailable (" + resolveError + "); the seam keeps water only.", 185424402);
			}
		}
	}

	private static Material WaveMaterial(Type type, string name)
	{
		object? obj = AccessTools.Field(type, name)?.GetValue(null);
		return (Material)((obj is Material) ? obj : null);
	}

	private static Func<float, float, float> Alpha(string name)
	{
		MethodInfo methodInfo = AccessTools.Method(typeof(SectionLayer_Waves), name, new Type[2]
		{
			typeof(float),
			typeof(float)
		}, (Type[])null);
		if (methodInfo == null)
		{
			return null;
		}
		try
		{
			return (Func<float, float, float>)Delegate.CreateDelegate(typeof(Func<float, float, float>), methodInfo);
		}
		catch
		{
			return null;
		}
	}

	private static Func<float, float, float, Vector3> Uv(string name)
	{
		MethodInfo methodInfo = AccessTools.Method(typeof(SectionLayer_Waves), name, new Type[3]
		{
			typeof(float),
			typeof(float),
			typeof(float)
		}, (Type[])null);
		if (methodInfo == null)
		{
			return null;
		}
		try
		{
			return (Func<float, float, float, Vector3>)Delegate.CreateDelegate(typeof(Func<float, float, float, Vector3>), methodInfo);
		}
		catch
		{
			return null;
		}
	}

	private static Func<float, float, float, Color32> Color32At(string name)
	{
		MethodInfo methodInfo = AccessTools.Method(typeof(SectionLayer_Waves), name, new Type[3]
		{
			typeof(float),
			typeof(float),
			typeof(float)
		}, (Type[])null);
		if (methodInfo == null)
		{
			return null;
		}
		try
		{
			return (Func<float, float, float, Color32>)Delegate.CreateDelegate(typeof(Func<float, float, float, Color32>), methodInfo);
		}
		catch
		{
			return null;
		}
	}

	private static void BuildLayerTable()
	{
		layers.Clear();
		Add(matWet, wetAlpha, swashUv, tinted: false, 1, stopsAtStones: true, needsSlope: false, null, 0f, notFrozenPatch: true);
		Add(matWetTurned, wetAlpha, swashTurnedUv, tinted: false, 2, stopsAtStones: true, needsSlope: false, null, 0f, notFrozenPatch: true);
		Add(matBody, bodyAlpha, bodyUv, tinted: true, 0, stopsAtStones: false, needsSlope: false, null, 0f, notFrozenPatch: false);
		Add(matWebOne, openLaceAlpha, webOneUv, tinted: false, 0, stopsAtStones: false, needsSlope: false, patchWebOne, 0.001f, notFrozenPatch: false);
		Add(matWebTwo, openLaceAlpha, webTwoUv, tinted: false, 0, stopsAtStones: false, needsSlope: false, patchWebTwo, 0.001f, notFrozenPatch: false);
		Add(matLace, laceAlpha, laceUv, tinted: false, 1, stopsAtStones: false, needsSlope: true, patchLace, 0.002f, notFrozenPatch: false);
		Add(matLaceTurned, laceAlpha, laceTurnedUv, tinted: false, 2, stopsAtStones: false, needsSlope: true, patchLace, 0.002f, notFrozenPatch: false);
		Add(matVeil, veilAlpha, shoreUv, tinted: true, 1, stopsAtStones: false, needsSlope: false, null, 0.003f, notFrozenPatch: false);
		Add(matVeilTurned, veilAlpha, shoreTurnedUv, tinted: true, 2, stopsAtStones: false, needsSlope: false, null, 0.003f, notFrozenPatch: false);
		Add(matRoller, rollerAlpha, shoreUv, tinted: false, 1, stopsAtStones: false, needsSlope: true, null, 0.004f, notFrozenPatch: false);
		Add(matRollerTurned, rollerAlpha, shoreTurnedUv, tinted: false, 2, stopsAtStones: false, needsSlope: true, null, 0.004f, notFrozenPatch: false);
		Add(matSwash, swashAlpha, swashUv, tinted: false, 1, stopsAtStones: true, needsSlope: false, null, 0.01f, notFrozenPatch: false);
		Add(matSwashTurned, swashAlpha, swashTurnedUv, tinted: false, 2, stopsAtStones: true, needsSlope: false, null, 0.01f, notFrozenPatch: false);
	}

	private static void Add(Material material, Func<float, float, float> alpha, Func<float, float, float, Vector3> uv, bool tinted, int turned, bool stopsAtStones, bool needsSlope, Func<float, float, float> patch, float altitudeOffset, bool notFrozenPatch)
	{
		if (!((object)material == (object)null) && alpha != null && uv != null)
		{
			layers.Add(new Layer
			{
				material = material,
				alpha = alpha,
				uv = uv,
				tinted = tinted,
				turned = turned,
				stopsAtStones = stopsAtStones,
				needsSlope = needsSlope,
				patch = patch,
				altitudeOffset = altitudeOffset,
				notFrozenPatch = notFrozenPatch
			});
		}
	}

	private static void AddCell(IntVec3 cell)
	{
		//IL_0000: Unknown result type (might be due to invalid IL or missing references)
		//IL_000a: Unknown result type (might be due to invalid IL or missing references)
		//IL_0026: Unknown result type (might be due to invalid IL or missing references)
		long item = ((long)cell.x << 32) ^ (uint)cell.z;
		if (cellSet.Add(item))
		{
			cells.Add(cell);
		}
	}

	private static void AppendBand(Map map, ShoreLayout shore)
	{
		//IL_0056: Unknown result type (might be due to invalid IL or missing references)
		if (WavesCompatMod.Settings != null && !WavesCompatMod.Settings.seamBandWaves)
		{
			return;
		}
		// 2026-12-06：岸线场已把 void 算成海（`voidAsSea`）时，这条"自绘补浪带"没有存在意义。
		if (WavesCompatMod.Settings != null && WavesCompatMod.Settings.voidAsSea)
		{
			return;
		}
		HashSet<IntVec3> hashSet = SeamBandCells(map);
		if (hashSet != null && hashSet.Count != 0)
		{
			if (bandSections.Count == 0)
			{
				EnsureBandSections(map, hashSet);
			}
			int num = BandSignature();
			if (bandBuiltMap != map.uniqueID || bandBuiltSignature != num)
			{
				BuildBand(map, shore, hashSet, num);
				ReportBand();
			}
			for (int i = 0; i < bandCommands.Count; i++)
			{
				commands.Add(bandCommands[i]);
			}
		}
	}

	internal static void ReportBand()
	{
		if (bandReported) return;
		bandReported = true;
		Log.Warning("[RimExodus.Compat] band stats: checked=" + bandChecked + " skippedCoverage=" + bandSkippedCoverage + " painted=" + bandPainted);
	}

	private static float FadeForCorner(Map map, HashSet<IntVec3> band, int x, int z)
	{
		//IL_0041: Unknown result type (might be due to invalid IL or missing references)
		//IL_004c: Unknown result type (might be due to invalid IL or missing references)
		//IL_005b: Unknown result type (might be due to invalid IL or missing references)
		int bandFadeCells = BandFadeCells;
		if (bandFadeCells <= 0)
		{
			return 1f;
		}
		IntVec3 val = default(IntVec3);
		for (int i = 1; i <= bandFadeCells; i++)
		{
			for (int j = -i; j <= i; j++)
			{
				for (int k = -i; k <= i; k++)
				{
					if (Math.Abs(j) != i && Math.Abs(k) != i)
					{
						continue;
					}
					val = new IntVec3(x + j, 0, z + k);
					if (GenGrid.InBounds(val, map) && !band.Contains(val))
					{
						TerrainDef val2 = map.terrainGrid.TerrainAt(val);
						if (val2 != null && !val2.dontRender)
						{
							return 0.3f + 0.7f * ((float)i / (float)bandFadeCells);
						}
					}
				}
			}
		}
		return 0f;
	}

	private static CornerResult ScaleAlpha(CornerResult c, float scale)
	{
		c.alpha = (byte)Mathf.Clamp(Mathf.RoundToInt((float)(int)c.alpha * scale), 0, 255);
		return c;
	}

	/// <summary>该格在某张图里是否是它自己的虚空格（六边形外，不参与绘制）。</summary>
	private static bool IsVoidCellIn(Map map, IntVec3 cell)
	{
		if (map == null || !cell.InBounds(map)) return true;
		try
		{
			var def = map.terrainGrid.TerrainAt(cell);
			return def == null || def.dontRender;
		}
		catch
		{
			return true;
		}
	}

	private const bool NeighbourCoverageTrusted = false;
	private static int bandChecked;
	private static int bandPainted;
	private static int bandSkippedCoverage;
	private static bool bandReported;

	private static bool WaveLayerCoversAnywhere(Map host, IntVec3 cell)
	{
		try
		{
			// 本图/邻图自己的虚空格上即使有浪层几何也**不会显示**（被六边形裁掉），不能算"已覆盖"。
			if (!IsVoidCellIn(host, cell) && WaveCoverage.Covered(host, cell))
			{
				return true;
			}

			// 2026-12-05 23:0x（方案1 改造）：**不再把"邻图浪层有几何"当成已覆盖**。
			// 实测（关掉本图水面层后那条缝是黑的）邻图这些格虽然有浪层几何，但**不出像素**
			// （RE/Borderless 只画邻图自身有效区的部分）。所以只参考本图覆盖，缝里由我们补浪。
			if (NeighbourCoverageTrusted)
			{
				var drawn = WaveClip.Drawn;
				for (var i = 0; i < drawn.Count; i++)
				{
					var neighbour = drawn[i];
					var local = cell - neighbour.Offset;
					if (!IsVoidCellIn(neighbour.Map, local) && WaveCoverage.Covered(neighbour.Map, local))
					{
						return true;
					}
				}
			}
		}
		catch
		{
		}

		return false;
	}

	private static void BuildBand(Map map, ShoreLayout shore, HashSet<IntVec3> band, int signature)
	{
		//IL_0067: Unknown result type (might be due to invalid IL or missing references)
		//IL_006c: Unknown result type (might be due to invalid IL or missing references)
		//IL_006e: Unknown result type (might be due to invalid IL or missing references)
		//IL_0070: Unknown result type (might be due to invalid IL or missing references)
		//IL_0077: Unknown result type (might be due to invalid IL or missing references)
		//IL_0085: Unknown result type (might be due to invalid IL or missing references)
		//IL_0087: Unknown result type (might be due to invalid IL or missing references)
		//IL_008e: Unknown result type (might be due to invalid IL or missing references)
		//IL_009e: Unknown result type (might be due to invalid IL or missing references)
		//IL_00a0: Unknown result type (might be due to invalid IL or missing references)
		//IL_00a9: Unknown result type (might be due to invalid IL or missing references)
		//IL_00b9: Unknown result type (might be due to invalid IL or missing references)
		//IL_00bb: Unknown result type (might be due to invalid IL or missing references)
		//IL_00c4: Unknown result type (might be due to invalid IL or missing references)
		//IL_01a9: Unknown result type (might be due to invalid IL or missing references)
		//IL_0108: Unknown result type (might be due to invalid IL or missing references)
		//IL_010f: Unknown result type (might be due to invalid IL or missing references)
		//IL_0126: Unknown result type (might be due to invalid IL or missing references)
		//IL_012d: Unknown result type (might be due to invalid IL or missing references)
		//IL_0146: Unknown result type (might be due to invalid IL or missing references)
		//IL_014f: Unknown result type (might be due to invalid IL or missing references)
		//IL_0168: Unknown result type (might be due to invalid IL or missing references)
		//IL_0171: Unknown result type (might be due to invalid IL or missing references)
		bandChecked = 0;
		bandSkippedCoverage = 0;
		bandPainted = 0;
		bandBuiltMap = map.uniqueID;
		bandBuiltSignature = signature;
		bandCommands.Clear();
		SampleOwnWaveLayerCached(map, band);
		float num = Altitudes.AltitudeFor((AltitudeLayer)3);
		for (int i = 0; i < layers.Count; i++)
		{
			Layer layer = layers[i];
			Bucket bucket = new Bucket
			{
				material = layer.material
			};
			float y = num + layer.altitudeOffset;
			foreach (IntVec3 item in band)
			{
				// 2026-12-05：只补"有水无浪"的缝。若任何已绘制地图（本图或邻图）的浪层在这一格本来就有几何，
				// 就绝不能再画——之前整片盲铺正是"我们的浪盖住邻图的浪"的根因。
				if (i == 0)
				{
					bandChecked++;
					if (WaveLayerCoversAnywhere(map, item)) bandSkippedCoverage++;
				}

				if (WaveLayerCoversAnywhere(map, item))
				{
					continue;
				}

				CornerResult cornerResult = SampleCorner(shore, i, item.x, item.z);
				CornerResult cornerResult2 = SampleCorner(shore, i, item.x, item.z + 1);
				CornerResult cornerResult3 = SampleCorner(shore, i, item.x + 1, item.z + 1);
				CornerResult cornerResult4 = SampleCorner(shore, i, item.x + 1, item.z);
				if (cornerResult.alpha == 0 && cornerResult2.alpha == 0 && cornerResult3.alpha == 0 && cornerResult4.alpha == 0)
				{
					continue;
				}
				if (BandFadeCells > 0)
				{
					cornerResult = ScaleAlpha(cornerResult, FadeForCorner(map, band, item.x, item.z));
					cornerResult2 = ScaleAlpha(cornerResult2, FadeForCorner(map, band, item.x, item.z + 1));
					cornerResult3 = ScaleAlpha(cornerResult3, FadeForCorner(map, band, item.x + 1, item.z + 1));
					cornerResult4 = ScaleAlpha(cornerResult4, FadeForCorner(map, band, item.x + 1, item.z));
					if (cornerResult.alpha == 0 && cornerResult2.alpha == 0 && cornerResult3.alpha == 0 && cornerResult4.alpha == 0)
					{
						continue;
					}
				}
				bandPainted++;
				AppendQuad(bucket, item, y, cornerResult, cornerResult2, cornerResult3, cornerResult4, layer.uv);
			}
			if (bucket.tris.Count != 0)
			{
				Upload(bucket);
				bandCommands.Add(CreateCommand(bucket));
			}
		}
	}

	private static void Rebuild(Map map, ShoreLayout shore, int version)
	{
		//IL_0064: Unknown result type (might be due to invalid IL or missing references)
		//IL_0122: Unknown result type (might be due to invalid IL or missing references)
		//IL_0127: Unknown result type (might be due to invalid IL or missing references)
		//IL_012b: Unknown result type (might be due to invalid IL or missing references)
		//IL_0278: Unknown result type (might be due to invalid IL or missing references)
		//IL_013e: Unknown result type (might be due to invalid IL or missing references)
		//IL_0145: Unknown result type (might be due to invalid IL or missing references)
		//IL_0156: Unknown result type (might be due to invalid IL or missing references)
		//IL_0159: Unknown result type (might be due to invalid IL or missing references)
		//IL_0160: Unknown result type (might be due to invalid IL or missing references)
		//IL_016e: Unknown result type (might be due to invalid IL or missing references)
		//IL_0171: Unknown result type (might be due to invalid IL or missing references)
		//IL_0178: Unknown result type (might be due to invalid IL or missing references)
		//IL_0188: Unknown result type (might be due to invalid IL or missing references)
		//IL_018b: Unknown result type (might be due to invalid IL or missing references)
		//IL_0194: Unknown result type (might be due to invalid IL or missing references)
		//IL_01a4: Unknown result type (might be due to invalid IL or missing references)
		//IL_01a7: Unknown result type (might be due to invalid IL or missing references)
		//IL_01b0: Unknown result type (might be due to invalid IL or missing references)
		//IL_01e4: Unknown result type (might be due to invalid IL or missing references)
		//IL_03a1: Unknown result type (might be due to invalid IL or missing references)
		builtVersion = version;
		builtShoreVersion = shore.Version;
		builtMap = map;
		builtCold = currentCold;
		commands.Clear();
		sampleCache.Clear();
		cells.Clear();
		cellSet.Clear();
		if (backdropCellsProp.GetValue(null) is IReadOnlyList<IntVec3> readOnlyList)
		{
			for (int i = 0; i < readOnlyList.Count; i++)
			{
				AddCell(readOnlyList[i]);
			}
		}
		for (int j = 0; j < bucketOrder.Count; j++)
		{
			Bucket bucket = bucketOrder[j];
			bucket.verts.Clear();
			bucket.colors.Clear();
			bucket.uvs.Clear();
			bucket.tris.Clear();
		}
		if (cells.Count == 0)
		{
			return;
		}
		float num = Altitudes.AltitudeFor((AltitudeLayer)3);
		for (int k = 0; k < layers.Count; k++)
		{
			Layer layer = layers[k];
			Bucket bucket2 = BucketFor(layer.material);
			float y = num + layer.altitudeOffset;
			cornerCache.Clear();
			for (int l = 0; l < cells.Count; l++)
			{
				IntVec3 val = cells[l];
				if (shore.HasRow(val.z) && !shore.Covered(val.x, val.z))
				{
					CornerResult c = Corner(shore, layer, val.x, val.z);
					CornerResult c2 = Corner(shore, layer, val.x, val.z + 1);
					CornerResult c3 = Corner(shore, layer, val.x + 1, val.z + 1);
					CornerResult c4 = Corner(shore, layer, val.x + 1, val.z);
					if (c.alpha != 0 || c2.alpha != 0 || c3.alpha != 0 || c4.alpha != 0)
					{
						AppendQuad(bucket2, val, y, c, c2, c3, c4, layer.uv);
					}
				}
			}
		}
		for (int m = 0; m < bucketOrder.Count; m++)
		{
			Bucket bucket3 = bucketOrder[m];
			if (bucket3.tris.Count != 0)
			{
				Upload(bucket3);
				commands.Add(CreateCommand(bucket3));
			}
		}
		AppendBand(map, shore);
		if (!DebugLog || !(Time.realtimeSinceStartup - lastLogAt > 20f))
		{
			return;
		}
		lastLogAt = Time.realtimeSinceStartup;
		int num2 = 0;
		int num3 = 0;
		for (int n = 0; n < bucketOrder.Count; n++)
		{
			int num4 = bucketOrder[n].tris.Count / 6;
			if (num4 > 0)
			{
				num3++;
			}
			num2 += num4;
		}
		Log.Warning("[RimExodus.Compat] void waves: cells=" + cells.Count + " quads=" + num2 + " layers=" + num3 + "/" + layers.Count + " meshes=" + commands.Count + " shoreVersion=" + shore.Version + " " + DescribeSample(shore));
	}

	private static string DescribeSample(ShoreLayout shore)
	{
		//IL_0037: Unknown result type (might be due to invalid IL or missing references)
		//IL_003c: Unknown result type (might be due to invalid IL or missing references)
		//IL_0094: Unknown result type (might be due to invalid IL or missing references)
		//IL_009a: Unknown result type (might be due to invalid IL or missing references)
		//IL_00c1: Unknown result type (might be due to invalid IL or missing references)
		//IL_00c7: Unknown result type (might be due to invalid IL or missing references)
		//IL_00ef: Unknown result type (might be due to invalid IL or missing references)
		//IL_00f5: Unknown result type (might be due to invalid IL or missing references)
		//IL_0155: Unknown result type (might be due to invalid IL or missing references)
		//IL_015a: Unknown result type (might be due to invalid IL or missing references)
		//IL_015c: Unknown result type (might be due to invalid IL or missing references)
		//IL_015f: Unknown result type (might be due to invalid IL or missing references)
		//IL_0166: Unknown result type (might be due to invalid IL or missing references)
		//IL_0177: Unknown result type (might be due to invalid IL or missing references)
		//IL_017a: Unknown result type (might be due to invalid IL or missing references)
		//IL_0181: Unknown result type (might be due to invalid IL or missing references)
		//IL_0199: Unknown result type (might be due to invalid IL or missing references)
		//IL_019c: Unknown result type (might be due to invalid IL or missing references)
		//IL_01a5: Unknown result type (might be due to invalid IL or missing references)
		//IL_01b8: Unknown result type (might be due to invalid IL or missing references)
		//IL_01bb: Unknown result type (might be due to invalid IL or missing references)
		//IL_01c4: Unknown result type (might be due to invalid IL or missing references)
		if (cells.Count == 0)
		{
			return "sample=-";
		}
		try
		{
			string text = string.Empty;
			for (int i = 0; i < 3; i++)
			{
				int index = (cells.Count - 1) * i / 2;
				IntVec3 val = cells[index];
				text = text + ((i == 0) ? " " : " ; ") + "c=" + val.x + "," + val.z + " d=" + shore.Corner(val.x, val.z).ToString("F1") + " s=" + shore.Strength(val.x, val.z).ToString("F2") + " r=" + shore.Reach(val.x, val.z).ToString("F2");
			}
			for (int j = 0; j < layers.Count; j++)
			{
				Layer layer = layers[j];
				cornerCache.Clear();
				int num = 0;
				int num2 = 0;
				for (int k = 0; k < cells.Count; k++)
				{
					IntVec3 val2 = cells[k];
					byte b = Math.Max(Math.Max(Corner(shore, layer, val2.x, val2.z).alpha, Corner(shore, layer, val2.x, val2.z + 1).alpha), Math.Max(Corner(shore, layer, val2.x + 1, val2.z + 1).alpha, Corner(shore, layer, val2.x + 1, val2.z).alpha));
					if (b != 0)
					{
						num++;
						if (b > num2)
						{
							num2 = b;
						}
					}
				}
				text = text + " | L" + j + ":" + num + "/" + num2;
			}
			cornerCache.Clear();
			return text;
		}
		catch (Exception ex)
		{
			return "sample failed: " + ex.Message;
		}
	}

	private static CornerResult Corner(ShoreLayout shore, Layer layer, int x, int z)
	{
		//IL_001a: Unknown result type (might be due to invalid IL or missing references)
		//IL_0062: Unknown result type (might be due to invalid IL or missing references)
		//IL_004e: Unknown result type (might be due to invalid IL or missing references)
		//IL_0067: Unknown result type (might be due to invalid IL or missing references)
		//IL_0138: Unknown result type (might be due to invalid IL or missing references)
		//IL_013a: Unknown result type (might be due to invalid IL or missing references)
		long key = ((long)x << 32) ^ (uint)z;
		if (cornerCache.TryGetValue(key, out var value))
		{
			return value;
		}
		EdgeSample edgeSample = ProjectedSample(shore, x, z);
		float distance = edgeSample.distance;
		float strength = edgeSample.strength;
		Color32 tint = (Color32)(layer.tinted ? waterColor(distance, strength, currentCold) : new Color32(byte.MaxValue, byte.MaxValue, byte.MaxValue, byte.MaxValue));
		float num = ((layer.turned == 0) ? 1f : ((layer.turned == 1) ? edgeSample.alongFirst : (1f - edgeSample.alongFirst)));
		num *= edgeSample.reach;
		if (layer.patch != null)
		{
			num *= layer.patch(x, z);
		}
		if (layer.notFrozenPatch && edgeSample.frozen)
		{
			num = 0f;
		}
		if (layer.needsSlope)
		{
			num *= edgeSample.waveSlope;
		}
		if (layer.stopsAtStones && edgeSample.blocked)
		{
			num = 0f;
		}
		CornerResult cornerResult = new CornerResult
		{
			alpha = (byte)Mathf.Clamp(Mathf.RoundToInt(layer.alpha(distance, strength) * num * 255f), 0, 255),
			tint = tint,
			waveDistance = edgeSample.waveDistance
		};
		cornerCache[key] = cornerResult;
		return cornerResult;
	}

	private static EdgeSample ProjectedSample(ShoreLayout shore, int x, int z)
	{
		//IL_002d: Unknown result type (might be due to invalid IL or missing references)
		//IL_0032: Unknown result type (might be due to invalid IL or missing references)
		//IL_0035: Unknown result type (might be due to invalid IL or missing references)
		//IL_0046: Unknown result type (might be due to invalid IL or missing references)
		//IL_0023: Unknown result type (might be due to invalid IL or missing references)
		//IL_008f: Unknown result type (might be due to invalid IL or missing references)
		//IL_0073: Unknown result type (might be due to invalid IL or missing references)
		long key = ((long)x << 32) ^ (uint)z;
		if (sampleCache.TryGetValue(key, out var value))
		{
			return value;
		}
		Map currentMap = Find.CurrentMap;
		if (currentMap == null)
		{
			return RawSample(shore, x, z);
		}
		IntVec3 size = currentMap.Size;
		int num = Mathf.Clamp(x, 0, size.x - 1);
		int num2 = Mathf.Clamp(z, 0, size.z - 1);
		int num3 = Mathf.Max(Mathf.Abs(x - num), Mathf.Abs(z - num2));
		EdgeSample edgeSample;
		if (num3 > 0)
		{
			edgeSample = RawSample(shore, num, num2);
			edgeSample.distance += num3;
		}
		else
		{
			edgeSample = RawSample(shore, x, z);
		}
		sampleCache[key] = edgeSample;
		return edgeSample;
	}

	private static EdgeSample RawSample(ShoreLayout shore, int x, int z)
	{
		return new EdgeSample
		{
			distance = shore.Corner(x, z),
			strength = shore.Strength(x, z),
			reach = shore.Reach(x, z),
			alongFirst = shore.AlongFirstDirection(x, z),
			waveDistance = shore.WaveDistance(x, z),
			waveSlope = shore.WaveSlope(x, z),
			blocked = shore.Blocked(x, z),
			frozen = shore.Frozen(x, z)
		};
	}

	private static int IndexOfMaterial(Material material)
	{
		for (int i = 0; i < layers.Count; i++)
		{
			if (layers[i].material == material)
			{
				return i;
			}
		}
		return -1;
	}

	private static CornerResult SampleCorner(ShoreLayout shore, int layerIndex, int x, int z)
	{
		//IL_0056: Unknown result type (might be due to invalid IL or missing references)
		//IL_005b: Unknown result type (might be due to invalid IL or missing references)
		//IL_0032: Unknown result type (might be due to invalid IL or missing references)
		//IL_0037: Unknown result type (might be due to invalid IL or missing references)
		if (!TrySampleOwnCorner(layerIndex, x, z, out var sampled))
		{
			return new CornerResult
			{
				alpha = 0,
				tint = new Color32(byte.MaxValue, byte.MaxValue, byte.MaxValue, byte.MaxValue)
			};
		}
		return new CornerResult
		{
			alpha = sampled.alpha,
			tint = sampled.color,
			waveDistance = shore.WaveDistance(x, z)
		};
	}

	private static void AppendQuad(Bucket bucket, IntVec3 cell, float y, CornerResult c0, CornerResult c1, CornerResult c2, CornerResult c3, Func<float, float, float, Vector3> uvAt)
	{
		//IL_000d: Unknown result type (might be due to invalid IL or missing references)
		//IL_0013: Unknown result type (might be due to invalid IL or missing references)
		//IL_0023: Unknown result type (might be due to invalid IL or missing references)
		//IL_0029: Unknown result type (might be due to invalid IL or missing references)
		//IL_003c: Unknown result type (might be due to invalid IL or missing references)
		//IL_0044: Unknown result type (might be due to invalid IL or missing references)
		//IL_0057: Unknown result type (might be due to invalid IL or missing references)
		//IL_005f: Unknown result type (might be due to invalid IL or missing references)
		int count = bucket.verts.Count;
		AppendVertex(bucket, cell.x, cell.z, y, c0, uvAt);
		AppendVertex(bucket, cell.x, cell.z + 1, y, c1, uvAt);
		AppendVertex(bucket, cell.x + 1, cell.z + 1, y, c2, uvAt);
		AppendVertex(bucket, cell.x + 1, cell.z, y, c3, uvAt);
		bucket.tris.Add(count);
		bucket.tris.Add(count + 2);
		bucket.tris.Add(count + 3);
		bucket.tris.Add(count);
		bucket.tris.Add(count + 1);
		bucket.tris.Add(count + 2);
	}

	private static void AppendVertex(Bucket bucket, int x, int z, float y, CornerResult corner, Func<float, float, float, Vector3> uvAt)
	{
		//IL_000b: Unknown result type (might be due to invalid IL or missing references)
		//IL_001d: Unknown result type (might be due to invalid IL or missing references)
		//IL_0029: Unknown result type (might be due to invalid IL or missing references)
		//IL_0035: Unknown result type (might be due to invalid IL or missing references)
		//IL_0046: Unknown result type (might be due to invalid IL or missing references)
		//IL_0063: Unknown result type (might be due to invalid IL or missing references)
		bucket.verts.Add(new Vector3((float)x, y, (float)z));
		bucket.colors.Add(new Color32(corner.tint.r, corner.tint.g, corner.tint.b, corner.alpha));
		bucket.uvs.Add(uvAt(x, z, corner.waveDistance));
	}

	private static Bucket BucketFor(Material material)
	{
		if (!buckets.TryGetValue(material, out var value))
		{
			value = new Bucket
			{
				material = material
			};
			buckets[material] = value;
			bucketOrder.Add(value);
		}
		return value;
	}

	private static void Upload(Bucket bucket)
	{
		//IL_000f: Unknown result type (might be due to invalid IL or missing references)
		//IL_0014: Unknown result type (might be due to invalid IL or missing references)
		//IL_0034: Expected O, but got Unknown
		if ((object)bucket.mesh == (object)null)
		{
			bucket.mesh = new Mesh
			{
				name = "RimExodusWaves_VoidWaves_" + bucket.material.name
			};
			try
			{
				bucket.mesh.MarkDynamic();
			}
			catch
			{
			}
		}
		Mesh mesh = bucket.mesh;
		mesh.Clear();
		mesh.SetVertices(bucket.verts);
		mesh.SetColors(bucket.colors);
		mesh.SetUVs(0, bucket.uvs, 0, bucket.uvs.Count);
		mesh.SetTriangles(bucket.tris, 0);
		mesh.RecalculateBounds();
	}

	private static object CreateCommand(Bucket bucket)
	{
		//IL_0034: Unknown result type (might be due to invalid IL or missing references)
		object obj = Activator.CreateInstance(commandType, nonPublic: true);
		meshField.SetValue(obj, bucket.mesh);
		materialField.SetValue(obj, bucket.material);
		matrixField.SetValue(obj, Matrix4x4.identity);
		renderQueueField.SetValue(obj, bucket.material.renderQueue);
		renderLayerField.SetValue(obj, 0);
		sequenceField.SetValue(obj, 0);
		return obj;
	}
    }
}
