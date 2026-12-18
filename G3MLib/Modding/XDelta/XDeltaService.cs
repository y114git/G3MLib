#if ANDROID
using System.IO;
using G3MLib.Modding.Logging;
using VCDiff.Decoders;
using VCDiff.Encoders;
using VCDiff.Includes;
using VCDiff.Shared;
#else
using System.Diagnostics;
using System.IO;
using G3MLib.Modding.Logging;
#endif

namespace G3MLib.Modding.XDelta;

public class XDeltaService
{
#if !ANDROID
	private readonly string? _configuredPath;
	private readonly string? _xdeltaPath;
	private readonly TimeSpan _processTimeout;
#endif

	public static string? DefaultExecutablePath { get => _defaultExecutablePath; set => _defaultExecutablePath = value; }
	private static volatile string? _defaultExecutablePath;
	private static readonly AsyncLocal<ExecutableScope?> CurrentExecutable = new();

	/// <summary>Overrides the xdelta executable for the current async operation without changing the process default.</summary>
	public static IDisposable UseExecutable(string executablePath)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
		var scope = new ExecutableScope(CurrentExecutable.Value, Path.GetFullPath(executablePath));
		CurrentExecutable.Value = scope;
		return scope;
	}

	private sealed class ExecutableScope(ExecutableScope? previous, string path) : IDisposable
	{
		public string Path { get; } = path;
		public void Dispose()
		{
			if (ReferenceEquals(CurrentExecutable.Value, this)) CurrentExecutable.Value = previous;
		}
	}

#if ANDROID
	public XDeltaService()
		: this(CurrentExecutable.Value?.Path ?? DefaultExecutablePath, TimeSpan.FromMinutes(5L))
	{
	}

	public XDeltaService(string? executablePath, TimeSpan processTimeout)
	{
	}

	// Keep instance signatures identical to the desktop API even though Android does not use per-instance executable paths.
#pragma warning disable CA1822
	public async Task<XDeltaResult> CreatePatchAsync(string originalPath, string modifiedPath, string outputPath)
	{
		if (!File.Exists(originalPath))
			return new XDeltaResult { Success = false, Error = "Original file not found: " + originalPath };
		if (!File.Exists(modifiedPath))
			return new XDeltaResult { Success = false, Error = "Modified file not found: " + modifiedPath };

		if (TryEnsureOutputDirectory(outputPath) is { } failure)
			return failure;

		var cancellation = ModdingCancellation.Token;
		return await Task.Run(() => EncodePatch(originalPath, modifiedPath, outputPath, cancellation), cancellation).ConfigureAwait(false);
	}

	public async Task<XDeltaResult> ApplyPatchAsync(string originalPath, string patchPath, string outputPath)
	{
		if (!File.Exists(originalPath))
			return new XDeltaResult { Success = false, Error = "Original file not found: " + originalPath };
		if (!File.Exists(patchPath))
			return new XDeltaResult { Success = false, Error = "Patch file not found: " + patchPath };

		if (TryEnsureOutputDirectory(outputPath) is { } failure)
			return failure;

		var cancellation = ModdingCancellation.Token;
		return await Task.Run(() => DecodePatch(originalPath, patchPath, outputPath, cancellation), cancellation).ConfigureAwait(false);
	}

	public Task<XDeltaResult> ExecuteRawAsync(string[] args)
	{
		ArgumentNullException.ThrowIfNull(args);
		return Task.FromResult(new XDeltaResult
		{
			Success = false,
			Error = "xdelta3 is not available on Android."
		});
	}
#pragma warning restore CA1822

	private static XDeltaResult EncodePatch(string originalPath, string modifiedPath, string outputPath, CancellationToken cancellation)
	{
		cancellation.ThrowIfCancellationRequested();
		var fullOutput = string.Empty;
		var outputCreated = false;
		try
		{
			var fullOriginal = Path.GetFullPath(originalPath);
			var fullModified = Path.GetFullPath(modifiedPath);
			fullOutput = Path.GetFullPath(outputPath);

			using var originalStream = new FileStream(fullOriginal, FileMode.Open, FileAccess.Read, FileShare.Read);
			using var modifiedStream = new FileStream(fullModified, FileMode.Open, FileAccess.Read, FileShare.Read);

			// VCDiff's encoder rejects zero-length inputs with ERROR; report this before creating an empty output file.
			if (originalStream.Length == 0)
				return new XDeltaResult { Success = false, Error = "Cannot create VCDIFF patch from an empty original file." };
			if (modifiedStream.Length == 0)
				return new XDeltaResult { Success = false, Error = "Cannot create VCDIFF patch for an empty modified file." };

			VCDiffResult result;
			using (var outputStream = new FileStream(fullOutput, FileMode.Create, FileAccess.Write, FileShare.None))
			{
				outputCreated = true;
				using var encoder = new VcEncoder(originalStream, modifiedStream, outputStream);
				// Write xdelta3-compatible Adler-32 window checksums so patches also decode with desktop xdelta3.
				result = encoder.Encode(interleaved: false, checksumFormat: ChecksumFormat.Xdelta3);
				outputStream.Flush();
			}

			if (cancellation.IsCancellationRequested)
			{
				TryDeletePartialOutput(fullOutput);
				cancellation.ThrowIfCancellationRequested();
			}

			if (result == VCDiffResult.SUCCESS)
				return new XDeltaResult { Success = true, Output = string.Empty };

			TryDeletePartialOutput(fullOutput);
			return new XDeltaResult { Success = false, Error = "Failed to create VCDIFF patch." };
		}
		catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
		{
			if (outputCreated)
				TryDeletePartialOutput(fullOutput);
			throw;
		}
		catch (Exception ex)
		{
			if (outputCreated)
				TryDeletePartialOutput(fullOutput);
			return new XDeltaResult { Success = false, Error = FormatVCDiffError(ex) };
		}
	}

	private static XDeltaResult DecodePatch(string originalPath, string patchPath, string outputPath, CancellationToken cancellation)
	{
		cancellation.ThrowIfCancellationRequested();
		var fullOutput = string.Empty;
		var outputCreated = false;
		try
		{
			var fullOriginal = Path.GetFullPath(originalPath);
			var fullPatch = Path.GetFullPath(patchPath);
			fullOutput = Path.GetFullPath(outputPath);

			using var originalStream = new FileStream(fullOriginal, FileMode.Open, FileAccess.Read, FileShare.Read);
			using var patchStream = new FileStream(fullPatch, FileMode.Open, FileAccess.Read, FileShare.Read);
			if (patchStream.Length == 0)
				return new XDeltaResult { Success = false, Error = "Patch file is empty." };

			VCDiffResult result;
			using (var outputStream = new FileStream(fullOutput, FileMode.Create, FileAccess.Write, FileShare.None))
			{
				outputCreated = true;
				using var decoder = new VcDecoder(originalStream, patchStream, outputStream);
				result = decoder.Decode(out _);
				outputStream.Flush();
			}

			if (cancellation.IsCancellationRequested)
			{
				TryDeletePartialOutput(fullOutput);
				cancellation.ThrowIfCancellationRequested();
			}

			if (result == VCDiffResult.SUCCESS)
				return new XDeltaResult { Success = true, Output = string.Empty };

			TryDeletePartialOutput(fullOutput);
			var error = result == VCDiffResult.EOD
				? "Failed to apply patch: unexpected end of patch file."
				: "Failed to apply patch: corrupt patch or mismatched source file.";
			return new XDeltaResult { Success = false, Error = error };
		}
		catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
		{
			if (outputCreated)
				TryDeletePartialOutput(fullOutput);
			throw;
		}
		catch (Exception ex)
		{
			if (outputCreated)
				TryDeletePartialOutput(fullOutput);
			return new XDeltaResult { Success = false, Error = FormatVCDiffError(ex) };
		}
	}

	private static string FormatVCDiffError(Exception ex)
	{
		if (ex is NotSupportedException)
		{
			if (ex.Message.Contains("Secondary compression id '1'", StringComparison.Ordinal))
				return "Unsupported xdelta secondary compression (DJW).";
			if (ex.Message.Contains("Secondary compression id '16'", StringComparison.Ordinal))
				return "Unsupported xdelta secondary compression (FGK).";
			return string.IsNullOrWhiteSpace(ex.Message) ? "Unsupported VCDIFF patch feature." : ex.Message;
		}
		if (ex is EndOfStreamException)
			return "Unexpected end of patch file.";
		return string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message;
	}

	private static void TryDeletePartialOutput(string outputPath)
	{
		try { File.Delete(outputPath); }
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { LogService.Warning(ex.Message); }
	}
#else
	public XDeltaService()
		: this(CurrentExecutable.Value?.Path ?? DefaultExecutablePath, TimeSpan.FromMinutes(5L))
	{
	}

	public XDeltaService(string? executablePath, TimeSpan processTimeout)
	{
		_configuredPath = executablePath;
		_xdeltaPath = !string.IsNullOrWhiteSpace(executablePath) && File.Exists(executablePath) ? Path.GetFullPath(executablePath) : null;
		_processTimeout = processTimeout;
	}

	public async Task<XDeltaResult> CreatePatchAsync(string originalPath, string modifiedPath, string outputPath)
	{
		if (_xdeltaPath == null)
			return FailedExecutableResult();
		if (!File.Exists(originalPath))
			return new XDeltaResult { Success = false, Error = "Original file not found: " + originalPath };
		if (!File.Exists(modifiedPath))
			return new XDeltaResult { Success = false, Error = "Modified file not found: " + modifiedPath };

		if (TryEnsureOutputDirectory(outputPath) is { } failure)
			return failure;
		return await ExecuteXDeltaAsync(["-e", "-s", Path.GetFullPath(originalPath), Path.GetFullPath(modifiedPath), Path.GetFullPath(outputPath)], outputPath).ConfigureAwait(false);
	}

	public async Task<XDeltaResult> ApplyPatchAsync(string originalPath, string patchPath, string outputPath)
	{
		if (_xdeltaPath == null)
			return FailedExecutableResult();
		if (!File.Exists(originalPath))
			return new XDeltaResult { Success = false, Error = "Original file not found: " + originalPath };
		if (!File.Exists(patchPath))
			return new XDeltaResult { Success = false, Error = "Patch file not found: " + patchPath };

		if (TryEnsureOutputDirectory(outputPath) is { } failure)
			return failure;
		return await ExecuteXDeltaAsync(["-d", "-s", Path.GetFullPath(originalPath), Path.GetFullPath(patchPath), Path.GetFullPath(outputPath)], outputPath).ConfigureAwait(false);
	}

	public Task<XDeltaResult> ExecuteRawAsync(string[] args)
	{
		ArgumentNullException.ThrowIfNull(args);
		return _xdeltaPath == null ? Task.FromResult(FailedExecutableResult()) : ExecuteXDeltaAsync(args);
	}

	private async Task<XDeltaResult> ExecuteXDeltaAsync(string[] args, string? outputPath = null)
	{
		try
		{
			ProcessStartInfo startInfo = new()
			{
				FileName = _xdeltaPath,
				UseShellExecute = false,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				CreateNoWindow = true
			};
			foreach (var arg in args)
				startInfo.ArgumentList.Add(arg);

			using var process = Process.Start(startInfo);
			if (process == null)
				return new XDeltaResult { Success = false, Error = "Failed to start xdelta process" };

			var outputTask = process.StandardOutput.ReadToEndAsync();
			var errorTask = process.StandardError.ReadToEndAsync();
			var cancellation = ModdingCancellation.Token;
			using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
			timeoutCts.CancelAfter(_processTimeout);
			try
			{
				await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				try
				{
					process.Kill(entireProcessTree: true);
					await process.WaitForExitAsync().ConfigureAwait(false);
				}
				catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
				{
					// the process already exited, the timeout or cancellation below still applies
				}
				if (cancellation.IsCancellationRequested)
				{
					// a killed xdelta leaves a partial file that would look like a finished output
					if (outputPath != null)
					{
						try { File.Delete(outputPath); }
						catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { LogService.Warning(ex.Message); }
					}
					cancellation.ThrowIfCancellationRequested();
				}
				return new XDeltaResult
				{
					Success = false,
					Error = $"xdelta timed out after {_processTimeout.TotalSeconds:F0}s and was terminated",
					Output = await outputTask.WaitAsync(TimeSpan.FromSeconds(2L)).ConfigureAwait(false) + await errorTask.WaitAsync(TimeSpan.FromSeconds(2L)).ConfigureAwait(false)
				};
			}

			var output = await outputTask.ConfigureAwait(false);
			var error = await errorTask.ConfigureAwait(false);
			if (process.ExitCode == 0)
				return new XDeltaResult { Success = true, Output = output + error };

			var exitMessage = $"xdelta exited with code {process.ExitCode}";
			return new XDeltaResult
			{
				Success = false,
				Error = string.IsNullOrEmpty(error) ? exitMessage : error.TrimEnd() + Environment.NewLine + exitMessage,
				Output = output
			};
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			return new XDeltaResult { Success = false, Error = ex.Message };
		}
	}

	private XDeltaResult FailedExecutableResult() => new()
	{
		Success = false,
		Error = string.IsNullOrWhiteSpace(_configuredPath) ? "xdelta executable path is not configured" : "xdelta executable not found: " + _configuredPath
	};
#endif

	private static void EnsureOutputDirectory(string outputPath)
	{
		var outputDirectory = Path.GetDirectoryName(outputPath);
		if (!string.IsNullOrEmpty(outputDirectory))
			Directory.CreateDirectory(outputDirectory);
	}

	private static XDeltaResult? TryEnsureOutputDirectory(string outputPath)
	{
		try
		{
			EnsureOutputDirectory(outputPath);
			return null;
		}
		catch (Exception ex)
		{
			return new XDeltaResult { Success = false, Error = ex.Message };
		}
	}
}

public sealed class XDeltaResult
{
	public bool Success { get; set; }
	public string? Error { get; set; }
	public string? Output { get; set; }
}
