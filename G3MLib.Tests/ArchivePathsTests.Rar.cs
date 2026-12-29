using G3MLib.Packages;

namespace G3MLib.Tests;

public sealed partial class ArchivePathsTests
{
    // RAR5 files made by WinRAR: game/data.win and game/audiogroup1.dat.
    [Theory]
    [InlineData("plain", false, "UmFyIRoHAQDz4YLrCwEFBwAGAQGAgIAAXGAyciQCAp0ABNwBIAYHMAyAAwAUZ2FtZS9hdWRpb2dyb3VwMS5kYXTFhRpDQz+yJK5A5Uf3UOFg2v9K1DQUdRF36hmV+NhZsbMdAgKdAAS0ASCBkGH+gAMADWdhbWUvZGF0YS53aW7AgBozAj+zJK5A5UEhycnRIP9JCHvVdVT8iDsmAE86CHIOAgIAAQAQgAAABGdhbWUdd1ZRAwUEAA==")]
    [InlineData("BLAKE2 hashes", false, "UmFyIRoHAQDz4YLrCwEFBwAGAQGAgIAA5mow008CAy6dAADcASCAAwAUZ2FtZS9hdWRpb2dyb3VwMS5kYXQiAgCbrSOs9CkDWlU2JumRoMCQ4nsUnNcMRft9G7Ua1VrloAoDAjecnU+vl90BxYUaQ0M/siSuQOVH91DhYNr/StQ0FHURd+oZlfg0WzgfSAIDLp0AALQBIIADAA1nYW1lL2RhdGEud2luIgIADjUhHQaitTk+479DMl4XC3s+vbA4LuvAuZrhfXUv01IKAwLjdJ1Pr5fdAcCAGjMCP7MkrkDlQSHJydEg/0kIe9V1VPyIOyYAIsS9LBoCAwsAAQAQgAAABGdhbWUKAwI3nJ1Pr5fdAR13VlEDBQQA")]
    [InlineData("solid", false, "UmFyIRoHAQAJ78hvCwEFBwQGAQGAgIAAzX4XTDACAwueAATcASAGBzAMgBsAFGdhbWUvYXVkaW9ncm91cDEuZGF0CgMCN5ydT6+X3QHGhxszAy+zJKiBFRpNzuQ5CD/SRkNeq6hpVyRghvxUgQC7KQIDC4YABLQBIIGQYf7AGwANZ2FtZS9kYXRhLndpbgoDAuN0nU+vl90BRh8D5V74Cii1YRoCAwsAAQAQwAAABGdhbWUKAwI3nJ1Pr5fdAR13VlEDBQQA")]
    [InlineData("encrypted", true, "UmFyIRoHAQDz4YLrCwEFBwAGAQGAgIAACG9NSWECAzygAATcASDOZynOgAMAFGdhbWUvYXVkaW9ncm91cDEuZGF0MAEAAw+mwlkMutJ/KXGhuEcS8O/sUVK16bfEJFZQeriVwOA4iyQahKzB6dJGZhWzeQoDAjecnU+vl90BSQMgar+/GXkh3V9Hlejq0zB/SryO0bwf8Xg+rcR4X8ujWBt5WgIDPKAABLQBIM3//DaAAwANZ2FtZS9kYXRhLndpbjABAAMPpsJZDLrSfylxobhHEvDv7LecFPvwiG7KRW5bGgCxSYQkGoSswenSRmYVs3kKAwLjdJ1Pr5fdAb6P/SZ3IS+cttLuTwcDCfrXud57i+oblANIaKTN1ihyIsS9LBoCAwsAAQAQgAAABGdhbWUKAwI3nJ1Pr5fdAR13VlEDBQQA")]
    [InlineData("encrypted names", true, "UmFyIRoHAQC055cwIQQAAAEP7Zcm78ux7W+yx7wpjZ8272PPDwsQPNPsjdn7gLZ7taGFHx7wkDPAwAFMcfjxo68eRTS5niTfLkLkcPR20jfgJMRNskCRfJM/axdXq6FB98VSBd5EhGrTxfgLA3PiGlmNxh28v44V7mQqISE50ERztpENcR9WnMuNOgx8d1682upqE912EvvnHxE6QdVdQI1w85/j9F+OsWu81UqIXPiX1c950XOHvaezx5vlAMsKTAVZXNPSJUDBL+0gHS681vBpodj5Ij/zNvgmsc24NEo02Igt6ntTTOiu9dVv2uL06dINtmI8B1HlcHy+F52KtjjUKZiehONSmkgu2cegWkruCJt46EbTQNtks220yVN9bm6umMDihV8AC0if7C/rNfblVSFRBJcMsahpI2KBsZf28ebV2G7AL6uRWC5wFaCih6foBCVKr1lfUpFeRtu9pH0K02h9KCubs0gB1gEPPjZyDvMtD6bSKxx+nxQQuFEVjipHhG+WUJ1PrA4cFzixhYAo7yRGcPGymOIMA7HU7n0eiB+tFMAD64eERpED/gFez71GKrvm+9kpLQzKKwtvrDutDIbxOQ80rYDmTW6u")]
    [InlineData("solid and encrypted", true, "UmFyIRoHAQAJ78hvCwEFBwQGAQGAgIAAUgnPEWECAzygAATcASCqyfTlgBsAFGdhbWUvYXVkaW9ncm91cDEuZGF0MAEAAw/hU4SUFeQ/kaUCBxqAKoYw9mrwcj7Q/3kkAd27x71ae+Of+WrBKawsARjkZQoDAjecnU+vl90B8hkbgGQBTGMWcbdzySSWbaejzXbIfBLqS020izekGs/z0lmVWgIDPJAABLQBIKJRYt3AGwANZ2FtZS9kYXRhLndpbjABAAMP4VOElBXkP5GlAgcagCqGMP0beplY8MgF9UV9RONefTbjn/lqwSmsLAEY5GUKAwLjdJ1Pr5fdAcvv0UIbZkHJoKOmPNA4qO4KKLVhGgIDCwABABDAAAAEZ2FtZQoDAjecnU+vl90BHXdWUQMFBAA=")]
    [InlineData("encrypted with BLAKE2 hashes", true, "UmFyIRoHAQDz4YLrCwEFBwAGAQGAgIAAndfM6YABAgNfoAAA3AEggAMAFGdhbWUvYXVkaW9ncm91cDEuZGF0MAEAAw8LiwHYP+fhnGGixNJCEnWF0ArYH//4zoy9gWE5JniJPllsiu8cy7YE/vlZESICAHefydYdPDBLy5slMcuiKd130XujW0aIVtzHF+KCx76sCgMCN5ydT6+X3QEDppCEErFW/epT3j73c5iKyvgegMpzoUphDDOqs6g4VtGYHRJ5AgNfoAAAtAEggAMADWdhbWUvZGF0YS53aW4wAQADDwuLAdg/5+GcYaLE0kISdYUO8hb/jND4kBrHUbg8hq2cWWyK7xzLtgT++VkRIgIAhrtTL+L5wCwVNkrCzKC+X3/FV+Rk2R0ZNpdKUW9EOZkKAwLjdJ1Pr5fdARdSZAks1PW/634Vn4P8lqRxyFlkXey4fyp7UMUkjl39IsS9LBoCAwsAAQAQgAAABGdhbWUKAwI3nJ1Pr5fdAR13VlEDBQQA")]
    public void ReadsRar5(string kind, bool encrypted, string content)
    {
        using var dir = new TempDir();
        var rar = dir.File("pack.rar");
        File.WriteAllBytes(rar, Convert.FromBase64String(content));
        using var paths = new ArchivePaths();

        var data = paths.Input(encrypted ? rar + "(PW)" : rar);

        Assert.True(File.ReadAllText(data) == string.Concat(Enumerable.Repeat("win-data ", 20)), kind);
        Assert.Equal(string.Concat(Enumerable.Repeat("audio-data ", 20)), File.ReadAllText(Path.Join(Path.GetDirectoryName(data), "audiogroup1.dat")));
        if (encrypted) Assert.Equal("Incorrect archive password.", Assert.Throws<InvalidDataException>(() => paths.Input(rar + "(no)")).Message);
    }
}
