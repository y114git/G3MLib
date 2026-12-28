using System.Diagnostics;
using System.IO;
using G3MLib.Modding.Logging;

namespace G3MLib.Modding.XDelta;

public partial class XDeltaService
{
	private readonly string? _configuredPath;
	private readonly string? _xdeltaPath;
	private readonly TimeSpan _processTimeout;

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

	public Task<XDeltaResult> CreatePatchAsync(string originalPath, string modifiedPath, string outputPath) =>
		CreatePatchAsync(originalPath, modifiedPath, outputPath, CancellationToken.None);

	/// <summary>Creates a patch. Cancelling stops xdelta, deletes its partial output and throws <see cref="OperationCanceledException"/>.</summary>
	public async Task<XDeltaResult> CreatePatchAsync(string originalPath, string modifiedPath, string outputPath, CancellationToken cancellationToken)
	{
		if (!CanRunFiles)
			return FailedExecutableResult();
		if (!File.Exists(originalPath))
			return new XDeltaResult { Success = false, Error = "Original file not found: " + originalPath };
		if (!File.Exists(modifiedPath))
			return new XDeltaResult { Success = false, Error = "Modified file not found: " + modifiedPath };

		using var cancellation = ModdingCancellation.Begin(cancellationToken);
		return await RunFilesAsync("-e", originalPath, modifiedPath, outputPath).ConfigureAwait(false);
	}

	public Task<XDeltaResult> ApplyPatchAsync(string originalPath, string patchPath, string outputPath) =>
		ApplyPatchAsync(originalPath, patchPath, outputPath, CancellationToken.None);

	/// <summary>Applies a patch. Cancelling stops xdelta, deletes its partial output and throws <see cref="OperationCanceledException"/>.</summary>
	public async Task<XDeltaResult> ApplyPatchAsync(string originalPath, string patchPath, string outputPath, CancellationToken cancellationToken)
	{
		if (!CanRunFiles)
			return FailedExecutableResult();
		if (!File.Exists(originalPath))
			return new XDeltaResult { Success = false, Error = "Original file not found: " + originalPath };
		if (!File.Exists(patchPath))
			return new XDeltaResult { Success = false, Error = "Patch file not found: " + patchPath };

		using var cancellation = ModdingCancellation.Begin(cancellationToken);
		return await RunFilesAsync("-d", originalPath, patchPath, outputPath).ConfigureAwait(false);
	}

	public Task<XDeltaResult> ExecuteRawAsync(string[] args) => ExecuteRawAsync(args, CancellationToken.None);

	/// <summary>Runs xdelta with the given arguments. Cancelling stops it and throws <see cref="OperationCanceledException"/>.</summary>
	public async Task<XDeltaResult> ExecuteRawAsync(string[] args, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(args);
		if (_xdeltaPath == null)
			return FailedExecutableResult();
		using var cancellation = ModdingCancellation.Begin(cancellationToken);
		return await ExecuteXDeltaAsync(args).ConfigureAwait(false);
	}

#if MOBILE
	// Without a program the Android build makes and applies patches in process.
	private bool CanRunFiles => _xdeltaPath != null || string.IsNullOrWhiteSpace(_configuredPath);
#else
	private bool CanRunFiles => _xdeltaPath != null;
#endif

	private async Task<XDeltaResult> RunFilesAsync(string mode, string original, string input, string output)
	{
#if MOBILE
		if (_xdeltaPath == null)
			return await RunInProcessAsync(mode, original, input, output).ConfigureAwait(false);
#endif
		string? work = null;
		string? created = null;
		var success = false;
		try
		{
			original = Path.GetFullPath(original);
			input = Path.GetFullPath(input);
			output = Path.GetFullPath(output);
			if (Path.GetDirectoryName(output) is { Length: > 0 } directory)
				Directory.CreateDirectory(directory);
			if (!OperatingSystem.IsWindows() || !(NeedsAlias(original) || NeedsAlias(input) || NeedsAlias(output)))
			{
				created = File.Exists(output) ? null : output;
				var direct = await ExecuteXDeltaAsync([mode, "-s", original, input, output]).ConfigureAwait(false);
				success = direct.Success;
				return direct;
			}

			// Windows xdelta builds that read ANSI arguments can open a different file after a lossy conversion.
			work = Directory.CreateDirectory(Path.Combine(TempRoot.Path, "g3mlib-xdelta-" + Guid.NewGuid().ToString("N"))).FullName;
			original = await PrepareInputAsync(work, original, "original").ConfigureAwait(false);
			input = await PrepareInputAsync(work, input, "input").ConfigureAwait(false);
			var result = await ExecuteXDeltaAsync([mode, "-s", original, input, "result"], workingDirectory: work).ConfigureAwait(false);
			if (result.Success)
			{
				ModdingCancellation.Throw();
				File.Move(Path.Combine(work, "result"), output);
			}
			return result;
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			return new XDeltaResult { Success = false, Error = ex.Message };
		}
		finally
		{
			// a stopped or failed xdelta leaves a partial file that would look like a finished output
			if (created != null && !success)
			{
				try { File.Delete(created); }
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { LogService.Warning(ex.Message); }
			}
			if (work != null)
			{
				try { DirectoryMover.Delete(work); }
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { LogService.Warning(ex.Message); }
			}
		}
	}

	private static bool NeedsAlias(string path) => path.Length >= 260 || !System.Text.Ascii.IsValid(path);

	private static async Task<string> PrepareInputAsync(string directory, string path, string name)
	{
		if (!NeedsAlias(path)) return path;
		var relative = Path.GetRelativePath(directory, path);
		if (path.Length < 260 && !NeedsAlias(relative)) return relative;
		using var source = File.OpenRead(path);
		using var target = File.Create(Path.Combine(directory, name));
		await source.CopyToAsync(target, ModdingCancellation.Token).ConfigureAwait(false);
		return name;
	}

	private async Task<XDeltaResult> ExecuteXDeltaAsync(string[] args, string workingDirectory = "")
	{
		try
		{
			ProcessStartInfo startInfo = new()
			{
				FileName = _xdeltaPath,
				WorkingDirectory = workingDirectory,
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
				cancellation.ThrowIfCancellationRequested();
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
}

public sealed class XDeltaResult
{
	public bool Success { get; set; }
	public string? Error { get; set; }
	public string? Output { get; set; }
}
