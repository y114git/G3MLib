using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace G3MLib.Packages;

public static class ApkPackage
{
    internal static void WarnDuplicate(string name) =>
        LogService.Warning($"Duplicate APK entry: {name}. Android 7.1 and older refuse this package.");

    private static readonly HashSet<string> UncompressedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".so", ".arsc", ".ogg", ".mp3", ".wav", ".m4a", ".aac", ".mid", ".midi",
        ".amr", ".wma", ".mp4", ".m4v", ".webm", ".mkv", ".3gp", ".png", ".jpg", ".jpeg", ".gif",
    };

    /// <summary>True for extensions that Android build tools keep uncompressed so the system can map or stream them directly.</summary>
    public static bool IsUncompressedExtension(string path) => UncompressedExtensions.Contains(Path.GetExtension(path));

    /// <summary>True for root APK entries whose modification can prevent Android from running the app.</summary>
    public static bool IsRuntimeEntry(string path)
    {
        if (path.Equals("AndroidManifest.xml", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("resources.arsc", StringComparison.OrdinalIgnoreCase)) return true;
        return !path.Contains('/') && !path.Contains('\\') && path.StartsWith("classes", StringComparison.OrdinalIgnoreCase) &&
            path.EndsWith(".dex", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True for APK v1 signature files under META-INF that must be stripped before re-signing.</summary>
    public static bool IsSignature(string name) =>
        name.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase) && name.IndexOf('/', 9) < 0
        && (name.EndsWith(".SF", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".RSA", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".DSA", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".EC", StringComparison.OrdinalIgnoreCase)
            || name.Equals("META-INF/MANIFEST.MF", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Signs an APK file in place using <paramref name="certificatePem"/> (certificate and RSA or EC private key): the JAR signature and
    /// APK Signature Scheme v2. Only old signature files are replaced, and uncompressed files are aligned.
    /// </summary>
    public static Task SignAsync(string file, string certificatePem, CancellationToken cancellationToken = default) =>
        Task.Run(() => ApkSigner.Sign(file, certificatePem, cancellationToken), cancellationToken);

    /// <summary>The local signing certificate made once and kept in <paramref name="file"/> so later builds install over earlier ones.</summary>
    public static string SigningPem(string file)
    {
        if (File.Exists(file)) return File.ReadAllText(file);
        using var rsa = RSA.Create(3072);
        using var certificate = SelfSigned(rsa);
        var pem = Pem(certificate, rsa);
        new FileInfo(file).Directory?.Create();
        try
        {
            WritePrivate(file, System.Text.Encoding.ASCII.GetBytes(pem), overwrite: false);
        }
        catch (IOException) when (File.Exists(file))
        {
            return File.ReadAllText(file); // another call made the key first, and there is only one
        }

        return pem;
    }

    private static X509Certificate2 SelfSigned(RSA rsa) => new CertificateRequest("CN=G3MStudio", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
        .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(30));

    // A private key: owner-only where the system has modes; on Windows the per-user profile folder already keeps others out.
    // The file takes its place only when it is whole, so a failed write leaves an earlier key as it was.
    private static void WritePrivate(string file, byte[] bytes, bool overwrite)
    {
        var temp = $"{file}.{Guid.NewGuid():N}.tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var stream = new FileStream(temp, options)) stream.Write(bytes);
            File.Move(temp, file, overwrite);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <summary>
    /// The user's own RSA or EC signing key, so a build can update an app signed with it: a PKCS#12 keystore (.p12, .pfx, or keytool's default .jks/.keystore since Java 9),
    /// an older JKS keystore, or a PEM file with the certificate and the private key (encrypted when a password is given).
    /// The key named <paramref name="alias"/> is used, or the first one when it is empty. <paramref name="keyPassword"/> is for a JKS key with a password of its own.
    /// </summary>
    /// <exception cref="KeyPasswordException">The key does not open with the password of its keystore.</exception>
    public static string KeyPem(string file, string? password, string alias = "", string? keyPassword = null)
    {
        if (Path.GetExtension(file).Equals(".pem", StringComparison.OrdinalIgnoreCase))
        {
            using var fromPem = ReadPem(File.ReadAllText(file), password);
            return Pem(fromPem);
        }

        var store = new Org.BouncyCastle.Security.JksStore();
        bool jks;
        using (var probe = File.OpenRead(file)) jks = store.Probe(probe); // the probe closes the stream it reads
        if (jks)
        {
            Load(file, stream => store.Load(stream, (password ?? "").ToCharArray()));
            var name = Pick(store.Aliases.Where(store.IsKeyEntry), alias);
            try
            {
                return Pem(store.GetKey(name, (keyPassword ?? password ?? "").ToCharArray()), store.GetCertificate(name));
            }
            catch (IOException e) when (keyPassword is null)
            {
                throw new KeyPasswordException(name, e);
            }
        }

        if (alias.Length == 0)
        {
            try
            {
                using var fromStore = X509CertificateLoader.LoadPkcs12FromFile(file, password, X509KeyStorageFlags.Exportable);
                return Pem(fromStore);
            }
            catch (CryptographicException)
            {
                // On Android it cannot read the RC2 encryption many keystores use, and calls the password wrong. The reader below can.
            }
        }

        var named = new Org.BouncyCastle.Pkcs.Pkcs12StoreBuilder().Build();
        Load(file, stream => named.Load(stream, (password ?? "").ToCharArray()));
        var key = Pick(named.Aliases.Where(named.IsKeyEntry), alias);
        return Pem(named.GetKey(key).Key, named.GetCertificate(key).Certificate);
    }

    // These stores report a wrong password as an IOException and a damaged file as almost anything; callers ask for the password again on a CryptographicException,
    // as the other key files give.
    private static void Load(string file, Action<Stream> load)
    {
        using var stream = File.OpenRead(file);
        try
        {
            load(stream);
        }
        catch (Exception e)
        {
            throw new CryptographicException(e.Message, e);
        }
    }

    /// <summary>Makes a signing key of the user's own: a PKCS#12 keystore, which Android Studio, keytool and apksigner read as well. An existing file is replaced.</summary>
    public static void CreateKey(string file, string password)
    {
        using var rsa = RSA.Create(3072);
        using var certificate = SelfSigned(rsa);
        var store = new Org.BouncyCastle.Pkcs.Pkcs12StoreBuilder().Build();
        store.SetKeyEntry("key0", new Org.BouncyCastle.Pkcs.AsymmetricKeyEntry(Org.BouncyCastle.Security.PrivateKeyFactory.CreateKey(rsa.ExportPkcs8PrivateKey())),
            [new Org.BouncyCastle.Pkcs.X509CertificateEntry(new Org.BouncyCastle.X509.X509Certificate(certificate.RawData))]);
        using var bytes = new MemoryStream();
        store.Save(bytes, password.ToCharArray(), new Org.BouncyCastle.Security.SecureRandom());
        WritePrivate(file, bytes.ToArray(), overwrite: true);
    }

    private static string Pick(IEnumerable<string> keys, string alias)
    {
        var names = keys.ToList();
        if (names.Count == 0) throw new CryptographicException("The store has no private key.");
        return alias.Length == 0 ? names[0] : names.Find(n => n.Equals(alias, StringComparison.OrdinalIgnoreCase))
            ?? throw new CryptographicException($"Key not found. Available keys: {string.Join(", ", names)}");
    }

    private static string Pem(Org.BouncyCastle.Crypto.AsymmetricKeyParameter key, Org.BouncyCastle.X509.X509Certificate certificate)
    {
        using var loaded = X509CertificateLoader.LoadCertificate(certificate.GetEncoded());
        using AsymmetricAlgorithm privateKey = key switch
        {
            Org.BouncyCastle.Crypto.Parameters.RsaKeyParameters => RSA.Create(),
            Org.BouncyCastle.Crypto.Parameters.ECPrivateKeyParameters => ECDsa.Create(),
            _ => throw new CryptographicException(UnsupportedKey)
        };
        privateKey.ImportPkcs8PrivateKey(Org.BouncyCastle.Pkcs.PrivateKeyInfoFactory.CreatePrivateKeyInfo(key).GetEncoded(), out _);
        return Pem(loaded, privateKey);
    }

    private const string UnsupportedKey = "APK signing requires an RSA or EC private key.";

    internal static X509Certificate2 ReadPem(string pem, string? password = null)
    {
        using var certificate = X509Certificate2.CreateFromPem(pem);
        if (certificate.GetKeyAlgorithm() is not ("1.2.840.113549.1.1.1" or "1.2.840.10045.2.1"))
            throw new CryptographicException(UnsupportedKey);
        return string.IsNullOrEmpty(password) ? X509Certificate2.CreateFromPem(pem, pem)
            : X509Certificate2.CreateFromEncryptedPem(pem, pem, password);
    }

    internal static AsymmetricAlgorithm SigningKey(X509Certificate2 certificate) =>
        (AsymmetricAlgorithm)certificate.GetRSAPrivateKey() ?? certificate.GetECDsaPrivateKey() ?? throw new CryptographicException(UnsupportedKey);

    private static string Pem(X509Certificate2 certificate)
    {
        using var key = SigningKey(certificate);
        return Pem(certificate, key);
    }

    private static string Pem(X509Certificate2 certificate, AsymmetricAlgorithm key) =>
        certificate.ExportCertificatePem() + "\n" + (key is RSA rsa ? rsa.ExportRSAPrivateKeyPem() : key.ExportPkcs8PrivateKeyPem());
}
