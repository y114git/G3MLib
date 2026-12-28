#if MOBILE
using G3MLib.DataFile.Scripting;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace G3MLib.Tests;

public sealed class MobileScriptTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("g3mlib-script-test-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (UnauthorizedAccessException) { } // Windows keeps a loaded library locked
    }

    private string Script(string name, string code)
    {
        var path = Path.Combine(_root, name + ".csx");
        File.WriteAllText(path, code);
        return path;
    }

    [Theory]
    [InlineData("System.Xml")]
    [InlineData("System.IO.Compression.dll")]
    [InlineData("System.Xml.Linq, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089")]
    public async Task AScriptCanNameALibraryOfTheFramework(string library)
    {
        var result = await ScriptRunner.RunAsync(Script("framework", $"#r \"{library}\"\nvar document = new System.Xml.XmlDocument();"), new ScriptGlobals(), TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
    }

    [Fact]
    public async Task ALibraryBesideAScriptIsNotSeenByTheNextScript()
    {
        var helper = CSharpCompilation.Create("helper", [CSharpSyntaxTree.ParseText("public static class Helper { public static int Value => 5; }", cancellationToken: TestContext.Current.CancellationToken)],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.True(helper.Emit(Path.Combine(_root, "helper.dll"), cancellationToken: TestContext.Current.CancellationToken).Success);

        var first = await ScriptRunner.RunAsync(Script("first", "#r \"helper.dll\"\nif (Helper.Value != 5) throw new Exception();"), new ScriptGlobals(), TestContext.Current.CancellationToken);
        var second = await ScriptRunner.RunAsync(Script("second", "var value = Helper.Value;"), new ScriptGlobals(), TestContext.Current.CancellationToken);

        Assert.True(first.Success, first.Error);
        Assert.False(second.Success);
    }

    [Fact]
    public async Task AScriptCancelledBeforeItStartsDoesNotRun()
    {
        using CancellationTokenSource source = new();
        var marker = Path.Combine(_root, "ran");
        ScriptGlobals globals = new()
        {
            MainThreadAction = action =>
            {
                source.Cancel();
                action();
            }
        };

        var result = await ScriptRunner.RunAsync(Script("cancelled", $"File.WriteAllText(@\"{marker}\", \"\");"), globals, source.Token);

        Assert.True(result.Cancelled);
        Assert.False(File.Exists(marker));
    }
}
#endif
