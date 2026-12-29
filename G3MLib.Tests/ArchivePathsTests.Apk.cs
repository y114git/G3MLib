using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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
    public void UnsupportedSigningKeysNameTheSupportedAlgorithms()
    {
        Assert.SkipWhen(OperatingSystem.IsMacOS(), ".NET cannot create DSA keys on macOS");
        using var dir = new TempDir();
        using var issuer = RSA.Create(2048);
        var now = DateTimeOffset.UtcNow;
        using var dsa = DSA.Create(2048);
        var subject = new CertificateRequest(new X500DistinguishedName("CN=Mine"), new PublicKey(dsa), HashAlgorithmName.SHA256);
        var signer = X509SignatureGenerator.CreateForRSA(issuer, RSASignaturePadding.Pkcs1);
        using var certificate = subject.Create(new X500DistinguishedName("CN=Issuer"), signer, now, now.AddDays(1), new byte[] { 1 });
        var path = dir.File("mine.pem");
        File.WriteAllText(path, certificate.ExportCertificatePem() + "\n" + dsa.ExportPkcs8PrivateKeyPem());
        var error = Assert.Throws<CryptographicException>(() => ApkPackage.KeyPem(path, null));
        Assert.Contains("RSA or EC", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(2048, 0x0103)]
    [InlineData(256, 0x0201)]
    [InlineData(384, 0x0202)]
    [InlineData(521, 0x0202)]
    public async Task BothApkSignaturesVerifyForEachKeyFile(int bits, int algorithm)
    {
        using var dir = new TempDir();
        using AsymmetricAlgorithm key = bits == 2048 ? RSA.Create(bits) : ECDsa.Create(ECCurve.CreateFromFriendlyName($"nistP{bits}"));
        var request = key is RSA rsa ? new CertificateRequest("CN=Mine", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            : new CertificateRequest("CN=Mine", (ECDsa)key, HashAlgorithmName.SHA256);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        var apk = dir.File("app.apk");
        WriteEntries(apk, ("assets/game.droid", "game"));

        async Task Verify(string pem)
        {
            await ApkPackage.SignAsync(apk, pem, TestContext.Current.CancellationToken);
            using (var zip = ZipFile.OpenRead(apk))
                Assert.NotNull(zip.GetEntry(key is RSA ? "META-INF/CERT.RSA" : "META-INF/CERT.EC"));
            var bytes = await File.ReadAllBytesAsync(apk, TestContext.Current.CancellationToken);
            var directory = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(^6));
            var block = directory - 8 - (int)BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(directory - 24));
            // Block size, pair size and ID, then lengths of signers, signer, signed data, digests and digest.
            Assert.Equal(algorithm, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(block + 40)));
            await VerifyApkAsync(apk, "21", "23");
            await VerifyApkAsync(apk, "24", "25");
        }

        var store = new Org.BouncyCastle.Pkcs.Pkcs12StoreBuilder().Build();
        var privateKey = Org.BouncyCastle.Security.PrivateKeyFactory.CreateKey(key.ExportPkcs8PrivateKey());
        var cert = new Org.BouncyCastle.X509.X509Certificate(certificate.RawData);
        store.SetKeyEntry("mine", new Org.BouncyCastle.Pkcs.AsymmetricKeyEntry(privateKey), [new Org.BouncyCastle.Pkcs.X509CertificateEntry(cert)]);
        foreach (var name in new[] { "mine.p12", "mine.pfx", "mine.jks", "mine.keystore" })
        {
            using (var file = File.Create(dir.File(name))) store.Save(file, "pw".ToCharArray(), new Org.BouncyCastle.Security.SecureRandom());
            await Verify(ApkPackage.KeyPem(dir.File(name), "pw", name.EndsWith(".jks", StringComparison.Ordinal) ? "MINE" : ""));
        }

        var jks = new Org.BouncyCastle.Security.JksStore();
        jks.SetKeyEntry("mine", privateKey, "entry".ToCharArray(), [cert]);
        jks.SetKeyEntry("same", privateKey, "pw".ToCharArray(), [cert]);
        var legacy = dir.File("old.jks");
        using (var file = File.Create(legacy)) jks.Save(file, "pw".ToCharArray());
        Assert.Throws<KeyPasswordException>(() => ApkPackage.KeyPem(legacy, "pw", "mine"));
        await Verify(ApkPackage.KeyPem(legacy, "pw", "mine", "entry"));
        await Verify(ApkPackage.KeyPem(legacy, "pw", "same"));

        var path = dir.File("mine.pem");
        void Write(string pem) => File.WriteAllText(path, certificate.ExportCertificatePem() + "\n" + pem);
        Write(key.ExportPkcs8PrivateKeyPem());
        await Verify(ApkPackage.KeyPem(path, null));
        Write(key.ExportEncryptedPkcs8PrivateKeyPem("pw", new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 1000)));
        await Verify(ApkPackage.KeyPem(path, "pw"));
        Write(key is RSA r ? r.ExportRSAPrivateKeyPem() : ((ECDsa)key).ExportECPrivateKeyPem());
        await Verify(ApkPackage.KeyPem(path, null));
        await Verify(ApkPackage.SigningPem(path));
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
