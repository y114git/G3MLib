using System.Collections.Concurrent;
using G3MLib.DataFile;
using G3MLib.Modding.Logging;

namespace G3MLib.Tests;

public sealed class ModdingLogTests
{
    [Fact]
    public async Task ConcurrentScopesKeepTheirMessagesAndProgressSeparate()
    {
        static async Task Check(string name)
        {
            List<ModdingLogMessage> messages = [];
            List<ModdingProgress> progress = [];
            using (LogService.BeginScope(messages.Add, progress.Add, verbose: true, suppress: false))
            {
                LogService.SetOperation(name);
                await Task.Yield();
                LogService.Info(name);
                LogService.ProgressRange(int.MaxValue, int.MaxValue, 0, 100);
            }
            Assert.Equal(name, Assert.Single(messages).Message);
            Assert.Equal(name, Assert.Single(progress).Operation);
            Assert.Equal(100, progress[0].Current);
        }
        await Task.WhenAll(Check("first"), Check("second"));
    }

    [Fact("ModdingLogTests.cs", 9)]
    public void LogIsDeliveredThroughTheHostEvent()
    {
        ConcurrentQueue<ModdingLogMessage> messages = [];
        void Capture(ModdingLogMessage message) => messages.Enqueue(message);

        LogService.MessageLogged += Capture;
        try
        {
            LogService.Log("test message");
        }
        finally
        {
            LogService.MessageLogged -= Capture;
        }

        Assert.Contains(messages, message => message is { Level: ModdingLogLevel.Trace, Message: "test message" });
    }

    [Fact]
    public void ReadingADataFileOrAnAudioGroupLogsNoLookupNoise()
    {
        using var original = GameMakerData.CreateNew2026LTS();
        using MemoryStream dataStream = new();
        GameMakerIO.Write(dataStream, original);
        // An audio group file holds FORM and AUDO only, without GEN8.
        byte[] audioGroup = [.. "FORM"u8, 12, 0, 0, 0, .. "AUDO"u8, 4, 0, 0, 0, 0, 0, 0, 0];
        List<ModdingLogMessage> messages = [];
        using (LogService.BeginScope(messages.Add, null, verbose: true))
        {
            dataStream.Position = 0;
            using var data = GameMakerIO.Read(dataStream);
            using var group = GameMakerIO.Read(new MemoryStream(audioGroup));
            Assert.Empty(group.EmbeddedAudio);
        }
        Assert.Contains(messages, message => message.Message.StartsWith("Reading chunk", StringComparison.Ordinal));
        Assert.DoesNotContain(messages, message => message.Message.Contains("staticObjSizeDict", StringComparison.Ordinal) || message.Message.Contains("is null", StringComparison.Ordinal));
    }

    [Fact]
    public void ProgressOfOneOperationNeverGoesBack()
    {
        List<ModdingLogMessage> messages = [];
        List<ModdingProgress> progress = [];
        using (LogService.BeginScope(messages.Add, progress.Add, verbose: true, suppress: false))
        using (LogService.BeginMonotonicProgress())
        {
            LogService.Progress(50, 100);
            LogService.ProgressRange(1, 10, 0, 100);
            LogService.Progress(3, 4);
            LogService.Info("kept");
            LogService.ProgressComplete();
        }
        Assert.Equal([50, 3, 0], progress.Select(p => p.Current));
        Assert.True(progress[^1].IsComplete);
        Assert.Equal("kept", Assert.Single(messages).Message);
    }

    [Fact]
    public void AnOperationInsideAnotherReportsInsideItsRangeOrNotAtAll()
    {
        List<ModdingProgress> progress = [];
        using (LogService.BeginScope(null, progress.Add, verbose: false, suppress: false))
        using (LogService.BeginMonotonicProgress())
        {
            LogService.Progress(10, 100);
            using (LogService.BeginNestedRange(10, 20))
            using (LogService.BeginMonotonicProgress())
            {
                LogService.Progress(50, 100);
                LogService.ProgressComplete();
            }
            using (LogService.BeginMonotonicProgress())
            {
                LogService.Progress(90, 100);
            }
            LogService.Progress(30, 100);
        }
        Assert.Equal([10, 15, 30], progress.Select(p => p.Current));
        Assert.DoesNotContain(progress, p => p.IsComplete);
    }

    [Fact]
    public void ProgressThatGoesBackWithinOnePercentIsDropped()
    {
        List<ModdingProgress> progress = [];
        using (LogService.BeginScope(null, progress.Add, verbose: false, suppress: false))
        using (LogService.BeginMonotonicProgress())
        {
            LogService.Progress(509, 1000);
            LogService.Progress(501, 1000);
            LogService.Progress(510, 1000);
        }
        Assert.Equal([509, 510], progress.Select(p => p.Current));
    }
}
