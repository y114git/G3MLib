using G3MLib.Modding.XDelta;

namespace G3MLib.Tests;

public sealed class XDeltaServiceTests
{
    [Fact]
    public async Task ScopedExecutablesRemainIsolatedAcrossAwait()
    {
        static async Task Check(string name)
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + name);
            using (XDeltaService.UseExecutable(path))
            {
                await Task.Yield();
                var result = await new XDeltaService().ExecuteRawAsync([]);
                Assert.Equal("xdelta executable not found: " + path, result.Error);
            }
        }
        await Task.WhenAll(Check("first"), Check("second"));
    }

    [Fact("XDeltaServiceTests.cs", 11)]
    public async Task CreatePatchReportsConfiguredMissingExecutable()
    {
        var missingExecutable = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var service = new XDeltaService(missingExecutable, TimeSpan.FromSeconds(1));

        var result = await service.CreatePatchAsync("original.win", "modified.win", "output.xdelta", TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal($"xdelta executable not found: {missingExecutable}", result.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WindowsPatchesUseShortAsciiArgumentsAndKeepExistingOutput(bool create)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("g3mlib-xdelta-test-");
        try
        {
            var tool = Path.Combine(root.FullName, "xdelta.cmd");
            var files = root.CreateSubdirectory("Łódź 漢字").FullName;
            var original = Path.Combine(files, "data.win");
            var input = Path.Combine(files, "rozdzial 1.xdelta");
            var output = Path.Combine(files, "wynik.bin");
            var token = TestContext.Current.CancellationToken;
            await File.WriteAllTextAsync(tool, "@echo off\r\nif not exist \"%~3\" exit /b 1\r\nif exist \"%~5\" exit /b 2\r\ntype \"%~4\" > \"%~5\"\r\necho %*\r\n", token);
            await File.WriteAllTextAsync(original, "source", token);
            await File.WriteAllTextAsync(input, "changed", token);
            var service = new XDeltaService(tool, TimeSpan.FromSeconds(15));
            Task<XDeltaResult> Run() => create
                ? service.CreatePatchAsync(original, input, output, token)
                : service.ApplyPatchAsync(original, input, output, token);

            var result = await Run();
            Assert.True(result.Success, result.Error);
            Assert.Matches(@"^-[ed] -s [ -~]+$", result.Output.Trim());
            Assert.DoesNotContain('?', result.Output);
            Assert.Equal("changed", await File.ReadAllTextAsync(output, token));
            await File.WriteAllTextAsync(output, "keep", token);
            Assert.False((await Run()).Success);
            Assert.Equal("keep", await File.ReadAllTextAsync(output, token));
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedOrCancelledRunLeavesNoPartialOutput(bool cancel)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("g3mlib-xdelta-test-");
        try
        {
            var tool = Path.Combine(root.FullName, "xdelta.cmd");
            var original = Path.Combine(root.FullName, "data.win");
            var output = Path.Combine(root.FullName, "output.bin");
            var token = TestContext.Current.CancellationToken;
            await File.WriteAllTextAsync(tool, "@echo off\r\necho partial > \"%~5\"\r\n" + (cancel ? "ping -n 60 127.0.0.1 > nul" : "exit /b 1") + "\r\n", token);
            await File.WriteAllTextAsync(original, "source", token);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            var run = new XDeltaService(tool, TimeSpan.FromSeconds(30)).ApplyPatchAsync(original, original, output, cancellation.Token);
            if (cancel)
            {
                while (!File.Exists(output)) await Task.Delay(20, token);
                await cancellation.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            }
            else Assert.False((await run).Success);
            Assert.False(File.Exists(output));
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PatchOperationsReportOutputDirectoryFailures(bool apply)
    {
        var directory = Path.Combine(Path.GetTempPath(), "G3MLibTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var original = Path.Combine(directory, "original.win");
            var other = Path.Combine(directory, apply ? "patch.xdelta" : "modified.win");
            var blockedDirectory = Path.Combine(directory, "blocked");
            await File.WriteAllTextAsync(original, "original", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(other, "other", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(blockedDirectory, "file", TestContext.Current.CancellationToken);

            var service = new XDeltaService(Environment.ProcessPath, TimeSpan.FromSeconds(1));
            var result = apply
                ? await service.ApplyPatchAsync(original, other, Path.Combine(blockedDirectory, "output.win"), TestContext.Current.CancellationToken)
                : await service.CreatePatchAsync(original, other, Path.Combine(blockedDirectory, "output.xdelta"), TestContext.Current.CancellationToken);

            Assert.False(result.Success);
            Assert.NotNull(result.Error);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
