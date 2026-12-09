using G3MLib.DataFile;
using G3MLib.DataFile.Models;
using G3MLib.Modding.Merging;
using G3MLib.Modding.Patching;

namespace G3MLib.Tests;

public sealed class MergeSoundSlotTests
{
    private static byte[] Audio(byte seed) => [seed, (byte)(seed + 1), (byte)(seed + 2), (byte)(seed + 3)];

    private static void AddSound(GameMakerData data, string name, byte seed, int index = -1)
    {
        var embedded = new GameMakerEmbeddedAudio { Data = Audio(seed) };
        data.EmbeddedAudio.Add(embedded);
        var sound = new GameMakerSound
        {
            Name = data.Strings.MakeString(name),
            Type = data.Strings.MakeString(".wav"),
            GroupID = 0,
            AudioID = data.EmbeddedAudio.Count - 1,
            AudioFile = embedded,
        };
        if (index < 0) data.Sounds.Add(sound);
        else data.Sounds.Insert(index, sound);
    }

    private static GameMakerData Read(string path)
    {
        using var stream = File.OpenRead(path);
        return GameMakerIO.Read(stream);
    }

    private static void Write(string path, GameMakerData data)
    {
        using var stream = File.Create(path);
        GameMakerIO.Write(stream, data);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoPatchesThatAddASoundKeepEachSoundsOwnAudio(bool sequential)
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-sndmerge-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                data.AudioGroups.Add(new GameMakerAudioGroup { Name = data.Strings.MakeString("default") });
                AddSound(data, "snd_a", 10);
                AddSound(data, "snd_b", 20);
                Write(original, data);
            }

            var patches = new List<string>();
            foreach (var (name, seed) in new[] { ("snd_first", (byte)100), ("snd_second", (byte)200) })
            {
                var modified = Path.Combine(directory, name + ".win");
                using (var data = Read(original))
                {
                    AddSound(data, name, seed, 0);
                    Write(modified, data);
                }
                var patch = Path.Combine(directory, name + ".g3mpatch");
                Assert.True((await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken)).Success);
                patches.Add(patch);
            }

            var output = Path.Combine(directory, "merged.win");
            Assert.True((await MergeService.MergePatchesAsync(original, patches, new MergeOptions { ApplyPath = output, UseSequentialMerge = sequential }, TestContext.Current.CancellationToken)).Success);

            using var merged = Read(output);
            Assert.Equal(Audio(10), merged.Sounds.ByName("snd_a").AudioFile!.Data);
            Assert.Equal(Audio(20), merged.Sounds.ByName("snd_b").AudioFile!.Data);
            Assert.Equal(Audio(100), merged.Sounds.ByName("snd_first").AudioFile!.Data);
            Assert.Equal(Audio(200), merged.Sounds.ByName("snd_second").AudioFile!.Data);
            Assert.Equal(4, merged.Sounds.Select(s => s.AudioID).Distinct().Count());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // Two patches that each append a sound (and a sprite when asked), made from the same original:
    // both fill the same new audio slot.
    private static async Task<(string Original, List<string> Patches)> CreateAppendedSoundPatchesAsync(string directory, bool withSprites = false)
    {
        var original = Path.Combine(directory, "original.win");
        using (var data = GameMakerData.CreateNew2026LTS())
        {
            data.AudioGroups.Add(new GameMakerAudioGroup { Name = data.Strings.MakeString("default") });
            AddSound(data, "snd_a", 10);
            AddSound(data, "snd_b", 20);
            if (withSprites)
                data.Sprites.Add(new GameMakerSprite { Name = data.Strings.MakeString("spr_base") });
            Write(original, data);
        }

        var patches = new List<string>();
        foreach (var (name, seed) in new[] { ("snd_first", (byte)100), ("snd_second", (byte)200) })
        {
            var modified = Path.Combine(directory, name + ".win");
            using (var data = Read(original))
            {
                AddSound(data, name, seed);
                if (withSprites)
                    data.Sprites.Add(new GameMakerSprite { Name = data.Strings.MakeString("spr" + name[3..]) });
                Write(modified, data);
            }
            var patch = Path.Combine(directory, name + ".g3mpatch");
            Assert.True((await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken)).Success);
            patches.Add(patch);
        }
        return (original, patches);
    }

    [Fact]
    public async Task AppendedSoundsFromTwoPatchesAreNoConflictAndKeepTheirAudio()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-sndslot-").FullName;
        try
        {
            var (original, patches) = await CreateAppendedSoundPatchesAsync(directory);

            var output = Path.Combine(directory, "merged.win");
            var result = await MergeService.MergePatchesAsync(original, patches, new MergeOptions { ApplyPath = output }, TestContext.Current.CancellationToken);

            Assert.True(result.Success, result.Error);
            Assert.Equal(0, result.TotalConflicts);
            using var merged = Read(output);
            Assert.Equal(Audio(100), merged.Sounds.ByName("snd_first").AudioFile!.Data);
            Assert.Equal(Audio(200), merged.Sounds.ByName("snd_second").AudioFile!.Data);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task AppendedSoundsFollowPatchOrderAndGetSequentialAudioIds()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-sndorder-").FullName;
        try
        {
            var (original, patches) = await CreateAppendedSoundPatchesAsync(directory);

            var output = Path.Combine(directory, "merged.win");
            Assert.True((await MergeService.MergePatchesAsync(original, patches, new MergeOptions { ApplyPath = output }, TestContext.Current.CancellationToken)).Success);
            var first = Path.Combine(directory, "seq1.win");
            var second = Path.Combine(directory, "seq2.win");
            Assert.True((await PatchService.ApplyPatchAsync(original, patches[0], first, cancellationToken: TestContext.Current.CancellationToken)).Success);
            Assert.True((await PatchService.ApplyPatchAsync(first, patches[1], second, verifyModifiedHash: false, cancellationToken: TestContext.Current.CancellationToken)).Success);

            using var merged = Read(output);
            using var sequential = Read(second);
            Assert.Equal(["snd_a", "snd_b", "snd_first", "snd_second"], merged.Sounds.Select(s => s.Name.Content));
            Assert.Equal(
                sequential.Sounds.Select(s => (s.Name.Content, s.AudioID)).OrderBy(s => s.Content),
                merged.Sounds.Select(s => (s.Name.Content, s.AudioID)).OrderBy(s => s.Content));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SequentialApplyKeepsTheNewAssetsOfAnEarlierPatchAtTheirIndices()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-seqorder-").FullName;
        try
        {
            var (original, patches) = await CreateAppendedSoundPatchesAsync(directory, withSprites: true);
            var first = Path.Combine(directory, "seq1.win");
            var second = Path.Combine(directory, "seq2.win");
            var single = Path.Combine(directory, "single.win");
            Assert.True((await PatchService.ApplyPatchAsync(original, patches[0], first, cancellationToken: TestContext.Current.CancellationToken)).Success);
            Assert.True((await PatchService.ApplyPatchAsync(first, patches[1], second, verifyModifiedHash: false, cancellationToken: TestContext.Current.CancellationToken)).Success);
            Assert.True((await PatchService.ApplyPatchAsync(original, patches[1], single, cancellationToken: TestContext.Current.CancellationToken)).Success);

            using var afterFirst = Read(first);
            using var afterSecond = Read(second);
            Assert.Equal(afterFirst.Sounds.IndexOf(afterFirst.Sounds.ByName("snd_first")), afterSecond.Sounds.IndexOf(afterSecond.Sounds.ByName("snd_first")));
            Assert.Equal(afterFirst.Sprites.IndexOf(afterFirst.Sprites.ByName("spr_first")), afterSecond.Sprites.IndexOf(afterSecond.Sprites.ByName("spr_first")));
            Assert.Equal(["snd_a", "snd_b", "snd_first", "snd_second"], afterSecond.Sounds.Select(s => s.Name.Content));

            using var modified = Read(Path.Combine(directory, "snd_second.win"));
            using var applied = Read(single);
            Assert.Equal(modified.Sounds.Select(s => s.Name.Content), applied.Sounds.Select(s => s.Name.Content));
            Assert.Equal(modified.Sprites.Select(s => s.Name.Content), applied.Sprites.Select(s => s.Name.Content));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task TheSameNewSoundFromTwoPatchesPlaysTheLaterPatchsAudio()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-sndsame-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                data.AudioGroups.Add(new GameMakerAudioGroup { Name = data.Strings.MakeString("default") });
                AddSound(data, "snd_a", 10);
                Write(original, data);
            }
            var patches = new List<string>();
            foreach (var seed in new byte[] { 100, 200 })
            {
                var modified = Path.Combine(directory, $"mod{seed}.win");
                using (var data = Read(original))
                {
                    AddSound(data, "snd_same", seed);
                    Write(modified, data);
                }
                var patch = Path.Combine(directory, $"mod{seed}.g3mpatch");
                Assert.True((await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken)).Success);
                patches.Add(patch);
            }

            var output = Path.Combine(directory, "merged.win");
            Assert.True((await MergeService.MergePatchesAsync(original, patches, new MergeOptions { ApplyPath = output }, TestContext.Current.CancellationToken)).Success);

            using var merged = Read(output);
            Assert.Equal(Audio(200), merged.Sounds.ByName("snd_same").AudioFile!.Data);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
