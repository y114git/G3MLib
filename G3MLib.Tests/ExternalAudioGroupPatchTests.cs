using G3MLib.DataFile;
using G3MLib.DataFile.Models;
using G3MLib.Modding.Patching;

namespace G3MLib.Tests;

public sealed class ExternalAudioGroupPatchTests
{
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

    // The audio id of a sound in an external group counts inside that group, so it may equal the slot of an embedded sound.
    [Fact]
    public async Task AnExternalGroupSoundKeepsItsNewAudioIdWhenAnEmbeddedSoundHoldsTheSameNumber()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-extaudio-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                data.AudioGroups.Add(new GameMakerAudioGroup { Name = data.Strings.MakeString("default") });
                data.AudioGroups.Add(new GameMakerAudioGroup { Name = data.Strings.MakeString("music") });
                var embedded = new GameMakerEmbeddedAudio { Data = [1, 2, 3, 4] };
                data.EmbeddedAudio.Add(embedded);
                data.Sounds.Add(new GameMakerSound { Name = data.Strings.MakeString("snd_embedded"), Type = data.Strings.MakeString(".wav"), GroupID = 0, AudioID = 0, AudioFile = embedded });
                data.Sounds.Add(new GameMakerSound { Name = data.Strings.MakeString("snd_music"), Type = data.Strings.MakeString(".ogg"), GroupID = 1, AudioGroup = data.AudioGroups[1], AudioID = 3 });
                Write(original, data);
            }

            var modified = Path.Combine(directory, "modified.win");
            using (var data = Read(original))
            {
                data.Sounds.ByName("snd_music").AudioID = 0;
                Write(modified, data);
            }

            var patch = Path.Combine(directory, "audio.g3mpatch");
            Assert.True((await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken)).Success);
            var output = Path.Combine(directory, "applied.win");
            Assert.True((await PatchService.ApplyPatchAsync(original, patch, output, cancellationToken: TestContext.Current.CancellationToken)).Success);

            using var applied = Read(output);
            Assert.Equal(0, applied.Sounds.ByName("snd_music").AudioID);
            Assert.Equal(1, applied.Sounds.ByName("snd_music").GroupID);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // A patch made from an xdelta sees the mod's data file next to the original group files, which lack the mod's new entries.
    [Fact]
    public async Task NewGroupSoundsWithoutAudioInThePatchKeepTheirPlaceAndOrder()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-extaudio-").FullName;
        try
        {
            using (var group = GameMakerData.CreateNew2026LTS())
            {
                group.EmbeddedAudio.Add(new GameMakerEmbeddedAudio { Data = [1, 2, 3, 4] });
                Write(Path.Combine(directory, "audiogroup1.dat"), group);
            }

            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                data.AudioGroups.Add(new GameMakerAudioGroup { Name = data.Strings.MakeString("default") });
                data.AudioGroups.Add(new GameMakerAudioGroup { Name = data.Strings.MakeString("voices") });
                data.Sounds.Add(new GameMakerSound { Name = data.Strings.MakeString("snd_voice"), Type = data.Strings.MakeString(".ogg"), GroupID = 1, AudioGroup = data.AudioGroups[1], AudioID = 0 });
                Write(original, data);
            }

            var modified = Path.Combine(directory, "modified.win");
            using (var data = Read(original))
            {
                data.Sounds.Add(new GameMakerSound { Name = data.Strings.MakeString("snd_zvoice"), Type = data.Strings.MakeString(".ogg"), GroupID = 1, AudioGroup = data.AudioGroups[1], AudioID = 1 });
                data.Sounds.Add(new GameMakerSound { Name = data.Strings.MakeString("snd_avoice"), Type = data.Strings.MakeString(".ogg"), GroupID = 1, AudioGroup = data.AudioGroups[1], AudioID = 2 });
                Write(modified, data);
            }

            var patch = Path.Combine(directory, "voices.g3mpatch");
            Assert.True((await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken)).Success);
            var output = Path.Combine(directory, "applied.win");
            var result = await PatchService.ApplyPatchAsync(original, patch, output, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(result.Success, result.Error);

            using var applied = Read(output);
            Assert.Equal(["snd_voice", "snd_zvoice", "snd_avoice"], applied.Sounds.Select(s => s.Name.Content));
            Assert.All(applied.Sounds, s => Assert.Same(applied.AudioGroups[1], s.AudioGroup));
            Assert.Equal([0, 1, 2], applied.Sounds.Select(s => s.AudioID));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task NewStreamedSoundsAndSoundsOfANewAudioGroupAreAdded()
    {
        var directory = Directory.CreateTempSubdirectory("g3mlib-extaudio-").FullName;
        try
        {
            var original = Path.Combine(directory, "original.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                data.AudioGroups.Add(new GameMakerAudioGroup { Name = data.Strings.MakeString("default") });
                Write(original, data);
            }

            var modified = Path.Combine(directory, "modified.win");
            using (var data = Read(original))
            {
                data.AudioGroups.Add(new GameMakerAudioGroup { Name = data.Strings.MakeString("voices") });
                data.Sounds.Add(new GameMakerSound { Name = data.Strings.MakeString("mus_new"), Type = data.Strings.MakeString(".ogg"), File = data.Strings.MakeString("mus_new.ogg"), GroupID = 0, AudioGroup = data.AudioGroups[0], AudioID = -1, Flags = GameMakerSound.AudioEntryFlags.Regular });
                data.Sounds.Add(new GameMakerSound { Name = data.Strings.MakeString("snd_line"), Type = data.Strings.MakeString(".ogg"), GroupID = 1, AudioGroup = data.AudioGroups[1], AudioID = 0 });
                Write(modified, data);
            }

            var patch = Path.Combine(directory, "music.g3mpatch");
            Assert.True((await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken)).Success);
            var output = Path.Combine(directory, "applied.win");
            var result = await PatchService.ApplyPatchAsync(original, patch, output, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(result.Success, result.Error);

            using var applied = Read(output);
            Assert.Equal(["mus_new", "snd_line"], applied.Sounds.Select(s => s.Name.Content));
            var music = applied.Sounds.ByName("mus_new");
            Assert.Equal(("mus_new.ogg", -1, GameMakerSound.AudioEntryFlags.Regular), (music.File.Content, music.AudioID, music.Flags));
            Assert.Null(music.AudioFile);
            Assert.Equal("voices", applied.Sounds.ByName("snd_line").AudioGroup.Name.Content);
            Assert.Empty(applied.EmbeddedAudio);
            Assert.Contains(result.Warnings, w => w.Contains("mus_new") && w.Contains("snd_line"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // The mod's own group file holds its new clip in front, so every existing clip moved one entry down.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SoundsWhoseClipsTheModRenumberedInItsGroupFilePointAtTheNewEntries(bool modDataBesideOriginalGroupCopy)
    {
        var root = Directory.CreateTempSubdirectory("g3mlib-extaudio-").FullName;
        try
        {
            static void Group(string dir, params byte[][] clips)
            {
                Directory.CreateDirectory(dir);
                using var group = GameMakerData.CreateNew2026LTS();
                foreach (var clip in clips)
                    group.EmbeddedAudio.Add(new GameMakerEmbeddedAudio { Data = clip });
                Write(Path.Combine(dir, "audiogroup1.dat"), group);
            }
            byte[] a = [1, 1, 1, 1], b = [2, 2, 2, 2], x = [9, 9, 9, 9];
            var orig = Path.Combine(root, "orig");
            var mod = Path.Combine(root, "mod");
            var game = Path.Combine(root, "game");
            Group(orig, a, b);
            // A patch made from an xdelta reads the mod's data next to a copy of the original group file.
            if (modDataBesideOriginalGroupCopy)
            {
                Directory.CreateDirectory(mod);
                File.Copy(Path.Combine(orig, "audiogroup1.dat"), Path.Combine(mod, "audiogroup1.dat"));
            }
            else
                Group(mod, x, a, b);
            Group(game, x, a, b);

            var original = Path.Combine(orig, "data.win");
            using (var data = GameMakerData.CreateNew2026LTS())
            {
                data.AudioGroups.Add(new GameMakerAudioGroup { Name = data.Strings.MakeString("default") });
                data.AudioGroups.Add(new GameMakerAudioGroup { Name = data.Strings.MakeString("voices") });
                data.Sounds.Add(new GameMakerSound { Name = data.Strings.MakeString("snd_a"), Type = data.Strings.MakeString(".ogg"), GroupID = 1, AudioGroup = data.AudioGroups[1], AudioID = 0 });
                data.Sounds.Add(new GameMakerSound { Name = data.Strings.MakeString("snd_b"), Type = data.Strings.MakeString(".ogg"), GroupID = 1, AudioGroup = data.AudioGroups[1], AudioID = 1 });
                Write(original, data);
            }
            var modified = Path.Combine(mod, "data.win");
            using (var data = Read(original))
            {
                data.Sounds.ByName("snd_a").AudioID = 1;
                data.Sounds.ByName("snd_b").AudioID = 2;
                data.Sounds.Add(new GameMakerSound { Name = data.Strings.MakeString("snd_x"), Type = data.Strings.MakeString(".ogg"), GroupID = 1, AudioGroup = data.AudioGroups[1], AudioID = 0 });
                Write(modified, data);
            }

            var patch = Path.Combine(root, "voices.g3mpatch");
            Assert.True((await PatchService.CreatePatchAsync(original, modified, patch, cancellationToken: TestContext.Current.CancellationToken)).Success);
            // G3M applies in the game folder, where the mod's group file already replaced the original one.
            var installed = Path.Combine(game, "data.win");
            File.Copy(original, installed);
            var output = Path.Combine(game, "patched.win");
            var result = await PatchService.ApplyPatchAsync(installed, patch, output, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(result.Success, result.Error);

            using var applied = Read(output);
            Assert.Equal([1, 2, 0], applied.Sounds.Select(s => s.AudioID));
            using var groupFile = Read(Path.Combine(game, "audiogroup1.dat"));
            Assert.Equal([x, a, b], groupFile.EmbeddedAudio.Select(e => e.Data.ToArray()));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
