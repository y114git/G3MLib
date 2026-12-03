using System.IO;
using G3MLib.DataFile;

namespace G3MLib.Modding.Patching;

public static class PatchInputService
{
	/// <summary>Copies a data file and its external audio groups, restoring replaced files if committing an output fails.</summary>
	public static void CopyDataFile(string sourcePath, string outputPath)
		=> WriteOutput(outputPath, staged =>
		{
			File.Copy(sourcePath, staged);
			CopyExternalAudioGroups(sourcePath, staged);
		});

	/// <summary>Writes and validates a data file, retaining existing output audio groups and copying missing groups from the source.</summary>
	public static void WriteDataFile(GameMakerData data, string outputPath, string? sourcePath = null)
		=> WriteOutput(outputPath, staged =>
		{
			using (var stream = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
			{
				GameMakerIO.Write(stream, data);
				stream.Flush(flushToDisk: true);
			}
			var audioGroups = ExternalAudioGroupPaths(data).ToArray();
			CopyExternalAudioGroups(outputPath, staged, audioGroups);
			if (sourcePath is not null) CopyExternalAudioGroups(sourcePath, staged, audioGroups);
		});

	private static void WriteOutput(string outputPath, Action<string> write)
	{
		var destination = Path.GetFullPath(outputPath);
		var directory = Path.GetDirectoryName(destination);
		Directory.CreateDirectory(directory);
		var stagingDirectory = Path.Combine(directory, ".g3mlib-output-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(stagingDirectory);
		try
		{
			var staged = Path.Combine(stagingDirectory, Path.GetFileName(destination));
			write(staged);
			CommitDataFile(staged, destination);
		}
		finally
		{
			try { DirectoryMover.Delete(stagingDirectory); }
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { LogService.Warning(ex.Message); }
		}
	}

	internal static void CommitDataFile(string stagedPath, string outputPath)
	{
		var sourceDirectory = Path.GetDirectoryName(Path.GetFullPath(stagedPath));
		var destinationDirectory = Path.GetDirectoryName(Path.GetFullPath(outputPath));
		var files = new List<(string Source, string Destination)>();
		foreach (var relativePath in AudioGroupPathsOf(stagedPath))
		{
			var source = GetSafeAudioGroupPath(sourceDirectory, relativePath) ?? throw new InvalidDataException("Audio group path escapes the data directory.");
			var destination = GetSafeAudioGroupPath(destinationDirectory, relativePath) ?? throw new InvalidDataException("Audio group path escapes the output directory.");
			if (File.Exists(source)) files.Add((source, destination));
		}
		files.Add((stagedPath, outputPath));
		OutputFileCommit.Commit(files);
	}

	/// <summary>The external audio group paths of a data file, without parsing it again when it was just validated.</summary>
	private static string[] AudioGroupPathsOf(string dataPath)
	{
		if (ValidatedDataFiles.TryGet(dataPath, out var known))
			return known;

		using var stream = File.OpenRead(dataPath);
		using var data = GameMakerIO.Read(stream);
		return [.. ExternalAudioGroupPaths(data)];
	}

	internal static IEnumerable<string> ExternalAudioGroupPaths(GameMakerData data) =>
		data.AudioGroups?.Select((group, index) => (Group: group, Index: index))
			.Where(item => item.Index > 0)
			.Select(item => string.IsNullOrWhiteSpace(item.Group?.Path?.Content) ? $"audiogroup{item.Index}.dat" : item.Group.Path.Content)
			.Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal) ?? [];

	public static bool IsXDelta(string path)
	{
		var extension = Path.GetExtension(path);
		return extension.Equals(".xdelta", StringComparison.OrdinalIgnoreCase) || extension.Equals(".vcdiff", StringComparison.OrdinalIgnoreCase);
	}

	public static async Task<string> MaterializeDataAsync(string originalPath, string inputPath, string tempDir)
	{
		using var validatedFiles = ValidatedDataFiles.Begin();
		if (!File.Exists(originalPath))
		{
			throw new FileNotFoundException("Original data file not found", originalPath);
		}
		if (!File.Exists(inputPath))
		{
			throw new FileNotFoundException("Patch input not found", inputPath);
		}
		Directory.CreateDirectory(tempDir);
		var ext = Path.GetExtension(inputPath).ToLowerInvariant();
		var output = Path.Combine(tempDir, $"materialized_{Guid.NewGuid():N}{Path.GetExtension(originalPath)}");
		if (DataFileExtensionUtil.IsDataFile(inputPath))
		{
			ValidateDataFile(inputPath, inputPath);
			return inputPath;
		}
		if (IsXDelta(inputPath))
		{
			var result = await new XDeltaService().ApplyPatchAsync(originalPath, inputPath, output).ConfigureAwait(false);
			if (!result.Success)
			{
				throw new InvalidOperationException("Failed to apply xdelta '" + Path.GetFileName(inputPath) + "': " + result.Error);
			}
			CopyExternalAudioGroups(originalPath, output);
		}
		else
		{
			if (ext == ".csx")
			{
				throw new NotSupportedException("CSX inputs require a scripting host; materialize the data file before invoking G3MLib.");
			}
			if (ext is not ".g3mpatch" and not ".zip")
			{
				throw new NotSupportedException($"Unsupported patch input '{Path.GetFileName(inputPath)}' ({ext}). Supported: .g3mpatch, .xdelta, .vcdiff, .csx and GameMaker data files.");
			}
			var patchResult = await PatchService.ApplyPatchAsync(originalPath, inputPath, output).ConfigureAwait(false);
			if (!patchResult.Success)
			{
				throw new InvalidOperationException("Failed to apply patch '" + Path.GetFileName(inputPath) + "': " + patchResult.Error);
			}
			CopyExternalAudioGroups(originalPath, output);
		}
		ValidateDataFile(output, inputPath);
		return output;
	}

	private static void ValidateDataFile(string dataPath, string inputPath)
	{
		try
		{
			if (ValidatedDataFiles.TryGet(dataPath, out _))
				return;

			using var stream = new FileStream(dataPath, FileMode.Open, FileAccess.Read, FileShare.Read);
			using (GameMakerIO.Read(stream))
			{
			}
		}
		catch (Exception ex)
		{
			if (!string.Equals(dataPath, inputPath, StringComparison.OrdinalIgnoreCase))
			{
				try
				{
					File.Delete(dataPath);
				}
				catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
				{
					LogService.Warning(cleanupEx.Message);
				}
			}
			throw new InvalidDataException("Validation failed for materialized input '" + Path.GetFileName(inputPath) + "': " + ex.Message, ex);
		}
	}

	/// <summary>Copies missing external audio groups beside a materialized data file, preserving groups already written there.</summary>
	public static void CopyExternalAudioGroups(string sourceDataPath, string materializedDataPath)
	{
		CopyExternalAudioGroups(sourceDataPath, materializedDataPath, AudioGroupPathsOf(materializedDataPath));
	}

	private static void CopyExternalAudioGroups(string sourceDataPath, string materializedDataPath, IEnumerable<string> audioGroupPaths)
	{
		var sourceDir = Path.GetDirectoryName(Path.GetFullPath(sourceDataPath));
		var materializedDir = Path.GetDirectoryName(Path.GetFullPath(materializedDataPath));
		if (string.IsNullOrWhiteSpace(sourceDir) || string.IsNullOrWhiteSpace(materializedDir))
		{
			return;
		}
		foreach (var relativePath in audioGroupPaths)
		{
			var sourcePath = GetSafeAudioGroupPath(sourceDir, relativePath) ?? throw new InvalidDataException("Audio group path escapes the data directory.");
			var destinationPath = GetSafeAudioGroupPath(materializedDir, relativePath) ?? throw new InvalidDataException("Audio group path escapes the output directory.");
			if (File.Exists(sourcePath) && !File.Exists(destinationPath))
			{
				Directory.CreateDirectory(Path.GetDirectoryName(destinationPath));
				File.Copy(sourcePath, destinationPath);
			}
		}
	}

	private static string? GetSafeAudioGroupPath(string baseDirectory, string relativePath)
	{
		try
		{
			var root = Path.GetFullPath(baseDirectory).TrimEnd(
			[
				Path.DirectorySeparatorChar,
				Path.AltDirectorySeparatorChar
			]);
			var path = Path.GetFullPath(Path.Combine(root, relativePath));
			return DataFile.Util.Paths.IsWithinDirectory(root, path) ? path : null;
		}
		catch
		{
			return null;
		}
	}
}
