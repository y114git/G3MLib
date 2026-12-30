#if MOBILE
using System.Text;
using G3MLib.Modding.XDelta;

namespace G3MLib.Tests;

public sealed class MobileXDeltaTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("g3mlib-xdelta-test-").FullName;
    private readonly string _original;
    private readonly string _modified;
    private readonly string _output;

    public MobileXDeltaTests()
    {
        _original = Path.Combine(_root, "original");
        _modified = Path.Combine(_root, "modified");
        _output = Path.Combine(_root, "output");
        // Fixtures/xdelta holds patches that xdelta 3.1.0 made between exactly these two files, one per compression
        var random = new Random(114);
        var source = Words(random, 60000);
        File.WriteAllText(_original, source);
        File.WriteAllText(_modified, source[..90000] + Words(random, 6000) + source[95000..200000] + Words(random, 40) + source[200000..]);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string Words(Random random, int count)
    {
        StringBuilder text = new();
        for (var i = 0; i < count; i++)
        {
            for (var length = random.Next(2, 8); length > 0; length--) text.Append((char)('a' + Math.Min(random.Next(26), random.Next(26))));
            text.Append(' ');
        }
        return text.ToString();
    }

    private static string Patch(string compression) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "xdelta", compression + ".xdelta");

    [Theory]
    [InlineData("djw")]
    [InlineData("lzma")]
    [InlineData("none")]
    public async Task PatchesOfXdeltaApply(string compression)
    {
        var result = await new XDeltaService().ApplyPatchAsync(_original, Patch(compression), _output, TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Equal(File.ReadAllBytes(_modified), File.ReadAllBytes(_output));
    }

    [Fact]
    public async Task CreatedPatchApplies()
    {
        var patch = Path.Combine(_root, "patch");
        var created = await new XDeltaService().CreatePatchAsync(_original, _modified, patch, TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);

        var applied = await new XDeltaService().ApplyPatchAsync(_original, patch, _output, TestContext.Current.CancellationToken);

        Assert.True(applied.Success, applied.Error);
        Assert.Equal(File.ReadAllBytes(_modified), File.ReadAllBytes(_output));
    }

    [Theory]
    [InlineData("djw")]
    [InlineData("lzma")]
    public async Task DamagedOrForeignPatchesLeaveNoOutput(string compression)
    {
        var bytes = File.ReadAllBytes(Patch(compression));
        var damaged = Path.Combine(_root, "damaged");
        var random = new Random(1);
        for (var i = 0; i < 40; i++)
        {
            var copy = (byte[])bytes.Clone();
            if (i % 4 == 0) copy = copy[..random.Next(copy.Length)];
            else copy[random.Next(60, copy.Length)] ^= (byte)(1 << random.Next(8));
            File.WriteAllBytes(damaged, copy);

            var result = await new XDeltaService().ApplyPatchAsync(_original, damaged, _output, TestContext.Current.CancellationToken);

            Assert.False(result.Success);
            Assert.False(string.IsNullOrEmpty(result.Error));
            Assert.False(File.Exists(_output));
        }

        var other = await new XDeltaService().ApplyPatchAsync(_modified, Patch(compression), _output, TestContext.Current.CancellationToken);
        Assert.False(other.Success);
        Assert.False(File.Exists(_output));
    }

    [Fact]
    public async Task ASectionThatStatesAnImpossibleSizeIsRefused()
    {
        var patch = Path.Combine(_root, "large");
        // One window whose first section is packed with LZMA and states 2 GB
        File.WriteAllBytes(patch, [0xD6, 0xC3, 0xC4, 0, 1, 2, 0, 11, 16, 1, 5, 0, 0, 0x87, 0xFF, 0xFF, 0xFF, 0x47]);

        var result = await new XDeltaService().ApplyPatchAsync(_original, patch, _output, TestContext.Current.CancellationToken);

        Assert.Equal("Failed to apply patch: corrupt patch.", result.Error);
        Assert.False(File.Exists(_output));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExistingOutputIsKept(bool create)
    {
        File.WriteAllText(_output, "keep");
        XDeltaService service = new();

        var result = create ? await service.CreatePatchAsync(_original, _modified, _output, TestContext.Current.CancellationToken) : await service.ApplyPatchAsync(_original, Patch("lzma"), _output, TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal("keep", File.ReadAllText(_output));
    }
}
#endif
