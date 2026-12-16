using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using G3MLib.DataFile;
using G3MLib.DataFile.Util;

namespace G3MLib.Modding.Caching;

public static class G3MCacheService
{
	private const int Schema = G3MCacheManifest.CurrentSchema;

	private const string ManifestEntryName = "g3mcache.json";

	private const string AnalysisEntryName = "data_analysis.json";

	private static readonly JsonSerializerOptions JsonOptions = new()
	{
		WriteIndented = false
	};

	public static G3MDataAnalysisCache? TryReadDataCache(string sourcePath, G3MCacheOptions? options)
	{
		bool shouldAppend;
		try
		{
			var analysis = TryReadAnalysis(sourcePath, options);
			if (analysis?.DataInfo == null || analysis.ResourceHashes.Count == 0)
			{
				return null;
			}
			var handler = new LogInterpolatedStringHandler(33, 1, out shouldAppend);
			if (shouldAppend)
			{
				handler.AppendLiteral("[Cache] Using analysis cache for ");
				handler.AppendFormatted(Path.GetFileName(sourcePath));
			}
			LogService.Log(ref handler);
			return analysis;
		}
		catch (Exception ex)
		{
			var logMessage2 = new LogInterpolatedStringHandler(36, 2, out shouldAppend);
			if (shouldAppend)
			{
				logMessage2.AppendLiteral("[Cache] Ignored invalid cache for ");
				logMessage2.AppendFormatted(Path.GetFileName(sourcePath));
				logMessage2.AppendLiteral(": ");
				logMessage2.AppendFormatted(ex.Message);
			}
			LogService.Log(ref logMessage2);
			return null;
		}
	}

	public static G3MDataInfoSnapshot? TryReadDataInfoSnapshot(string sourcePath, G3MCacheOptions? options)
	{
		bool shouldAppend;
		try
		{
			var analysis = TryReadAnalysis(sourcePath, options);
			if (analysis?.InfoSnapshot == null)
			{
				return null;
			}
			var handler = new LogInterpolatedStringHandler(29, 1, out shouldAppend);
			if (shouldAppend)
			{
				handler.AppendLiteral("[Cache] Using info cache for ");
				handler.AppendFormatted(Path.GetFileName(sourcePath));
			}
			LogService.Log(ref handler);
			return analysis.InfoSnapshot;
		}
		catch (Exception ex)
		{
			var logMessage2 = new LogInterpolatedStringHandler(41, 2, out shouldAppend);
			if (shouldAppend)
			{
				logMessage2.AppendLiteral("[Cache] Ignored invalid info cache for ");
				logMessage2.AppendFormatted(Path.GetFileName(sourcePath));
				logMessage2.AppendLiteral(": ");
				logMessage2.AppendFormatted(ex.Message);
			}
			LogService.Log(ref logMessage2);
			return null;
		}
	}

	public static DataFileInfo? TryReadDataFileInfo(string sourcePath, G3MCacheOptions? options)
	{
		try
		{
			return TryReadAnalysis(sourcePath, options)?.DataInfo;
		}
		catch
		{
			return null;
		}
	}

	private static G3MDataAnalysisCache? TryReadAnalysis(string sourcePath, G3MCacheOptions? options)
	{
		if (options == null || !options.CanRead)
		{
			return null;
		}
		var cachePath = GetCachePath(options.ReadDirectory, sourcePath);
		if (!File.Exists(cachePath))
		{
			return null;
		}
		using var zip = ZipFile.OpenRead(cachePath);
		var manifest = ReadJson<G3MCacheManifest>(zip, ManifestEntryName);
		if (!IsValidForSource(manifest, sourcePath))
		{
			return null;
		}
		var analysis = ReadJson<G3MDataAnalysisCache>(zip, AnalysisEntryName);
		if (analysis?.DataInfo != null)
		{
			analysis.DataInfo.AudioGroupFiles = manifest?.AudioGroups?.Select(stamp => stamp.File).ToList();
		}
		if (analysis?.Content is { } content)
		{
			Resources.ResourceHashService.Remember(new Resources.ResourceHashSet { Hashes = analysis.ResourceHashes, Content = content, ExternalFiles = analysis.ExternalFiles ?? [] });
		}
		return analysis;
	}

	public static async Task WriteDataInfoCacheAsync(string sourcePath, G3MDataInfoSnapshot infoSnapshot, G3MCacheOptions? options)
	{
		ArgumentNullException.ThrowIfNull(infoSnapshot);
		if (options != null && options.CanWrite)
		{
			var existingAnalysis = TryReadDataCache(sourcePath, options);
			if (existingAnalysis != null)
			{
				await WriteDataCacheAsync(sourcePath, existingAnalysis.DataInfo, existingAnalysis.ResourceHashes, existingAnalysis.ResourceNameCounts, ToReadOnlyOrderNames(existingAnalysis.OrderSensitiveNames), options, infoSnapshot).ConfigureAwait(false);
				return;
			}
			var dataFileInfo = new DataFileInfo
			{
				Filename = infoSnapshot.File,
				Size = infoSnapshot.Size
			};
			var dataFileInfo2 = dataFileInfo;
			dataFileInfo2.Md5 = await HashService.ComputeFileHashAsync(sourcePath).ConfigureAwait(false);
			dataFileInfo.BytecodeVersion = infoSnapshot.BytecodeVersion;
			dataFileInfo.GmsVersion = infoSnapshot.Version;
			dataFileInfo.GeneralInfo = infoSnapshot.GeneralInfo;
			dataFileInfo.AudioGroupFiles = infoSnapshot.AudioGroupFiles;
			await WriteDataCacheAsync(sourcePath, dataFileInfo, [], [], new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase), options, infoSnapshot).ConfigureAwait(false);
		}
	}

	public static async Task WriteDataCacheAsync(string sourcePath, DataFileInfo dataInfo, Dictionary<string, Dictionary<string, string>> resourceHashes, Dictionary<string, Dictionary<string, int>> resourceNameCounts, Dictionary<string, IReadOnlyList<string>> orderSensitiveNames, G3MCacheOptions? options, G3MDataInfoSnapshot? infoSnapshot = null)
	{
		// The content checks travel with the hashes they were made with (see ResourceHashService.SetOf).
		var hashSet = Resources.ResourceHashService.SetOf(resourceHashes);
		var content = hashSet?.Content;
		var externalFiles = hashSet?.ExternalFiles;
		ArgumentNullException.ThrowIfNull(dataInfo);
		if (options == null || !options.CanWrite)
		{
			return;
		}
		string? tempPath = null;
		bool shouldAppend;
		try
		{
			Directory.CreateDirectory(options.WriteDirectory);
			var cachePath = GetCachePath(options.WriteDirectory, sourcePath);
			infoSnapshot ??= TryReadDataInfoSnapshot(sourcePath, options);
			tempPath = $"{cachePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
			var info = new FileInfo(sourcePath);
			var manifest = new G3MCacheManifest
			{
				Schema = Schema,
				CreatedAt = DateTime.UtcNow.ToString("O"),
				Tool = new Patching.ToolInfo
				{
					Name = ModdingMetadata.ToolName,
					Version = ModdingMetadata.ToolVersion
				},
				SourceFile = Path.GetFileName(sourcePath),
				SourceSize = info.Length,
				SourceLastWriteUtcTicks = info.LastWriteTimeUtc.Ticks,
				SourceMd5 = dataInfo.Md5,
				AudioGroups = CollectAudioGroupStamps(sourcePath, dataInfo.AudioGroupFiles),
				ExternalFiles = externalFiles is null ? null : [.. externalFiles]
			};
			var analysis = new G3MDataAnalysisCache
			{
				DataInfo = dataInfo,
				ResourceHashes = resourceHashes,
				ResourceNameCounts = resourceNameCounts,
				OrderSensitiveNames = orderSensitiveNames.ToDictionary<KeyValuePair<string, IReadOnlyList<string>>, string, List<string>>(kvp => kvp.Key, kvp => [.. kvp.Value], StringComparer.OrdinalIgnoreCase),
				InfoSnapshot = infoSnapshot,
				Content = content,
				ExternalFiles = externalFiles is null ? null : [.. externalFiles]
			};
			using (var zip = await ZipFile.OpenAsync(tempPath, ZipArchiveMode.Create).ConfigureAwait(false))
			{
				WriteJson(zip, "g3mcache.json", manifest);
				WriteJson(zip, "data_analysis.json", analysis);
			}
			File.Move(tempPath, cachePath, overwrite: true);
			await Task.CompletedTask.ConfigureAwait(false);
			var handler = new LogInterpolatedStringHandler(33, 1, out shouldAppend);
			if (shouldAppend)
			{
				handler.AppendLiteral("[Cache] Wrote analysis cache for ");
				handler.AppendFormatted(Path.GetFileName(sourcePath));
			}
			LogService.Log(ref handler);
		}
		catch (Exception ex)
		{
			var logMessage2 = new LogInterpolatedStringHandler(36, 2, out shouldAppend);
			if (shouldAppend)
			{
				logMessage2.AppendLiteral("[Cache] Could not write cache for ");
				logMessage2.AppendFormatted(Path.GetFileName(sourcePath));
				logMessage2.AppendLiteral(": ");
				logMessage2.AppendFormatted(ex.Message);
			}
			LogService.Log(ref logMessage2);
		}
		finally
		{
			if (tempPath != null)
			{
				try
				{
					File.Delete(tempPath);
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					LogService.Warning(ex.Message);
				}
			}
		}
	}

	public static Dictionary<string, IReadOnlyList<string>> ToReadOnlyOrderNames(Dictionary<string, List<string>> names)
	{
		return names.ToDictionary<KeyValuePair<string, List<string>>, string, IReadOnlyList<string>>(kvp => kvp.Key, kvp => kvp.Value, StringComparer.OrdinalIgnoreCase);
	}

	public static G3MDataInfoSnapshot BuildInfoSnapshot(string sourcePath, GameMakerData data)
	{
		ArgumentNullException.ThrowIfNull(data);
		var generalInfo = data.GeneralInfo;
		var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
		{
			["Sprites"] = data.Sprites?.Count ?? 0,
			["Sounds"] = data.Sounds?.Count ?? 0,
			["Code"] = data.Code?.Count ?? 0,
			["GameObjects"] = data.GameObjects?.Count ?? 0,
			["Rooms"] = data.Rooms?.Count ?? 0,
			["Backgrounds"] = data.Backgrounds?.Count ?? 0,
			["Fonts"] = data.Fonts?.Count ?? 0,
			["Scripts"] = data.Scripts?.Count ?? 0,
			["Shaders"] = data.Shaders?.Count ?? 0,
			["Paths"] = data.Paths?.Count ?? 0,
			["Timelines"] = data.Timelines?.Count ?? 0,
			["Extensions"] = data.Extensions?.Count ?? 0,
			["Variables"] = data.Variables?.Count ?? 0,
			["Functions"] = data.Functions?.Count ?? 0,
			["Strings"] = data.Strings?.Count ?? 0,
			["AudioGroups"] = data.AudioGroups?.Count ?? 0,
			["EmbeddedTextures"] = data.EmbeddedTextures?.Count ?? 0,
			["TexturePageItems"] = data.TexturePageItems?.Count ?? 0,
			["TextureGroupInfo"] = data.TextureGroupInfo?.Count ?? 0,
			["Tilesets"] = data.Backgrounds?.Count ?? 0
		};
		var topLevelCode = data.Code?.Count(c => c?.ParentEntry == null) ?? 0;
		var obj = new G3MDataInfoSnapshot
		{
			File = Path.GetFileName(sourcePath),
			Size = new FileInfo(sourcePath).Length,
			Game = generalInfo?.DisplayName?.Content ?? "Unknown",
			BytecodeVersion = generalInfo?.BytecodeVersion ?? 0,
			Version = GeneralInfoUtil.GetVersionDisplay(generalInfo),
			GeneralInfo = GeneralInfoUtil.ExtractGeneralInfo(data),
			ResourceCounts = counts,
			VariablesByInstanceType = (from g in (data.Variables ?? []).GroupBy(v => v.InstanceType.ToString())
									   orderby g.Count() descending
									   select g).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal),
			FirstFunction = (data.Functions == null || data.Functions.Count <= 0) ? null : data.Functions[0]?.Name?.Content
		};
		object lastFunction;
		if (data.Functions == null || data.Functions.Count <= 0)
		{
			lastFunction = null;
		}
		else
		{
			var functions = data.Functions;
			lastFunction = functions[functions.Count - 1]?.Name?.Content;
		}
		obj.LastFunction = (string?)lastFunction;
		obj.TopLevelCodeCount = topLevelCode;
		obj.ChildCodeCount = (data.Code?.Count ?? 0) - topLevelCode;
		obj.AudioGroups = data.AudioGroups?.Select(g => g?.Name?.Content ?? "?").ToList() ?? [];
		obj.AudioGroupFiles = [.. PatchInputService.ExternalAudioGroupPaths(data)];
		obj.Extensions = data.Extensions?.Select(e => e?.Name?.Content ?? "?").ToList() ?? [];
		obj.RoomOrderPreview = (from r in (generalInfo?.RoomOrder ?? []).Take(10)
								select r?.Resource?.Name?.Content ?? "?").ToList();
		obj.RoomOrderCount = (generalInfo?.RoomOrder?.Count).GetValueOrDefault();
		return obj;
	}

	private static bool IsValidForSource(G3MCacheManifest? manifest, string sourcePath)
	{
		if (manifest == null || manifest.Schema != Schema || !string.Equals(manifest.SourceKind, "data", StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}
		if (manifest.AudioGroups == null || !AudioGroupsMatch(manifest.AudioGroups, CollectAudioGroupStamps(sourcePath, manifest.AudioGroups.Select(stamp => stamp.File))))
		{
			return false;
		}
		// A texture page or sound file that changed, appeared or went away since the hashes were made leaves them out of date.
		if (manifest.ExternalFiles?.Exists(file => !ExternalFileMatches(file)) == true)
		{
			return false;
		}
		var info = new FileInfo(sourcePath);
		if (info.Length != manifest.SourceSize)
		{
			return false;
		}
		if (!string.IsNullOrWhiteSpace(manifest.SourceMd5))
		{
			return string.Equals(HashService.ComputeFileHash(sourcePath), manifest.SourceMd5, StringComparison.OrdinalIgnoreCase);
		}
		return info.LastWriteTimeUtc.Ticks == manifest.SourceLastWriteUtcTicks;
	}

	private static List<G3MCacheAudioGroupStamp> CollectAudioGroupStamps(string sourcePath, IEnumerable<string>? knownFiles)
	{
		var dataDir = Path.GetDirectoryName(Path.GetFullPath(sourcePath));
		if (string.IsNullOrWhiteSpace(dataDir) || !Directory.Exists(dataDir))
		{
			return [];
		}
		var options = new EnumerationOptions
		{
			MatchCasing = MatchCasing.CaseInsensitive,
			RecurseSubdirectories = false
		};
		// Custom audio group paths are only known from the data file, so writers pass them in and readers reuse the recorded list.
		var files = Directory.EnumerateFiles(dataDir, "audiogroup*.dat", options)
			.Select(path => Path.GetFileName(path))
			.Concat(knownFiles ?? [])
			.Distinct(StringComparer.OrdinalIgnoreCase);
		List<G3MCacheAudioGroupStamp> stamps = [];
		foreach (var file in files)
		{
			var path = Path.GetFullPath(Path.Combine(dataDir, file));
			if (!Paths.IsWithinDirectory(dataDir, path))
			{
				continue;
			}
			var info = new FileInfo(path);
			stamps.Add(new G3MCacheAudioGroupStamp
			{
				File = file,
				Size = info.Exists ? info.Length : -1,
				LastWriteUtcTicks = info.Exists ? info.LastWriteTimeUtc.Ticks : 0
			});
		}
		stamps.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.File, b.File));
		return stamps;
	}

	private static bool ExternalFileMatches(Resources.ExternalFile file)
	{
		try
		{
			var info = new FileInfo(file.Path);
			return info.Exists ? info.Length == file.Size && info.LastWriteTimeUtc.Ticks == file.LastWriteUtcTicks : file.Size < 0;
		}
		catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
		{
			// A path the cache cannot check means the hashes are made again.
			return false;
		}
	}

	private static bool AudioGroupsMatch(List<G3MCacheAudioGroupStamp> cached, List<G3MCacheAudioGroupStamp> current)
	{
		return cached.Count == current.Count
			&& cached.OrderBy(stamp => stamp.File, StringComparer.OrdinalIgnoreCase).Zip(current).All(pair =>
				string.Equals(pair.First.File, pair.Second.File, StringComparison.OrdinalIgnoreCase)
				&& pair.First.Size == pair.Second.Size
				&& pair.First.LastWriteUtcTicks == pair.Second.LastWriteUtcTicks);
	}

	private static string GetCachePath(string directory, string sourcePath)
	{
		var info = new FileInfo(sourcePath);
		var identity = $"{Path.GetFullPath(sourcePath).ToUpperInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
		var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..24];
		var safeName = Path.GetFileNameWithoutExtension(sourcePath);
		var invalidFileNameChars = Path.GetInvalidFileNameChars();
		foreach (var c in invalidFileNameChars)
		{
			safeName = safeName.Replace(c, '_');
		}
		return Path.Combine(directory, safeName + "_" + hash + ".g3mcache");
	}

	private static T? ReadJson<T>(ZipArchive zip, string entryName)
	{
		var entry = zip.GetEntry(entryName);
		if (entry == null)
		{
			return default;
		}
		using var stream = entry.Open();
		return JsonSerializer.Deserialize<T>(stream, JsonOptions);
	}

	private static void WriteJson<T>(ZipArchive zip, string entryName, T value)
	{
		using var stream = zip.CreateEntry(entryName, CompressionLevel.Fastest).Open();
		JsonSerializer.Serialize(stream, value, JsonOptions);
	}
}
