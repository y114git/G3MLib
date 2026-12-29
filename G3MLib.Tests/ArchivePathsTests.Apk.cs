using System.Diagnostics;
using System.IO.Compression;
using G3MLib.Packages;

namespace G3MLib.Tests;

public sealed partial class ArchivePathsTests
{
    private static void WriteEntries(string zip, params (string Name, string Text)[] entries)
    {
        using var archive = ZipFile.Open(zip, ZipArchiveMode.Create);
        foreach (var (name, text) in entries)
        {
            using var writer = new StreamWriter(archive.CreateEntry(name).Open());
            writer.Write(text);
        }
    }

    [Fact]
    public async Task SigningAnApkKeepsMetaInfFilesThatAreNotSignatures()
    {
        using var dir = new TempDir();
        var apk = dir.File("app.apk");
        WriteEntries(apk, ("assets/game.droid", "old"), ("META-INF/services/example.Service", "impl"), ("META-INF/LICENSE", "license"),
            ("META-INF/kotlin.version", "2.0"), ("META-INF/OLD.SF", "old"), ("META-INF/OLD.RSA", "old"), ("META-INF/MANIFEST.MF", "old"));
        using (var paths = new ArchivePaths(TestContext.Current.CancellationToken) { SigningKey = () => ApkPackage.SigningPem(dir.File("local.pem")) })
        {
            File.WriteAllText(paths.Output(apk + "/assets/game.droid"), "new");
            await paths.CommitAsync(TestContext.Current.CancellationToken);
        }

        using (var built = ZipFile.OpenRead(apk))
        {
            Assert.Equal("impl", ReadEntry(built, "META-INF/services/example.Service"));
            Assert.Equal("license", ReadEntry(built, "META-INF/LICENSE"));
            Assert.Equal("2.0", ReadEntry(built, "META-INF/kotlin.version"));
            Assert.Null(built.GetEntry("META-INF/OLD.SF"));
            Assert.Null(built.GetEntry("META-INF/OLD.RSA"));
        }

        // Below 24 Android checks the JAR signature, from 24 the signature of the whole file.
        await VerifyApkAsync(apk, "21", "23");
        await VerifyApkAsync(apk, "24", "25");
    }

    [Fact]
    public async Task ParallelCallsMakeOneLocalSigningKey()
    {
        using var dir = new TempDir();
        using var start = new Barrier(4);
        var keys = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(() =>
        {
            start.SignalAndWait();
            return ApkPackage.SigningPem(dir.File("local.pem"));
        }, TaskCreationOptions.LongRunning)));
        Assert.Single(keys.Distinct());
        Assert.Equal(keys[0], File.ReadAllText(dir.File("local.pem")));
    }

    private static async Task VerifyApkAsync(string apk, string minSdk, string maxSdk)
    {
        var apksigner = FindApksigner();
        Assert.SkipWhen(apksigner is null, "apksigner was not found.");
        var start = new ProcessStartInfo(apksigner!) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in (string[])["verify", "--min-sdk-version", minSdk, "--max-sdk-version", maxSdk, apk]) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var error = await process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.True(process.ExitCode == 0, $"apksigner {minSdk}-{maxSdk}: {await output}\n{error}");
    }
}
