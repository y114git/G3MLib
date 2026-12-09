using G3MLib.DataFile;
using G3MLib.DataFile.Project;
using G3MLib.DataFile.Scripting;

namespace G3MLib.Tests;

public sealed class ScriptGlobalsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"G3MLibTests-{Guid.NewGuid():N}");

    public ScriptGlobalsTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string WriteScript(string name, string source)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, source);
        return path;
    }

    [Fact]
    public async Task CancelledTokenStopsAScriptThatNeverChecksItAtTheNextLibraryCall()
    {
        using var source = new CancellationTokenSource();
        List<string> messages = [];
        ScriptGlobals globals = new() { MessageHandler = text => { messages.Add(text); source.Cancel(); } };
        var script = WriteScript("loop.csx", "while (true) ScriptMessage(\"tick\");");

        var result = await ScriptRunner.RunAsync(script, globals, source.Token);

        Assert.False(result.Success);
        Assert.True(result.Cancelled);
        Assert.Single(messages);
        Assert.False(globals.CancellationToken.IsCancellationRequested);
    }

    [Fact]
    public async Task CancelledNestedScriptMakesTheOuterRunCancelled()
    {
        using var source = new CancellationTokenSource();
        ScriptGlobals globals = new() { MessageHandler = _ => source.Cancel() };
        WriteScript("child.csx", "while (true) ScriptMessage(\"tick\");");
        var parent = WriteScript("parent.csx", "RunUMTScript(\"child.csx\");");

        var result = await ScriptRunner.RunAsync(parent, globals, source.Token);

        Assert.True(result.Cancelled);
    }

    [Fact]
    public async Task BusyGateIsWaitedForBeforeTheMainThreadActionStarts()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        var entered = false;
        ScriptGlobals globals = new(data) { MainThreadAction = action => { entered = true; action(); } };
        var script = WriteScript("noop.csx", "");
        using var holder = data.Gate.BeginWrite(cancellationToken: TestContext.Current.CancellationToken);

        Task<ScriptRunResult> run;
        using (ExecutionContext.SuppressFlow())
            run = Task.Run(() => ScriptRunner.RunAsync(script, globals, timeout: TimeSpan.FromMilliseconds(200)), TestContext.Current.CancellationToken);
        var result = await run;

        Assert.True(result.Cancelled);
        Assert.False(entered);
    }

    [Fact]
    public async Task TimeoutEndsARunAndTheScriptCanObserveTheToken()
    {
        ScriptGlobals globals = new();
        var script = WriteScript("wait.csx", "CancellationToken.WaitHandle.WaitOne(10000); CancellationToken.ThrowIfCancellationRequested();");

        var result = await ScriptRunner.RunAsync(script, globals, timeout: TimeSpan.FromMilliseconds(100), cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Cancelled);
        Assert.Contains("timed out", result.Error);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ScriptRunner.RunAsync(script, globals, timeout: TimeSpan.Zero, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task InfiniteTimeoutRunsWithoutALimit()
    {
        var result = await ScriptRunner.RunAsync(WriteScript("infinite.csx", ""), new ScriptGlobals(), timeout: Timeout.InfiniteTimeSpan, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
    }

    [Fact]
    public async Task ScriptWithoutDataCanCreateItAndTheNewDataIsNotGated()
    {
        ScriptGlobals globals = new();

        var result = await ScriptRunner.RunAsync(WriteScript("make.csx", "MakeNewDataFile();"), globals, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.NotNull(globals.Data);
        using var free = globals.Data.Gate.BeginWrite(TimeSpan.Zero, cancellationToken: TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ScriptFailureIsNotReportedAsCancelled()
    {
        var result = await ScriptRunner.RunAsync(WriteScript("fail.csx", "throw new System.InvalidOperationException(\"x\");"), new ScriptGlobals(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.False(result.Cancelled);
    }

    [Fact]
    public async Task ScriptSeesTheInterfaceMembersAndHostHandlers()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        List<string> messages = [];
        ScriptGlobals globals = new(data, "data.win") { MessageHandler = messages.Add };
        var script = WriteScript("a.csx", "EnsureDataLoaded(); ScriptMessage(Data.Rooms.Count.ToString() + FilePath); SetProgressBar(\"x\", \"y\", 5, 10); IncrementProgress();");

        var result = await ScriptRunner.RunAsync(script, globals, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Equal([data.Rooms.Count + "data.win"], messages);
        Assert.Equal(6, globals.GetProgress());
        Assert.True(globals.ScriptExecutionSuccess);
    }

    [Fact]
    public async Task ScriptsWrittenForUndertaleModToolAreTranslated()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        ScriptGlobals globals = new(data);
        var script = WriteScript("utmt.csx", "using UndertaleModLib.Models;\nUndertaleData d = Data;\nif (d.Rooms.Count < 0) ScriptError(\"no\");\nScriptMessage(typeof(UndertaleRoom).Name);");
        List<string> messages = [];
        globals.MessageHandler = messages.Add;

        var result = await ScriptRunner.RunAsync(script, globals, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Equal(["GameMakerRoom"], messages);
    }

    [Fact]
    public async Task ScriptErrorAndMissingDataAreReported()
    {
        ScriptGlobals globals = new();

        var noData = await ScriptRunner.RunAsync(WriteScript("nodata.csx", "EnsureDataLoaded();"), globals, cancellationToken: TestContext.Current.CancellationToken);
        var error = await ScriptRunner.RunAsync(WriteScript("error.csx", "ScriptError(\"stop\", \"Title\");"), globals, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("No data file is currently loaded!", noData.Error);
        Assert.Equal("stop", error.Error);
        Assert.False(globals.ScriptExecutionSuccess);
        Assert.Equal("Title", globals.ScriptErrorType);
        var broken = await ScriptRunner.RunAsync(WriteScript("broken.csx", "int x = ;"), globals, cancellationToken: TestContext.Current.CancellationToken);
        Assert.StartsWith("Compilation error:", broken.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DialogsNeedAHost()
    {
        ScriptGlobals globals = new();

        var result = await ScriptRunner.RunAsync(WriteScript("dialog.csx", "PromptChooseDirectory();"), globals, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("UI host", result.Error, StringComparison.Ordinal);
        Assert.False(globals.ScriptQuestion("ok?"));
    }

    [Fact]
    public async Task NestedScriptsRunInsideTheRootOnly()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "mod"));
        File.WriteAllText(Path.Combine(_dir, "mod", "child.csx"), "ScriptMessage(\"child\");");
        File.WriteAllText(Path.Combine(_dir, "outside.csx"), "ScriptMessage(\"outside\");");
        List<string> messages = [];
        ScriptGlobals globals = new() { MessageHandler = messages.Add };

        var ok = await ScriptRunner.RunAsync(WriteScript(Path.Combine("mod", "parent.csx"), "RunUMTScript(\"child.csx\");"), globals, cancellationToken: TestContext.Current.CancellationToken);
        var escape = await ScriptRunner.RunAsync(WriteScript(Path.Combine("mod", "escape.csx"), "RunUMTScript(\"../outside.csx\");"), globals, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(ok.Success, ok.Error);
        Assert.Equal(["child"], messages);
        Assert.Equal("Nested script path escapes the script directory.", escape.Error);
    }

    [Fact]
    public void FilesAreComparedByContent()
    {
        var a = WriteScript("a.bin", "same");
        var b = WriteScript("b.bin", "same");
        var c = WriteScript("c.bin", "diff");

        ScriptGlobals globals = new();

        Assert.True(globals.AreFilesIdentical(a, b));
        Assert.False(globals.AreFilesIdentical(a, c));
    }

    [Fact]
    public void ProjectContextRunsTranslatedScriptsThroughTheSameHost()
    {
        var script = WriteScript("project.csx", "UndertaleData d = null;\nScriptMessage(\"ran\" + (d is null));");
        var context = ProjectContext.CreateWithDataFilePaths("input.win", "output.win", Path.Combine(_dir, "project.json"));
        List<string> messages = [];
        context.ScriptMessageHandler = messages.Add;

        Assert.True(context.RunUMTScript(script), context.ScriptErrorMessage);
        Assert.Equal(["ranTrue"], messages);
        Assert.True(context.LintUMTScript(script));
        Assert.False(context.LintUMTScript(WriteScript("broken.csx", "int x = ;")));
        Assert.Equal("CompilationErrorException", context.ScriptErrorType);
    }

    private sealed class AskingGlobals : ScriptGlobals
    {
        public string? Asked;

        public override string ScriptInputDialog(string title, string label, string defaultInput, string cancelText, string submitText, bool isMultiline, bool preventClose)
        {
            Asked = $"{title}|{label}|{defaultInput}|{cancelText}|{submitText}|{isMultiline}|{preventClose}";
            return "typed";
        }
    }

    [Fact]
    public async Task ShortScriptInputDialogFormMapsToTheFullForm()
    {
        AskingGlobals globals = new();
        var script = WriteScript("ask.csx", "var a = ScriptInputDialog(\"T\", \"L\", \"D\", true, true); var b = ScriptInputDialog(\"T\", \"L\", \"D\", false, false); ScriptMessage(a + \"/\" + b);");
        List<string> messages = [];
        globals.MessageHandler = messages.Add;

        var result = await ScriptRunner.RunAsync(script, globals, TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Equal("T|L|D|Cancel|OK|True|False", globals.Asked);
        Assert.Equal("typed/D", Assert.Single(messages));
    }

    [Fact]
    public async Task LoadedHelpersAndUndertaleModToolImportsAndJsonCompileLikeInUndertaleModTool()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        List<string> messages = [];
        ScriptGlobals globals = new(data, "data.win") { MessageHandler = messages.Add };
        WriteScript("helper.csx", "string RoomCount(UndertaleData d) => d.Rooms.Count.ToString();");
        var script = WriteScript("main.csx", "#load \"helper.csx\"\nusing UndertaleModTool;\nusing Newtonsoft.Json;\nScriptMessage(RoomCount(Data) + JsonConvert.SerializeObject(new[] { 1 }));");

        var result = await ScriptRunner.RunAsync(script, globals, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Equal(data.Rooms.Count + "[1]", Assert.Single(messages));
    }

    [Theory]
    [InlineData("using System.Windows.Forms;\nForm f = new();", true)]
    [InlineData("using System.Drawing;\nvar b = new Bitmap(1, 1);", true)]
    [InlineData("var b = new Bitmap(1, 1);", false)]
    [InlineData("int x = \"no\";", false)]
    public async Task CompileErrorSaysPlainlyWhenAScriptNeedsUndertaleModToolWindows(string source, bool needsWindows)
    {
        var result = await ScriptRunner.RunAsync(WriteScript("ui.csx", source), new ScriptGlobals(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(needsWindows, result.Error!.StartsWith("This script opens its own window", StringComparison.Ordinal));
        Assert.Equal(!needsWindows, result.Error.StartsWith("Compilation error:", StringComparison.Ordinal));
    }
    [Fact]
    public void ExePathIsTheFolderAboveScriptsLikeInUndertaleModTool()
    {
        var root = Path.GetFullPath(_dir);
        Assert.Equal(root, new ScriptGlobals(scriptPath: Path.Combine(root, "Scripts", "Technical Scripts", "a.csx")).ExePath);
        Assert.Equal(root, new ScriptGlobals(scriptPath: Path.Combine(root, "Scripts", "a.csx")).ExePath);
        Assert.Equal(Path.Combine(root, "mine"), new ScriptGlobals(scriptPath: Path.Combine(root, "mine", "a.csx")).ExePath);
        // a Scripts folder further up is someone else's folder, not UndertaleModTool's layout
        Assert.Equal(Path.Combine(root, "Scripts", "a", "b"), new ScriptGlobals(scriptPath: Path.Combine(root, "Scripts", "a", "b", "c.csx")).ExePath);
    }

    [Fact]
    public async Task ScriptInOneCategoryRunsAScriptOfAnotherCategoryByExePath()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "Scripts", "Technical Scripts"));
        Directory.CreateDirectory(Path.Combine(_dir, "Scripts", "Other"));
        File.WriteAllText(Path.Combine(_dir, "Scripts", "Other", "child.csx"), "ScriptMessage(\"child\");");
        var parent = Path.Combine(_dir, "Scripts", "Technical Scripts", "parent.csx");
        File.WriteAllText(parent, "RunUMTScript(Path.Join(ExePath, \"Scripts\", \"Other\", \"child.csx\"));");
        List<string> messages = [];
        ScriptGlobals globals = new(scriptPath: parent) { MessageHandler = messages.Add };

        var result = await ScriptRunner.RunAsync(parent, globals, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Equal("child", Assert.Single(messages));
    }
}
