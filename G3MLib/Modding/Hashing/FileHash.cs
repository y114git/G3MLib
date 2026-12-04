using System.IO;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace G3MLib.Modding.Hashing;

public static class FileHash
{
	private const int BufferSize = 1024 * 1024;

	public static async Task<string> ComputeMd5Async(string filePath, CancellationToken cancellationToken = default)
	{
		using var handle = File.OpenHandle(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.SequentialScan);
		using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
		// Not pooled: a read still running after an exception may write into its buffer
		var current = new byte[BufferSize];
		var next = new byte[BufferSize];
		long offset = 0;
		var read = RandomAccess.Read(handle, current, offset);
		while (read > 0)
		{
			cancellationToken.ThrowIfCancellationRequested();
			offset += read;
			var pending = ReadAhead(handle, next, offset);
			md5.AppendData(current, 0, read);
			read = await pending.ConfigureAwait(false);
			(current, next) = (next, current);
		}
		return Convert.ToHexStringLower(md5.GetHashAndReset());
	}

	public static string ComputeMd5(string filePath)
	{
		using var handle = File.OpenHandle(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.SequentialScan);
		using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
		// Not pooled: a read still running after an exception may write into its buffer
		var current = new byte[BufferSize];
		var next = new byte[BufferSize];
		long offset = 0;
		var read = RandomAccess.Read(handle, current, offset);
		while (read > 0)
		{
			offset += read;
			var hashed = read;
			try
			{
				Parallel.Invoke(
					() => read = RandomAccess.Read(handle, next, offset),
					() => md5.AppendData(current, 0, hashed));
			}
			catch (AggregateException e)
			{
				// Callers catch the read error itself, as before the read ran on its own thread
				ExceptionDispatchInfo.Throw(e.InnerExceptions[0]);
				throw;
			}
			(current, next) = (next, current);
		}
		return Convert.ToHexStringLower(md5.GetHashAndReset());
	}

	// Reads the next block on another thread while the current one is hashed, so disk and hash time overlap.
	private static Task<int> ReadAhead(SafeFileHandle handle, byte[] buffer, long offset) =>
		Task.Run(() => RandomAccess.Read(handle, buffer, offset));

	public static bool HaveSameSize(string firstPath, string secondPath)
	{
		return new FileInfo(firstPath).Length == new FileInfo(secondPath).Length;
	}
}
