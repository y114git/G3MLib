using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ImageMagick;
using G3MLib.Analyzer.Decompiler;
using G3MLib.DataFile;
using G3MLib.DataFile.Decompiler;
using G3MLib.DataFile.Models;

namespace G3MLib.Modding.Merging;

public class MergeOptions
{
	public string? OutputPath { get; set; }
	public string? ApplyPath { get; set; }
	public bool UseCodeMerge { get; set; }
	public bool UsePropertyMerge { get; set; }
	public bool UseSequentialMerge { get; set; }
	public string? ReportPath { get; set; }
	public G3MCacheOptions? CacheOptions { get; set; }
}

public class MergeResult
{
	public bool Success { get; set; }
	public string? Error { get; set; }
	public string? OutputPath { get; set; }
	public int TotalConflicts { get; set; }
	public int AutoMerged { get; set; }
}

public static partial class MergeService
{
	private const int DataFileBufferSize = 1024 * 1024;
	private const string MemoryFailurePrefix = "Out of memory while merging: ";

	private static FileStream OpenDataReadStream(string path) =>
		new(path, FileMode.Open, FileAccess.Read, FileShare.Read, DataFileBufferSize, FileOptions.SequentialScan);

	private static Task WriteDataFileAsync(string path, GameMakerData data) =>
		AtomicFile.WriteAsync(path, stream => GameMakerIO.WriteAsync(stream, data), DataFileBufferSize);

	private static int GetNormalizationConcurrency(bool lowMemory)
	{
		if (lowMemory)
			return 1;

		var memoryBudget = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
		return memoryBudget >= 8L * 1024 * 1024 * 1024 ? 2 : 1;
	}

	private static bool IsOutOfMemory(Exception exception) =>
		exception is OutOfMemoryException ||
		exception is AggregateException aggregate && aggregate.Flatten().InnerExceptions.Any(IsOutOfMemory);

	private static readonly HashSet<string> s_codeSensitiveResourceTypes = new(StringComparer.OrdinalIgnoreCase)
	{
		"CodeEntries",
		"Scripts",
		"GlobalScripts",
		"Functions",
		"Variables",
		"GeneralInfo"
	};

	private static readonly (string Section, Func<PatchAssetRemaps, Dictionary<int, int>> Target)[] s_assetRemapSections =
	[
		("objects", r => r.Objects),
		("sprites", r => r.Sprites),
		("sounds", r => r.Sounds),
		("backgrounds", r => r.Backgrounds),
		("paths", r => r.Paths),
		("scripts", r => r.Scripts),
		("fonts", r => r.Fonts),
		("rooms", r => r.Rooms),
		("timelines", r => r.Timelines),
		("shaders", r => r.Shaders),
		("extensions", r => r.Extensions),
		("audiogroups", r => r.AudioGroups)
	];

	private sealed record ConflictEntry(
		string File, string Status, string Strategy, string Winner, string? Details = null, string? Diff = null);

	private sealed record ResourceTouchKey(string ResourceType, string ResourceName);

	private sealed class PatchAssetRemaps
	{
		public Dictionary<int, int> Objects { get; } = [];
		public Dictionary<int, int> Sprites { get; } = [];
		public Dictionary<int, int> Sounds { get; } = [];
		public Dictionary<int, int> Backgrounds { get; } = [];
		public Dictionary<int, int> Paths { get; } = [];
		public Dictionary<int, int> Scripts { get; } = [];
		public Dictionary<int, int> Fonts { get; } = [];
		public Dictionary<int, int> Timelines { get; } = [];
		public Dictionary<int, int> Rooms { get; } = [];
		public Dictionary<int, int> Shaders { get; } = [];
		public Dictionary<int, int> Extensions { get; } = [];
		public Dictionary<int, int> AudioGroups { get; } = [];
		public HashSet<string> ShiftedAssetNames { get; } = new(StringComparer.Ordinal);
		public Dictionary<string, int> ShiftedAssetNameIndices { get; } = new(StringComparer.Ordinal);

		public bool HasAny =>
			Objects.Count > 0 || Sprites.Count > 0 || Sounds.Count > 0 ||
			Backgrounds.Count > 0 || Paths.Count > 0 || Scripts.Count > 0 ||
			Fonts.Count > 0 || Timelines.Count > 0 || Rooms.Count > 0 ||
			Shaders.Count > 0 || Extensions.Count > 0 || AudioGroups.Count > 0 ||
			ShiftedAssetNameIndices.Count > 0;
	}

	private static bool RequiresPatchConversion(string path)
	{
		var ext = Path.GetExtension(path).ToLowerInvariant();
		return ext is not ".g3mpatch" and not ".zip";
	}

	private static ValueTask<(Dictionary<string, Dictionary<string, string>> Hashes, DataFileInfo Info, Dictionary<string, Dictionary<string, int>> NameCounts, Dictionary<string, IReadOnlyList<string>> OrderedNames)> GetOriginalSnapshotAsync(GameMakerData data, string path, G3MCacheOptions? cacheOptions)
	{
		// A cache without the content checks is hashed again, so patches made from it can tell what they could read.
		var cached = G3MCacheService.TryReadDataCache(path, cacheOptions);
		if (cached?.Content != null)
		{
			return ValueTask.FromResult((cached.ResourceHashes, cached.DataInfo, cached.ResourceNameCounts, G3MCacheService.ToReadOnlyOrderNames(cached.OrderSensitiveNames)));
		}
		return GetUncachedOriginalSnapshotAsync(data, path, cacheOptions);
	}

	private static async ValueTask<(Dictionary<string, Dictionary<string, string>> Hashes, DataFileInfo Info, Dictionary<string, Dictionary<string, int>> NameCounts, Dictionary<string, IReadOnlyList<string>> OrderedNames)> GetUncachedOriginalSnapshotAsync(GameMakerData data, string path, G3MCacheOptions? cacheOptions)
	{
		var set = ResourceHashService.HashAllWithContent(data, path);
		var hashes = set.Hashes;
		var nameCounts = PatchService.GetResourceNameCountsForReuse(data);
		var orderedNames = PatchService.GetOrderSensitiveResourceNamesForReuse(data);
		DataFileInfo info = new()
		{
			Filename = Path.GetFileName(path),
			Size = new FileInfo(path).Length,
			Md5 = await HashService.ComputeFileHashAsync(path).ConfigureAwait(false),
			BytecodeVersion = data.GeneralInfo?.BytecodeVersion ?? 0,
			GmsVersion = GeneralInfoUtil.GetVersionDisplay(data.GeneralInfo),
			GeneralInfo = GeneralInfoUtil.ExtractGeneralInfo(data),
			AudioGroupFiles = [.. PatchInputService.ExternalAudioGroupPaths(data)]
		};
		await G3MCacheService.WriteDataCacheAsync(path, info, hashes, nameCounts, orderedNames, cacheOptions).ConfigureAwait(false);
		return (hashes, info, nameCounts, orderedNames);
	}

	private static async Task<G3MPatchManifest?> TryReadPatchManifestAsync(string patchPath)
	{
		try
		{
#pragma warning disable CA2007 // an await using declaration cannot configure its disposal
			await using var archive = await ZipFile.OpenReadAsync(patchPath).ConfigureAwait(false);
#pragma warning restore CA2007
			var manifestEntry = archive.GetEntry("g3mpatch.json");
			if (manifestEntry == null)
				return null;

			var manifestStream = await manifestEntry.OpenAsync().ConfigureAwait(false);
			await using (manifestStream.ConfigureAwait(false))
			{
				return await JsonSerializer.DeserializeAsync<G3MPatchManifest>(manifestStream).ConfigureAwait(false);
			}
		}
		catch
		{
			return null;
		}
	}

	private static bool IsNoOpPatch(G3MPatchManifest? manifest)
	{
		var stats = manifest?.Statistics;
		if (stats == null)
			return false;

		return stats.TotalChanged == 0 &&
			stats.TotalNew == 0 &&
			stats.TotalDeleted == 0 &&
			stats.TotalChangedFiles == 0 &&
			stats.TotalNewFiles == 0;
	}

	private static bool ManifestTouchesCodeSensitiveResources(G3MPatchManifest? manifest)
	{
		if (manifest?.Resources == null)
			return false;

		foreach (var resourceType in s_codeSensitiveResourceTypes)
		{
			if (!manifest.Resources.TryGetValue(resourceType, out var resource))
				continue;
			if ((resource.Changed?.Count ?? 0) > 0 ||
				(resource.New?.Count ?? 0) > 0 ||
				(resource.Deleted?.Count ?? 0) > 0)
			{
				return true;
			}
		}

		return false;
	}

	private static bool SourceSupportsExactBase(string sourcePath)
	{
		return PatchInputService.IsXDelta(sourcePath) || DataFileExtensionUtil.IsDataFile(sourcePath);
	}

	private static int TryGetBestExactCodeBasePatchIndex(PatchFileSystem[] patches, string[] sourcePaths)
	{
		var best = -1;

		for (var i = 0; i < patches.Length; i++)
		{
			if (!SourceSupportsExactBase(sourcePaths[i]) ||
				!ManifestTouchesCodeSensitiveResources(patches[i].Manifest))
			{
				continue;
			}

			if (best < 0)
				best = i;
		}

		return best;
	}

	private sealed class ExactCodeBaseFinalizeResult
	{
		public bool Success { get; init; }
		public string? Error { get; init; }
	}

	private static async Task<bool> TryMaterializeExactBaseDataAsync(
		string originalPath,
		string sourceInputPath,
		string outputPath)
	{
		var outDir = Path.GetDirectoryName(outputPath);
		if (!string.IsNullOrWhiteSpace(outDir))
			Directory.CreateDirectory(outDir);

		if (DataFileExtensionUtil.IsDataFile(sourceInputPath))
		{
			PatchInputService.CopyDataFile(sourceInputPath, outputPath);
			return true;
		}

		string? xdeltaPath = null;
		if (PatchInputService.IsXDelta(sourceInputPath))
		{
			xdeltaPath = sourceInputPath;
		}
		if (string.IsNullOrWhiteSpace(xdeltaPath))
			return false;

		var xdelta = new XDeltaService();
		var result = await xdelta.ApplyPatchAsync(originalPath, xdeltaPath, outputPath).ConfigureAwait(false);
		if (result.Success) PatchInputService.CopyExternalAudioGroups(originalPath, outputPath);
		return result.Success;
	}

	private static async Task<ExactCodeBaseFinalizeResult> TryFinalizeUsingExactCodeBaseAsync(
		string originalPath,
		string[] sourcePatchPaths,
		PatchFileSystem[] normalizedPatchFileSystems,
		int basePatchIndex,
		PatchFileSystem finalPfs,
		string zipOutputPath,
		bool saveZip,
		string? applyPath,
		Dictionary<string, Dictionary<string, string>>? sharedOriginalHashes,
		DataFileInfo? sharedOriginalInfo,
		Dictionary<string, Dictionary<string, int>>? sharedOriginalNameCounts,
		Dictionary<string, IReadOnlyList<string>>? sharedOriginalOrderedNames,
		G3MCacheOptions? cacheOptions,
		PatchAssetRemaps exactBaseAssetRemap,
		SoundAudioIdRemapResult soundAudioIdRemaps)
	{
		var tempRoot = Path.Combine(TempRoot.Path, $"g3mlib_merge_exact_{Guid.NewGuid():N}");
		Directory.CreateDirectory(tempRoot);

		var baseDataPath = Path.Combine(tempRoot, "base.win");
		var overlayPatchPath = Path.Combine(tempRoot, "overlay.g3mpatch");
		var mergedDataPath = Path.Combine(tempRoot, "merged.win");

		try
		{
			if (!await TryMaterializeExactBaseDataAsync(originalPath, sourcePatchPaths[basePatchIndex], baseDataPath).ConfigureAwait(false))
			{
				return new ExactCodeBaseFinalizeResult
				{
					Success = false,
					Error = $"Merge failed: exact code-base patch '{Path.GetFileName(sourcePatchPaths[basePatchIndex])}' has no exact source"
				};
			}

			using var baseStream = OpenDataReadStream(baseDataPath);
			using var baseData = await GameMakerIO.ReadAsync(baseStream).ConfigureAwait(false);

			var overlayPfs = BuildOverlayAgainstExactCodeBase(
				finalPfs,
				normalizedPatchFileSystems[basePatchIndex],
				exactBaseAssetRemap,
				excludeCodeSensitiveResources: false);
			if (basePatchIndex == normalizedPatchFileSystems.Length - 1)
			{
				RemoveOverlayResourcesTouchedByBasePatch(
					overlayPfs,
					normalizedPatchFileSystems[basePatchIndex],
					"Sprites",
					"Sounds",
					"Fonts",
					"Backgrounds",
					"Paths",
					"Shaders",
					"AudioGroups",
					"TextureGroupInfo",
					"Tilesets");

				foreach (var helperPath in overlayPfs.GetAllFilePaths().Where(path =>
					path.EndsWith("texture_page_items.json", StringComparison.OrdinalIgnoreCase) ||
					path.EndsWith("sprite_frame_map.json", StringComparison.OrdinalIgnoreCase)).ToList())
				{
					overlayPfs.RemoveFile(helperPath);
				}

				foreach (var path in overlayPfs.GetAllFilePaths().Where(path =>
					GetTopLevelFolder(path).Equals("TexturePageItems", StringComparison.OrdinalIgnoreCase) ||
					GetTopLevelFolder(path).Equals("EmbeddedTextures", StringComparison.OrdinalIgnoreCase)).ToList())
				{
					overlayPfs.RemoveFile(path);
				}
				overlayPfs.RebuildDirectoryIndex();
			}
			if (overlayPfs.FileCount > 0 || overlayPfs.GmlEntries.Count > 0 || overlayPfs.AsmEntries.Count > 0)
			{
				overlayPfs.SaveToZip(overlayPatchPath, manifest: null);
				var overlayResult = await PatchService.ApplyPatchInMemoryAsync(baseData, overlayPatchPath, baseDataPath).ConfigureAwait(false);
				if (!overlayResult.Success)
				{
					return new ExactCodeBaseFinalizeResult
					{
						Success = false,
						Error = $"Exact code-base overlay apply failed: {overlayResult.Error}"
					};
				}
			}

			RepairMergedEmbeddedSoundAudioSlots(baseData, finalPfs, normalizedPatchFileSystems, soundAudioIdRemaps.AffectedSoundNames);
			RepairExactMergedChildCodeOffsetsFromAsm(baseData, finalPfs, normalizedPatchFileSystems);
			await RepairExactMergedChildCodeMetadataFromSourceDataAsync(
				baseData,
				originalPath,
				sourcePatchPaths,
				tempRoot).ConfigureAwait(false);
			DataIntegrityService.RepairAndValidate(baseData);

			var mergedDir = Path.GetDirectoryName(mergedDataPath);
			if (!string.IsNullOrWhiteSpace(mergedDir))
				Directory.CreateDirectory(mergedDir);

			await WriteDataFileAsync(mergedDataPath, baseData).ConfigureAwait(false);

			var savedValidationError = PatchService.ValidateSavedDataFile(mergedDataPath);
			if (savedValidationError != null)
			{
				TryDeleteFile(mergedDataPath);
				return new ExactCodeBaseFinalizeResult
				{
					Success = false,
					Error = $"Saved merged data validation failed: {savedValidationError}"
				};
			}

			if (saveZip)
			{
				var createResult = await PatchService.CreatePatchAsync(
					originalPath,
					mergedDataPath,
					zipOutputPath,
					sharedOriginalHashes,
					sharedOriginalInfo,
					sharedOriginalNameCounts,
					sharedOriginalOrderedNames,
					baseData,
					includeXdeltaFallback: false,
					cacheOptions: cacheOptions).ConfigureAwait(false);

				if (!createResult.Success)
				{
					return new ExactCodeBaseFinalizeResult
					{
						Success = false,
						Error = $"Failed to create merged patch from exact code-base output: {createResult.Error}"
					};
				}
			}

			using var committing = ModdingCancellation.Uncancellable();
			if (!string.IsNullOrWhiteSpace(applyPath))
				PatchInputService.CopyDataFile(mergedDataPath, applyPath);
			return new ExactCodeBaseFinalizeResult { Success = true };
		}
		finally
		{
			try
			{
				if (File.Exists(baseDataPath)) File.Delete(baseDataPath);
				if (File.Exists(mergedDataPath)) File.Delete(mergedDataPath);
				if (File.Exists(overlayPatchPath)) File.Delete(overlayPatchPath);
				foreach (var sidecar in Directory.Exists(tempRoot) ? Directory.GetFiles(tempRoot, "audiogroup*.dat") : [])
					File.Delete(sidecar);
				if (Directory.Exists(tempRoot))
					Directory.Delete(tempRoot, recursive: true);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				LogService.Warning(ex.Message);
			}
		}
	}

	private static void RepairExactMergedChildCodeOffsetsFromAsm(
		GameMakerData data,
		PatchFileSystem finalPfs,
		PatchFileSystem[] sourcePatches)
	{
		var candidatePatches = new List<PatchFileSystem> { finalPfs };
		candidatePatches.AddRange(sourcePatches.Reverse());

		var repairedParents = 0;
		foreach (var parent in data.Code ?? [])
		{
			var parentName = parent?.Name?.Content;
			if (parent == null ||
				parent.ParentEntry != null ||
				string.IsNullOrEmpty(parentName) ||
				parent.ChildEntries == null ||
				parent.ChildEntries.Count == 0 ||
				parent.ChildEntries.All(child => child?.Offset != 0))
			{
				continue;
			}

			foreach (var patch in candidatePatches)
			{
				if ((!patch.AsmEntries.TryGetValue(parentName, out var asm) &&
					 !patch.AsmEntries.TryGetValue(ResourceExportService.SafeName(parentName), out asm)) ||
					!asm.Contains("\n> ", StringComparison.Ordinal))
				{
					continue;
				}

				var snapshot = parent.ChildEntries
					.Where(child => child?.Name?.Content != null)
					.ToDictionary(
						child => child.Name.Content,
						child => (child.Offset, child.LocalsCount, child.ArgumentsCount),
						StringComparer.Ordinal);

				try
				{
					var assembled = Assembler.Assemble(asm, data, null, parent);
					if (assembled.Count != (parent.Instructions?.Count ?? 0))
					{
						RestoreChildCodeMetadata(parent, snapshot);
						continue;
					}

					if (parent.ChildEntries.Any(child => child?.Offset == 0))
					{
						RestoreChildCodeMetadata(parent, snapshot);
						continue;
					}

					repairedParents++;
					break;
				}
				catch
				{
					RestoreChildCodeMetadata(parent, snapshot);
				}
			}
		}

		if (repairedParents > 0)
			LogService.Log($"[MergeService] Repaired child code offsets for {repairedParents} exact-merge parent entrie(s)");
	}

	private static void RestoreChildCodeMetadata(
		GameMakerCode parent,
		Dictionary<string, (uint Offset, uint LocalsCount, ushort ArgumentsCount)> snapshot)
	{
		foreach (var child in parent.ChildEntries ?? [])
		{
			var name = child?.Name?.Content;
			if (child == null || string.IsNullOrEmpty(name) || !snapshot.TryGetValue(name, out var saved))
				continue;

			child.Offset = saved.Offset;
			child.LocalsCount = saved.LocalsCount;
			child.ArgumentsCount = saved.ArgumentsCount;
		}
	}

	private static async Task RepairExactMergedChildCodeMetadataFromSourceDataAsync(
		GameMakerData data,
		string originalPath,
		string[] sourcePatchPaths,
		string tempRoot)
	{
		var missingChildren = (data.Code ?? [])
			.Where(code => code?.ParentEntry != null && code.Offset == 0 && !string.IsNullOrEmpty(code.Name?.Content))
			.ToList();
		if (missingChildren.Count == 0)
			return;

		var missingByParent = missingChildren
			.GroupBy(code => code.ParentEntry.Name?.Content ?? string.Empty, StringComparer.Ordinal)
			.Where(group => !string.IsNullOrEmpty(group.Key))
			.ToDictionary(
				group => group.Key,
				group => group.ToDictionary(code => code.Name.Content, code => code, StringComparer.Ordinal),
				StringComparer.Ordinal);
		if (missingByParent.Count == 0)
			return;

		var repaired = 0;
		for (var i = sourcePatchPaths.Length - 1; i >= 0 && missingByParent.Count > 0; i--)
		{
			var sourceDataPath = Path.Combine(tempRoot, $"child_metadata_source_{i}.win");
			var materialized = await TryMaterializeExactBaseDataAsync(originalPath, sourcePatchPaths[i], sourceDataPath).ConfigureAwait(false);
			if (!materialized)
			{
				var applyResult = await PatchService.ApplyPatchAsync(originalPath, sourcePatchPaths[i], sourceDataPath, allowXdeltaFallback: false, verifyModifiedHash: false).ConfigureAwait(false);
				materialized = applyResult.Success;
			}
			if (!materialized || !File.Exists(sourceDataPath))
				continue;

			GameMakerData? sourceData = null;
			try
			{
				using (var stream = OpenDataReadStream(sourceDataPath))
					sourceData = await GameMakerIO.ReadAsync(stream).ConfigureAwait(false);

				var neededParents = missingByParent.Keys.ToHashSet(StringComparer.Ordinal);
				foreach (var sourceParent in sourceData.Code ?? [])
				{
					var parentName = sourceParent?.Name?.Content;
					if (sourceParent == null ||
						sourceParent.ParentEntry != null ||
						string.IsNullOrEmpty(parentName) ||
						!neededParents.Contains(parentName) ||
						sourceParent.ChildEntries == null ||
						!missingByParent.TryGetValue(parentName, out var targetChildren))
					{
						continue;
					}

					foreach (var sourceChild in sourceParent.ChildEntries)
					{
						var childName = sourceChild?.Name?.Content;
						if (sourceChild == null ||
							string.IsNullOrEmpty(childName) ||
							sourceChild.Offset == 0 ||
							!targetChildren.TryGetValue(childName, out var targetChild) ||
							targetChild.ParentEntry == null ||
							targetChild.ParentEntry.Length != sourceParent.Length)
						{
							continue;
						}

						targetChild.Offset = sourceChild.Offset;
						targetChild.LocalsCount = sourceChild.LocalsCount;
						targetChild.ArgumentsCount = sourceChild.ArgumentsCount;
						targetChildren.Remove(childName);
						repaired++;
					}

					if (targetChildren.Count == 0)
						missingByParent.Remove(parentName);
				}
			}
			finally
			{
				sourceData?.Dispose();
				TryDeleteFile(sourceDataPath);
			}
		}

		if (repaired > 0)
			LogService.Log($"[MergeService] Repaired {repaired} exact-merge child code metadata entrie(s) from source data");
	}

	private static void TryDeleteFile(string path)
	{
		try
		{
			if (File.Exists(path))
				File.Delete(path);
		}
		catch
		{
			// Best-effort cleanup for temporary merge materialization.
		}
	}

	private static PatchFileSystem BuildOverlayAgainstExactCodeBase(
		PatchFileSystem finalPfs,
		PatchFileSystem basePatchPfs,
		PatchAssetRemaps? baseAssetRemap,
		bool excludeCodeSensitiveResources = true,
		bool excludeGlobalTextureWorld = true)
	{
		var overlay = new PatchFileSystem();

		foreach (var (path, data) in finalPfs.GetAllFiles())
		{
			var resourceType = GetTopLevelFolder(path);
			var isHelper = path.StartsWith("Helpers/", StringComparison.OrdinalIgnoreCase) ||
							path.StartsWith("AssetOrder/", StringComparison.OrdinalIgnoreCase);

			if (isHelper)
			{
				if (excludeGlobalTextureWorld &&
					(path.EndsWith("texture_page_items.json", StringComparison.OrdinalIgnoreCase) ||
					 path.EndsWith("sprite_frame_map.json", StringComparison.OrdinalIgnoreCase)))
				{
					continue;
				}

				if (excludeCodeSensitiveResources &&
					(path.EndsWith("variables_functions.json", StringComparison.OrdinalIgnoreCase) ||
					 path.EndsWith("code_patch_metadata.json", StringComparison.OrdinalIgnoreCase) ||
					 path.EndsWith("object_events.json", StringComparison.OrdinalIgnoreCase)))
				{
					continue;
				}

				overlay.AddFile(path, data);
				continue;
			}

			if (excludeCodeSensitiveResources && s_codeSensitiveResourceTypes.Contains(resourceType))
				continue;

			if (excludeGlobalTextureWorld &&
				(resourceType.Equals("TexturePageItems", StringComparison.OrdinalIgnoreCase) ||
				resourceType.Equals("EmbeddedTextures", StringComparison.OrdinalIgnoreCase)))
			{
				continue;
			}

			if (basePatchPfs.TryGetFile(path, out var baseBytes) &&
				baseBytes.AsSpan().SequenceEqual(data))
			{
				continue;
			}

			overlay.AddFile(path, data);
		}

		if (!excludeCodeSensitiveResources)
		{
			foreach (var (entryKey, gml) in finalPfs.GmlEntries)
			{
				var needsFinalContextCompile = baseAssetRemap != null && ContainsShiftedAssetName(gml, baseAssetRemap);
				if (basePatchPfs.GmlEntries.TryGetValue(entryKey, out var baseGml) &&
					string.Equals(baseGml, gml, StringComparison.Ordinal) &&
					!needsFinalContextCompile)
				{
					continue;
				}

				overlay.AddGmlEntry(
					entryKey,
					gml,
					finalPfs.CodeEntryLogicalNames.GetValueOrDefault(entryKey));
			}

			foreach (var (entryKey, asm) in finalPfs.AsmEntries)
			{
				if (overlay.GmlEntries.ContainsKey(entryKey))
					continue;

				if (basePatchPfs.AsmEntries.TryGetValue(entryKey, out var baseAsm) &&
					string.Equals(baseAsm, asm, StringComparison.Ordinal))
				{
					continue;
				}

				overlay.AddAsmEntry(
					entryKey,
					asm,
					finalPfs.AsmEntryPaths.GetValueOrDefault(entryKey),
					finalPfs.CodeEntryLogicalNames.GetValueOrDefault(entryKey));
			}
		}

		return overlay;
	}

	private static void RemoveOverlayResourcesTouchedByBasePatch(
		PatchFileSystem overlay,
		PatchFileSystem basePatchPfs,
		params string[] resourceTypes)
	{
		var baseResources = basePatchPfs.Manifest?.Resources;
		if (baseResources == null)
			return;

		foreach (var resourceType in resourceTypes)
		{
			if (!baseResources.TryGetValue(resourceType, out var changes))
				continue;

			foreach (var resourceName in (changes.Changed ?? []).Select(c => c.Name)
				.Concat((changes.New ?? []).Select(c => c.Name))
				.Where(n => !string.IsNullOrWhiteSpace(n))
				.Distinct(StringComparer.Ordinal)
				.Cast<string>()
				.ToList())
			{
				RemoveResourceFromPatch(overlay, resourceType, resourceName);
			}
		}
	}

	private static bool IsSingletonResourceType(string resourceType) =>
		resourceType.Equals("GeneralInfo", StringComparison.OrdinalIgnoreCase) ||
		resourceType.Equals("TexturePageItems", StringComparison.OrdinalIgnoreCase) ||
		resourceType.Equals("Variables", StringComparison.OrdinalIgnoreCase) ||
		resourceType.Equals("Functions", StringComparison.OrdinalIgnoreCase);

	private static bool IsPathForResource(string path, string resourceType, string resourceName)
	{
		var prefix = resourceType + "/";
		if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
			return false;

		if (IsSingletonResourceType(resourceType))
			return true;

		var remainder = path[prefix.Length..];
		return remainder.StartsWith(resourceName + "/", StringComparison.Ordinal) ||
			   remainder.Equals(resourceName, StringComparison.Ordinal) ||
			   remainder.StartsWith(resourceName + ".", StringComparison.Ordinal);
	}

	private static void RemoveResourceFromPatch(PatchFileSystem patch, string resourceType, string resourceName)
	{
		if (resourceType.Equals("CodeEntries", StringComparison.OrdinalIgnoreCase))
		{
			patch.RemoveGmlEntry(resourceName);
			patch.RemoveAsmEntry(resourceName);
			var safeCodeKey = ResourceExportService.SafeName(resourceName);
			if (!string.Equals(safeCodeKey, resourceName, StringComparison.Ordinal))
			{
				patch.RemoveGmlEntry(safeCodeKey);
				patch.RemoveAsmEntry(safeCodeKey);
			}
		}

		foreach (var path in patch.GetAllFilePaths().Where(p => IsPathForResource(p, resourceType, resourceName)).ToList())
			patch.RemoveFile(path);
	}

	private static string GetTopLevelFolder(string path)
	{
		var slash = path.IndexOf('/', StringComparison.Ordinal);
		return slash >= 0 ? path[..slash] : path;
	}
	// Main Pipeline
	public static Task<MergeResult> MergePatchesAsync(string originalPath, List<string> patchPaths, MergeOptions options)
		=> MergePatchesAsync(originalPath, patchPaths, options, CancellationToken.None);

	/// <summary>Merges patches. A cancelled call throws <see cref="OperationCanceledException"/>, leaves existing outputs untouched and removes its temporary files. Cancellation is ignored once the outputs are being committed.</summary>
	public static async Task<MergeResult> MergePatchesAsync(
		string originalPath,
		List<string> patchPaths,
		MergeOptions options,
		CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(patchPaths);
		ArgumentNullException.ThrowIfNull(options);
		using var cancellationScope = ModdingCancellation.Begin(cancellationToken);
		using var progressScope = LogService.BeginMonotonicProgress();
		using var validatedFiles = ValidatedDataFiles.Begin();
		cancellationToken.ThrowIfCancellationRequested();
		if (options.UseSequentialMerge)
		{
			if (options.UseCodeMerge || options.UsePropertyMerge)
				return new MergeResult { Success = false, Error = "Sequential merge does not support code or property merging." };
			return await MergePatchesSequentiallyAsync(originalPath, patchPaths, options).ConfigureAwait(false);
		}
		return await MergePatchesFastAsync(originalPath, patchPaths, options).ConfigureAwait(false);
	}

	private static async Task<MergeResult> MergePatchesFastAsync(
		string originalPath,
		List<string> patchPaths,
		MergeOptions options)
	{
		if (!File.Exists(originalPath))
			return new MergeResult { Success = false, Error = $"Original file not found: {originalPath}" };

		foreach (var p in patchPaths)
		{
			if (!File.Exists(p))
				return new MergeResult { Success = false, Error = $"Patch not found: {p}" };
		}

		if (patchPaths.Count < 2)
			return new MergeResult { Success = false, Error = "At least 2 patches are required for merge" };

		// Determine output paths
		var saveZip = options.OutputPath != null || options.ApplyPath == null;
		var applyData = options.ApplyPath != null;
		string zipOutputPath;
		if (options.OutputPath != null)
			zipOutputPath = options.OutputPath;
		else
		{
			var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
			zipOutputPath = Path.Combine(Path.GetDirectoryName(originalPath), $"merged_{timestamp}.g3mpatch");
		}

		var totalSw = Stopwatch.StartNew();
		var stepSw = new Stopwatch();
		var conflicts = new List<ConflictEntry>();
		var tempFiles = new List<string>();

		// Progress: 0-5 load original, 5-15 normalize patches, 15-65 merge loop,
		//           65-75 helpers, 75-80 manifest, 80-88 save patch, 88-98 apply, 98-100 report
		var patchNames = BuildPatchNames(patchPaths);

		// Initial display (always visible)
		LogService.Info($"Merge: {patchPaths.Count} patches with original {Path.GetFileName(originalPath)}");
		for (var i = 0; i < patchPaths.Count; i++)
			LogService.Info($"  [{i + 1}] {patchNames[i]}");

		LogService.SetOperation("Merging");
		LogService.Progress(0, 100);

		GameMakerData? originalData = null;
		try
		{
			stepSw.Restart();
			LogService.Progress(1, 100);

			using (var stream = OpenDataReadStream(originalPath))
				originalData = await GameMakerIO.ReadAsync(stream).ConfigureAwait(false);

			var originalAssetOrder = ExtractAssetOrder(originalData);
			var originalEmbeddedTextureCount = originalData.EmbeddedTextures?.Count ?? 0;
			var originalEmbeddedAudioCount = originalData.EmbeddedAudio?.Count ?? 0;
			var originalTpiCount = originalData.TexturePageItems?.Count ?? 0;

			// Pre-compute original hashes + info only when raw data/xdelta inputs need conversion.
			var origHashSw = Stopwatch.StartNew();
			var needsPatchConversion = patchPaths.Any(RequiresPatchConversion);
			Dictionary<string, Dictionary<string, string>>? sharedOriginalHashes = null;
			DataFileInfo? sharedOriginalInfo = null;
			Dictionary<string, Dictionary<string, int>>? sharedOriginalNameCounts = null;
			Dictionary<string, IReadOnlyList<string>>? sharedOriginalOrderedNames = null;
			if (needsPatchConversion)
			{
				(sharedOriginalHashes, sharedOriginalInfo, sharedOriginalNameCounts, sharedOriginalOrderedNames) = await GetOriginalSnapshotAsync(originalData, originalPath, options.CacheOptions).ConfigureAwait(false);
			}

			LogService.Log($"[Bench] Load original: {stepSw.Elapsed.TotalSeconds:F2}s " +
				$"(prep hash: {origHashSw.Elapsed.TotalSeconds:F2}s, convert inputs: {needsPatchConversion}, {originalData.GeneralInfo?.DisplayName?.Content ?? "?"})");
			LogService.Progress(5, 100);
			stepSw.Restart();
			var patchFileSystems = new PatchFileSystem[patchPaths.Count];

			// Suppress sub-operation output during parallel normalization
			if (!LogService.Verbose) LogService.Suppress = true;

			// DATA/xdelta normalization is memory-heavy. Keep enough parallelism on
			// larger systems without allowing a multi-patch merge to exhaust RAM.
			var maxConcurrentConversions = GetNormalizationConcurrency(lowMemory: false);
			using var conversionSemaphore = new SemaphoreSlim(maxConcurrentConversions);
			var normalizeTasks = new Task<string>[patchPaths.Count];
			for (var i = 0; i < patchPaths.Count; i++)
			{
				var idx = i;
				var path = patchPaths[idx];
				normalizeTasks[idx] = Task.Run(async () =>
				{
					var requiresConversion = RequiresPatchConversion(path);
					if (requiresConversion)
						await conversionSemaphore.WaitAsync().ConfigureAwait(false);
					try
					{
						var zipPath = await PatchService.EnsureG3MPatchAsync(originalPath, path, null, sharedOriginalHashes, sharedOriginalInfo, sharedOriginalNameCounts, sharedOriginalOrderedNames, options.CacheOptions).ConfigureAwait(false);
						if (zipPath != path)
						{
							lock (tempFiles)
								tempFiles.Add(zipPath);
						}
						return zipPath;
					}
					finally
					{
						if (requiresConversion)
							conversionSemaphore.Release();
					}
				});
			}

			var zipPaths = await Task.WhenAll(normalizeTasks).ConfigureAwait(false);

			LogService.Suppress = false;
			LogService.SetOperation("Merging");

			await Parallel.ForEachAsync(
				Enumerable.Range(0, patchPaths.Count),
				new ParallelOptions { MaxDegreeOfParallelism = maxConcurrentConversions, CancellationToken = ModdingCancellation.Token },
				(i, _) =>
				{
					patchFileSystems[i] = PatchFileSystem.LoadFromZip(zipPaths[i], loadExactPayloads: false);
					return ValueTask.CompletedTask;
				}).ConfigureAwait(false);

			for (var i = 0; i < patchPaths.Count; i++)
			{
				LogService.Log($"[Bench] Patch {i + 1}/{patchPaths.Count} ({patchNames[i]}): " +
					$"{patchFileSystems[i].FileCount} files + {patchFileSystems[i].GmlEntries.Count} GML + {patchFileSystems[i].AsmEntries.Count} ASM");
			}

			SeparateCaseOnlyFolders(patchFileSystems);
			var resourceTouchCounts = BuildResourceTouchCounts(patchFileSystems);

			LogService.Log($"[Bench] All patches normalized (parallel): {stepSw.Elapsed.TotalSeconds:F2}s");
			LogService.Progress(15, 100);

			// Prepare decompiler for 3-way code merge
			var decompileCache = new Dictionary<string, string?>();
			GlobalDecompileContext? decompileCtx = new(originalData);
			// Pre-compute asset index remaps (patch order → merged order)
			// so hardcoded numeric asset ids in GML/ASM code are corrected.
			var patchAssetOrders = LoadPatchAssetOrders(patchFileSystems);
			var patchAssetRemaps = BuildPatchAssetRemaps(originalAssetOrder, patchAssetOrders, patchNames);
			var originalAssetRemap = BuildOriginalAssetRemap(originalAssetOrder, patchAssetOrders);
			stepSw.Restart();
			var finalPfs = new PatchFileSystem();
			// Track which patch last wrote each file/code entry (for report)
			var fileOwner = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			var codeOwner = new Dictionary<string, string>(StringComparer.Ordinal);
			// Every patch whose code a kept payload holds: one, or several after a code merge
			var codeOwners = new Dictionary<string, List<PatchFileSystem>>(StringComparer.Ordinal);
			var originalTilesets = new OriginalTilesets(originalData);

			for (var pi = 0; pi < patchFileSystems.Length; pi++)
			{
				var patchStepSw = Stopwatch.StartNew();
				var pfs = patchFileSystems[pi];
				var patchName = patchNames[pi];
				var patchPriority = pi + 1;
				var assetRemap = patchAssetRemaps[pi];

				// Sub-progress range for this patch within 15-65
				var patchProgressStart = 15 + pi * 50 / patchFileSystems.Length;
				var patchProgressEnd = 15 + (pi + 1) * 50 / patchFileSystems.Length;

				var allFiles = pfs.GetAllFiles();
				var fileIdx = 0;
				var totalFiles = allFiles.Count;
				int filesAdded = 0, filesConflict = 0;

				foreach (var (filePath, fileData) in allFiles)
				{
					fileIdx++;
					if (fileIdx % 50 == 0)
					{
						var subPct = patchProgressStart + fileIdx * (patchProgressEnd - patchProgressStart) / 2 / Math.Max(totalFiles, 1);
						LogService.Progress(subPct, 100);
					}

					if (filePath.StartsWith("Helpers/", StringComparison.OrdinalIgnoreCase) ||
						filePath.StartsWith("AssetOrder/", StringComparison.OrdinalIgnoreCase))
						continue;
					if (filePath.Equals("g3mpatch.json", StringComparison.OrdinalIgnoreCase))
						continue;

					if (!finalPfs.TryGetFile(filePath, out var existingData))
					{
						finalPfs.AddFile(filePath, fileData);
						fileOwner[filePath] = patchName;
						filesAdded++;
						continue;
					}

					if (existingData.AsSpan().SequenceEqual(fileData))
						continue;

					// A patch can carry tilesets that it did not change
					if (OriginalTilesets.IsTilesetPath(filePath))
					{
						if (originalTilesets.Has(filePath, fileData))
							continue;
						if (originalTilesets.Has(filePath, existingData))
						{
							finalPfs.AddFile(filePath, fileData);
							fileOwner[filePath] = patchName;
							filesAdded++;
							continue;
						}
					}

					// Patches that each add a sound fill the same first free audio slot; the audioID remap
					// after the loop gives every new sound its own slot and payload.
					if (filePath.StartsWith("EmbeddedAudio/", StringComparison.OrdinalIgnoreCase) &&
						ParseTrailingIndex(Path.GetFileNameWithoutExtension(filePath)) >= originalEmbeddedAudioCount)
						continue;

					if (ShouldKeepExistingLanguageSprite(filePath))
					{
						var prevOwner = fileOwner.GetValueOrDefault(filePath, "?");
						conflicts.Add(new ConflictEntry(filePath, "Resolved", "Language Sprite Preservation",
							prevOwner,
							"Kept lower-priority language sprite payload; higher-priority patch supplied a conflicting ja/lang sprite file that would revert translated UI art."));
						continue;
					}

					if (ShouldKeepExistingFontCoverage(filePath, finalPfs, pfs, originalData, out var fontDetails))
					{
						var prevOwner = fileOwner.GetValueOrDefault(filePath, "?");
						conflicts.Add(new ConflictEntry(filePath, "Resolved", "Font Coverage Preservation",
							prevOwner,
							fontDetails));
						continue;
					}

					if (filePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
					{
						try
						{
							var merged = TryThreeWayJsonMerge(filePath, originalData, existingData, fileData, options.UsePropertyMerge);
							if (merged != null || options.UsePropertyMerge)
							{
								merged ??= JsonDeepMerge(existingData, fileData);
								finalPfs.AddFile(filePath, merged);
								var prevOwner = fileOwner.GetValueOrDefault(filePath, "?");
								fileOwner[filePath] = $"{prevOwner} + {patchName}";
								conflicts.Add(new ConflictEntry(filePath, "Resolved", "Properties Merge",
									$"{prevOwner} + {patchName}",
									DescribeJsonMerge(filePath, originalData, existingData, fileData, merged)));
								continue;
							}
						}
						catch { /* fall through to overwrite */ }
					}

					if (TryResolveSpriteFrameConflict(filePath, originalData, existingData, fileData, out var chosenFrame, out var frameDetails))
					{
						finalPfs.AddFile(filePath, chosenFrame);
						var prevOwner = fileOwner.GetValueOrDefault(filePath, "?");
						fileOwner[filePath] = $"{prevOwner} + {patchName}";
						conflicts.Add(new ConflictEntry(filePath, "Resolved", "Sprite Frame Merge",
							$"{prevOwner} + {patchName}", frameDetails));
						continue;
					}

					var prevFileOwner = fileOwner.GetValueOrDefault(filePath, "Original");
					finalPfs.AddFile(filePath, fileData);
					fileOwner[filePath] = patchName;
					filesConflict++;
					conflicts.Add(new ConflictEntry(filePath, "Conflict", "Overwrite",
						$"{patchName} over {prevFileOwner}",
						DescribeFileConflict(filePath, originalData, existingData, fileData)));
				}

				var midProgress = (patchProgressStart + patchProgressEnd) / 2;
				LogService.Progress(midProgress, 100);

				var codeIdx = 0;
				var totalCode = pfs.GmlEntries.Count;
				int codeAdded = 0, codeConflict = 0, codeMerged = 0;

				foreach (var (codeName, rawGmlCode) in pfs.GmlEntries)
				{
					var logicalCodeName = pfs.CodeEntryLogicalNames.GetValueOrDefault(codeName) ?? codeName;
					var gmlCode = RemapAssetIndicesGml(rawGmlCode, assetRemap);
					var canPreserveAsm = pfs.AsmEntries.ContainsKey(codeName);
					codeIdx++;
					if (codeIdx % 100 == 0)
					{
						var subPct = midProgress + codeIdx * (patchProgressEnd - midProgress) / 2 / Math.Max(totalCode, 1);
						LogService.Progress(subPct, 100);
					}

					var originalGmlForCode =
						GetOriginalGml(originalData, decompileCtx, decompileCache, codeName)
						?? GetOriginalGml(originalData, decompileCtx, decompileCache, logicalCodeName);
					var incomingIsBase = originalGmlForCode != null &&
						(GmlTextEquals(rawGmlCode, originalGmlForCode) ||
						 GmlTextEquals(gmlCode, originalGmlForCode));
					var baseNeedsAssetRecompile = incomingIsBase &&
						originalGmlForCode != null &&
						ContainsShiftedAssetName(originalGmlForCode, originalAssetRemap);
					if (baseNeedsAssetRecompile)
					{
						gmlCode = RemapAssetIndicesGml(originalGmlForCode, originalAssetRemap);
					}

					if (incomingIsBase && !baseNeedsAssetRecompile && !finalPfs.GmlEntries.ContainsKey(codeName))
					{
						continue;
					}

					if (!finalPfs.GmlEntries.TryGetValue(codeName, out var existingGml))
					{
						if (finalPfs.AsmEntries.TryGetValue(codeName, out var existingAsm) &&
							!(canPreserveAsm && AsmTextEquals(existingAsm, RemapAssetIndicesAsm(pfs.AsmEntries[codeName], assetRemap))))
						{
							codeConflict++;
							conflicts.Add(AsmOverwriteConflict(codeName, patchName, codeOwner.GetValueOrDefault(codeName, "Original")));
						}
						finalPfs.AddGmlEntry(codeName, gmlCode, logicalCodeName);
						if (canPreserveAsm && pfs.AsmEntries.TryGetValue(codeName, out var asmCode))
							finalPfs.AddAsmEntry(
								codeName,
								RemapAssetIndicesAsm(asmCode, assetRemap),
								pfs.AsmEntryPaths.GetValueOrDefault(codeName),
								logicalCodeName);
						else
							finalPfs.RemoveAsmEntry(codeName);
						codeOwner[codeName] = patchName;
						codeOwners[codeName] = [pfs];
						codeAdded++;
						continue;
					}

					if (existingGml == gmlCode) continue;

					if (originalGmlForCode != null)
					{
						var rawIncomingIsBase = incomingIsBase;
						var existingIsBase = GmlTextEquals(existingGml, originalGmlForCode);

						if (rawIncomingIsBase &&
							!GmlTextEquals(existingGml, originalGmlForCode))
						{
							continue;
						}

						if (existingIsBase && !rawIncomingIsBase)
						{
							finalPfs.AddGmlEntry(codeName, gmlCode, logicalCodeName);
							if (canPreserveAsm && pfs.AsmEntries.TryGetValue(codeName, out var incomingAsm))
								finalPfs.AddAsmEntry(
									codeName,
									RemapAssetIndicesAsm(incomingAsm, assetRemap),
									pfs.AsmEntryPaths.GetValueOrDefault(codeName),
									logicalCodeName);
							else
								finalPfs.RemoveAsmEntry(codeName);
							codeOwner[codeName] = patchName;
							codeOwners[codeName] = [pfs];
							codeAdded++;
							continue;
						}
					}

					if (options.UseCodeMerge)
					{
						var baseGml = originalGmlForCode ?? GetOriginalGml(originalData, decompileCtx, decompileCache, codeName);
						if (baseGml == null && !string.Equals(logicalCodeName, codeName, StringComparison.Ordinal))
							baseGml = GetOriginalGml(originalData, decompileCtx, decompileCache, logicalCodeName);
						if (baseGml != null)
						{
							var (merged, hasConflicts) = ThreeWayMerge(baseGml, existingGml, gmlCode);
							if (merged != null && !hasConflicts)
							{
								finalPfs.AddGmlEntry(codeName, merged, logicalCodeName);
								finalPfs.RemoveAsmEntry(codeName);
								codeMerged++;
								var prevCodeOwner = codeOwner.GetValueOrDefault(codeName, "?");
								codeOwner[codeName] = $"{prevCodeOwner} + {patchName}";
								codeOwners[codeName] = [.. codeOwners.GetValueOrDefault(codeName) ?? [], pfs];
								var mergeDiff = GenerateThreeWayDiff(baseGml, merged, prevCodeOwner, patchName);
								conflicts.Add(new ConflictEntry(
									$"CodeEntries/{codeName}",
									"Resolved",
									"Code Merge",
									$"{prevCodeOwner} + {patchName}",
									null,
									mergeDiff));
								continue;
							}
						}
					}

					var prevCodeOwner2 = codeOwner.GetValueOrDefault(codeName, "Original");
					finalPfs.AddGmlEntry(codeName, gmlCode, logicalCodeName);
					if (canPreserveAsm && pfs.AsmEntries.TryGetValue(codeName, out var newAsm))
						finalPfs.AddAsmEntry(
							codeName,
							RemapAssetIndicesAsm(newAsm, assetRemap),
							pfs.AsmEntryPaths.GetValueOrDefault(codeName),
							logicalCodeName);
					else
						finalPfs.RemoveAsmEntry(codeName);
					codeOwner[codeName] = patchName;
					codeOwners[codeName] = [pfs];
					codeConflict++;
					conflicts.Add(new ConflictEntry(
						$"CodeEntries/{codeName}", "Conflict", "Overwrite",
						$"{patchName} over {prevCodeOwner2}",
						null,
						GenerateUnifiedDiff(existingGml, gmlCode, prevCodeOwner2, patchName)));
				}

				// ASM-only entries have no GML source to recompile or merge, so the last patch wins, as for other code.
				foreach (var (codeName, rawAsmCode) in pfs.AsmEntries)
				{
					if (codeName.Contains('/') || pfs.GmlEntries.ContainsKey(codeName))
						continue;

					var asmCode = RemapAssetIndicesAsm(rawAsmCode, assetRemap);
					var hasAsm = finalPfs.AsmEntries.TryGetValue(codeName, out var existingAsm);
					if (hasAsm && AsmTextEquals(existingAsm ?? "", asmCode))
						continue;
					if (hasAsm || finalPfs.GmlEntries.ContainsKey(codeName))
					{
						codeConflict++;
						conflicts.Add(AsmOverwriteConflict(codeName, patchName, codeOwner.GetValueOrDefault(codeName, "Original")));
					}
					var logicalCodeName = pfs.CodeEntryLogicalNames.GetValueOrDefault(codeName) ?? codeName;
					finalPfs.AddAsmEntry(codeName, asmCode, pfs.AsmEntryPaths.GetValueOrDefault(codeName), logicalCodeName);
					finalPfs.RemoveGmlEntry(codeName);
					codeOwner[codeName] = patchName;
					codeOwners[codeName] = [pfs];
				}

				TakeChildAsm(finalPfs, pfs, codeOwners, asm => RemapAssetIndicesAsm(asm, assetRemap));

				PropagateDeletions(pfs, patchName, conflicts, resourceTouchCounts);

				LogService.Progress(patchProgressEnd, 100);
				LogService.Log($"[Bench] Patch {patchPriority}/{patchFileSystems.Length} ({patchName}): {patchStepSw.Elapsed.TotalSeconds:F2}s " +
					$"(+{filesAdded} files, {filesConflict} file conflicts, +{codeAdded} code, {codeConflict} code conflicts, {codeMerged} code merged)");
			}

			LogService.Log($"[Bench] Merge loop total: {stepSw.Elapsed.TotalSeconds:F2}s, {conflicts.Count} conflict entries");
			LogService.Progress(65, 100);

			var addedBaseAssetRecompile = AddOriginalCodeEntriesForShiftedAssets(
				originalData,
				decompileCtx,
				decompileCache,
				originalAssetRemap,
				finalPfs);
			if (addedBaseAssetRecompile > 0)
				LogService.Log($"[MergeService] Added {addedBaseAssetRecompile} unchanged code entries for asset-index recompilation");
			stepSw.Restart();

			var includeTexturePageHelpers = HasEmbeddedTexturePayload(patchFileSystems);
			var mergedAssetOrder = MergeAssetOrders(originalAssetOrder, patchFileSystems, originalEmbeddedTextureCount, originalTpiCount, includeTexturePageHelpers);
			finalPfs.AddTextFile("Helpers/asset_order.txt", mergedAssetOrder);
			LogService.Progress(67, 100);

			var mergedVarFuncs = MergeVariablesFunctions(originalData, patchFileSystems);
			if (mergedVarFuncs != null)
				finalPfs.AddTextFile("Helpers/variables_functions.json", TakeKeptDescriptors(mergedVarFuncs, originalData, codeOwners));
			else if (MergePartialCodeMetadata(originalData, patchFileSystems, finalPfs, codeOwners) is { } partialCodeMetadata)
				finalPfs.AddTextFile("Helpers/code_patch_metadata.json", partialCodeMetadata);
			LogService.Progress(69, 100);

			var mergedObjEvents = MergeObjectEvents(patchFileSystems);
			if (mergedObjEvents != null)
				finalPfs.AddTextFile("Helpers/object_events.json", mergedObjEvents);
			LogService.Progress(71, 100);

			MergeTextureHelpers(finalPfs, patchFileSystems, originalData, originalEmbeddedTextureCount, originalTpiCount, conflicts);
			RepairInvalidPngEntries(finalPfs, patchFileSystems, originalData, conflicts);
			var soundAudioIdRemaps = RemapMergedEmbeddedSoundAudioIds(finalPfs, originalData, mergedAssetOrder, patchFileSystems);
			if (soundAudioIdRemaps.Remaps.Count > 0)
			{
				foreach (var pfs in patchFileSystems)
					ApplySoundAudioIdRemaps(pfs, soundAudioIdRemaps.Remaps);
			}
			LogService.Progress(73, 100);

			LogService.Log($"[Bench] Helper files merge: {stepSw.Elapsed.TotalSeconds:F2}s");

			var exactCodeBasePatchIndex = TryGetBestExactCodeBasePatchIndex(patchFileSystems, [.. patchPaths]);
			if (exactCodeBasePatchIndex >= 0)
			{
				LogService.Log($"[MergeService] Using exact code-base merge path from '{patchNames[exactCodeBasePatchIndex]}'");
				var exactCodeBaseResult = await TryFinalizeUsingExactCodeBaseAsync(
					originalPath,
					[.. patchPaths],
					patchFileSystems,
					exactCodeBasePatchIndex,
					finalPfs,
					zipOutputPath,
					saveZip,
					options.ApplyPath,
					sharedOriginalHashes,
					sharedOriginalInfo,
					sharedOriginalNameCounts,
					sharedOriginalOrderedNames,
					options.CacheOptions,
					patchAssetRemaps[exactCodeBasePatchIndex],
					soundAudioIdRemaps).ConfigureAwait(false);

				if (!exactCodeBaseResult.Success)
				{
					return new MergeResult
					{
						Success = false,
						Error = exactCodeBaseResult.Error,
						TotalConflicts = conflicts.Count(c => c.Status == "Conflict"),
						AutoMerged = conflicts.Count(c => c.Status == "Resolved")
					};
				}

				var exactLogPath = options.ReportPath;
				if (exactLogPath != null || conflicts.Count > 0)
				{
					exactLogPath ??= Path.ChangeExtension(applyData ? options.ApplyPath : zipOutputPath, ".merge_log.md");
					await File.WriteAllTextAsync(exactLogPath, GenerateConflictReport(patchNames, conflicts)).ConfigureAwait(false);
					LogService.Log($"[Bench] Conflict report: {exactLogPath} ({conflicts.Count} entries)");
				}

				LogService.Progress(100, 100);
				LogService.ProgressComplete();

				totalSw.Stop();
				var exactTotalConflicts = conflicts.Count(c => c.Status == "Conflict");
				var exactAutoMerged = conflicts.Count(c => c.Status == "Resolved");
				LogService.Info($"Merge complete in {totalSw.Elapsed.TotalSeconds:F1}s: exact code-base path, {exactTotalConflicts} conflicts, {exactAutoMerged} auto-merged");
				if (saveZip) LogService.Info($"  Patch: {zipOutputPath}");
				if (!string.IsNullOrWhiteSpace(options.ApplyPath)) LogService.Info($"  Applied: {options.ApplyPath}");
				if (exactLogPath != null) LogService.Info($"  Report: {exactLogPath}");

				return new MergeResult
				{
					Success = true,
					OutputPath = saveZip ? zipOutputPath : options.ApplyPath,
					TotalConflicts = exactTotalConflicts,
					AutoMerged = exactAutoMerged
				};
			}

			// Release original data
			decompileCtx = null;
			originalData.Dispose();
			originalData = null;
			decompileCache.Clear();
			GC.Collect(2, GCCollectionMode.Aggressive, true, true);
			LogService.Progress(75, 100);
			stepSw.Restart();

			var manifest = BuildMergedManifest(patchFileSystems);
			finalPfs.RebuildDirectoryIndex();
			LogService.Progress(78, 100);

			var stagedZipPath = Path.GetFullPath(zipOutputPath) + $".{Guid.NewGuid():N}.tmp";
			if (saveZip)
			{
				tempFiles.Add(stagedZipPath);
				finalPfs.SaveToZip(stagedZipPath, manifest);
				LogService.Log($"[Bench] Save patch: {stepSw.Elapsed.TotalSeconds:F2}s ({zipOutputPath})");
			}
			LogService.Progress(88, 100);
			if (applyData)
			{
				stepSw.Restart();

				// If the patch was not saved yet, save it to temp.
				var applyZipPath = stagedZipPath;
				if (!saveZip)
				{
					applyZipPath = Path.Combine(TempRoot.Path, $"g3m_merge_{Guid.NewGuid():N}.g3mpatch");
					finalPfs.SaveToZip(applyZipPath, manifest);
					tempFiles.Add(applyZipPath);
				}

				PatchApplyResult applyResult;
				using (LogService.BeginNestedRange(88, 99))
					applyResult = await PatchService.ApplyPatchAsync(originalPath, applyZipPath, options.ApplyPath).ConfigureAwait(false);
				LogService.SetOperation("Merging");
				if (!applyResult.Success)
					return new MergeResult
					{
						Success = false,
						Error = $"Merge succeeded but apply failed: {applyResult.Error}",
						TotalConflicts = conflicts.Count
					};

				LogService.Log($"[Bench] Apply patch: {stepSw.Elapsed.TotalSeconds:F2}s ({options.ApplyPath})");
			}
			using var committing = ModdingCancellation.Uncancellable();
			if (saveZip) File.Move(stagedZipPath, zipOutputPath, overwrite: true);
			LogService.Progress(98, 100);
			var logPath = options.ReportPath;
			if (logPath != null || conflicts.Count > 0)
			{
				logPath ??= Path.ChangeExtension(applyData ? options.ApplyPath : zipOutputPath, ".merge_log.md");
				await File.WriteAllTextAsync(logPath, GenerateConflictReport(patchNames, conflicts)).ConfigureAwait(false);
				LogService.Log($"[Bench] Conflict report: {logPath} ({conflicts.Count} entries)");
			}

			LogService.Progress(100, 100);
			LogService.ProgressComplete();

			totalSw.Stop();
			var totalConflicts = conflicts.Count(c => c.Status == "Conflict");
			var autoMerged = conflicts.Count(c => c.Status == "Resolved");

			// Final summary (always visible)
			LogService.Info($"Merge complete in {totalSw.Elapsed.TotalSeconds:F1}s: " +
				$"{finalPfs.FileCount} files + {finalPfs.GmlEntries.Count} GML + {finalPfs.AsmEntries.Count} ASM, " +
				$"{totalConflicts} conflicts, {autoMerged} auto-merged");
			if (saveZip) LogService.Info($"  Patch: {zipOutputPath}");
			if (applyData) LogService.Info($"  Applied: {options.ApplyPath}");
			if (logPath != null) LogService.Info($"  Report: {logPath}");

			return new MergeResult
			{
				Success = true,
				OutputPath = saveZip ? zipOutputPath : options.ApplyPath,
				TotalConflicts = totalConflicts,
				AutoMerged = autoMerged
			};
		}
		catch (Exception ex) when (ModdingCancellation.IsCancellation(ex))
		{
			LogService.Suppress = false;
			ModdingCancellation.Rethrow(ex, ModdingCancellation.Token);
			throw;
		}
		catch (Exception ex) when (IsOutOfMemory(ex))
		{
			return new MergeResult { Success = false, Error = MemoryFailurePrefix + ex.Message };
		}
		catch (Exception ex)
		{
			return new MergeResult { Success = false, Error = $"Merge failed: {ex.Message}" };
		}
		finally
		{
			originalData?.Dispose();
			LogService.Suppress = false;
			foreach (var temp in tempFiles)
				try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { LogService.Warning(ex.Message); }
		}
	}

	private static async Task<MergeResult> MergePatchesSequentiallyAsync(
		string originalPath,
		List<string> patchPaths,
		MergeOptions options)
	{
		if (!File.Exists(originalPath))
			return new MergeResult { Success = false, Error = $"Original file not found: {originalPath}" };

		foreach (var patchPath in patchPaths)
		{
			if (!File.Exists(patchPath))
				return new MergeResult { Success = false, Error = $"Patch not found: {patchPath}" };
		}

		if (patchPaths.Count < 2)
			return new MergeResult { Success = false, Error = "At least 2 patches are required for merge" };

		var zipOutputPath = options.OutputPath;
		if (zipOutputPath == null && options.ApplyPath == null)
		{
			var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
			zipOutputPath = Path.Combine(Path.GetDirectoryName(originalPath), $"merged_{timestamp}.g3mpatch");
		}

		var patchNames = BuildPatchNames(patchPaths);
		var tempFiles = new List<string>();
		GameMakerData? currentData = null;
		string? dataDirectory = null;
		var writeReport = !string.IsNullOrWhiteSpace(options.ReportPath);
		var report = writeReport ? new StringBuilder() : null;
		var totalSw = Stopwatch.StartNew();
		var precomputeSw = new Stopwatch();
		var applyLoopSw = new Stopwatch();
		var finalPatchSw = new Stopwatch();

		LogService.Info($"Merge: {patchPaths.Count} patches with original {Path.GetFileName(originalPath)}");
		for (var i = 0; i < patchPaths.Count; i++)
			LogService.Info($"  [{i + 1}] {patchNames[i]}");
		LogService.Info("  pipeline: sequential");

		LogService.SetOperation("Sequential merge");
		LogService.Progress(0, 100);

		try
		{
			var normalizedPatchPaths = patchPaths.ToArray();
			var needsPatchConversion = patchPaths.Any(RequiresPatchConversion);
			var needsOriginalSnapshot = needsPatchConversion || !string.IsNullOrWhiteSpace(zipOutputPath);
			Dictionary<string, Dictionary<string, string>>? sharedOriginalHashes = null;
			DataFileInfo? sharedOriginalInfo = null;
			Dictionary<string, Dictionary<string, int>>? sharedOriginalNameCounts = null;
			Dictionary<string, IReadOnlyList<string>>? sharedOriginalOrderedNames = null;

			if (needsOriginalSnapshot)
			{
				precomputeSw.Start();
				LogService.Progress(2, 100);
				LogService.Log(needsPatchConversion
					? "[Bench] Sequential precompute: loading original hashes/info for raw inputs + final patch creation..."
					: "[Bench] Sequential precompute: loading original hashes/info for final patch creation...");

				using (var stream = OpenDataReadStream(originalPath))
				{
					using var originalData = await GameMakerIO.ReadAsync(stream).ConfigureAwait(false);
					(sharedOriginalHashes, sharedOriginalInfo, sharedOriginalNameCounts, sharedOriginalOrderedNames) = await GetOriginalSnapshotAsync(originalData, originalPath, options.CacheOptions).ConfigureAwait(false);
				}

				if (needsPatchConversion)
				{
					LogService.Progress(4, 100);
					LogService.Log("[Bench] Sequential pre-normalization: converting raw inputs against original...");

					using var normSemaphore = new SemaphoreSlim(GetNormalizationConcurrency(lowMemory: true));
					var normalizeTasks = new Task<string>[patchPaths.Count];
					for (var i = 0; i < patchPaths.Count; i++)
					{
						var idx = i;
						normalizeTasks[idx] = Task.Run(async () =>
						{
							if (!RequiresPatchConversion(patchPaths[idx]))
								return patchPaths[idx];

							await normSemaphore.WaitAsync().ConfigureAwait(false);
							try
							{
								var zipPath = await PatchService.EnsureG3MPatchAsync(
									originalPath,
									patchPaths[idx],
									null,
									sharedOriginalHashes,
									sharedOriginalInfo,
									sharedOriginalNameCounts,
									sharedOriginalOrderedNames,
									options.CacheOptions).ConfigureAwait(false);
								if (!string.Equals(zipPath, patchPaths[idx], StringComparison.OrdinalIgnoreCase))
								{
									lock (tempFiles)
										tempFiles.Add(zipPath);
								}
								return zipPath;
							}
							finally
							{
								normSemaphore.Release();
							}
						});
					}

					normalizedPatchPaths = await Task.WhenAll(normalizeTasks).ConfigureAwait(false);
				}
				precomputeSw.Stop();
			}

			dataDirectory = Directory.CreateTempSubdirectory("g3mlib-merge-sequential-").FullName;
			var currentDataPath = Path.Combine(dataDirectory, Path.GetFileName(originalPath));
			PatchInputService.CopyDataFile(originalPath, currentDataPath);
			tempFiles.Add(currentDataPath);

			var currentKnownMd5 = sharedOriginalInfo?.Md5;
			if (string.IsNullOrWhiteSpace(currentKnownMd5))
				currentKnownMd5 = await HashService.ComputeFileHashAsync(originalPath).ConfigureAwait(false);

			using (var stream = OpenDataReadStream(currentDataPath))
			{
				currentData = await GameMakerIO.ReadAsync(stream).ConfigureAwait(false);
			}

			if (report != null)
			{
				report.AppendLine("# Sequential Merge Report");
				report.AppendLine();
				report.AppendLine(CultureInfo.InvariantCulture, $"Original: `{Path.GetFileName(originalPath)}`");
				report.AppendLine("Pipeline: `sequential`");
				report.AppendLine();
				report.AppendLine("| Step | Patch | Apply Seconds | Output Md5 |");
				report.AppendLine("| ---: | :---- | ------------: | :--------- |");
			}

			var originalGlobalInit = currentData.GlobalInitScripts?.Select(s => s?.Code?.Name?.Content ?? "").ToArray() ?? [];
			var originalGameEnd = currentData.GameEndScripts?.Select(s => s?.Code?.Name?.Content ?? "").ToArray() ?? [];
			var (unchangedTilesets, preservedTilesetNames) = await AnalyzeSequentialTilesetsAsync(currentData, normalizedPatchPaths).ConfigureAwait(false);
			applyLoopSw.Start();
			for (var i = 0; i < patchPaths.Count; i++)
			{
				LogService.Progress(5 + i * 70 / patchPaths.Count, 100);
				using var applyRange = LogService.BeginNestedRange(5 + i * 70 / patchPaths.Count, 5 + (i + 1) * 70 / patchPaths.Count);

				var normalizedPatchPath = normalizedPatchPaths[i];
				var manifest = await TryReadPatchManifestAsync(normalizedPatchPath).ConfigureAwait(false);

				if (IsNoOpPatch(manifest))
				{
					if (report != null)
					{
						var outputMd5 = await HashService.ComputeFileHashAsync(currentDataPath).ConfigureAwait(false);
						report.AppendLine(CultureInfo.InvariantCulture, $"| {i + 1} | `{patchNames[i]}` | 0.00 | `{outputMd5}` |");
					}
					continue;
				}

				Dictionary<string, byte[]>? fileOverrides = null;
				if (i > 0 && manifest?.Resources?.ContainsKey("GlobalScripts") == true)
				{
					var patchPfs = PatchFileSystem.LoadFromZip(normalizedPatchPath, loadExactPayloads: false);
					if (patchPfs.TryGetFile("GlobalScripts/global_scripts.json", out var incomingGlobalScripts)
						&& TryMergeSequentialGlobalScripts(originalGlobalInit, originalGameEnd, currentData, incomingGlobalScripts) is { } mergedGlobalScripts)
					{
						fileOverrides = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
						{
							["GlobalScripts/global_scripts.json"] = mergedGlobalScripts
						};
					}
				}

				var applySw = Stopwatch.StartNew();
				PatchApplyResult applyResult;

				var canUseExactDiskApply =
					unchangedTilesets[i].Count == 0 &&
					preservedTilesetNames[i].Count == 0 &&
					fileOverrides == null &&
					manifest?.Original?.Md5 != null &&
					manifest?.Modified?.Md5 != null &&
					currentKnownMd5 != null &&
					manifest.Original.Md5.Equals(currentKnownMd5, StringComparison.OrdinalIgnoreCase);

				if (canUseExactDiskApply)
				{
					applyResult = await PatchService.ApplyPatchAsync(
						currentDataPath,
						normalizedPatchPath,
						currentDataPath,
						allowXdeltaFallback: false,
						verifyModifiedHash: true).ConfigureAwait(false);

					if (applyResult.Success)
					{
						currentData.Dispose();
						using var reloadStream = OpenDataReadStream(currentDataPath);
						currentData = await GameMakerIO.ReadAsync(reloadStream).ConfigureAwait(false);
						currentKnownMd5 = manifest?.Modified?.Md5;
					}
				}
				else
				{
					applyResult = await PatchService.ApplyPatchInMemoryAsync(
						currentData,
						normalizedPatchPath,
						currentDataPath,
						unchangedTilesets[i],
						preservedTilesetNames[i],
						fileOverrides).ConfigureAwait(false);

					if (applyResult.Success)
						currentKnownMd5 = null;
				}
				applySw.Stop();

				if (!applyResult.Success)
				{
					return new MergeResult
					{
						Success = false,
						Error = $"Sequential merge failed on patch '{patchNames[i]}': {applyResult.Error}"
					};
				}

				if (report != null)
				{
					await WriteDataFileAsync(currentDataPath, currentData).ConfigureAwait(false);
					var outputMd5 = await HashService.ComputeFileHashAsync(currentDataPath).ConfigureAwait(false);
					report.AppendLine(CultureInfo.InvariantCulture, $"| {i + 1} | `{patchNames[i]}` | {applySw.Elapsed.TotalSeconds:F2} | `{outputMd5}` |");
				}
			}
			applyLoopSw.Stop();

			LogService.Progress(78, 100);

			await WriteDataFileAsync(currentDataPath, currentData).ConfigureAwait(false);

			var validationError = PatchService.ValidateSavedDataFile(currentDataPath);
			if (validationError is not null)
				return new MergeResult { Success = false, Error = "Saved merged data validation failed: " + validationError };

			if (!string.IsNullOrWhiteSpace(zipOutputPath))
			{
				finalPatchSw.Start();
				var createResult = await PatchService.CreatePatchAsync(
					originalPath,
					currentDataPath,
					zipOutputPath,
					sharedOriginalHashes,
					sharedOriginalInfo,
					sharedOriginalNameCounts,
					sharedOriginalOrderedNames,
					currentData,
					includeXdeltaFallback: false,
					cacheOptions: options.CacheOptions).ConfigureAwait(false);
				finalPatchSw.Stop();

				if (!createResult.Success)
				{
					return new MergeResult
					{
						Success = false,
						Error = $"Sequential merge produced merged data, but patch creation failed: {createResult.Error}"
					};
				}
			}

			using var committing = ModdingCancellation.Uncancellable();
			LogService.Progress(92, 100);

			if (!string.IsNullOrWhiteSpace(options.ApplyPath))
			{
				PatchInputService.CopyDataFile(currentDataPath, options.ApplyPath);
			}

			var reportPath = options.ReportPath;
			if (!string.IsNullOrWhiteSpace(reportPath))
			{
				var reportDir = Path.GetDirectoryName(reportPath);
				if (!string.IsNullOrWhiteSpace(reportDir))
					Directory.CreateDirectory(reportDir);
				report.AppendLine();
				report.AppendLine(CultureInfo.InvariantCulture, $"Precompute seconds: `{precomputeSw.Elapsed.TotalSeconds:F2}`");
				report.AppendLine(CultureInfo.InvariantCulture, $"Apply loop seconds: `{applyLoopSw.Elapsed.TotalSeconds:F2}`");
				report.AppendLine(CultureInfo.InvariantCulture, $"Final patch create seconds: `{finalPatchSw.Elapsed.TotalSeconds:F2}`");
				report.AppendLine(CultureInfo.InvariantCulture, $"Total seconds: `{totalSw.Elapsed.TotalSeconds:F2}`");
				await File.WriteAllTextAsync(reportPath, report.ToString()).ConfigureAwait(false);
			}

			LogService.Progress(100, 100);
			LogService.ProgressComplete();
			LogService.Info($"Sequential merge complete in {totalSw.Elapsed.TotalSeconds:F1}s");
			if (!string.IsNullOrWhiteSpace(zipOutputPath))
				LogService.Info($"  Patch: {zipOutputPath}");
			if (!string.IsNullOrWhiteSpace(options.ApplyPath))
				LogService.Info($"  Applied: {options.ApplyPath}");
			if (!string.IsNullOrWhiteSpace(reportPath))
				LogService.Info($"  Report: {reportPath}");

			return new MergeResult
			{
				Success = true,
				OutputPath = options.ApplyPath ?? zipOutputPath,
				TotalConflicts = 0,
				AutoMerged = 0
			};
		}
		catch (Exception ex) when (ModdingCancellation.IsCancellation(ex))
		{
			ModdingCancellation.Rethrow(ex, ModdingCancellation.Token);
			throw;
		}
		catch (Exception ex)
		{
			return new MergeResult { Success = false, Error = $"Sequential merge failed: {ex.Message}" };
		}
		finally
		{
			currentData?.Dispose();
			if (dataDirectory is not null)
				try { Directory.Delete(dataDirectory, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { LogService.Warning(ex.Message); }
			foreach (var temp in tempFiles)
				try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { LogService.Warning(ex.Message); }
		}
	}

	/// <summary>The tileset files of the original game, exported when first needed.</summary>
	private sealed class OriginalTilesets(GameMakerData data)
	{
		private Dictionary<string, byte[]>? _files;

		public static bool IsTilesetPath(string path) => path.StartsWith("Tilesets/", StringComparison.OrdinalIgnoreCase);

		public bool Has(string path, byte[] content)
		{
			_files ??= Export();
			if (!_files.TryGetValue(path, out var original))
				return false;
			if (content.AsSpan().SequenceEqual(original))
				return true;
			if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
				return PngBytesEqual(content, original);
			// The sprite index shifts when a patch adds sprites, so it does not tell that the tileset changed
			return ParseJsonObject(content) is { } properties && ParseJsonObject(original) is { } originalProperties &&
				properties.All(property => property.Key == "gms2ExportedSpriteIndex" || (originalProperties.TryGetPropertyValue(property.Key, out var originalValue) && JsonNodeDeepEquals(property.Value, originalValue))) &&
				originalProperties.All(property => property.Key == "gms2ExportedSpriteIndex" || properties.ContainsKey(property.Key));
		}

		private Dictionary<string, byte[]> Export()
		{
			var directory = Directory.CreateTempSubdirectory("g3mlib-merge-tilesets-").FullName;
			try
			{
				ResourceExportService.ExportTilesets(data, directory);
				var folder = Path.Combine(directory, "Tilesets");
				return Directory.Exists(folder)
					? Directory.GetFiles(folder).ToDictionary(file => "Tilesets/" + Path.GetFileName(file), File.ReadAllBytes, StringComparer.Ordinal)
					: [];
			}
			finally
			{
				try { Directory.Delete(directory, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { LogService.Warning(ex.Message); }
			}
		}
	}

	// For each patch, the tileset files that equal the original game's and that an earlier patch changed,
	// plus the exact tileset resource names whose picture an earlier patch changed and this patch did not.
	private static async Task<(HashSet<string>[] SkippedFiles, HashSet<string>[] PreservedBackgroundNames)> AnalyzeSequentialTilesetsAsync(GameMakerData originalData, string[] patchPaths)
	{
		HashSet<string>[] skipped = [.. patchPaths.Select(_ => new HashSet<string>(StringComparer.OrdinalIgnoreCase))];
		HashSet<string>[] preserved = [.. patchPaths.Select(_ => new HashSet<string>(StringComparer.Ordinal))];
		List<int> carriers = [];
		for (var i = 0; i < patchPaths.Length; i++)
		{
			var manifest = await TryReadPatchManifestAsync(patchPaths[i]).ConfigureAwait(false);
			if (manifest?.Resources?.ContainsKey("Tilesets") == true || manifest?.Resources?.ContainsKey("Backgrounds") == true)
				carriers.Add(i);
		}
		if (carriers.Count == 0)
			return (skipped, preserved);

		var original = new OriginalTilesets(originalData);
		HashSet<string> changedFiles = new(StringComparer.OrdinalIgnoreCase);
		HashSet<string> changedPictureNames = new(StringComparer.Ordinal);
		HashSet<int> carrierSet = [.. carriers];
		for (var i = 0; i < patchPaths.Length; i++)
		{
			if (!carrierSet.Contains(i))
			{
				foreach (var name in changedPictureNames)
					preserved[i].Add(name);
				continue;
			}

			var patch = PatchFileSystem.LoadFromZip(patchPaths[i], loadExactPayloads: false);
			var files = patch.GetAllFiles();
			Dictionary<string, string> tilesetNamesByStem = new(StringComparer.OrdinalIgnoreCase);
			foreach (var (path, content) in files)
			{
				if (OriginalTilesets.IsTilesetPath(path) && path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
					&& ParseJsonObject(content) is { } obj && obj["name"]?.GetValue<string>() is { } n)
				{
					tilesetNamesByStem[Path.GetFileNameWithoutExtension(path)] = n;
				}
			}

			HashSet<string> patchChangedPictures = new(StringComparer.Ordinal);
			foreach (var (path, content) in files)
			{
				if (!OriginalTilesets.IsTilesetPath(path))
					continue;
				if (!original.Has(path, content))
				{
					changedFiles.Add(path);
					if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
					{
						var stem = Path.GetFileNameWithoutExtension(path);
						var name = tilesetNamesByStem.GetValueOrDefault(stem) ?? ResourceExportService.StripIndex(stem);
						patchChangedPictures.Add(name);
					}
				}
				else if (changedFiles.Contains(path))
				{
					skipped[i].Add(path);
				}
			}

			foreach (var name in changedPictureNames)
			{
				if (!patchChangedPictures.Contains(name))
					preserved[i].Add(name);
			}
			foreach (var name in patchChangedPictures)
				changedPictureNames.Add(name);
		}
		return (skipped, preserved);
	}

	// Asset Order Merge (union approach - preserves original indices)
	private static Dictionary<string, List<string>> ExtractAssetOrder(GameMakerData data)
	{
		var order = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

		void AddList<T>(string section, IList<T>? assets) where T : GameMakerNamedResource
		{
			var list = new List<string>();
			if (assets != null)
				foreach (var a in assets)
					list.Add(a?.Name?.Content ?? "(null)");
			order[section] = list;
		}

		AddList("sounds", data.Sounds);
		AddList("sprites", data.Sprites);
		AddList("backgrounds", data.Backgrounds);
		AddList("paths", data.Paths);
		AddList("scripts", data.Scripts);
		AddList("fonts", data.Fonts);
		AddList("objects", data.GameObjects);
		AddList("timelines", data.Timelines);
		AddList("rooms", data.Rooms);
		AddList("shaders", data.Shaders);
		AddList("extensions", data.Extensions);
		AddList("audiogroups", data.AudioGroups);

		return order;
	}

	private static string MergeAssetOrders(
		Dictionary<string, List<string>> originalOrder,
		PatchFileSystem[] patches,
		int originalEmbeddedTextureCount,
		int originalTpiCount,
		bool includeTextureCounts)
	{
		// Parse each patch's asset_order.txt
		var patchOrders = new List<Dictionary<string, List<string>>>();
		var patchCounts = new List<Dictionary<string, string>>();
		Dictionary<string, string>? latestCounts = null;

		foreach (var pfs in patches)
		{
			var aoPath = $"{pfs.HelpersPrefix}/asset_order.txt";
			if (!pfs.FileExists(aoPath)) continue;
			var text = pfs.ReadAllText(aoPath);
			var (sections, counts) = ParseAssetOrderText(text);
			patchOrders.Add(sections);
			patchCounts.Add(counts);
			if (counts.Count > 0) latestCounts = counts;
		}

		if (patchOrders.Count == 0)
			return ""; // No asset orders found

		var mergedOrder = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
		var sectionNames = new[] { "sounds", "sprites", "backgrounds", "paths", "scripts",
			"fonts", "objects", "timelines", "rooms", "shaders", "extensions", "audiogroups" };

		foreach (var section in sectionNames)
		{
			var origList = originalOrder.GetValueOrDefault(section) ?? [];
			mergedOrder[section] = BuildMergedAssetOrderSection(origList, patchOrders, section);
		}

		// Build output text
		var sb = new StringBuilder();
		foreach (var section in sectionNames)
		{
			sb.AppendLine(CultureInfo.InvariantCulture, $"@@{section}@@");
			if (mergedOrder.TryGetValue(section, out var items))
				foreach (var item in items)
					sb.AppendLine(item);
		}

		// Append @@counts@@ section from the latest patch (with adjustments)
		sb.AppendLine("@@counts@@");
		if (latestCounts != null)
		{
			if (includeTextureCounts)
			{
				latestCounts["EmbeddedTextures"] = ComputeMergedCount(patchCounts, "EmbeddedTextures", originalEmbeddedTextureCount).ToString(CultureInfo.InvariantCulture);
				latestCounts["TexturePageItems"] = ComputeMergedCount(patchCounts, "TexturePageItems", originalTpiCount).ToString(CultureInfo.InvariantCulture);
			}
			else
			{
				latestCounts.Remove("EmbeddedTextures");
				latestCounts.Remove("TexturePageItems");
			}
			foreach (var (key, value) in latestCounts)
				sb.AppendLine(CultureInfo.InvariantCulture, $"{key}={value}");
		}

		return sb.ToString();
	}

	private static List<string> BuildMergedAssetOrderSection(
		List<string> originalList,
		IReadOnlyList<Dictionary<string, List<string>>> patchOrders,
		string section)
	{
		List<string> merged = [];
		var mergedCounts = new Dictionary<string, int>(StringComparer.Ordinal);

		static void AddEntry(List<string> target, Dictionary<string, int> counts, string? entry)
		{
			if (string.IsNullOrWhiteSpace(entry))
				return;
			target.Add(entry);
			counts[entry] = counts.GetValueOrDefault(entry) + 1;
		}

		var baseList = SelectBaseAssetOrderSection(originalList, patchOrders, section);

		foreach (var entry in baseList)
			AddEntry(merged, mergedCounts, entry);
		AppendMissingOrderMultiplicity(merged, mergedCounts, originalList);
		foreach (var patchOrder in patchOrders)
		{
			if (patchOrder.TryGetValue(section, out var patchList))
				AppendMissingOrderMultiplicity(merged, mergedCounts, patchList);
		}

		return merged;
	}

	private sealed record SoundAudioIdRemapResult(
		Dictionary<string, (int OldAudioId, int NewAudioId)> Remaps,
		HashSet<string> AffectedSoundNames);

	private static SoundAudioIdRemapResult RemapMergedEmbeddedSoundAudioIds(
		PatchFileSystem finalPfs,
		GameMakerData originalData,
		string mergedAssetOrder,
		PatchFileSystem[] sourcePatches)
	{
		var remaps = new Dictionary<string, (int OldAudioId, int NewAudioId)>(StringComparer.Ordinal);
		var affected = new HashSet<string>(StringComparer.Ordinal);
		var soundJsonPaths = finalPfs.GetAllFilePaths()
			.Where(path => path.StartsWith("Sounds/", StringComparison.OrdinalIgnoreCase) &&
						   path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
			.ToList();
		if (soundJsonPaths.Count == 0)
			return new SoundAudioIdRemapResult(remaps, affected);

		var sourcePayloads = new Dictionary<string, MergedSoundPayload>(StringComparer.Ordinal);
		foreach (var payloads in sourcePatches.Select(ReadMergedSoundPayloads))
		{
			foreach (var (name, payload) in payloads)
				sourcePayloads[name] = payload;
		}

		var audioIdOwners = new Dictionary<int, string>();
		var originalEmbeddedAudioCount = originalData.EmbeddedAudio?.Count ?? 0;
		var newSlotOwners = new List<(string SoundName, int AudioId)>();
		var nextAudioId = Math.Max(
			originalData.EmbeddedAudio?.Count ?? 0,
			originalData.Sounds.Where(s => s != null && s.GroupID <= 0 && s.AudioID >= 0)
				.Select(s => s.AudioID + 1)
				.DefaultIfEmpty(0)
				.Max());
		int NextFreeAudioId()
		{
			while (audioIdOwners.ContainsKey(nextAudioId))
				nextAudioId++;
			return nextAudioId++;
		}

		var pathsBySoundName = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var path in soundJsonPaths)
		{
			try
			{
				var node = JsonNode.Parse(finalPfs.ReadAllText(path))?.AsObject();
				var name = node?["name"]?.GetValue<string>();
				if (!string.IsNullOrWhiteSpace(name))
					pathsBySoundName[name] = path;
			}
			catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or IOException)
			{
				// a sound entry with unreadable json gets no path mapping
			}
		}

		var (sections, _) = ParseAssetOrderText(mergedAssetOrder);
		var orderedNames = sections.TryGetValue("sounds", out var sounds)
			? sounds.Where(IsRealAssetOrderEntry).ToList()
			: [];
		var orderedNameSet = new HashSet<string>(orderedNames, StringComparer.Ordinal);

		foreach (var name in pathsBySoundName.Keys.OrderBy(x => x, StringComparer.Ordinal))
		{
			if (orderedNameSet.Add(name))
				orderedNames.Add(name);
		}

		var remapped = 0;
		foreach (var soundName in orderedNames)
		{
			if (!pathsBySoundName.TryGetValue(soundName, out var path))
				continue;

			JsonObject? node;
			try
			{
				node = JsonNode.Parse(finalPfs.ReadAllText(path))?.AsObject();
			}
			catch
			{
				continue;
			}

			if (node == null)
				continue;

			var groupId = node["groupID"]?.GetValue<int>() ?? -1;
			var audioId = node["audioID"]?.GetValue<int>() ?? -1;
			if (groupId > 0 || audioId < 0)
				continue;

			if (!audioIdOwners.TryGetValue(audioId, out var ownerName) ||
				string.Equals(ownerName, soundName, StringComparison.Ordinal))
			{
				audioIdOwners[audioId] = soundName;
				if (audioId >= originalEmbeddedAudioCount)
					newSlotOwners.Add((soundName, audioId));
				continue;
			}

			var newAudioId = NextFreeAudioId();
			node["audioID"] = newAudioId;
			audioIdOwners[newAudioId] = soundName;
			finalPfs.AddTextFile(path, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
			RemapEmbeddedAudioEntry(finalPfs, audioId, newAudioId);
			remaps[soundName] = (audioId, newAudioId);
			affected.Add(ownerName);
			affected.Add(soundName);
			remapped++;
		}

		if (remapped > 0)
		{
			RestoreAffectedEmbeddedAudioEntries(finalPfs, sourcePayloads, affected, remaps, pathsBySoundName);
			LogService.Log($"[MergeService] Remapped {remapped} embedded sound audioID collision(s)");
		}
		// The merge loop keeps the first patch's bytes of a new slot; the sound that owns the slot may come from a later patch
		foreach (var (soundName, audioId) in newSlotOwners)
		{
			if (!affected.Contains(soundName) && sourcePayloads.TryGetValue(soundName, out var payload) && payload.AudioBytes != null)
				WriteEmbeddedAudioEntry(finalPfs, audioId, payload.AudioBytes);
		}
		return new SoundAudioIdRemapResult(remaps, affected);
	}

	private static void RestoreAffectedEmbeddedAudioEntries(
		PatchFileSystem finalPfs,
		Dictionary<string, MergedSoundPayload> sourcePayloads,
		HashSet<string> affectedSoundNames,
		Dictionary<string, (int OldAudioId, int NewAudioId)> remaps,
		Dictionary<string, string> pathsBySoundName)
	{
		foreach (var soundName in affectedSoundNames)
		{
			if (!sourcePayloads.TryGetValue(soundName, out var payload) ||
				payload.GroupId > 0 ||
				payload.AudioId < 0 ||
				payload.AudioBytes == null)
			{
				continue;
			}

			// The source payload still names the patch's own slot; a remapped sound owns its new slot now.
			var audioId = remaps.TryGetValue(soundName, out var remap) ? remap.NewAudioId : payload.AudioId;
			WriteEmbeddedAudioEntry(finalPfs, audioId, payload.AudioBytes);
			WriteSoundAudioPayload(finalPfs, pathsBySoundName.GetValueOrDefault(soundName) ?? $"Sounds/{soundName}/{soundName}.json", payload);
		}
	}

	private static void WriteSoundAudioPayload(PatchFileSystem pfs, string jsonPath, MergedSoundPayload payload)
	{
		if (payload.AudioBytes == null)
			return;

		var extension = string.IsNullOrWhiteSpace(payload.Extension) ? ".wav" : payload.Extension;
		if (!extension.StartsWith('.'))
			extension = "." + extension;

		pfs.AddFile(jsonPath[..^".json".Length] + extension, payload.AudioBytes);
	}

	private static void WriteEmbeddedAudioEntry(PatchFileSystem pfs, int audioId, byte[] bytes)
	{
		var name = $"audio_{audioId:D4}";
		var root = $"EmbeddedAudio/{name}";
		pfs.AddFile($"{root}/{name}.bin", bytes);
		pfs.AddTextFile($"{root}/{name}.json", JsonSerializer.Serialize(new Dictionary<string, int>
		{
			["index"] = audioId
		}, IndentedJson));
	}

	private static void ApplySoundAudioIdRemaps(
		PatchFileSystem pfs,
		Dictionary<string, (int OldAudioId, int NewAudioId)> remaps)
	{
		if (remaps.Count == 0)
			return;

		foreach (var path in pfs.GetAllFilePaths()
					 .Where(path => path.StartsWith("Sounds/", StringComparison.OrdinalIgnoreCase) &&
									path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
					 .ToList())
		{
			JsonObject? node;
			try
			{
				node = JsonNode.Parse(pfs.ReadAllText(path))?.AsObject();
			}
			catch
			{
				continue;
			}

			var soundName = node?["name"]?.GetValue<string>();
			if (string.IsNullOrWhiteSpace(soundName) ||
				!remaps.TryGetValue(soundName, out var remap))
			{
				continue;
			}

			var audioId = node?["audioID"]?.GetValue<int>() ?? -1;
			var groupId = node?["groupID"]?.GetValue<int>() ?? -1;
			if (groupId > 0 || audioId != remap.OldAudioId)
				continue;

			node["audioID"] = remap.NewAudioId;
			pfs.AddTextFile(path, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
			RemapEmbeddedAudioEntry(pfs, remap.OldAudioId, remap.NewAudioId);
		}
	}

	private static void RepairMergedEmbeddedSoundAudioSlots(
		GameMakerData data,
		PatchFileSystem finalPfs,
		PatchFileSystem[] sourcePatches,
		HashSet<string> affectedSoundNames)
	{
		if (affectedSoundNames.Count == 0)
			return;

		var assetOrder = finalPfs.FileExists("Helpers/asset_order.txt")
			? finalPfs.ReadAllText("Helpers/asset_order.txt")
			: "";
		var (sections, _) = ParseAssetOrderText(assetOrder);
		var orderedNames = sections.TryGetValue("sounds", out var sounds)
			? sounds.Where(IsRealAssetOrderEntry).ToList()
			: [.. data.Sounds.Select(s => s?.Name?.Content ?? "").Where(n => !string.IsNullOrWhiteSpace(n))];

		var soundPayloads = ReadMergedSoundPayloads(finalPfs);
		foreach (var sourcePayloads in sourcePatches.Select(ReadMergedSoundPayloads))
		{
			foreach (var (name, payload) in sourcePayloads)
				soundPayloads[name] = payload;
		}
		var audioIdOwners = new Dictionary<(int GroupId, int AudioId), string>();
		if (data.EmbeddedAudio == null)
			return;
		var nextAudioId = data.EmbeddedAudio.Count;
		var repaired = 0;

		GameMakerEmbeddedAudio EnsureSlot(int audioId)
		{
			while (data.EmbeddedAudio.Count <= audioId)
				data.EmbeddedAudio.Add(new GameMakerEmbeddedAudio());
			return data.EmbeddedAudio[audioId];
		}

		int NextFreeAudioId()
		{
			while (audioIdOwners.ContainsKey((0, nextAudioId)))
				nextAudioId++;
			return nextAudioId++;
		}

		foreach (var soundName in orderedNames)
		{
			if (!affectedSoundNames.Contains(soundName))
				continue;

			var sound = data.Sounds.ByName(soundName);
			if (sound == null)
				continue;

			soundPayloads.TryGetValue(soundName, out var payload);
			var groupId = payload?.GroupId >= 0 ? payload.GroupId : sound.GroupID;
			var audioId = payload?.AudioId >= 0 ? payload.AudioId : sound.AudioID;
			if (groupId > 0 || audioId < 0)
				continue;

			if (audioIdOwners.TryGetValue((groupId, audioId), out var owner) &&
				!string.Equals(owner, soundName, StringComparison.Ordinal))
			{
				audioId = NextFreeAudioId();
				repaired++;
			}

			audioIdOwners[(groupId, audioId)] = soundName;
			sound.GroupID = groupId;
			if (data.AudioGroups != null && groupId >= 0 && groupId < data.AudioGroups.Count)
				sound.AudioGroup = data.AudioGroups[groupId];
			sound.AudioID = audioId;
			sound.AudioFile = EnsureSlot(audioId);
			if (payload?.AudioBytes != null)
				sound.AudioFile.Data = payload.AudioBytes;
		}

		if (repaired > 0)
			LogService.Log($"[MergeService] Repaired {repaired} duplicate embedded sound slot(s) in merged data");
	}

	private sealed record MergedSoundPayload(int AudioId, int GroupId, string Extension, byte[]? AudioBytes);

	private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

	private static Dictionary<string, MergedSoundPayload> ReadMergedSoundPayloads(PatchFileSystem finalPfs)
	{
		var result = new Dictionary<string, MergedSoundPayload>(StringComparer.Ordinal);
		var allPaths = finalPfs.GetAllFilePaths().ToArray();
		foreach (var path in allPaths
					 .Where(path => path.StartsWith("Sounds/", StringComparison.OrdinalIgnoreCase) &&
									path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
		{
			try
			{
				var node = JsonNode.Parse(finalPfs.ReadAllText(path))?.AsObject();
				var soundName = node?["name"]?.GetValue<string>();
				if (string.IsNullOrWhiteSpace(soundName))
					continue;

				var audioId = node?["audioID"]?.GetValue<int>() ?? -1;
				var groupId = node?["groupID"]?.GetValue<int>() ?? -1;
				var extension = node?["type"]?.GetValue<string>() ?? "";
				if (string.IsNullOrWhiteSpace(extension))
				{
					var fileName = node?["file"]?.GetValue<string>() ?? "";
					extension = Path.GetExtension(fileName);
				}
				var dir = path[..path.LastIndexOf('/')];
				byte[]? audioBytes = null;
				foreach (var audioPath in allPaths.Where(p =>
							 p.StartsWith(dir + "/", StringComparison.OrdinalIgnoreCase) &&
							 (p.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) ||
							  p.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase))))
				{
					audioBytes = finalPfs.ReadAllBytes(audioPath);
					break;
				}

				if (audioBytes == null && groupId <= 0 && audioId >= 0)
				{
					var audioRoot = $"EmbeddedAudio/audio_{audioId:D4}/";
					foreach (var audioPath in allPaths.Where(p =>
								 p.StartsWith(audioRoot, StringComparison.OrdinalIgnoreCase) &&
								 p.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)))
					{
						audioBytes = finalPfs.ReadAllBytes(audioPath);
						break;
					}
				}

				result[soundName] = new MergedSoundPayload(audioId, groupId, extension, audioBytes);
			}
			catch (Exception ex)
			{
				LogService.Log($"Skipped merged sound payload: {ex.Message}");
			}
		}

		return result;
	}

	private static void RemapEmbeddedAudioEntry(PatchFileSystem finalPfs, int oldAudioId, int newAudioId)
	{
		var oldName = $"audio_{oldAudioId:D4}";
		var newName = $"audio_{newAudioId:D4}";
		var oldRoot = $"EmbeddedAudio/{oldName}";
		var newRoot = $"EmbeddedAudio/{newName}";

		foreach (var path in finalPfs.GetAllFilePaths()
					 .Where(path => path.StartsWith(oldRoot + "/", StringComparison.OrdinalIgnoreCase))
					 .ToList())
		{
			var bytes = finalPfs.ReadAllBytes(path);
			var fileName = Path.GetFileName(path);
			var extension = Path.GetExtension(fileName);
			var newPath = $"{newRoot}/{newName}{extension}";

			if (extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
			{
				try
				{
					var node = JsonNode.Parse(bytes)?.AsObject();
					if (node != null)
					{
						node["index"] = newAudioId;
						bytes = Encoding.UTF8.GetBytes(node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
					}
				}
				catch (Exception ex) when (ex is JsonException or InvalidOperationException)
				{
					// the original json bytes are kept when the index cannot be rewritten
				}
			}

			finalPfs.AddFile(newPath, bytes);
			finalPfs.RemoveFile(path);
		}
	}

	private static List<string> SelectBaseAssetOrderSection(
		List<string> originalList,
		IReadOnlyList<Dictionary<string, List<string>>> patchOrders,
		string section)
	{
		var selected = originalList;
		var selectedScore = 0;

		foreach (var patchOrder in patchOrders)
		{
			if (!patchOrder.TryGetValue(section, out var patchList))
				continue;

			var score = ComputeAssetOrderDifferenceScore(originalList, patchList);
			if (score > 0 && score >= selectedScore)
			{
				selected = patchList;
				selectedScore = score;
			}
		}

		return selected;
	}

	private static int ComputeAssetOrderDifferenceScore(List<string> originalList, List<string> patchList)
	{
		// Appended entries do not count: a patch that only adds assets keeps the original order as base,
		// so every patch's new assets follow in patch order.
		var common = Math.Min(originalList.Count, patchList.Count);
		var score = Math.Max(originalList.Count - patchList.Count, 0);
		for (var i = 0; i < common; i++)
		{
			if (!string.Equals(originalList[i], patchList[i], StringComparison.Ordinal))
				score++;
		}
		return score;
	}

	private static void AppendMissingOrderMultiplicity(
		List<string> merged,
		Dictionary<string, int> mergedCounts,
		List<string> source)
	{
		var sourceCounts = CountOrderEntries(source);
		foreach (var entry in source)
		{
			if (string.IsNullOrWhiteSpace(entry))
				continue;

			var sourceCount = sourceCounts.GetValueOrDefault(entry);
			var mergedCount = mergedCounts.GetValueOrDefault(entry);
			if (sourceCount > mergedCount)
			{
				merged.Add(entry);
				mergedCounts[entry] = mergedCount + 1;
			}
		}
	}

	private static int ComputeMergedCount(List<Dictionary<string, string>> patchCounts, string key, int originalCount)
	{
		var merged = originalCount;
		foreach (var counts in patchCounts)
		{
			if (counts.TryGetValue(key, out var text) && int.TryParse(text, out var patchCount) && patchCount > originalCount)
				merged += patchCount - originalCount;
		}
		return merged;
	}

	private static Dictionary<string, int> CountOrderEntries(List<string> entries)
	{
		var result = new Dictionary<string, int>(StringComparer.Ordinal);
		foreach (var entry in entries)
		{
			if (string.IsNullOrWhiteSpace(entry))
				continue;
			result[entry] = result.GetValueOrDefault(entry) + 1;
		}
		return result;
	}

	private static Dictionary<string, List<string>>[] LoadPatchAssetOrders(PatchFileSystem[] patches)
	{
		var result = new Dictionary<string, List<string>>[patches.Length];
		foreach (var i in Enumerable.Range(0, patches.Length))
		{
			var aoPath = $"{patches[i].HelpersPrefix}/asset_order.txt";
			if (!patches[i].FileExists(aoPath))
			{
				result[i] = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
				continue;
			}

			var (sections, _) = ParseAssetOrderText(patches[i].ReadAllText(aoPath));
			result[i] = sections;
		}
		return result;
	}

	private static PatchAssetRemaps[] BuildPatchAssetRemaps(
		Dictionary<string, List<string>> originalOrder,
		Dictionary<string, List<string>>[] patchOrders,
		string[] patchNames)
	{
		var result = new PatchAssetRemaps[patchOrders.Length];
		foreach (var (section, target) in s_assetRemapSections)
		{
			var originalList = originalOrder.GetValueOrDefault(section) ?? [];
			var mergedNames = BuildMergedAssetOrderSection(originalList, patchOrders, section);

			var mergedIndicesByName = new Dictionary<string, List<int>>(StringComparer.Ordinal);
			for (var i = 0; i < mergedNames.Count; i++)
			{
				var name = mergedNames[i];
				if (!IsRealAssetOrderEntry(name))
					continue;
				if (!mergedIndicesByName.TryGetValue(name, out var indices))
				{
					indices = [];
					mergedIndicesByName[name] = indices;
				}
				indices.Add(i);
			}
			var mergedUniqueIndex = mergedIndicesByName
				.Where(kvp => kvp.Value.Count == 1)
				.ToDictionary(kvp => kvp.Key, kvp => kvp.Value[0], StringComparer.Ordinal);

			foreach (var pi in Enumerable.Range(0, patchOrders.Length))
			{
				result[pi] ??= new PatchAssetRemaps();
				if (!patchOrders[pi].TryGetValue(section, out var patchList))
					continue;

				var remap = target(result[pi]);
				var seenInPatch = new Dictionary<string, int>(StringComparer.Ordinal);
				for (var currentIndex = 0; currentIndex < patchList.Count; currentIndex++)
				{
					var name = patchList[currentIndex];
					if (!IsRealAssetOrderEntry(name))
						continue;

					var occurrence = seenInPatch.GetValueOrDefault(name);
					seenInPatch[name] = occurrence + 1;

					if (mergedIndicesByName.TryGetValue(name, out var mergedOccurrences) &&
						occurrence < mergedOccurrences.Count &&
						mergedOccurrences[occurrence] != currentIndex)
					{
						var mergedIdx = mergedOccurrences[occurrence];
						remap[currentIndex] = mergedIdx;
						result[pi].ShiftedAssetNames.Add(name);
						if (mergedUniqueIndex.TryGetValue(name, out var uniqueIndex))
							result[pi].ShiftedAssetNameIndices[name] = uniqueIndex;
					}
				}

				if (remap.Count > 0)
					LogService.Log($"[MergeService] {section} index remap for '{patchNames[pi]}': {remap.Count} indices shifted");
			}
		}

		foreach (var i in Enumerable.Range(0, result.Length))
			result[i] ??= new PatchAssetRemaps();
		return result;
	}

	private static PatchAssetRemaps BuildOriginalAssetRemap(
		Dictionary<string, List<string>> originalOrder,
		Dictionary<string, List<string>>[] patchOrders)
	{
		var result = new PatchAssetRemaps();
		foreach (var (section, target) in s_assetRemapSections)
		{
			var originalList = originalOrder.GetValueOrDefault(section) ?? [];
			var mergedNames = BuildMergedAssetOrderSection(originalList, patchOrders, section);

			var mergedIndicesByName = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
			for (var i = 0; i < mergedNames.Count; i++)
			{
				var name = mergedNames[i];
				if (!IsRealAssetOrderEntry(name))
					continue;
				if (!mergedIndicesByName.TryGetValue(name, out var indices))
				{
					indices = new Queue<int>();
					mergedIndicesByName[name] = indices;
				}
				indices.Enqueue(i);
			}

			var remap = target(result);
			for (var originalIndex = 0; originalIndex < originalList.Count; originalIndex++)
			{
				var name = originalList[originalIndex];
				if (!IsRealAssetOrderEntry(name))
					continue;
				if (!mergedIndicesByName.TryGetValue(name, out var indices) || indices.Count == 0)
					continue;

				var mergedIndex = indices.Dequeue();
				if (mergedIndex == originalIndex)
					continue;

				remap[originalIndex] = mergedIndex;
				result.ShiftedAssetNames.Add(name);
				result.ShiftedAssetNameIndices[name] = mergedIndex;
			}
		}

		if (result.HasAny)
			LogService.Log($"[MergeService] Original asset index remap for unchanged code: {result.ShiftedAssetNameIndices.Count} shifted names");
		return result;
	}

	private static int AddOriginalCodeEntriesForShiftedAssets(
		GameMakerData originalData,
		GlobalDecompileContext decompileCtx,
		Dictionary<string, string?> decompileCache,
		PatchAssetRemaps originalAssetRemap,
		PatchFileSystem finalPfs)
	{
		if (!originalAssetRemap.HasAny)
			return 0;

		var added = 0;
		foreach (var descriptor in CodeEntryArchiveIdentity.DescribeEntries(originalData))
		{
			if (descriptor.ParentArchiveKey != null)
				continue;

			var codeName = descriptor.LogicalName;
			var archiveKey = descriptor.ArchiveKey;
			if (string.IsNullOrWhiteSpace(codeName) ||
				finalPfs.GmlEntries.ContainsKey(archiveKey) ||
				finalPfs.AsmEntries.ContainsKey(archiveKey) ||
				finalPfs.GmlEntries.ContainsKey(codeName) ||
				finalPfs.AsmEntries.ContainsKey(codeName))
			{
				continue;
			}

			var originalGml = GetOriginalGml(originalData, decompileCtx, decompileCache, codeName);
			if (string.IsNullOrWhiteSpace(originalGml) ||
				!ContainsShiftedAssetName(originalGml, originalAssetRemap))
			{
				continue;
			}

			finalPfs.AddGmlEntry(archiveKey, RemapAssetIndicesGml(originalGml, originalAssetRemap), codeName);
			added++;
		}

		return added;
	}

	private static bool IsRealAssetOrderEntry(string? value) =>
		!string.IsNullOrWhiteSpace(value) &&
		!string.Equals(value, "(null)", StringComparison.Ordinal) &&
		!int.TryParse(value, out _);

	private static (Dictionary<string, List<string>> sections, Dictionary<string, string> counts) ParseAssetOrderText(string text)
	{
		var sections = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
		var counts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		string? currentSection = null;
		var inCounts = false;

		foreach (var rawLine in text.Split('\n', StringSplitOptions.None))
		{
			var line = rawLine.TrimEnd('\r');
			if (line.StartsWith("@@", StringComparison.Ordinal) && line.EndsWith("@@", StringComparison.Ordinal))
			{
				currentSection = line.Trim('@').ToLowerInvariant();
				inCounts = currentSection == "counts";
				if (!inCounts && !sections.ContainsKey(currentSection))
					sections[currentSection] = [];
				continue;
			}

			if (string.IsNullOrWhiteSpace(line)) continue;

			if (inCounts)
			{
				var eqIdx = line.IndexOf('=', StringComparison.Ordinal);
				if (eqIdx > 0)
					counts[line[..eqIdx]] = line[(eqIdx + 1)..];
			}
			else if (currentSection != null && sections.TryGetValue(currentSection, out var list))
			{
				list.Add(line);
			}
		}

		return (sections, counts);
	}
	// Variables/Functions Merge (union)
	private static string? MergeVariablesFunctions(GameMakerData originalData, PatchFileSystem[] patches)
	{
		// Variables and functions are index-sensitive for bytecode. Keep the
		// original table as a stable prefix and append only genuinely new
		// entries from patches in priority order.
		var variables = new List<(string name, int instType, int varId)>();
		var variableKeys = new HashSet<(string name, int instType)>();
		var functions = new List<string>();
		var functionKeys = new HashSet<string>(StringComparer.Ordinal);
		var codeEntries = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
		Dictionary<string, object>? varCounts = null;
		var codeMetadata = new Dictionary<string, int[]>(StringComparer.Ordinal);
		// Only a patch with full metadata asks for a full table: seeding alone would turn partial
		// code metadata into a full rewrite, which apply handles differently from each input patch.
		SeedVariablesFunctionsFromOriginal(originalData, variables, functions, codeEntries);
		var foundAny = false;
		variableKeys = [.. variables.Select(v => (v.name, v.instType))];
		functionKeys = functions.ToHashSet(StringComparer.Ordinal);

		foreach (var pfs in patches)
		{
			var vfPath = $"{pfs.HelpersPrefix}/variables_functions.json";
			if (!pfs.FileExists(vfPath)) continue;
			foundAny = true;

			using var doc = JsonDocument.Parse(pfs.ReadAllText(vfPath));
			var root = doc.RootElement;

			// Variables: union by (name, instanceType), preserving stable indices.
			if (root.TryGetProperty("variables", out var varArray))
			{
				var patchVariables = new List<(string name, int instType, int varId)>();
				foreach (var v in varArray.EnumerateArray())
				{
					var name = v.GetProperty("n").GetString() ?? "";
					var instType = v.GetProperty("t").GetInt32();
					var varId = v.GetProperty("id").GetInt32();
					if (!string.IsNullOrEmpty(name))
						patchVariables.Add((name, instType, varId));
				}

				foreach (var variable in patchVariables)
				{
					if (variableKeys.Add((variable.name, variable.instType)))
						variables.Add(variable);
				}
			}

			// Functions: union
			if (root.TryGetProperty("functions", out var funcArray))
			{
				var patchFunctions = new List<string>();
				foreach (var f in funcArray.EnumerateArray())
				{
					var fname = f.GetString();
					if (!string.IsNullOrEmpty(fname))
					{
						fname = CanonicalizeFunctionName(fname);
						patchFunctions.Add(fname);
					}
				}

				foreach (var function in patchFunctions)
				{
					if (functionKeys.Add(function))
						functions.Add(function);
				}
			}

			// CodeEntries: union
			if (root.TryGetProperty("codeEntries", out var ceArray))
			{
				foreach (var ce in ceArray.EnumerateArray())
				{
					if (ce.ValueKind == JsonValueKind.Object)
					{
						var key = ce.TryGetProperty("key", out var keyElem) ? keyElem.GetString() : null;
						var name = ce.TryGetProperty("name", out var nameElem) ? nameElem.GetString() : null;
						if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(name))
							continue;

						var descriptor = new Dictionary<string, object>
						{
							["key"] = key,
							["name"] = name,
							["occurrence"] = ce.TryGetProperty("occurrence", out var occElem) ? occElem.GetInt32() : 1
						};
						if (ce.TryGetProperty("parent", out var parentElem))
						{
							var parent = parentElem.GetString();
							if (!string.IsNullOrWhiteSpace(parent))
								descriptor["parent"] = parent;
						}
						codeEntries[key] = descriptor;
					}
					else if (ce.ValueKind == JsonValueKind.String)
					{
						var ceName = ce.GetString();
						if (string.IsNullOrWhiteSpace(ceName))
							continue;

						if (!codeEntries.ContainsKey(ceName))
						{
							codeEntries[ceName] = new Dictionary<string, object>
							{
								["key"] = ceName,
								["name"] = ceName,
								["occurrence"] = 1
							};
						}
					}
				}
			}

			// VarCounts: later patch wins (highest priority has final state)
			if (root.TryGetProperty("varCounts", out var vcElem))
			{
				varCounts = [];
				if (vcElem.TryGetProperty("varCount1", out var vc1)) varCounts["varCount1"] = vc1.GetInt32();
				if (vcElem.TryGetProperty("varCount2", out var vc2)) varCounts["varCount2"] = vc2.GetInt32();
				if (vcElem.TryGetProperty("maxLocalVarCount", out var mlvc)) varCounts["maxLocalVarCount"] = mlvc.GetInt32();
			}

			// CodeMetadata: union (later patch wins per entry)
			if (root.TryGetProperty("codeMetadata", out var cmElem) && cmElem.ValueKind == JsonValueKind.Object)
			{
				foreach (var prop in cmElem.EnumerateObject())
				{
					if (prop.Value.ValueKind == JsonValueKind.Array)
					{
						var arr = prop.Value.EnumerateArray().Select(e => e.GetInt32()).ToArray();
						if (arr.Length >= 2)
							codeMetadata[prop.Name] = arr;
					}
				}
			}
		}

		if (!foundAny) return null;

		// Serialize
		var varList = variables
			.Select(v => new Dictionary<string, object> { ["n"] = v.name, ["t"] = v.instType, ["id"] = v.varId })
			.ToList();

		var result = new Dictionary<string, object>
		{
			["variables"] = varList,
			["functions"] = functions,
			// Apply orders the Code list by this list: original entries first, then new ones in patch order.
			["codeEntries"] = codeEntries.Values.ToList()
		};

		if (varCounts != null)
			result["varCounts"] = varCounts;

		if (codeMetadata.Count > 0)
			result["codeMetadata"] = codeMetadata;

		return JsonSerializer.Serialize(result);
	}

	// Partial code metadata names only the code entries the merged patch carries, like each input's own.
	private static string? MergePartialCodeMetadata(GameMakerData originalData, PatchFileSystem[] patches, PatchFileSystem finalPfs, Dictionary<string, List<PatchFileSystem>> codeOwners)
	{
		var codeEntries = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
		foreach (var pfs in patches)
		{
			var path = $"{pfs.HelpersPrefix}/code_patch_metadata.json";
			if (!pfs.FileExists(path))
				continue;
			if (JsonNode.Parse(pfs.ReadAllText(path))?["codeEntries"] is not JsonArray entries)
				continue;
			foreach (var entry in entries)
			{
				if (entry?["key"]?.GetValue<string>() is { Length: > 0 } key)
					codeEntries.TryAdd(key, entry.DeepClone());
			}
		}

		// Original entries the merge added for asset-index recompiles need a descriptor too.
		var names = finalPfs.GmlEntries.Keys.Concat(finalPfs.AsmEntries.Keys)
			.Select(key => finalPfs.CodeEntryLogicalNames.GetValueOrDefault(key) ?? key)
			.ToHashSet(StringComparer.Ordinal);
		var ordered = new JsonArray();
		foreach (var descriptor in CodeEntryArchiveIdentity.DescribeEntries(originalData, names))
		{
			var entry = new JsonObject
			{
				["key"] = descriptor.ArchiveKey,
				["name"] = descriptor.LogicalName,
				["occurrence"] = descriptor.Occurrence
			};
			if (!string.IsNullOrWhiteSpace(descriptor.ParentArchiveKey))
				entry["parent"] = descriptor.ParentArchiveKey;
			ordered.Add(codeEntries.Remove(descriptor.ArchiveKey, out var fromPatch) ? fromPatch : entry);
		}
		foreach (var entry in codeEntries.Values)
			ordered.Add(entry);
		if (ordered.Count == 0)
			return null;

		var regrouped = RegroupByKeptPayloads([.. ordered.OfType<JsonNode>().Select(entry => entry.DeepClone())], DescriptorKey, DescriptorsOfKeptPayloads(originalData, codeOwners), descriptor => descriptor.DeepClone());
		return new JsonObject { ["codeEntries"] = new JsonArray([.. regrouped]), ["completeCodeEntries"] = false }.ToJsonString();
	}

	private static string TakeKeptDescriptors(string metadataJson, GameMakerData originalData, Dictionary<string, List<PatchFileSystem>> codeOwners)
	{
		if (JsonNode.Parse(metadataJson) is not JsonObject root || root["codeEntries"] is not JsonArray entries)
			return metadataJson;
		List<JsonNode> list = [.. entries.OfType<JsonNode>().Select(entry => entry.DeepClone())];
		var regrouped = RegroupByKeptPayloads(list, DescriptorKey, DescriptorsOfKeptPayloads(originalData, codeOwners), descriptor => descriptor.DeepClone());
		if (ReferenceEquals(regrouped, list))
			return metadataJson;
		root["codeEntries"] = new JsonArray([.. regrouped]);
		return root.ToJsonString();
	}

	private static string DescriptorKey(JsonNode? descriptor) => descriptor?["key"]?.GetValue<string>() ?? "";

	// A root's descriptors and those of its children come from the patch whose payload of that root the merge kept, so a
	// function that patch moved to another script gets its new parent. Only roots whose descriptors differ are replaced.
	private static List<T> RegroupByKeptPayloads<T>(List<T> entries, Func<T, string> keyOf, Dictionary<string, List<JsonObject>> keptDescriptors, Func<JsonObject, T> convert)
	{
		static string RootOf(string key) => key.Split('/')[0];
		var current = entries.GroupBy(entry => RootOf(keyOf(entry)), StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Select(keyOf).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
		var replaced = keptDescriptors.Where(pair => !current.TryGetValue(pair.Key, out var keys) || !keys.SetEquals(pair.Value.Select(DescriptorKey)))
			.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
		if (replaced.Count == 0)
			return entries;
		var result = new List<T>(entries.Count);
		var emitted = new HashSet<string>(StringComparer.Ordinal);
		foreach (var entry in entries)
		{
			var root = RootOf(keyOf(entry));
			if (!replaced.TryGetValue(root, out var descriptors))
				result.Add(entry);
			else if (emitted.Add(root))
				result.AddRange(descriptors.Select(convert));
		}
		foreach (var (root, descriptors) in replaced)
		{
			if (emitted.Add(root))
				result.AddRange(descriptors.Select(convert));
		}
		return result;
	}

	private static Dictionary<string, List<JsonObject>> DescriptorsOfKeptPayloads(GameMakerData originalData, Dictionary<string, List<PatchFileSystem>> codeOwners)
	{
		static string RootOf(string key) => key.Split('/')[0];
		var result = new Dictionary<string, List<JsonObject>>(StringComparer.Ordinal);
		var descriptorsByPatch = codeOwners.Values.SelectMany(owners => owners).Distinct().ToDictionary(pfs => pfs, pfs => ReadCodeDescriptors(pfs).ToLookup(descriptor => RootOf(DescriptorKey(descriptor)), StringComparer.Ordinal));
		var originalKeys = CodeEntryArchiveIdentity.DescribeEntries(originalData).Select(descriptor => descriptor.ArchiveKey).ToLookup(RootOf, StringComparer.Ordinal);
		foreach (var (root, owners) in codeOwners)
		{
			var groups = owners.Select(pfs => descriptorsByPatch[pfs][root].ToList()).ToList();
			if (groups.Any(group => group.Count == 0))
				continue;
			// Code merged from several patches has a child any of them added and no child any of them removed
			var inOriginal = originalKeys[root].ToHashSet(StringComparer.Ordinal);
			result[root] = [.. groups.SelectMany(group => group).DistinctBy(DescriptorKey).Where(descriptor =>
				!inOriginal.Contains(DescriptorKey(descriptor)) || groups.All(group => group.Any(other => DescriptorKey(other) == DescriptorKey(descriptor))))];
		}
		return result;
	}

	// The ASM of child entries belongs to the code it was built with: it comes from the patch that supplied the
	// ASM of the root, and code without ASM, such as merged code, has none.
	private static void TakeChildAsm(PatchFileSystem finalPfs, PatchFileSystem pfs, Dictionary<string, List<PatchFileSystem>> codeOwners, Func<string, string> remap)
	{
		static ILookup<string, string> ChildrenByRoot(PatchFileSystem files) => files.AsmEntries.Keys.Where(key => key.Contains('/')).ToLookup(key => key.Split('/')[0], StringComparer.Ordinal);
		var children = ChildrenByRoot(pfs);
		var keptChildren = ChildrenByRoot(finalPfs);
		foreach (var root in pfs.GmlEntries.Keys.Concat(pfs.AsmEntries.Keys).Select(key => key.Split('/')[0]).ToHashSet(StringComparer.Ordinal))
		{
			var listsRoot = pfs.GmlEntries.ContainsKey(root) || pfs.AsmEntries.ContainsKey(root);
			if (listsRoot)
			{
				if (!codeOwners.TryGetValue(root, out var owners) || !ReferenceEquals(owners[^1], pfs))
					continue;
				foreach (var key in keptChildren[root])
					finalPfs.RemoveAsmEntry(key);
				if (!finalPfs.AsmEntries.ContainsKey(root))
					continue;
			}
			foreach (var key in children[root])
			{
				if (listsRoot || (!finalPfs.AsmEntries.ContainsKey(key) && !finalPfs.GmlEntries.ContainsKey(root)))
					finalPfs.AddAsmEntry(key, remap(pfs.AsmEntries[key]), pfs.AsmEntryPaths.GetValueOrDefault(key), pfs.CodeEntryLogicalNames.GetValueOrDefault(key) ?? key);
			}
		}
	}

	private static bool AsmTextEquals(string left, string right) =>
		left == right || ResourceHashService.StringIndexSuffixRegex().Replace(left.ReplaceLineEndings("\n"), "\"") == ResourceHashService.StringIndexSuffixRegex().Replace(right.ReplaceLineEndings("\n"), "\"");

	private static ConflictEntry AsmOverwriteConflict(string codeName, string patchName, string previousOwner) =>
		new($"CodeEntries/{codeName}", "Conflict", "Overwrite", $"{patchName} over {previousOwner}", null);

	private static List<JsonObject> ReadCodeDescriptors(PatchFileSystem pfs)
	{
		foreach (var file in new[] { "variables_functions.json", "code_patch_metadata.json" })
		{
			var path = $"{pfs.HelpersPrefix}/{file}";
			if (pfs.FileExists(path))
			{
				return JsonNode.Parse(pfs.ReadAllText(path))?["codeEntries"] is JsonArray entries
					? [.. entries.OfType<JsonObject>().Where(entry => entry["key"]?.GetValue<string>() is { Length: > 0 } && entry["name"]?.GetValue<string>() is { Length: > 0 })]
					: [];
			}
		}
		return [];
	}

	private static void SeedVariablesFunctionsFromOriginal(
		GameMakerData originalData,
		List<(string name, int instType, int varId)> variables,
		List<string> functions,
		Dictionary<string, Dictionary<string, object>> codeEntries)
	{
		foreach (var variable in originalData.Variables ?? [])
		{
			var variableEntry = variable;
			if (variableEntry == null)
				continue;

			var name = variableEntry.Name?.Content;
			if (string.IsNullOrEmpty(name))
				continue;

			var instType = (int)variableEntry.InstanceType;
			variables.Add((name, instType, variableEntry.VarID));
		}

		foreach (var function in originalData.Functions ?? [])
		{
			var name = function?.Name?.Content;
			if (string.IsNullOrEmpty(name))
				continue;

			functions.Add(name);
		}

		foreach (var descriptor in CodeEntryArchiveIdentity.DescribeEntries(originalData))
		{
			if (string.IsNullOrWhiteSpace(descriptor.ArchiveKey) || string.IsNullOrWhiteSpace(descriptor.LogicalName))
				continue;

			var entry = new Dictionary<string, object>
			{
				["key"] = descriptor.ArchiveKey,
				["name"] = descriptor.LogicalName,
				["occurrence"] = descriptor.Occurrence
			};
			if (!string.IsNullOrWhiteSpace(descriptor.ParentArchiveKey))
				entry["parent"] = descriptor.ParentArchiveKey;

			codeEntries[descriptor.ArchiveKey] = entry;
		}
	}
	// Object Events Merge (union per object)
	private static string? MergeObjectEvents(PatchFileSystem[] patches)
	{
		// Union events per object; later patch wins on conflict.
		// Collision events (type=4) keyed by object name (cn), others by type+subtype.
		var merged = new Dictionary<string, List<Dictionary<string, object>>>(StringComparer.Ordinal);
		var foundAny = false;

		foreach (var pfs in patches)
		{
			var oePath = $"{pfs.HelpersPrefix}/object_events.json";
			if (!pfs.FileExists(oePath)) continue;
			foundAny = true;

			using var doc = JsonDocument.Parse(pfs.ReadAllText(oePath));
			foreach (var obj in doc.RootElement.EnumerateObject())
			{
				var events = new List<Dictionary<string, object>>();

				foreach (var evt in obj.Value.EnumerateArray())
				{
					var t = evt.GetProperty("t").GetInt32();
					var s = evt.GetProperty("s").GetUInt32();

					var evtDict = new Dictionary<string, object> { ["t"] = t, ["s"] = s };
					if (evt.TryGetProperty("c", out var c)) evtDict["c"] = c.GetString() ?? "";
					if (evt.TryGetProperty("cn", out var cn)) evtDict["cn"] = cn.GetString() ?? "";
					if (evt.TryGetProperty("co", out var co)) evtDict["co"] = co.GetInt32();
					// Apply rebuilds events from their actions; an event whose action has no code exists only through them.
					if (evt.TryGetProperty("actions", out var actions)) evtDict["actions"] = actions.Clone();

					events.Add(evtDict);
				}

				if (!merged.TryGetValue(obj.Name, out var existingEvents))
				{
					merged[obj.Name] = events;
				}
				else
				{
					// Merge: add events from this patch, replacing duplicates
					// For collision events (type=4), key by collision object NAME (cn) to handle different orderings
					// For all other events, key by (type, subtype)
					var existingKeys = new Dictionary<string, int>();
					for (var i = 0; i < existingEvents.Count; i++)
					{
						var et = Convert.ToInt32(existingEvents[i]["t"], CultureInfo.InvariantCulture);
						var key = et == 4 && existingEvents[i].TryGetValue("cn", out var ecn) && ecn is string ecnStr && ecnStr.Length != 0
							? $"{et}_cn_{ecnStr}_{(existingEvents[i].TryGetValue("co", out var eco) ? Convert.ToInt32(eco, CultureInfo.InvariantCulture) : -1)}"
							: $"{et}_{existingEvents[i]["s"]}";
						existingKeys[key] = i;
					}

					foreach (var evt in events)
					{
						var et = Convert.ToInt32(evt["t"], CultureInfo.InvariantCulture);
						var key = et == 4 && evt.TryGetValue("cn", out var ecn) && ecn is string ecnStr && ecnStr.Length != 0
							? $"{et}_cn_{ecnStr}_{(evt.TryGetValue("co", out var eco) ? Convert.ToInt32(eco, CultureInfo.InvariantCulture) : -1)}"
							: $"{et}_{evt["s"]}";
						if (existingKeys.TryGetValue(key, out var idx))
							existingEvents[idx] = evt; // Overwrite
						else
							existingEvents.Add(evt); // New event
					}
				}
			}
		}

		if (!foundAny) return null;
		return JsonSerializer.Serialize(merged);
	}
	// Texture Helpers Merge (TPIs + frame maps)
	private static void MergeTextureHelpers(
		PatchFileSystem finalPfs,
		PatchFileSystem[] patches,
		GameMakerData originalData,
		int originalEmbeddedTextureCount,
		int originalTpiCount,
		List<ConflictEntry> conflicts)
	{
		foreach (var path in finalPfs.GetAllFilePaths()
					 .Where(p => p.StartsWith("EmbeddedTextures/", StringComparison.OrdinalIgnoreCase))
					 .ToArray())
		{
			finalPfs.RemoveFile(path);
		}

		finalPfs.RemoveFile("Helpers/texture_page_items.json");
		finalPfs.RemoveFile("Helpers/sprite_frame_map.json");
		finalPfs.RemoveFile("TexturePageItems/texture_page_items.json");

		var textureOffsets = new int[patches.Length];
		var mergedTextureCount = originalEmbeddedTextureCount;
		if (HasEmbeddedTexturePayload(patches))
		{
			foreach (var pi in Enumerable.Range(0, patches.Length))
			{
				textureOffsets[pi] = mergedTextureCount - originalEmbeddedTextureCount;

				var embeddedRoot = "EmbeddedTextures";
				if (!patches[pi].DirectoryExists(embeddedRoot))
					continue;

				foreach (var texDir in patches[pi].GetDirectories(embeddedRoot))
				{
					var patchIndex = ParseTrailingIndex(Path.GetFileName(texDir));
					if (patchIndex < 0)
						continue;

					var mergedIndex = patchIndex < originalEmbeddedTextureCount
						? patchIndex
						: originalEmbeddedTextureCount + textureOffsets[pi] + (patchIndex - originalEmbeddedTextureCount);
					var mergedName = $"texture_{mergedIndex:D4}";
					foreach (var file in patches[pi].GetFiles(texDir))
					{
						var bytes = patches[pi].ReadAllBytes(file);
						var ext = Path.GetExtension(file);
						if (ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
							continue;
						var dest = $"EmbeddedTextures/{mergedName}/{mergedName}{ext}";
						finalPfs.AddFile(dest, bytes);
					}

					var sourceJsonPath = $"{texDir}/{Path.GetFileName(texDir)}.json";
					if (patches[pi].FileExists(sourceJsonPath))
					{
						var remappedJson = RemapEmbeddedTextureJson(patches[pi].ReadAllBytes(sourceJsonPath), mergedIndex);
						finalPfs.AddFile($"EmbeddedTextures/{mergedName}/{mergedName}.json", remappedJson);
					}
				}

				var patchTextureCount = GetPatchCount(patches[pi], "EmbeddedTextures");
				if (patchTextureCount > originalEmbeddedTextureCount)
					mergedTextureCount += patchTextureCount - originalEmbeddedTextureCount;
			}
		}

		// texture_page_items.json: merge existing TPIs by priority, then append new TPIs.
		// Existing TPIs can be modified in-place by mods, so indices 0..origCount-1
		// are not necessarily identical across patches.
		var tpiOffsets = new int[patches.Length]; // TPI index offset for each patch's new entries

		// Collect all patches' TPI data
		var allTpis = new List<int[][]>();
		var referencedChangedTpis = new List<HashSet<int>>();
		foreach (var pfs in patches)
		{
			var tpiPath = $"{pfs.HelpersPrefix}/texture_page_items.json";
			if (!pfs.FileExists(tpiPath))
			{
				allTpis.Add([]);
				referencedChangedTpis.Add([]);
				continue;
			}
			var tpiData = JsonSerializer.Deserialize<int[][]>(pfs.ReadAllText(tpiPath));
			allTpis.Add(tpiData ?? []);
			referencedChangedTpis.Add(BuildTexturePageItemsReferencedByChangedResources(pfs));
		}

		// Build merged TPI list
		var tpiList = new List<int[]>();
		var originalTpis = BuildOriginalTexturePageItems(originalData);

		for (var i = 0; i < originalTpiCount; i++)
		{
			var selected = i < originalTpis.Length
				? (int[])originalTpis[i].Clone()
				: [];

			foreach (var pi in Enumerable.Range(0, patches.Length))
			{
				var patchTpis = allTpis[pi];
				if (i >= patchTpis.Length)
					continue;

				var candidate = patchTpis[i];
				if (!referencedChangedTpis[pi].Contains(i))
					continue;

				var candidateChanged = i >= originalTpis.Length ||
					!TexturePageItemEquals(candidate, originalTpis[i]);
				if (!candidateChanged)
					continue;

				selected = RemapTexturePageItemTextureIndex(candidate, originalEmbeddedTextureCount, textureOffsets[pi]);
			}

			tpiList.Add(selected);
		}

		// Append new TPIs from each patch, tracking offsets
		foreach (var pi in Enumerable.Range(0, patches.Length))
		{
			tpiOffsets[pi] = tpiList.Count - originalTpiCount;
			var patchTpis = allTpis[pi];
			for (var i = originalTpiCount; i < patchTpis.Length; i++)
			{
				tpiList.Add(RemapTexturePageItemTextureIndex(patchTpis[i], originalEmbeddedTextureCount, textureOffsets[pi]));
			}
		}

		var mergedTpiHelpers = false;
		if (tpiList.Count > 0)
		{
			finalPfs.AddTextFile("Helpers/texture_page_items.json", JsonSerializer.Serialize(tpiList.ToArray()));
			mergedTpiHelpers = true;
		}

		// sprite_frame_map.json: union of entries, adjusting TPI indices for each patch
		var mergedSprites = new Dictionary<string, int[]>(StringComparer.Ordinal);
		var mergedBgs = new Dictionary<string, int>(StringComparer.Ordinal);
		var mergedFonts = new Dictionary<string, int>(StringComparer.Ordinal);

		foreach (var pi in Enumerable.Range(0, patches.Length))
		{
			var sfmPath = $"{patches[pi].HelpersPrefix}/sprite_frame_map.json";
			if (!patches[pi].FileExists(sfmPath)) continue;

			using var doc = JsonDocument.Parse(patches[pi].ReadAllText(sfmPath));
			var offset = tpiOffsets[pi];

			if (doc.RootElement.TryGetProperty("sprites", out var sprites))
			{
				foreach (var sp in sprites.EnumerateObject())
				{
					if (!PatchHasResourcePayload(patches[pi], "Sprites", sp.Name))
						continue;

					var indices = sp.Value.EnumerateArray().Select(e => e.GetInt32()).ToArray();
					// Shift indices for new TPIs (>= originalTpiCount)
					foreach (ref var index in indices.AsSpan())
					{
						if (index >= originalTpiCount)
							index += offset;
					}
					mergedSprites[sp.Name] = indices; // Later patches overwrite
				}
			}

			if (doc.RootElement.TryGetProperty("backgrounds", out var bgs))
			{
				foreach (var bg in bgs.EnumerateObject())
				{
					if (!PatchHasAnyResourcePayload(patches[pi], bg.Name, "Backgrounds", "Tilesets"))
						continue;

					var idx = bg.Value.GetInt32();
					mergedBgs[bg.Name] = idx >= originalTpiCount ? idx + offset : idx;
				}
			}

			if (doc.RootElement.TryGetProperty("fonts", out var fonts))
			{
				foreach (var font in fonts.EnumerateObject())
				{
					if (!PatchHasResourcePayload(patches[pi], "Fonts", font.Name))
						continue;
					if (!patches[pi].FileExists($"Fonts/{font.Name}/texture.png") && !patches[pi].FileExists($"Fonts/{ResourceExportService.HashedName(font.Name)}/texture.png"))
						continue;

					var idx = font.Value.GetInt32();
					mergedFonts[font.Name] = idx >= originalTpiCount ? idx + offset : idx;
				}
			}
		}

		if (mergedSprites.Count > 0 || mergedBgs.Count > 0 || mergedFonts.Count > 0)
		{
			var sfm = new Dictionary<string, object>
			{
				["sprites"] = mergedSprites,
				["backgrounds"] = mergedBgs,
				["fonts"] = mergedFonts
			};
			finalPfs.AddTextFile("Helpers/sprite_frame_map.json", JsonSerializer.Serialize(sfm));
		}

		if (mergedTpiHelpers)
		{
			conflicts.RemoveAll(c =>
				c.File.Equals("TexturePageItems/texture_page_items.json", StringComparison.OrdinalIgnoreCase));

			conflicts.Add(new ConflictEntry(
				"TexturePageItems/texture_page_items.json",
				"Resolved",
				"TexturePageItems Merge",
				"Merged helper output",
				"TexturePageItems were rebuilt through helper merge and sprite/frame remapping, so the raw file overwrite was not the final outcome"));
		}

		NormalizeEmbeddedTextureMetadata(finalPfs);
	}

	private static void NormalizeEmbeddedTextureMetadata(PatchFileSystem pfs)
	{
		foreach (var path in pfs.GetAllFilePaths()
					 .Where(p => p.StartsWith("EmbeddedTextures/", StringComparison.OrdinalIgnoreCase) &&
								 p.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
					 .ToArray())
		{
			var parts = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
			if (parts.Length < 3)
				continue;

			var folderIndex = ParseTrailingIndex(parts[^2]);
			var fileIndex = ParseTrailingIndex(Path.GetFileNameWithoutExtension(parts[^1]));
			if (folderIndex < 0 || fileIndex != folderIndex)
				continue;

			pfs.AddFile(path, RemapEmbeddedTextureJson(pfs.ReadAllBytes(path), folderIndex));
		}
	}

	private static int[][] BuildOriginalTexturePageItems(GameMakerData data)
	{
		if (data.TexturePageItems == null)
			return [];

		var embeddedTextureIndices = new Dictionary<GameMakerEmbeddedTexture, int>();
		for (var i = 0; i < data.EmbeddedTextures.Count; i++)
		{
			if (data.EmbeddedTextures[i] != null)
				embeddedTextureIndices[data.EmbeddedTextures[i]] = i;
		}

		var result = new int[data.TexturePageItems.Count][];
		foreach (var i in Enumerable.Range(0, data.TexturePageItems.Count))
		{
			var tpi = data.TexturePageItems[i];
			var texIdx = tpi?.TexturePage != null && embeddedTextureIndices.TryGetValue(tpi.TexturePage, out var textureIndex)
				? textureIndex
				: -1;
			result[i] = tpi == null
				? []
				: [texIdx, tpi.SourceX, tpi.SourceY, tpi.SourceWidth, tpi.SourceHeight,
					tpi.TargetX, tpi.TargetY, tpi.TargetWidth, tpi.TargetHeight, tpi.BoundingWidth, tpi.BoundingHeight];
		}
		return result;
	}

	private static int[] RemapTexturePageItemTextureIndex(int[] tpi, int originalEmbeddedTextureCount, int textureOffset)
	{
		var result = (int[])tpi.Clone();
		if (result.Length > 0 && result[0] >= originalEmbeddedTextureCount)
			result[0] += textureOffset;
		return result;
	}

	private static bool TexturePageItemEquals(int[] left, int[] right)
	{
		return left.AsSpan().SequenceEqual(right);
	}

	// Two patches can hold resources whose names differ only in case, such as 'spr' and 'SPR', each in a plain folder. Patch
	// paths ignore case, so the later one moves to its hashed folder; one that any patch has there already moves in all of them.
	private static void SeparateCaseOnlyFolders(PatchFileSystem[] patches)
	{
		if (patches.Length < 2)
			return;

		var all = new HashSet<(string Type, string Folder)>();
		List<(string Type, string Folder)> ordered = [];
		foreach (var pfs in patches)
		{
			(string Type, string Folder) last = default;
			foreach (var path in pfs.GetAllFilePaths())
			{
				var slash = path.IndexOf('/', StringComparison.Ordinal);
				if (slash < 0 || path.StartsWith("Helpers/", StringComparison.OrdinalIgnoreCase) || path.StartsWith("AssetOrder/", StringComparison.OrdinalIgnoreCase))
					continue;
				var end = path.IndexOf('/', slash + 1);
				var folder = end < 0 ? Path.GetFileNameWithoutExtension(path.AsSpan(slash + 1)) : path.AsSpan(slash + 1, end - slash - 1);
				if (folder.SequenceEqual(last.Folder) && path.AsSpan(0, slash).SequenceEqual(last.Type))
					continue;
				last = (path[..slash], folder.ToString());
				if (!all.Add(last))
					continue;
				ordered.Add(last);
			}
		}

		var plain = new Dictionary<(string Type, string Folder), string>();
		foreach (var entry in ordered)
		{
			var baseName = ResourceExportService.StripIndex(entry.Folder);
			var hashedFolder = ResourceExportService.HashedName(baseName) + entry.Folder[baseName.Length..];
			if ((hashedFolder == entry.Folder || !all.Contains((entry.Type, hashedFolder))) && plain.TryAdd((entry.Type, entry.Folder.ToLowerInvariant()), entry.Folder))
				continue;
			LogService.Log($"[MergeService] Moving {entry.Type}/{entry.Folder} to {hashedFolder}, its name differs only in case from another resource's");
			foreach (var pfs in patches)
				pfs.RenameResourceFolder(entry.Type, entry.Folder, hashedFolder);
		}
	}

	internal static bool PatchHasResourcePayload(PatchFileSystem pfs, string resourceRoot, string resourceName)
	{
		var prefix = resourceRoot + "/";
		string[] names = [ResourceExportService.SafeName(resourceName), ResourceExportService.LegacySafeName(resourceName), ResourceExportService.HashedName(resourceName)];
		return pfs.GetAllFilePaths().Any(path =>
		{
			if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
				return false;
			var slash = path.IndexOf('/', prefix.Length);
			if (slash < 0)
				return false;
			var folder = path.AsSpan(prefix.Length, slash - prefix.Length);
			foreach (var name in names)
			{
				if (folder.StartsWith(name, StringComparison.Ordinal) && (folder.Length == name.Length ||
					folder[name.Length..].StartsWith("__idx", StringComparison.Ordinal) && folder.Length > name.Length + 5 && !folder[(name.Length + 5)..].ContainsAnyExceptInRange('0', '9')))
				{
					return true;
				}
			}
			return false;
		});
	}

	private static bool PatchHasAnyResourcePayload(PatchFileSystem pfs, string resourceName, params string[] resourceRoots)
	{
		foreach (var root in resourceRoots)
		{
			if (PatchHasResourcePayload(pfs, root, resourceName))
				return true;
		}
		return false;
	}

	private static HashSet<int> BuildTexturePageItemsReferencedByChangedResources(PatchFileSystem pfs)
	{
		var result = new HashSet<int>();
		var sfmPath = $"{pfs.HelpersPrefix}/sprite_frame_map.json";
		if (!pfs.FileExists(sfmPath))
			return result;

		try
		{
			using var doc = JsonDocument.Parse(pfs.ReadAllText(sfmPath));
			if (doc.RootElement.TryGetProperty("sprites", out var sprites))
			{
				foreach (var sp in sprites.EnumerateObject())
				{
					if (!PatchHasResourcePayload(pfs, "Sprites", sp.Name))
						continue;

					foreach (var idx in sp.Value.EnumerateArray())
						AddTpiIndex(result, idx.GetInt32());
				}
			}

			if (doc.RootElement.TryGetProperty("backgrounds", out var bgs))
			{
				foreach (var bg in bgs.EnumerateObject())
				{
					if (!PatchHasAnyResourcePayload(pfs, bg.Name, "Backgrounds", "Tilesets"))
						continue;

					AddTpiIndex(result, bg.Value.GetInt32());
				}
			}

			if (doc.RootElement.TryGetProperty("fonts", out var fonts))
			{
				foreach (var font in fonts.EnumerateObject())
				{
					if (!PatchHasResourcePayload(pfs, "Fonts", font.Name))
						continue;

					AddTpiIndex(result, font.Value.GetInt32());
				}
			}
		}
		catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or IOException)
		{
			// an unreadable patch json yields the indexes collected so far
		}

		return result;
	}

	private static void AddTpiIndex(HashSet<int> set, int index)
	{
		if (index >= 0)
			set.Add(index);
	}

	private static bool ShouldKeepExistingLanguageSprite(string filePath)
	{
		if (!filePath.StartsWith("Sprites/", StringComparison.OrdinalIgnoreCase))
			return false;

		var parts = filePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
		if (parts.Length < 3)
			return false;

		var spriteName = parts[1];
		return spriteName.StartsWith("spr_ja_", StringComparison.OrdinalIgnoreCase) ||
			   spriteName.StartsWith("bg_lang_ja_", StringComparison.OrdinalIgnoreCase) ||
			   spriteName.StartsWith("spr_fnt_ja_", StringComparison.OrdinalIgnoreCase);
	}

	private static bool ShouldKeepExistingFontCoverage(
		string filePath,
		PatchFileSystem finalPfs,
		PatchFileSystem incomingPfs,
		GameMakerData originalData,
		out string details)
	{
		details = "";
		var parts = filePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
		if (parts.Length < 3 ||
			!parts[0].Equals("Fonts", StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}

		var fontName = parts[1];
		if (!fontName.StartsWith("fnt_ja_", StringComparison.OrdinalIgnoreCase))
			return false;

		var fontJsonPath = $"Fonts/{fontName}/font.json";
		if (!finalPfs.FileExists(fontJsonPath) || !incomingPfs.FileExists(fontJsonPath))
			return false;

		var existingGlyphs = TryGetFontGlyphCount(finalPfs.ReadAllBytes(fontJsonPath));
		var incomingGlyphs = TryGetFontGlyphCount(incomingPfs.ReadAllBytes(fontJsonPath));
		var originalGlyphs = originalData.Fonts.ByName(fontName)?.Glyphs?.Count ?? -1;

		if (existingGlyphs < 0 || incomingGlyphs < 0 || originalGlyphs < 0)
			return false;

		var existingHasExpandedCoverage = existingGlyphs >= originalGlyphs + 500 &&
										   existingGlyphs >= incomingGlyphs + 500;
		if (!existingHasExpandedCoverage)
			return false;

		details = $"Kept existing {fontName} payload because it has expanded glyph coverage ({existingGlyphs} glyphs) while incoming has {incomingGlyphs}; replacing it would discard lower-priority glyph additions.";
		return true;
	}

	private static int TryGetFontGlyphCount(byte[] fontJson)
	{
		try
		{
			using var doc = JsonDocument.Parse(fontJson);
			return doc.RootElement.TryGetProperty("glyphs", out var glyphs) &&
				   glyphs.ValueKind == JsonValueKind.Array
				? glyphs.GetArrayLength()
				: -1;
		}
		catch
		{
			return -1;
		}
	}

	private static string CanonicalizeFunctionName(string functionName)
	{
		const string nestedGlobalScriptPrefix = "gml_Script_gml_GlobalScript_";
		if (functionName.StartsWith(nestedGlobalScriptPrefix, StringComparison.Ordinal))
			return "gml_Script_" + functionName[nestedGlobalScriptPrefix.Length..];
		return functionName;
	}

	private static bool GmlTextEquals(string? left, string? right)
	{
		if (left == null || right == null)
			return left == right;
		return string.Equals(NormalizeGmlText(left), NormalizeGmlText(right), StringComparison.Ordinal);
	}

	private static string NormalizeGmlText(string text)
	{
		return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim().TrimStart('\uFEFF');
	}
	// 3-Way Code Merge (LCS-based)
	private static string? GetOriginalGml(
		GameMakerData data,
		GlobalDecompileContext ctx,
		Dictionary<string, string?> cache,
		string codeName)
	{
		if (cache.TryGetValue(codeName, out var cached)) return cached;

		var code = data.Code?.ByName(codeName);
		if (code == null)
		{
			cache[codeName] = null;
			return null;
		}

		try
		{
			var gml = new DecompileContext(ctx, code, data.ToolInfo.DecompilerSettings).DecompileToString();
			cache[codeName] = gml;
			return gml;
		}
		catch
		{
			cache[codeName] = null;
			return null;
		}
	}

	/// <summary>
	/// 3-way merge: combine changes from ours (accumulated FinalPFS) and theirs (current patch)
	/// relative to the base (original). On conflict, theirs (higher priority) wins.
	/// Returns (mergedText, hasConflicts). Null mergedText = total failure.
	/// </summary>
	internal static (string? merged, bool hasConflicts) ThreeWayMerge(
		string baseText, string oursText, string theirsText)
	{
		// Trivial cases
		if (oursText == theirsText) return (oursText, false);
		if (oursText == baseText) return (theirsText, false);
		if (theirsText == baseText) return (oursText, false);

		var baseLines = SplitLines(baseText);
		var oursLines = SplitLines(oursText);
		var theirsLines = SplitLines(theirsText);

		// Size limit for O(NM) LCS
		var complexity = Math.Max(
			(long)baseLines.Length * oursLines.Length,
			(long)baseLines.Length * theirsLines.Length);
		if (complexity > 10_000_000)
			return (theirsText, true); // Too large for 3-way, use higher priority

		// Compute edits from base → each side
		var oursEdits = ComputeEdits(baseLines, oursLines);
		var theirsEdits = ComputeEdits(baseLines, theirsLines);

		if (oursEdits.Count == 0) return (theirsText, false);
		if (theirsEdits.Count == 0) return (oursText, false);

		// Check for overlapping non-identical edits (conflicts)
		var hasConflicts = false;
		foreach (var (oBaseStart, oBaseEnd, oReplacement) in oursEdits)
		{
			foreach (var (tBaseStart, tBaseEnd, tReplacement) in theirsEdits)
			{
				if (oBaseStart < tBaseEnd && tBaseStart < oBaseEnd)
				{
					if (oBaseStart != tBaseStart || oBaseEnd != tBaseEnd ||
						!oReplacement.SequenceEqual(tReplacement))
					{
						hasConflicts = true;
						break;
					}
				}
			}
			if (hasConflicts) break;
		}

		var allEdits = new List<(int BaseStart, int BaseEnd, string[] Replacement, int Side)>();
		allEdits.AddRange(oursEdits.Select(e => (e.BaseStart, e.BaseEnd, e.Replacement, Side: 0)));
		allEdits.AddRange(theirsEdits.Select(e => (e.BaseStart, e.BaseEnd, e.Replacement, Side: 1)));
		allEdits = [.. allEdits
			.OrderBy(e => e.BaseStart)
			.ThenBy(e => e.BaseEnd)
			.ThenBy(e => e.Side)];

		var result = new List<string>();
		var pos = 0;
		for (var editIdx = 0; editIdx < allEdits.Count;)
		{
			var cluster = new List<(int BaseStart, int BaseEnd, string[] Replacement, int Side)> { allEdits[editIdx] };
			var start = allEdits[editIdx].BaseStart;
			var end = allEdits[editIdx].BaseEnd;
			editIdx++;

			while (editIdx < allEdits.Count && EditsOverlapCluster(allEdits[editIdx], start, end))
			{
				cluster.Add(allEdits[editIdx]);
				end = Math.Max(end, allEdits[editIdx].BaseEnd);
				editIdx++;
			}

			// Add unchanged base lines before this edit
			for (var i = pos; i < start; i++)
				result.Add(baseLines[i]);

			if (cluster.Count == 1)
			{
				result.AddRange(cluster[0].Replacement);
			}
			else if (cluster.All(e => e.BaseStart == cluster[0].BaseStart && e.BaseEnd == cluster[0].BaseEnd && e.Replacement.SequenceEqual(cluster[0].Replacement)))
			{
				// Both sides made the same edit: take it once, no conflict
				result.AddRange(cluster[0].Replacement);
			}
			else
			{
				hasConflicts = true;
				var chosen = cluster.Any(e => e.Side == 1)
					? cluster.Where(e => e.Side == 1).ToList()
					: [.. cluster.Where(e => e.Side == 0)];
				result.AddRange(BuildClusterReplacement(baseLines, start, end, chosen));
			}
			pos = end;
		}
		// Add remaining base lines
		for (var i = pos; i < baseLines.Length; i++)
			result.Add(baseLines[i]);

		return (string.Join("\n", result), hasConflicts);
	}

	private static bool HasEmbeddedTexturePayload(PatchFileSystem[] patches) =>
		patches.Any(p => p.DirectoryExists("EmbeddedTextures"));

	private static int ParseTrailingIndex(string value)
	{
		var match = TrailingNumberRegex().Match(value);
		return match.Success && int.TryParse(match.Groups[1].Value, out var index) ? index : -1;
	}

	private static byte[] RemapEmbeddedTextureJson(byte[] bytes, int index)
	{
		try
		{
			using var doc = JsonDocument.Parse(bytes);
			using var stream = new MemoryStream();
			using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
			{
				writer.WriteStartObject();
				writer.WriteNumber("index", index);
				writer.WriteString("name", $"Texture {index}");
				foreach (var prop in doc.RootElement.EnumerateObject())
				{
					if (prop.NameEquals("index") || prop.NameEquals("name"))
						continue;
					prop.WriteTo(writer);
				}
				writer.WriteEndObject();
			}
			return stream.ToArray();
		}
		catch
		{
			return bytes;
		}
	}

	private static int GetPatchCount(PatchFileSystem pfs, string key)
	{
		var aoPath = $"{pfs.HelpersPrefix}/asset_order.txt";
		if (!pfs.FileExists(aoPath))
			return 0;
		var (_, counts) = ParseAssetOrderText(pfs.ReadAllText(aoPath));
		return counts.TryGetValue(key, out var value) && int.TryParse(value, out var count) ? count : 0;
	}

	private static bool EditsOverlapCluster(
		(int BaseStart, int BaseEnd, string[] Replacement, int Side) edit,
		int clusterStart,
		int clusterEnd)
	{
		if (edit.BaseStart < clusterEnd)
			return true;
		if (edit.BaseStart == clusterStart && edit.BaseEnd == clusterStart)
			return true;
		if (edit.BaseStart == clusterEnd && edit.BaseStart == edit.BaseEnd)
			return true;
		return false;
	}

	private static IEnumerable<string> BuildClusterReplacement(
		string[] baseLines,
		int clusterStart,
		int clusterEnd,
		List<(int BaseStart, int BaseEnd, string[] Replacement, int Side)> chosen)
	{
		chosen = [.. chosen.OrderBy(e => e.BaseStart).ThenBy(e => e.BaseEnd)];
		var pos = clusterStart;
		foreach (var (BaseStart, BaseEnd, Replacement, Side) in chosen)
		{
			if (BaseStart < pos)
				continue;
			for (var i = pos; i < BaseStart; i++)
				yield return baseLines[i];
			foreach (var line in Replacement)
				yield return line;
			pos = BaseEnd;
		}
		for (var i = pos; i < clusterEnd; i++)
			yield return baseLines[i];
	}

	/// <summary>
	/// Compute edits: list of (baseStart, baseEnd, replacement[]) that transform base into mod.
	/// Uses LCS (Longest Common Subsequence) to find matching lines.
	/// </summary>
	private static List<(int BaseStart, int BaseEnd, string[] Replacement)> ComputeEdits(
		string[] baseLines, string[] modLines)
	{
		var lcs = ComputeLCS(baseLines, modLines);
		var edits = new List<(int, int, string[])>();

		int basePrev = 0, modPrev = 0;
		foreach (var (bi, mi) in lcs)
		{
			if (bi != basePrev || mi != modPrev)
				edits.Add((basePrev, bi, modLines[modPrev..mi]));
			basePrev = bi + 1;
			modPrev = mi + 1;
		}

		if (basePrev < baseLines.Length || modPrev < modLines.Length)
			edits.Add((basePrev, baseLines.Length, modLines[modPrev..]));

		return edits;
	}

	/// <summary>
	/// O(NM) LCS using dynamic programming. Returns matched (baseIndex, modIndex) pairs.
	/// </summary>
	private static List<(int, int)> ComputeLCS(string[] a, string[] b)
	{
		int n = a.Length, m = b.Length;
		if (n == 0 || m == 0) return [];

		var dp = new int[n + 1][];
		for (var i = 0; i <= n; i++) dp[i] = new int[m + 1];
		for (var i = 1; i <= n; i++)
			for (var j = 1; j <= m; j++)
				dp[i][j] = a[i - 1] == b[j - 1] ? dp[i - 1][j - 1] + 1 : Math.Max(dp[i - 1][j], dp[i][j - 1]);

		// Backtrack
		var result = new List<(int, int)>();
		int x = n, y = m;
		while (x > 0 && y > 0)
		{
			if (a[x - 1] == b[y - 1])
			{
				result.Add((x - 1, y - 1));
				x--; y--;
			}
			else if (dp[x - 1][y] >= dp[x][y - 1])
				x--;
			else
				y--;
		}

		result.Reverse();
		return result;
	}

	private static string[] SplitLines(string text)
	{
		return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal).Split('\n');
	}
	// JSON Deep Merge
	/// <summary>
	/// Deep merge two JSON documents. Object fields are merged recursively;
	/// arrays and primitives from the incoming document overwrite the existing.
	/// </summary>
	private static byte[] JsonDeepMerge(byte[] existingBytes, byte[] incomingBytes)
	{
		var existing = JsonNode.Parse(existingBytes);
		var incoming = JsonNode.Parse(incomingBytes);

		if (existing is JsonObject existObj && incoming is JsonObject incomingObj)
		{
			MergeJsonObjects(existObj, incomingObj);
			return Encoding.UTF8.GetBytes(existObj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
		}

		// Non-object root: incoming overwrites
		return incomingBytes;
	}

	private static byte[]? TryThreeWayJsonMerge(
		string filePath,
		GameMakerData originalData,
		byte[] existingBytes,
		byte[] incomingBytes,
		bool propertyMerge)
	{
		if (IsGameObjectJsonPath(filePath) &&
			(TryGetExportedJsonName(existingBytes, out var objectName) || TryGetExportedJsonName(incomingBytes, out objectName)))
		{
			return TryThreeWayExportedJsonMerge(
				existingBytes,
				incomingBytes,
				tempDir => ResourceExportService.ExportGameObjects(originalData, tempDir, new HashSet<string>(StringComparer.Ordinal) { objectName }),
				tempDir => Directory.EnumerateFiles(Path.Combine(tempDir, "GameObjects"), "object.json", SearchOption.AllDirectories).FirstOrDefault());
		}

		if (TryGetSpriteJsonName(filePath, out var spriteName))
			return TryThreeWayExportedJsonMerge(
				existingBytes,
				incomingBytes,
				tempDir => ResourceExportService.ExportSprites(originalData, tempDir, new HashSet<string>(StringComparer.Ordinal) { spriteName }),
				tempDir => Path.Combine(tempDir, "Sprites", SafeFileName(spriteName), SafeFileName(spriteName) + ".json"));

		if (TryNameListMerge(filePath, originalData, existingBytes, incomingBytes) is { } nameLists)
			return nameLists;

		if (filePath.Equals("Options/options.json", StringComparison.OrdinalIgnoreCase))
			return TryThreeWayOptionsMerge(originalData, existingBytes, incomingBytes);

		if (!filePath.Equals("GeneralInfo/GeneralInfo.json", StringComparison.OrdinalIgnoreCase))
			return null;

		var tempDir = Path.Combine(TempRoot.Path, $"g3m_base_json_{Guid.NewGuid():N}");
		try
		{
			ResourceExportService.ExportGeneralInfo(originalData, tempDir);
			var basePath = Path.Combine(tempDir, "GeneralInfo", "GeneralInfo.json");
			if (!File.Exists(basePath))
				return null;

			var baseNode = ParseJsonObject(File.ReadAllBytes(basePath));
			var existingNode = ParseJsonObject(existingBytes);
			var incomingNode = ParseJsonObject(incomingBytes);
			if (baseNode == null || existingNode == null || incomingNode == null)
				return null;

			var merged = ThreeWayMergeJsonObjects(baseNode, existingNode, incomingNode);
			MergeNameListField(baseNode, existingNode, incomingNode, merged, "roomOrder");
			return Encoding.UTF8.GetBytes(merged.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
		}
		finally
		{
			try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { LogService.Warning(ex.Message); }
		}
	}

	private static byte[]? TryThreeWayExportedJsonMerge(
		byte[] existingBytes,
		byte[] incomingBytes,
		Action<string> exportBase,
		Func<string, string?> findBasePath)
	{
		var tempDir = Path.Combine(TempRoot.Path, $"g3m_base_json_{Guid.NewGuid():N}");
		try
		{
			exportBase(tempDir);
			var basePath = findBasePath(tempDir);
			if (basePath == null || !File.Exists(basePath))
				return null;

			var baseNode = ParseJsonObject(File.ReadAllBytes(basePath));
			var existingNode = ParseJsonObject(existingBytes);
			var incomingNode = ParseJsonObject(incomingBytes);
			if (baseNode == null || existingNode == null || incomingNode == null)
				return null;

			var merged = ThreeWayMergeJsonObjects(baseNode, existingNode, incomingNode);
			return Encoding.UTF8.GetBytes(merged.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
		}
		finally
		{
			try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { LogService.Warning(ex.Message); }
		}
	}

	private static byte[]? TryThreeWayOptionsMerge(
		GameMakerData originalData,
		byte[] existingBytes,
		byte[] incomingBytes)
	{
		if (originalData.Options == null)
			return null;

		var tempDir = Path.Combine(TempRoot.Path, $"g3m_base_options_{Guid.NewGuid():N}");
		try
		{
			ResourceExportService.ExportOptions(originalData, tempDir);
			var basePath = Path.Combine(tempDir, "Options", "options.json");
			if (!File.Exists(basePath))
				return null;

			var baseNode = ParseJsonObject(File.ReadAllBytes(basePath));
			var existingNode = ParseJsonObject(existingBytes);
			var incomingNode = ParseJsonObject(incomingBytes);
			if (baseNode == null || existingNode == null || incomingNode == null)
				return null;

			var merged = ThreeWayMergeJsonObjects(baseNode, existingNode, incomingNode);
			merged["constants"] = MergeOptionsConstants(
				baseNode["constants"] as JsonArray,
				existingNode["constants"] as JsonArray,
				incomingNode["constants"] as JsonArray);
			return Encoding.UTF8.GetBytes(merged.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
		}
		finally
		{
			try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { LogService.Warning(ex.Message); }
		}
	}

	private static JsonArray MergeOptionsConstants(JsonArray? baseArray, JsonArray? oursArray, JsonArray? theirsArray)
	{
		var result = new JsonArray();
		var baseByName = ConstantsByName(baseArray);
		var oursByName = ConstantsByName(oursArray);
		var theirsByName = ConstantsByName(theirsArray);

		var names = baseByName.Keys
			.Concat(oursByName.Keys)
			.Concat(theirsByName.Keys)
			.Distinct(StringComparer.Ordinal)
			.OrderBy(n => n, StringComparer.Ordinal);

		foreach (var name in names)
		{
			baseByName.TryGetValue(name, out var baseValue);
			oursByName.TryGetValue(name, out var oursValue);
			theirsByName.TryGetValue(name, out var theirsValue);

			JsonNode? chosen;
			if (JsonNodeDeepEquals(oursValue, theirsValue))
				chosen = oursValue;
			else if (JsonNodeDeepEquals(oursValue, baseValue))
				chosen = theirsValue;
			else if (JsonNodeDeepEquals(theirsValue, baseValue))
				chosen = oursValue;
			else
				chosen = theirsValue;

			if (chosen != null)
				result.Add(chosen.DeepClone());
		}

		return result;
	}

	private static JsonObject? ParseJsonObject(byte[] bytes)
	{
		if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
			bytes = bytes[3..];
		return JsonNode.Parse(bytes) as JsonObject;
	}

	private static bool TryGetExportedJsonName(byte[] bytes, out string name)
	{
		name = ParseJsonObject(bytes)?["name"]?.GetValue<string>() ?? string.Empty;
		return !string.IsNullOrWhiteSpace(name);
	}

	private static Dictionary<string, JsonNode?> ConstantsByName(JsonArray? array)
	{
		var result = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
		if (array == null) return result;

		foreach (var item in array)
		{
			if (item is JsonObject obj &&
				obj.TryGetPropertyValue("name", out var nameNode) &&
				nameNode?.GetValue<string>() is string name &&
				!string.IsNullOrWhiteSpace(name))
			{
				result[name] = item.DeepClone();
			}
		}

		return result;
	}

	private static JsonObject ThreeWayMergeJsonObjects(JsonObject baseObj, JsonObject oursObj, JsonObject theirsObj)
	{
		var result = new JsonObject();
		var keys = baseObj.Select(p => p.Key)
			.Concat(oursObj.Select(p => p.Key))
			.Concat(theirsObj.Select(p => p.Key))
			.Distinct(StringComparer.Ordinal)
			.OrderBy(k => k, StringComparer.Ordinal);

		foreach (var key in keys)
		{
			baseObj.TryGetPropertyValue(key, out var baseValue);
			oursObj.TryGetPropertyValue(key, out var oursValue);
			theirsObj.TryGetPropertyValue(key, out var theirsValue);

			if (baseValue is JsonObject baseChild &&
				oursValue is JsonObject oursChild &&
				theirsValue is JsonObject theirsChild)
			{
				result[key] = ThreeWayMergeJsonObjects(baseChild, oursChild, theirsChild);
				continue;
			}

			if (baseValue is JsonArray baseArray &&
				oursValue is JsonArray oursArray &&
				theirsValue is JsonArray theirsArray)
			{
				result[key] = ThreeWayMergeJsonArrays(baseArray, oursArray, theirsArray);
				continue;
			}

			var oursEqualsBase = JsonNodeDeepEquals(oursValue, baseValue);
			var theirsEqualsBase = JsonNodeDeepEquals(theirsValue, baseValue);

			if (JsonNodeDeepEquals(oursValue, theirsValue))
				result[key] = oursValue?.DeepClone();
			else if (oursEqualsBase)
				result[key] = theirsValue?.DeepClone();
			else if (theirsEqualsBase)
				result[key] = oursValue?.DeepClone();
			else
				result[key] = theirsValue?.DeepClone();
		}

		return result;
	}

	private static JsonArray ThreeWayMergeJsonArrays(JsonArray baseArray, JsonArray oursArray, JsonArray theirsArray)
	{
		if (TryKeyJsonObjectArray(baseArray, out var baseByKey) &&
			TryKeyJsonObjectArray(oursArray, out var oursByKey) &&
			TryKeyJsonObjectArray(theirsArray, out var theirsByKey))
		{
			var result = new JsonArray();
			var keys = baseByKey.Keys
				.Concat(oursByKey.Keys)
				.Concat(theirsByKey.Keys)
				.Distinct(StringComparer.Ordinal)
				.OrderBy(k => ArrayKeyOrder(baseArray, oursArray, theirsArray, k))
				.ThenBy(k => k, StringComparer.Ordinal);

			foreach (var key in keys)
			{
				baseByKey.TryGetValue(key, out var baseValue);
				oursByKey.TryGetValue(key, out var oursValue);
				theirsByKey.TryGetValue(key, out var theirsValue);

				if (baseValue is JsonObject baseObj &&
					oursValue is JsonObject oursObj &&
					theirsValue is JsonObject theirsObj)
				{
					result.Add(ThreeWayMergeJsonObjects(baseObj, oursObj, theirsObj));
					continue;
				}

				var chosen = ChooseThreeWayJsonValue(baseValue, oursValue, theirsValue);
				if (chosen != null)
					result.Add(chosen.DeepClone());
			}

			return result;
		}

		if (baseArray.Count == oursArray.Count && baseArray.Count == theirsArray.Count)
		{
			var result = new JsonArray();
			foreach (var i in Enumerable.Range(0, baseArray.Count))
			{
				var baseValue = baseArray[i];
				var oursValue = oursArray[i];
				var theirsValue = theirsArray[i];
				if (baseValue is JsonObject baseObj &&
					oursValue is JsonObject oursObj &&
					theirsValue is JsonObject theirsObj)
					result.Add(ThreeWayMergeJsonObjects(baseObj, oursObj, theirsObj));
				else
					result.Add(ChooseThreeWayJsonValue(baseValue, oursValue, theirsValue)?.DeepClone());
			}
			return result;
		}

		return ChooseThreeWayJsonValue(baseArray, oursArray, theirsArray)?.DeepClone() as JsonArray
			?? [];
	}

	private static JsonNode? ChooseThreeWayJsonValue(JsonNode? baseValue, JsonNode? oursValue, JsonNode? theirsValue)
	{
		var oursEqualsBase = JsonNodeDeepEquals(oursValue, baseValue);
		var theirsEqualsBase = JsonNodeDeepEquals(theirsValue, baseValue);

		if (JsonNodeDeepEquals(oursValue, theirsValue))
			return oursValue;
		if (oursEqualsBase)
			return theirsValue;
		if (theirsEqualsBase)
			return oursValue;
		return theirsValue;
	}

	private static bool TryKeyJsonObjectArray(JsonArray array, out Dictionary<string, JsonNode?> byKey)
	{
		byKey = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
		foreach (var item in array)
		{
			if (item is not JsonObject obj || !TryGetJsonObjectStableKey(obj, out var key) || byKey.ContainsKey(key))
			{
				byKey.Clear();
				return false;
			}
			byKey[key] = item;
		}
		return true;
	}

	private static bool TryGetJsonObjectStableKey(JsonObject obj, out string key)
	{
		foreach (var propertyName in new[] { "name", "id", "index", "frameIndex" })
		{
			if (!obj.TryGetPropertyValue(propertyName, out var value) || value == null)
				continue;
			key = value.ToJsonString();
			return true;
		}

		key = string.Empty;
		return false;
	}

	private static int ArrayKeyOrder(JsonArray baseArray, JsonArray oursArray, JsonArray theirsArray, string key)
	{
		var order = FindArrayKeyIndex(baseArray, key);
		if (order >= 0) return order;
		order = FindArrayKeyIndex(oursArray, key);
		if (order >= 0) return baseArray.Count + order;
		order = FindArrayKeyIndex(theirsArray, key);
		return order >= 0 ? baseArray.Count + oursArray.Count + order : int.MaxValue;
	}

	private static int FindArrayKeyIndex(JsonArray array, string key)
	{
		for (var i = 0; i < array.Count; i++)
		{
			if (array[i] is JsonObject obj &&
				TryGetJsonObjectStableKey(obj, out var itemKey) &&
				itemKey == key)
				return i;
		}
		return -1;
	}

	private static bool JsonNodeDeepEquals(JsonNode? left, JsonNode? right) =>
		left?.ToJsonString() == right?.ToJsonString();

	private static void MergeJsonObjects(JsonObject target, JsonObject source)
	{
		foreach (var prop in source)
		{
			if (prop.Value == null)
			{
				target[prop.Key] = null;
				continue;
			}

			if (target[prop.Key] is JsonObject targetObj && prop.Value is JsonObject sourceObj)
			{
				// Recursive merge for nested objects
				MergeJsonObjects(targetObj, sourceObj);
			}
			else if (target[prop.Key] is JsonArray targetArray && prop.Value is JsonArray sourceArray)
			{
				target[prop.Key] = MergeJsonArrays(targetArray, sourceArray);
			}
			else
			{
				// Overwrite (arrays and primitives)
				target[prop.Key] = prop.Value.DeepClone();
			}
		}
	}

	private static JsonArray MergeJsonArrays(JsonArray target, JsonArray source)
	{
		if (TryKeyJsonObjectArray(target, out var targetByKey) &&
			TryKeyJsonObjectArray(source, out var sourceByKey))
		{
			var result = new JsonArray();
			var keys = targetByKey.Keys
				.Concat(sourceByKey.Keys)
				.Distinct(StringComparer.Ordinal)
				.OrderBy(k => ArrayKeyOrder(target, source, [], k))
				.ThenBy(k => k, StringComparer.Ordinal);

			foreach (var key in keys)
			{
				targetByKey.TryGetValue(key, out var targetValue);
				sourceByKey.TryGetValue(key, out var sourceValue);

				if (targetValue is JsonObject targetObj && sourceValue is JsonObject sourceObj)
				{
					var mergedObj = targetObj.DeepClone().AsObject();
					MergeJsonObjects(mergedObj, sourceObj);
					result.Add(mergedObj);
				}
				else
				{
					result.Add((sourceValue ?? targetValue)?.DeepClone());
				}
			}

			return result;
		}

		if (target.Count == source.Count)
		{
			var result = new JsonArray();
			foreach (var i in Enumerable.Range(0, target.Count))
			{
				if (target[i] is JsonObject targetObj && source[i] is JsonObject sourceObj)
				{
					var mergedObj = targetObj.DeepClone().AsObject();
					MergeJsonObjects(mergedObj, sourceObj);
					result.Add(mergedObj);
				}
				else
				{
					result.Add(source[i]?.DeepClone());
				}
			}
			return result;
		}

		return source.DeepClone().AsArray();
	}
	// Manifest Generation
	private static G3MPatchManifest BuildMergedManifest(
		PatchFileSystem[] patches)
	{
		// Use first patch's original info (all patches share the same original)
		DataFileInfo? originalInfo = null;
		foreach (var pfs in patches)
		{
			if (pfs.Manifest?.Original != null)
			{
				originalInfo = pfs.Manifest.Original;
				break;
			}
		}

		// Combine resource changes from all patches
		var mergedResources = new Dictionary<string, ResourceTypeChanges>();

		foreach (var pfs in patches)
		{
			if (pfs.Manifest?.Resources == null) continue;
			foreach (var (resType, changes) in pfs.Manifest.Resources)
			{
				if (!mergedResources.TryGetValue(resType, out var merged))
				{
					merged = new ResourceTypeChanges { Changed = [], New = [], Deleted = [] };
					mergedResources[resType] = merged;
				}
				merged.Changed ??= [];
				merged.New ??= [];
				merged.Deleted ??= [];

				// Merge changed/new (deduplicate by name)
				var existingNames = new HashSet<string>(
					(merged.Changed ?? []).Select(c => c.Name ?? "")
					.Concat((merged.New ?? []).Select(n => n.Name ?? "")),
					StringComparer.Ordinal);

				var mergedChanged = merged.Changed;
				var mergedNew = merged.New;

				foreach (var c in changes.Changed ?? [])
					if (!string.IsNullOrEmpty(c.Name) && existingNames.Add(c.Name))
						mergedChanged.Add(c);

				foreach (var n in changes.New ?? [])
					if (!string.IsNullOrEmpty(n.Name) && existingNames.Add(n.Name))
						mergedNew.Add(n);

				var deletedNames = new HashSet<string>(merged.Deleted ?? [], StringComparer.Ordinal);
				foreach (var deleted in changes.Deleted ?? [])
				{
					if (!string.IsNullOrWhiteSpace(deleted) && deletedNames.Add(deleted))
						merged.Deleted.Add(deleted);
				}
			}
		}

		// Calculate statistics from final PFS
		var stats = new PatchStatistics();
		foreach (var (_, changes) in mergedResources)
		{
			stats.TotalChanged += changes.Changed?.Count ?? 0;
			stats.TotalNew += changes.New?.Count ?? 0;
			stats.TotalDeleted += changes.Deleted?.Count ?? 0;
			foreach (var changed in changes.Changed ?? [])
				stats.TotalChangedFiles += changed.Files?.Count ?? 0;
			foreach (var added in changes.New ?? [])
				stats.TotalNewFiles += added.Files?.Count ?? 0;
		}

		return new G3MPatchManifest
		{
			CreatedAt = DateTime.UtcNow.ToString("o"),
			Library = new Patching.ToolInfo { Name = "G3MLib", Version = ModdingMetadata.LibraryVersion },
			Tool = new Patching.ToolInfo { Name = ModdingMetadata.ToolName, Version = ModdingMetadata.ToolVersion },
			Original = originalInfo,
			Resources = mergedResources,
			Statistics = stats,
			ApplyPlan = PatchService.BuildPatchApplyPlan(mergedResources)
		};
	}
	// Conflict Report Generation
	/// <summary>
	/// Build display names for patches. Uses parent folder name when filenames collide.
	/// </summary>
	private static string[] BuildPatchNames(List<string> patchPaths)
	{
		var rawNames = patchPaths.Select(Path.GetFileNameWithoutExtension).ToArray();

		// Check for duplicates
		var nameGroups = rawNames.Select((n, i) => (name: n, idx: i))
			.GroupBy(x => x.name, StringComparer.OrdinalIgnoreCase)
			.Where(g => g.Skip(1).Any())
			.SelectMany(g => g)
			.Select(x => x.idx)
			.ToHashSet();

		if (nameGroups.Count == 0) return rawNames;

		var result = new string[rawNames.Length];
		for (var i = 0; i < rawNames.Length; i++)
		{
			if (nameGroups.Contains(i))
			{
				// For DELTAHUB paths like .../mods/ModName/chapter_X/Chapter4.xdelta,
				// use grandParent (mod name) as the display name
				var grandParent = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(patchPaths[i]))) ?? "";
				result[i] = !string.IsNullOrEmpty(grandParent) ? grandParent : rawNames[i];
			}
			else
			{
				result[i] = rawNames[i];
			}
		}

		return result;
	}

	private static void PropagateDeletions(
		PatchFileSystem patchPfs,
		string patchName,
		List<ConflictEntry> conflicts,
		Dictionary<ResourceTouchKey, int> resourceTouchCounts)
	{
		if (patchPfs.Manifest?.Resources == null)
			return;

		foreach (var (resourceType, changes) in patchPfs.Manifest.Resources)
		{
			if (changes.Deleted?.Count > 0)
			{
				foreach (var deletedName in changes.Deleted ?? [])
				{
					if (string.IsNullOrWhiteSpace(deletedName))
						continue;

					var key = new ResourceTouchKey(resourceType, deletedName);
					if (!resourceTouchCounts.TryGetValue(key, out var touchCount) || touchCount <= 1)
					{
						continue;
					}

					// Only report skipped deletion when another patch also touched the
					// same resource relative to the shared original. Otherwise this is
					// not a real merge conflict and must not inflate the report.
					conflicts.Add(new ConflictEntry(
						$"{resourceType}/{deletedName}",
						"Skipped",
						"Deletion",
						patchName,
						"Resource deletion skipped because another patch also modified this resource relative to the original"));
				}
			}
		}
	}

	private static Dictionary<ResourceTouchKey, int> BuildResourceTouchCounts(PatchFileSystem[] patches)
	{
		var counts = new Dictionary<ResourceTouchKey, int>();

		foreach (var patch in patches)
		{
			if (patch.Manifest?.Resources == null)
				continue;

			var uniqueTouches = new HashSet<ResourceTouchKey>();
			foreach (var (resourceType, changes) in patch.Manifest.Resources)
			{
				foreach (var changed in changes.Changed ?? [])
				{
					if (!string.IsNullOrWhiteSpace(changed.Name))
					{
						uniqueTouches.Add(new ResourceTouchKey(resourceType, changed.Name));
					}
				}

				foreach (var added in changes.New ?? [])
				{
					if (!string.IsNullOrWhiteSpace(added.Name))
					{
						uniqueTouches.Add(new ResourceTouchKey(resourceType, added.Name));
					}
				}

				foreach (var deleted in changes.Deleted ?? [])
				{
					if (!string.IsNullOrWhiteSpace(deleted))
					{
						uniqueTouches.Add(new ResourceTouchKey(resourceType, deleted));
					}
				}
			}

			foreach (var touch in uniqueTouches)
			{
				counts[touch] = counts.TryGetValue(touch, out var existing) ? existing + 1 : 1;
			}
		}

		return counts;
	}

	/// <summary>
	/// Extract short display name from conflict file path.
	/// "CodeEntries/gml_Object_obj_darkcontroller_Step_0" → "gml_Object_obj_darkcontroller_Step_0"
	/// "EmbeddedTextures/texture_0033/texture_0033.png" → "texture_0033.png"
	/// </summary>
	private static string ShortName(string path)
	{
		var parts = path.Split('/');
		return parts.Length > 0 ? parts[^1] : path;
	}

	/// <summary>
	/// Extract resource type section from conflict file path.
	/// "CodeEntries/gml_..." → "CodeEntries"
	/// "EmbeddedTextures/..." → "EmbeddedTextures"
	/// "Sprites/spr_kris/..." → "Sprites"
	/// </summary>
	private static string ResourceSection(string path)
	{
		var slash = path.IndexOf('/', StringComparison.Ordinal);
		return slash > 0 ? path[..slash] : "Other";
	}

	private static bool TryGetSpriteJsonName(string path, out string spriteName)
	{
		spriteName = string.Empty;
		var normalized = path.Replace('\\', '/');
		if (!normalized.StartsWith("Sprites/", StringComparison.OrdinalIgnoreCase) ||
			!normalized.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
			return false;

		var parts = normalized.Split('/');
		if (parts.Length < 3)
			return false;

		spriteName = Path.GetFileNameWithoutExtension(parts[^1]);
		return !string.IsNullOrWhiteSpace(spriteName);
	}

	private static bool IsGameObjectJsonPath(string path)
	{
		var normalized = path.Replace('\\', '/');
		return normalized.StartsWith("GameObjects/", StringComparison.OrdinalIgnoreCase) &&
			   normalized.EndsWith("/object.json", StringComparison.OrdinalIgnoreCase);
	}

	private static bool TryGetSpriteFramePath(string path, out string spriteName, out int frameIndex)
	{
		spriteName = string.Empty;
		frameIndex = -1;
		var normalized = path.Replace('\\', '/');
		if (!normalized.StartsWith("Sprites/", StringComparison.OrdinalIgnoreCase) ||
			!normalized.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
			return false;

		var parts = normalized.Split('/');
		if (parts.Length < 3)
			return false;

		var file = Path.GetFileNameWithoutExtension(parts[^1]);
		var match = SpriteFrameFileRegex().Match(file);
		if (!match.Success || !int.TryParse(match.Groups["index"].Value, out frameIndex))
			return false;

		spriteName = match.Groups["name"].Value;
		return !string.IsNullOrWhiteSpace(spriteName);
	}

	private static string SafeFileName(string name)
	{
		var invalid = Path.GetInvalidFileNameChars().ToHashSet();
		var chars = name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray();
		return new string(chars);
	}

	private static string DescribeFileConflict(string filePath, GameMakerData originalData, byte[] existingData, byte[] incomingData)
	{
		if (TryGetSpriteFramePath(filePath, out var spriteName, out var frameIndex))
		{
			var baseBytes = TryExportOriginalSpriteFrame(originalData, spriteName, frameIndex);
			var existingChanged = baseBytes == null || !existingData.AsSpan().SequenceEqual(baseBytes);
			var incomingChanged = baseBytes == null || !incomingData.AsSpan().SequenceEqual(baseBytes);
			return $"Sprite frame conflict: sprite={spriteName}, frame={frameIndex}, previousChanged={existingChanged}, incomingChanged={incomingChanged}, previousSha256={ShortHash(existingData)}, incomingSha256={ShortHash(incomingData)}";
		}

		if (TryGetSpriteJsonName(filePath, out var spriteJsonName))
			return $"Sprite metadata conflict: sprite={spriteJsonName}, previousBytes={existingData.Length}, incomingBytes={incomingData.Length}";

		return $"Binary/text file conflict: previousBytes={existingData.Length}, incomingBytes={incomingData.Length}, previousSha256={ShortHash(existingData)}, incomingSha256={ShortHash(incomingData)}";
	}

	private static string? DescribeJsonMerge(string filePath, GameMakerData originalData, byte[] existingData, byte[] incomingData, byte[] mergedData)
	{
		if (!TryGetSpriteJsonName(filePath, out var spriteName))
			return null;

		var baseJson = TryExportOriginalSpriteJson(originalData, spriteName);
		var baseFrames = CountSpriteJsonFrames(baseJson);
		var existingFrames = CountSpriteJsonFrames(existingData);
		var incomingFrames = CountSpriteJsonFrames(incomingData);
		var mergedFrames = CountSpriteJsonFrames(mergedData);
		return $"Sprite metadata merge: sprite={spriteName}, baseFrames={baseFrames}, previousFrames={existingFrames}, incomingFrames={incomingFrames}, mergedFrames={mergedFrames}";
	}

	private static bool TryResolveSpriteFrameConflict(
		string filePath,
		GameMakerData originalData,
		byte[] existingData,
		byte[] incomingData,
		out byte[] chosen,
		out string details)
	{
		chosen = incomingData;
		details = string.Empty;
		if (!TryGetSpriteFramePath(filePath, out var spriteName, out var frameIndex))
			return false;

		var baseBytes = TryExportOriginalSpriteFrame(originalData, spriteName, frameIndex);
		if (baseBytes == null)
			return false;

		var existingEqualsBase = PngBytesEqual(existingData, baseBytes);
		var incomingEqualsBase = PngBytesEqual(incomingData, baseBytes);
		if (existingEqualsBase == incomingEqualsBase)
			return false;

		chosen = existingEqualsBase ? incomingData : existingData;
		details = $"Sprite frame non-overlap: sprite={spriteName}, frame={frameIndex}, kept={(existingEqualsBase ? "incoming" : "previous")} change; baseSha256={ShortHash(baseBytes)}, previousSha256={ShortHash(existingData)}, incomingSha256={ShortHash(incomingData)}";
		return true;
	}

	private static byte[]? TryExportOriginalSpriteJson(GameMakerData originalData, string spriteName)
	{
		var tempDir = Path.Combine(TempRoot.Path, $"g3m_sprite_json_{Guid.NewGuid():N}");
		try
		{
			ResourceExportService.ExportSprites(originalData, tempDir, new HashSet<string>(StringComparer.Ordinal) { spriteName });
			var path = Path.Combine(tempDir, "Sprites", SafeFileName(spriteName), SafeFileName(spriteName) + ".json");
			return File.Exists(path) ? File.ReadAllBytes(path) : null;
		}
		finally
		{
			try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { LogService.Warning(ex.Message); }
		}
	}

	private static byte[]? TryExportOriginalSpriteFrame(GameMakerData originalData, string spriteName, int frameIndex)
	{
		var tempDir = Path.Combine(TempRoot.Path, $"g3m_sprite_frame_{Guid.NewGuid():N}");
		try
		{
			ResourceExportService.ExportSprites(originalData, tempDir, new HashSet<string>(StringComparer.Ordinal) { spriteName });
			var path = Path.Combine(tempDir, "Sprites", SafeFileName(spriteName), $"{SafeFileName(spriteName)}_{frameIndex}.png");
			return File.Exists(path) ? File.ReadAllBytes(path) : null;
		}
		finally
		{
			try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { LogService.Warning(ex.Message); }
		}
	}

	private static bool PngBytesEqual(byte[] left, byte[] right)
	{
		if (left.AsSpan().SequenceEqual(right))
			return true;

		try
		{
			using var leftImage = new MagickImage(left);
			using var rightImage = new MagickImage(right);
			if (leftImage.Width != rightImage.Width || leftImage.Height != rightImage.Height)
				return false;

			leftImage.Strip();
			rightImage.Strip();
			return leftImage.ToByteArray(MagickFormat.Png).AsSpan()
				.SequenceEqual(rightImage.ToByteArray(MagickFormat.Png));
		}
		catch
		{
			return false;
		}
	}

	private static int CountSpriteJsonFrames(byte[]? json)
	{
		if (json == null)
			return -1;
		try
		{
			var node = ParseJsonObject(json);
			return node?["textureFrames"] is JsonArray arr ? arr.Count : -1;
		}
		catch
		{
			return -1;
		}
	}

	private static string ShortHash(byte[] data) =>
		Convert.ToHexStringLower(SHA256.HashData(data))[..12];

	private static string EscapeMarkdownTable(string value) =>
		value.Replace("|", "\\|", StringComparison.Ordinal).Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);

	private static void RepairInvalidPngEntries(PatchFileSystem finalPfs, PatchFileSystem[] sources, GameMakerData originalData, List<ConflictEntry> conflicts)
	{
		var pngPaths = finalPfs.GetAllFilePaths()
			.Where(p => p.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
			.ToArray();

		foreach (var path in pngPaths)
		{
			if (!finalPfs.TryGetFile(path, out var data) || IsPngSignature(data))
				continue;

			byte[]? replacement = null;
			foreach (var source in sources.Reverse())
			{
				if (source.TryGetFile(path, out var candidate) && IsPngSignature(candidate))
				{
					replacement = candidate;
					break;
				}
			}

			if (replacement == null &&
				TryGetSpriteFramePath(path, out var spriteName, out var frameIndex))
			{
				replacement = TryExportOriginalSpriteFrame(originalData, spriteName, frameIndex);
			}

			if (replacement == null)
			{
				finalPfs.RemoveFile(path);
				conflicts.Add(new ConflictEntry(path, "Resolved", "PNG Payload Repair", "Removed invalid payload",
					$"Invalid PNG payload removed from merged patch; sha256={ShortHash(data)}"));
				continue;
			}

			finalPfs.AddFile(path, replacement);
			conflicts.Add(new ConflictEntry(path, "Resolved", "PNG Payload Repair", "Valid source payload",
				$"Replaced invalid PNG payload in merged patch; badSha256={ShortHash(data)}, fixedSha256={ShortHash(replacement)}"));
		}
	}

	private static bool IsPngSignature(byte[] data) =>
		data.Length >= 8 &&
		data[0] == 0x89 &&
		data[1] == 0x50 &&
		data[2] == 0x4E &&
		data[3] == 0x47 &&
		data[4] == 0x0D &&
		data[5] == 0x0A &&
		data[6] == 0x1A &&
		data[7] == 0x0A;

	private static string GenerateConflictReport(string[] patchNames, List<ConflictEntry> conflicts)
	{
		var sb = new StringBuilder();
		sb.AppendLine("# G3MLib Merge Report");
		sb.AppendLine();
		sb.AppendLine(CultureInfo.InvariantCulture, $"**Date:** {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC");
		sb.AppendLine(CultureInfo.InvariantCulture, $"**Patches:** {string.Join(", ", patchNames.Select((n, i) => $"{n} (priority {i + 1})"))}");
		sb.AppendLine();

		var totalConflicts = conflicts.Count(c => c.Status == "Conflict");
		var totalResolved = conflicts.Count(c => c.Status == "Resolved");
		sb.AppendLine(CultureInfo.InvariantCulture, $"**Summary:** {totalConflicts} conflicts, {totalResolved} auto-resolved");
		sb.AppendLine();

		if (conflicts.Count == 0)
		{
			sb.AppendLine("No conflicts detected. All patches merged cleanly.");
			return sb.ToString();
		}

		// Group by resource type, CodeEntries last (most verbose)
		var groups = conflicts
			.GroupBy(c => ResourceSection(c.File))
			.OrderBy(g => g.Key == "CodeEntries" ? 1 : 0)
			.ThenBy(g => g.Key);

		foreach (var group in groups)
		{
			sb.AppendLine(CultureInfo.InvariantCulture, $"## {group.Key}");
			sb.AppendLine();
			sb.AppendLine("| File | Status | Strategy | Winner | Details |");
			sb.AppendLine("|------|--------|----------|--------|---------|");

			foreach (var c in group.OrderBy(c => c.File))
			{
				// Use raw name without backtick-wrapping to avoid markdown escaping underscores
				sb.AppendLine(CultureInfo.InvariantCulture, $"| {ShortName(c.File)} | **{c.Status}** | {c.Strategy} | {c.Winner} | {EscapeMarkdownTable(c.Details ?? "")} |");
			}

			sb.AppendLine();

			// Append unified diffs for entries that have them
			var withDiffs = group.Where(c => !string.IsNullOrEmpty(c.Diff)).ToList();
			if (withDiffs.Count > 0)
			{
				sb.AppendLine("### Changes");
				sb.AppendLine();
				foreach (var c in withDiffs)
				{
					sb.AppendLine(CultureInfo.InvariantCulture, $"#### {ShortName(c.File)}");
					sb.AppendLine();
					sb.AppendLine("```diff");
					sb.AppendLine(c.Diff);
					sb.AppendLine("```");
					sb.AppendLine();
				}
			}
		}

		return sb.ToString();
	}
	// Diff Helpers (for conflict report)
	/// <summary>
	/// Generate a unified diff between two code versions (for overwrite conflicts).
	/// Shows only changed hunks with context lines.
	/// </summary>
	private static string GenerateUnifiedDiff(string oldText, string newText, string oldLabel, string newLabel)
	{
		var oldLines = SplitLines(oldText);
		var newLines = SplitLines(newText);
		var lcs = ComputeLCS(oldLines, newLines);

		var sb = new StringBuilder();
		sb.AppendLine(CultureInfo.InvariantCulture, $"--- {oldLabel}");
		sb.AppendLine(CultureInfo.InvariantCulture, $"+++ {newLabel}");

		// Build hunks from LCS
		int oldPos = 0, newPos = 0;

		foreach (var (oi, ni) in lcs)
		{
			if (oi != oldPos || ni != newPos)
			{
				// Show context before the change
				var hunkOldStart = Math.Max(0, oldPos);
				var hunkNewStart = Math.Max(0, newPos);
				sb.AppendLine(CultureInfo.InvariantCulture, $"@@ -{hunkOldStart + 1},{oi - oldPos} +{hunkNewStart + 1},{ni - newPos} @@");
				for (var i = oldPos; i < oi; i++)
					sb.AppendLine(CultureInfo.InvariantCulture, $"-{oldLines[i]}");
				for (var i = newPos; i < ni; i++)
					sb.AppendLine(CultureInfo.InvariantCulture, $"+{newLines[i]}");
			}
			oldPos = oi + 1;
			newPos = ni + 1;
		}

		// Trailing changes
		if (oldPos < oldLines.Length || newPos < newLines.Length)
		{
			sb.AppendLine(CultureInfo.InvariantCulture, $"@@ -{oldPos + 1},{oldLines.Length - oldPos} +{newPos + 1},{newLines.Length - newPos} @@");
			for (var i = oldPos; i < oldLines.Length; i++)
				sb.AppendLine(CultureInfo.InvariantCulture, $"-{oldLines[i]}");
			for (var i = newPos; i < newLines.Length; i++)
				sb.AppendLine(CultureInfo.InvariantCulture, $"+{newLines[i]}");
		}

		// Limit output size
		var result = sb.ToString();
		if (result.Length > 4000)
			result = result[..4000] + "\n... (truncated)";
		return result;
	}

	/// <summary>
	/// Generate a diff showing how a 3-way merge combined changes from two patches.
	/// Shows: base → each side's changes → final merged result.
	/// </summary>
	private static string GenerateThreeWayDiff(
		string baseText, string mergedText,
		string oursLabel, string theirsLabel)
	{
		var baseLines = SplitLines(baseText);
		var mergedLines = SplitLines(mergedText);

		var sb = new StringBuilder();
		sb.AppendLine(CultureInfo.InvariantCulture, $"Base: Original | Side A: {oursLabel} | Side B: {theirsLabel}");
		sb.AppendLine($"--- Original");
		sb.AppendLine(CultureInfo.InvariantCulture, $"+++ Merged ({oursLabel} + {theirsLabel})");

		// Show diff from base → merged
		var lcs = ComputeLCS(baseLines, mergedLines);
		int oldPos = 0, newPos = 0;

		foreach (var (oi, ni) in lcs)
		{
			if (oi != oldPos || ni != newPos)
			{
				sb.AppendLine(CultureInfo.InvariantCulture, $"@@ -{oldPos + 1},{oi - oldPos} +{newPos + 1},{ni - newPos} @@");
				for (var i = oldPos; i < oi; i++)
					sb.AppendLine(CultureInfo.InvariantCulture, $"-{baseLines[i]}");
				for (var i = newPos; i < ni; i++)
					sb.AppendLine(CultureInfo.InvariantCulture, $"+{mergedLines[i]}");
			}
			oldPos = oi + 1;
			newPos = ni + 1;
		}

		if (oldPos < baseLines.Length || newPos < mergedLines.Length)
		{
			sb.AppendLine(CultureInfo.InvariantCulture, $"@@ -{oldPos + 1},{baseLines.Length - oldPos} +{newPos + 1},{mergedLines.Length - newPos} @@");
			for (var i = oldPos; i < baseLines.Length; i++)
				sb.AppendLine(CultureInfo.InvariantCulture, $"-{baseLines[i]}");
			for (var i = newPos; i < mergedLines.Length; i++)
				sb.AppendLine(CultureInfo.InvariantCulture, $"+{mergedLines[i]}");
		}

		var result = sb.ToString();
		if (result.Length > 4000)
			result = result[..4000] + "\n... (truncated)";
		return result;
	}
	// Asset index remapping helpers
	[GeneratedRegex(@"(?<fn>\b(?:i_ex|instance_number|instance_exists|instance_find)\s*\(\s*)(?<value>-?\d+)(?<suffix>\s*(?:,|\)))",
		RegexOptions.IgnoreCase)]
	private static partial Regex GmlObjectFirstArgRegex();

	[GeneratedRegex(@"(?<fn>\b(?:instance_create|instance_place|place_meeting|position_meeting|collision_point)\s*\((?:[^,\r\n]*,\s*){2})(?<value>-?\d+)(?<suffix>\s*(?:,|\)))",
		RegexOptions.IgnoreCase)]
	private static partial Regex GmlObjectThirdArgRegex();

	[GeneratedRegex(@"(?<fn>\b(?:instance_create_depth|instance_create_layer|collision_circle)\s*\((?:[^,\r\n]*,\s*){3})(?<value>-?\d+)(?<suffix>\s*(?:,|\)))",
		RegexOptions.IgnoreCase)]
	private static partial Regex GmlObjectFourthArgRegex();

	[GeneratedRegex(@"(?<fn>\b(?:collision_rectangle|collision_line)\s*\((?:[^,\r\n]*,\s*){4})(?<value>-?\d+)(?<suffix>\s*(?:,|\)))",
		RegexOptions.IgnoreCase)]
	private static partial Regex GmlObjectFifthArgRegex();

	[GeneratedRegex(@"(?<fn>\bwith\s*\(\s*)(?<value>-?\d+)(?<suffix>\s*\))",
		RegexOptions.IgnoreCase)]
	private static partial Regex GmlWithObjectRegex();

	[GeneratedRegex(@"(?<fn>\b(?:var\s+)?(?<lhs>(?:(?:[A-Za-z_]\w*)\s*\.\s*)?[A-Za-z_]\w*(?:\s*\[[^\r\n;=]+\])?)\s*=\s*)(?<value>-?\d+)(?<suffix>\s*(?:;|$))",
		RegexOptions.IgnoreCase | RegexOptions.Multiline)]
	private static partial Regex GmlNumericAssignmentRegex();

	[GeneratedRegex(@"(?<fn>\b(?:draw_sprite|draw_sprite_ext|draw_sprite_part|draw_sprite_part_ext|draw_sprite_tiled|draw_sprite_tiled_ext|sprite_get_\w+|c_sprite)\s*\(\s*)(?<value>-?\d+)(?<suffix>\s*(?:,|\)))",
		RegexOptions.IgnoreCase)]
	private static partial Regex GmlSpriteFirstArgRegex();

	[GeneratedRegex(@"(?<fn>\b(?:scr_marker|scr_dark_marker)\s*\((?:[^,\r\n]*,\s*){2})(?<value>-?\d+)(?<suffix>\s*(?:,|\)))",
		RegexOptions.IgnoreCase)]
	private static partial Regex GmlSpriteThirdArgRegex();

	[GeneratedRegex(@"(?<fn>\b(?:sprite_index|mask_index)\s*=\s*)(?<value>-?\d+)(?<suffix>\b)",
		RegexOptions.IgnoreCase)]
	private static partial Regex GmlSpriteAssignmentRegex();


	[GeneratedRegex(@"(?<fn>\b(?:audio_play_sound|sound_play|snd_play|snd_play_volume|audio_stop_sound|audio_pause_sound|audio_resume_sound|audio_is_playing)\s*\(\s*)(?<value>-?\d+)(?<suffix>\s*(?:,|\)))",
		RegexOptions.IgnoreCase)]
	private static partial Regex GmlSoundFirstArgRegex();

	[GeneratedRegex(@"(?<fn>\b(?:draw_set_font|font_get_name|font_get_size)\s*\(\s*)(?<value>-?\d+)(?<suffix>\s*(?:,|\)))",
		RegexOptions.IgnoreCase)]
	private static partial Regex GmlFontFirstArgRegex();

	[GeneratedRegex(@"(?<fn>\b(?:background_get_width|background_get_height|draw_background|draw_background_ext)\s*\(\s*)(?<value>-?\d+)(?<suffix>\s*(?:,|\)))",
		RegexOptions.IgnoreCase)]
	private static partial Regex GmlBackgroundFirstArgRegex();

	[GeneratedRegex(@"(?<fn>\bbackground_index\s*=\s*)(?<value>-?\d+)(?<suffix>\b)",
		RegexOptions.IgnoreCase)]
	private static partial Regex GmlBackgroundAssignmentRegex();

	[GeneratedRegex(@"(?<fn>\b(?:path_start|path_get_length|path_get_kind|path_get_closed|path_get_precision|path_get_number|path_get_point_x|path_get_point_y|path_get_point_speed|path_delete|path_duplicate|path_assign|path_append|path_add_point|path_insert_point|path_change_point|path_delete_point|path_clear_points|path_reverse|path_mirror|path_flip|path_rotate|path_scale|path_shift)\s*\(\s*)(?<value>-?\d+)(?<suffix>\s*(?:,|\)))",
		RegexOptions.IgnoreCase)]
	private static partial Regex GmlPathFirstArgRegex();

	[GeneratedRegex(@"(?<fn>\bpath_index\s*=\s*)(?<value>-?\d+)(?<suffix>\b)",
		RegexOptions.IgnoreCase)]
	private static partial Regex GmlPathAssignmentRegex();

	[GeneratedRegex(@"(?<fn>\bscript_execute\s*\(\s*)(?<value>-?\d+)(?<suffix>\s*(?:,|\)))",
		RegexOptions.IgnoreCase)]
	private static partial Regex GmlScriptFirstArgRegex();

	[GeneratedRegex(@"(?<fn>\b(?:timeline_exists|timeline_get_name|timeline_moment_add_script|timeline_moment_clear|timeline_clear)\s*\(\s*)(?<value>-?\d+)(?<suffix>\s*(?:,|\)))",
		RegexOptions.IgnoreCase)]
	private static partial Regex GmlTimelineFirstArgRegex();

	[GeneratedRegex(@"(?<fn>\btimeline_index\s*=\s*)(?<value>-?\d+)(?<suffix>\b)",
		RegexOptions.IgnoreCase)]
	private static partial Regex GmlTimelineAssignmentRegex();

	[GeneratedRegex(@"(?<fn>\b(?:room_goto|room_goto_next|room_goto_previous|room_exists)\s*\(\s*)(?<value>-?\d+)(?<suffix>\s*(?:,|\)))",
		RegexOptions.IgnoreCase)]
	private static partial Regex GmlRoomFirstArgRegex();

	[GeneratedRegex(@"(?<fn>\broom\s*=\s*)(?<value>-?\d+)(?<suffix>\b)",
		RegexOptions.IgnoreCase)]
	private static partial Regex GmlRoomAssignmentRegex();

	[GeneratedRegex(@"(?<fn>\b(?:shader_set|shader_is_compiled|shader_get_sampler_index|shader_get_uniform|shader_set_uniform_i|shader_set_uniform_i_array|shader_set_uniform_f|shader_set_uniform_f_array|shader_set_uniform_matrix|shader_set_uniform_matrix_array|shader_enable_corner_id)\s*\(\s*)(?<value>-?\d+)(?<suffix>\s*(?:,|\)))",
		RegexOptions.IgnoreCase)]
	private static partial Regex GmlShaderFirstArgRegex();

	[GeneratedRegex(@"(?<fn>\b(?:audio_group_load|audio_group_load_progress|audio_group_unload|audio_group_is_loaded|audio_group_name)\s*\(\s*)(?<value>-?\d+)(?<suffix>\s*(?:,|\)))",
		RegexOptions.IgnoreCase)]
	private static partial Regex GmlAudioGroupFirstArgRegex();

	[GeneratedRegex(@"^(?<prefix>\s*push(?:i\.e|\.i)\s+)(?<value>-?\d+)(?<suffix>\s*;.*\bg3m-resource\s*=\s*(?<type>\w+)\b.*)$",
		RegexOptions.IgnoreCase | RegexOptions.Multiline)]
	private static partial Regex AsmResourcePushRegex();

	[GeneratedRegex(@"^(?<prefix>\s*(?:push\.v|pop\.v\.[a-z]+)\s+)(?<value>\d+)(?<suffix>\.[A-Za-z_]\w*.*)$",
		RegexOptions.IgnoreCase | RegexOptions.Multiline)]
	private static partial Regex AsmObjectMemberReferenceRegex();

	[GeneratedRegex(@"(?<prefix>^\s*push(?:i\.e|\.i)\s+)(?<value>-?\d+)(?<suffix>\s*\r?\n\s*conv\.i\.v\s*\r?\n\s*call\.i\s+(?:draw_sprite(?:_ext|_part|_part_ext|_tiled|_tiled_ext)?|sprite_get_\w+|c_sprite)\(argc=\d+\).*$)",
		RegexOptions.IgnoreCase | RegexOptions.Multiline)]
	private static partial Regex AsmSpriteCallFirstArgRegex();

	private static string RemapAssetIndicesGml(string gml, PatchAssetRemaps remap)
	{
		if (!remap.HasAny)
			return gml;

		gml = RemapGmlRegex(gml, GmlObjectFirstArgRegex(), remap.Objects);
		gml = RemapGmlRegex(gml, GmlObjectThirdArgRegex(), remap.Objects);
		gml = RemapGmlRegex(gml, GmlObjectFourthArgRegex(), remap.Objects);
		gml = RemapGmlRegex(gml, GmlObjectFifthArgRegex(), remap.Objects);
		gml = RemapGmlRegex(gml, GmlWithObjectRegex(), remap.Objects);
		gml = RemapGmlVariableAssignments(gml, remap.Objects, IsIdentifierUsedAsObjectArgument);

		gml = RemapGmlRegex(gml, GmlSpriteFirstArgRegex(), remap.Sprites);
		gml = RemapGmlRegex(gml, GmlSpriteThirdArgRegex(), remap.Sprites);
		gml = RemapGmlRegex(gml, GmlSpriteAssignmentRegex(), remap.Sprites);
		gml = RemapGmlVariableAssignments(gml, remap.Sprites, IsIdentifierUsedAsSpriteArgument);

		gml = RemapGmlRegex(gml, GmlSoundFirstArgRegex(), remap.Sounds);
		gml = RemapGmlVariableAssignments(gml, remap.Sounds, IsIdentifierUsedAsSoundArgument);

		gml = RemapGmlRegex(gml, GmlFontFirstArgRegex(), remap.Fonts);
		gml = RemapGmlVariableAssignments(gml, remap.Fonts, IsIdentifierUsedAsFontArgument);
		gml = RemapGmlRegex(gml, GmlBackgroundFirstArgRegex(), remap.Backgrounds);
		gml = RemapGmlRegex(gml, GmlBackgroundAssignmentRegex(), remap.Backgrounds);
		gml = RemapGmlVariableAssignments(gml, remap.Backgrounds, IsIdentifierUsedAsBackgroundArgument);
		gml = RemapGmlRegex(gml, GmlPathFirstArgRegex(), remap.Paths);
		gml = RemapGmlRegex(gml, GmlPathAssignmentRegex(), remap.Paths);
		gml = RemapGmlVariableAssignments(gml, remap.Paths, IsIdentifierUsedAsPathArgument);
		gml = RemapGmlRegex(gml, GmlScriptFirstArgRegex(), remap.Scripts);
		gml = RemapGmlVariableAssignments(gml, remap.Scripts, IsIdentifierUsedAsScriptArgument);
		gml = RemapGmlRegex(gml, GmlTimelineFirstArgRegex(), remap.Timelines);
		gml = RemapGmlRegex(gml, GmlTimelineAssignmentRegex(), remap.Timelines);
		gml = RemapGmlVariableAssignments(gml, remap.Timelines, IsIdentifierUsedAsTimelineArgument);
		gml = RemapGmlRegex(gml, GmlRoomFirstArgRegex(), remap.Rooms);
		gml = RemapGmlRegex(gml, GmlRoomAssignmentRegex(), remap.Rooms);
		gml = RemapGmlVariableAssignments(gml, remap.Rooms, IsIdentifierUsedAsRoomArgument);
		gml = RemapGmlRegex(gml, GmlShaderFirstArgRegex(), remap.Shaders);
		gml = RemapGmlVariableAssignments(gml, remap.Shaders, IsIdentifierUsedAsShaderArgument);
		gml = RemapGmlRegex(gml, GmlAudioGroupFirstArgRegex(), remap.AudioGroups);
		gml = RemapGmlVariableAssignments(gml, remap.AudioGroups, IsIdentifierUsedAsAudioGroupArgument);
		return gml;
	}

	private static string RemapGmlVariableAssignments(
		string gml,
		Dictionary<int, int> remap,
		Func<string, string, bool> isIdentifierUsedAsResource)
	{
		if (remap.Count == 0)
			return gml;

		return GmlNumericAssignmentRegex().Replace(gml, m =>
		{
			var lhs = NormalizeGmlReference(m.Groups["lhs"].Value);
			var name = ExtractLastIdentifier(lhs);
			if (string.IsNullOrEmpty(lhs) ||
				!int.TryParse(m.Groups["value"].Value, out var value) ||
				!remap.TryGetValue(value, out var newValue) ||
				!isIdentifierUsedAsResource(gml, lhs) &&
				 (string.IsNullOrEmpty(name) || !isIdentifierUsedAsResource(gml, name)))
			{
				return m.Value;
			}

			return m.Groups["fn"].Value + newValue.ToString(CultureInfo.InvariantCulture) + m.Groups["suffix"].Value;
		});
	}

	private static string NormalizeGmlReference(string value) =>
		WhitespaceRegex().Replace(value, string.Empty);

	private static string ExtractLastIdentifier(string value)
	{
		var matches = IdentifierRegex().Matches(value);
		return matches.Count == 0 ? string.Empty : matches[^1].Value;
	}

	[GeneratedRegex(@"(\d+)$")]
	private static partial Regex TrailingNumberRegex();

	[GeneratedRegex(@"^(?<name>.+)_(?<index>\d+)$", RegexOptions.CultureInvariant)]
	private static partial Regex SpriteFrameFileRegex();

	[GeneratedRegex(@"\s+")]
	private static partial Regex WhitespaceRegex();

	[GeneratedRegex(@"[A-Za-z_]\w*")]
	private static partial Regex IdentifierRegex();

	private static string RefPattern(string identifier) =>
		Regex.Escape(NormalizeGmlReference(identifier));

	// Game scripts are untrusted text: a scan that times out counts as no match instead of hanging the merge, and is logged
	private static bool SafeIsMatch(string input, string pattern, RegexOptions options)
	{
		try
		{
			return Regex.IsMatch(input, pattern, options, TimeSpan.FromSeconds(2));
		}
		catch (RegexMatchTimeoutException)
		{
			LogService.Warning("A script scan timed out and was counted as no match.");
			return false;
		}
	}

	private static bool IsIdentifierUsedAsObjectArgument(string gml, string identifier)
	{
		var escaped = RefPattern(identifier);
		return SafeIsMatch(gml, $@"\b(?:i_ex|instance_number|instance_exists|instance_find)\s*\(\s*{escaped}\b", RegexOptions.IgnoreCase) ||
			   SafeIsMatch(gml, $@"\b{escaped}\s*\.\s*[A-Za-z_]\w*", RegexOptions.IgnoreCase) ||
			   SafeIsMatch(gml, $@"\b(?:instance_create|instance_create_depth|instance_create_layer|instance_place|place_meeting|position_meeting|collision_point)\s*\((?:[^,\r\n]*,\s*){{2}}{escaped}\b", RegexOptions.IgnoreCase) ||
			   SafeIsMatch(gml, $@"\bcollision_circle\s*\((?:[^,\r\n]*,\s*){{3}}{escaped}\b", RegexOptions.IgnoreCase) ||
			   SafeIsMatch(gml, $@"\b(?:collision_rectangle|collision_line)\s*\((?:[^,\r\n]*,\s*){{4}}{escaped}\b", RegexOptions.IgnoreCase) ||
			   SafeIsMatch(gml, $@"\bwith\s*\(\s*{escaped}\s*\)", RegexOptions.IgnoreCase);
	}

	private static bool IsIdentifierUsedAsSoundArgument(string gml, string identifier)
	{
		var escaped = RefPattern(identifier);
		return SafeIsMatch(
			gml,
			$@"\b(?:audio_play_sound|sound_play|snd_play|snd_play_volume|audio_stop_sound|audio_pause_sound|audio_resume_sound|audio_is_playing)\s*\(\s*{escaped}\b",
			RegexOptions.IgnoreCase);
	}

	private static bool IsIdentifierUsedAsSpriteArgument(string gml, string identifier)
	{
		var escaped = RefPattern(identifier);
		if (IsLikelySpriteVariableName(identifier))
			return true;
		return SafeIsMatch(
				   gml,
				   $@"\b(?:draw_sprite|draw_sprite_ext|draw_sprite_part|draw_sprite_part_ext|sprite_get_width|sprite_get_height|sprite_get_number|c_sprite)\s*\(\s*{escaped}\b",
				   RegexOptions.IgnoreCase) ||
			   SafeIsMatch(
				   gml,
				   $@"\b(?:scr_marker|scr_dark_marker)\s*\((?:[^,\r\n]*,\s*){{2}}{escaped}\b",
				   RegexOptions.IgnoreCase) ||
			   SafeIsMatch(
				   gml,
				   $@"\b(?:sprite_index|mask_index)\s*=\s*{escaped}\b",
				   RegexOptions.IgnoreCase);
	}

	private static bool IsIdentifierUsedAsFontArgument(string gml, string identifier)
	{
		var escaped = RefPattern(identifier);
		return IsLikelyResourceVariableName(identifier, "font", "fnt") ||
			   SafeIsMatch(gml, $@"\b(?:draw_set_font|font_get_name|font_get_size)\s*\(\s*{escaped}\b", RegexOptions.IgnoreCase);
	}

	private static bool IsIdentifierUsedAsBackgroundArgument(string gml, string identifier)
	{
		var escaped = RefPattern(identifier);
		return IsLikelyResourceVariableName(identifier, "background", "bg", "bkg") ||
			   SafeIsMatch(gml, $@"\b(?:background_get_width|background_get_height|draw_background|draw_background_ext)\s*\(\s*{escaped}\b", RegexOptions.IgnoreCase) ||
			   SafeIsMatch(gml, $@"\bbackground_index\s*=\s*{escaped}\b", RegexOptions.IgnoreCase);
	}

	private static bool IsIdentifierUsedAsPathArgument(string gml, string identifier)
	{
		var escaped = RefPattern(identifier);
		return IsLikelyResourceVariableName(identifier, "path", "pth") ||
			   SafeIsMatch(gml, $@"\bpath_\w+\s*\(\s*{escaped}\b", RegexOptions.IgnoreCase) ||
			   SafeIsMatch(gml, $@"\bpath_index\s*=\s*{escaped}\b", RegexOptions.IgnoreCase);
	}

	private static bool IsIdentifierUsedAsScriptArgument(string gml, string identifier)
	{
		var escaped = RefPattern(identifier);
		return IsLikelyResourceVariableName(identifier, "script", "scr") ||
			   SafeIsMatch(gml, $@"\bscript_execute\s*\(\s*{escaped}\b", RegexOptions.IgnoreCase);
	}

	private static bool IsIdentifierUsedAsTimelineArgument(string gml, string identifier)
	{
		var escaped = RefPattern(identifier);
		return IsLikelyResourceVariableName(identifier, "timeline", "tl") ||
			   SafeIsMatch(gml, $@"\btimeline_\w+\s*\(\s*{escaped}\b", RegexOptions.IgnoreCase) ||
			   SafeIsMatch(gml, $@"\btimeline_index\s*=\s*{escaped}\b", RegexOptions.IgnoreCase);
	}

	private static bool IsIdentifierUsedAsRoomArgument(string gml, string identifier)
	{
		var escaped = RefPattern(identifier);
		return IsLikelyResourceVariableName(identifier, "room", "rm") ||
			   SafeIsMatch(gml, $@"\b(?:room_goto|room_goto_next|room_goto_previous|room_exists)\s*\(\s*{escaped}\b", RegexOptions.IgnoreCase) ||
			   SafeIsMatch(gml, $@"\broom\s*=\s*{escaped}\b", RegexOptions.IgnoreCase);
	}

	private static bool IsIdentifierUsedAsShaderArgument(string gml, string identifier)
	{
		var escaped = RefPattern(identifier);
		return IsLikelyResourceVariableName(identifier, "shader", "shd") ||
			   SafeIsMatch(gml, $@"\bshader_\w+\s*\(\s*{escaped}\b", RegexOptions.IgnoreCase);
	}

	private static bool IsIdentifierUsedAsAudioGroupArgument(string gml, string identifier)
	{
		var escaped = RefPattern(identifier);
		return IsLikelyResourceVariableName(identifier, "audiogroup", "audio_group") ||
			   SafeIsMatch(gml, $@"\baudio_group_\w+\s*\(\s*{escaped}\b", RegexOptions.IgnoreCase);
	}

	private static bool IsLikelySpriteVariableName(string identifier) =>
		identifier.Contains("sprite", StringComparison.OrdinalIgnoreCase) ||
		identifier.Contains("spr", StringComparison.OrdinalIgnoreCase) ||
		identifier.Contains("mask", StringComparison.OrdinalIgnoreCase);

	private static bool IsLikelyResourceVariableName(string identifier, params string[] tokens) =>
		tokens.Any(token => identifier.Contains(token, StringComparison.OrdinalIgnoreCase));

	private static bool ContainsShiftedAssetName(string gml, PatchAssetRemaps remap)
	{
		if (remap.ShiftedAssetNames.Count == 0)
			return false;

		foreach (var name in remap.ShiftedAssetNames)
		{
			if (!HasSafeAssetNamePrefix(name))
				continue;
			if (gml.Contains(name, StringComparison.Ordinal))
				return true;
		}
		return false;
	}

	private static bool HasSafeAssetNamePrefix(string name) =>
		name.StartsWith("obj_", StringComparison.Ordinal) ||
		name.StartsWith("spr_", StringComparison.Ordinal) ||
		name.StartsWith("snd_", StringComparison.Ordinal) ||
		name.StartsWith("bg_", StringComparison.Ordinal) ||
		name.StartsWith("bkg_", StringComparison.Ordinal) ||
		name.StartsWith("fnt_", StringComparison.Ordinal) ||
		name.StartsWith("font_", StringComparison.Ordinal) ||
		name.StartsWith("path_", StringComparison.Ordinal) ||
		name.StartsWith("pth_", StringComparison.Ordinal) ||
		name.StartsWith("tl_", StringComparison.Ordinal) ||
		name.StartsWith("timeline_", StringComparison.Ordinal) ||
		name.StartsWith("rm_", StringComparison.Ordinal) ||
		name.StartsWith("shd_", StringComparison.Ordinal);

	private static string RemapGmlRegex(string gml, Regex regex, Dictionary<int, int> remap)
	{
		if (remap.Count == 0)
			return gml;

		return regex.Replace(gml, m =>
		{
			if (!int.TryParse(m.Groups["value"].Value, out var value) ||
				!remap.TryGetValue(value, out var newValue))
			{
				return m.Value;
			}
			return m.Groups["fn"].Value + newValue.ToString(CultureInfo.InvariantCulture) + m.Groups["suffix"].Value;
		});
	}

	private static string RemapAssetIndicesAsm(string asm, PatchAssetRemaps remap)
	{
		if (!remap.HasAny) return asm;
		asm = RemapAsmContextualResourcePush(asm, AsmSpriteCallFirstArgRegex(), remap.Sprites);

		asm = AsmResourcePushRegex().Replace(asm, m =>
		{
			if (!int.TryParse(m.Groups["value"].Value, out var val))
				return m.Value;

			var map = m.Groups["type"].Value.ToLowerInvariant() switch
			{
				"object" or "gameobject" or "gameobjects" => remap.Objects,
				"sprite" or "sprites" => remap.Sprites,
				"sound" or "sounds" => remap.Sounds,
				"background" or "backgrounds" => remap.Backgrounds,
				"path" or "paths" => remap.Paths,
				"script" or "scripts" => remap.Scripts,
				"font" or "fonts" => remap.Fonts,
				"timeline" or "timelines" => remap.Timelines,
				"room" or "rooms" => remap.Rooms,
				"shader" or "shaders" => remap.Shaders,
				"extension" or "extensions" => remap.Extensions,
				"audiogroup" or "audiogroups" or "audio_group" or "audio_groups" => remap.AudioGroups,
				_ => []
			};

			if (map.TryGetValue(val, out var newVal))
				return m.Groups["prefix"].Value + newVal.ToString(CultureInfo.InvariantCulture) + m.Groups["suffix"].Value;
			return m.Value;
		});

		if (remap.Objects.Count == 0)
			return asm;

		return AsmObjectMemberReferenceRegex().Replace(asm, m =>
		{
			if (!int.TryParse(m.Groups["value"].Value, out var val) ||
				!remap.Objects.TryGetValue(val, out var newVal))
			{
				return m.Value;
			}
			return m.Groups["prefix"].Value + newVal.ToString(CultureInfo.InvariantCulture) + m.Groups["suffix"].Value;
		});
	}

	private static string RemapAsmContextualResourcePush(string asm, Regex regex, Dictionary<int, int> remap)
	{
		if (remap.Count == 0)
			return asm;

		return regex.Replace(asm, m =>
		{
			if (!int.TryParse(m.Groups["value"].Value, out var value) ||
				!remap.TryGetValue(value, out var newValue))
			{
				return m.Value;
			}

			return m.Groups["prefix"].Value + newValue.ToString(CultureInfo.InvariantCulture) + m.Groups["suffix"].Value;
		});
	}
}
