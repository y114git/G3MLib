using System.Collections.ObjectModel;
using G3MLib.DataFile;
using G3MLib.DataFile.Compiler;
using G3MLib.DataFile.Models;

namespace G3MLib.Tests;

public sealed class CodeImportGroupTests
{
    [Fact("CodeImportGroupTests.cs", 9)]
    public void QueueReplaceCreatesAndLinksScriptCode()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        CodeImportGroup codeImportGroup = new(data);
        codeImportGroup.QueueReplace("gml_Script_probe", "return 1;");
        codeImportGroup.Import();
        var gameMakerScript = data.Scripts.ByName("probe");
        Assert.NotNull(gameMakerScript.Code);
        Assert.Same(gameMakerScript.Code, data.Code.ByName("gml_Script_probe"));
    }

    [Fact("CodeImportGroupTests.cs", 23)]
    public void QueueReplaceWithoutAssetCreationCreatesOnlyCode()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        CodeImportGroup codeImportGroup = new(data)
        {
            AutoCreateAssets = false
        };
        codeImportGroup.QueueReplace("gml_Script_probe", "return 1;");
        codeImportGroup.Import();
        Assert.NotNull(data.Code.ByName("gml_Script_probe"));
        Assert.Null(data.Scripts.ByName("probe"));
    }

    [Fact("CodeImportGroupTests.cs", 36)]
    public void QueueAppendAndPrependModifyExistingCode()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        CodeImportGroup initial = new(data);
        initial.QueueReplace("gml_Script_probe", "return 1;");
        initial.Import();

        CodeImportGroup edits = new(data);
        edits.QueuePrepend("gml_Script_probe", "var before = 0;");
        edits.QueueAppend("gml_Script_probe", "var after = 2;");
        edits.Import();

        var code = data.Code.ByName("gml_Script_probe");
        Assert.NotEmpty(code.Instructions);
        Assert.NotNull(data.Scripts.ByName("probe").Code);
    }

    [Fact("CodeImportGroupTests.cs", 57)]
    public void QueueFindReplaceModifiesExistingCode()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        CodeImportGroup initial = new(data);
        initial.QueueReplace("gml_Script_probe", "return 1;");
        initial.Import();

        CodeImportGroup edits = new(data);
        edits.QueueFindReplace("gml_Script_probe", "return 1;", "return 2;");
        edits.Import();

        Assert.Equal("pushi.e 2", data.Code.ByName("gml_Script_probe").Instructions[0].ToString());
    }

    [Fact("CodeImportGroupTests.cs", 36)]
    public void QueueReplaceCreatesGlobalInitAndObjectEvent()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        CodeImportGroup codeImportGroup = new(data);
        codeImportGroup.QueueReplace("gml_GlobalScript_boot", "return 1;");
        codeImportGroup.QueueReplace("gml_Object_obj_probe_Create_0", "return 2;");
        codeImportGroup.Import();
        Assert.Equal("gml_GlobalScript_boot", Assert.Single(data.GlobalInitScripts).Code.Name.Content);
        var action = Assert.Single((IEnumerable<GameMakerGameObject.EventAction>)Assert.Single((IEnumerable<GameMakerGameObject.Event>)((Collection<GameMakerPointerList<GameMakerGameObject.Event>>)(object)data.GameObjects.ByName("obj_probe").Events)[0]).Actions);
        Assert.NotNull(action.CodeId);
        Assert.Equal("gml_Object_obj_probe_Create_0", action.CodeId.Name.Content);
    }

    [Fact("CodeImportGroupTests.cs", 54)]
    public void QueueReplaceCreatesCollisionEvent()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        data.GameObjects.Add(new GameMakerGameObject
        {
            Name = data.Strings.MakeString("obj_target")
        });
        CodeImportGroup codeImportGroup = new(data);
        codeImportGroup.QueueReplace("gml_Object_obj_probe_Collision_obj_target", "return 3;");
        codeImportGroup.Import();
        var @event = Assert.Single((IEnumerable<GameMakerGameObject.Event>)((Collection<GameMakerPointerList<GameMakerGameObject.Event>>)(object)data.GameObjects.ByName("obj_probe").Events)[4]);
        Assert.Equal(0u, @event.EventSubtype);
    }

    // A script asset whose code declares no function yet, and code that calls it
    private static GameMakerCode EarlyCaller(GameMakerData data, string script, string prefix = "gml_GlobalScript_")
    {
        CodeImportGroup group = new(data);
        group.QueueReplace(prefix + script, "global.ready = 1;");
        group.Import();
        if (data.Scripts.ByName(script) is null)
            data.Scripts.Add(new GameMakerScript { Name = data.Strings.MakeString(script), Code = data.Code.ByName(prefix + script) });
        group = new(data);
        group.QueueReplace("gml_Object_obj_probe_Create_0", $"value = {script}(5);");
        group.Import();
        var caller = data.Code.ByName("gml_Object_obj_probe_Create_0");
        Assert.Contains(script, Calls(caller));
        return caller;
    }

    private static IEnumerable<string> Calls(GameMakerCode code) => code.Instructions.Select(i => i.ValueFunction?.Name?.Content).OfType<string>();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CodeCompiledBeforeAGlobalFunctionCallsTheFunction(bool relink)
    {
        using var data = GameMakerData.CreateNew2026LTS();
        var caller = EarlyCaller(data, "probe");

        CodeImportGroup group = new(data) { RelinkScriptCalls = relink };
        group.QueueReplace("gml_GlobalScript_probe", "function probe(arg0) { return arg0 * 2; }");
        group.Import();

        Assert.Contains(relink ? "gml_Script_probe" : "probe", Calls(caller));
        Assert.Equal(relink, data.Functions.ByName("probe") is null);
        Assert.Contains(caller.Instructions.First(i => i.ValueFunction?.Name?.Content.EndsWith("probe", StringComparison.Ordinal) == true).ValueFunction, data.Functions);

        using var stream = new MemoryStream();
        GameMakerIO.Write(stream, data);
        stream.Position = 0;
        using var reread = GameMakerIO.Read(stream);
        Assert.Contains(relink ? "gml_Script_probe" : "probe", Calls(reread.Code.ByName(caller.Name.Content)));
    }

    [Fact]
    public void ACallCompiledEarlierInTheSameImportReachesTheFunction()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        CodeImportGroup group = new(data);
        group.QueueReplace("gml_GlobalScript_probe", "global.ready = 1;");
        data.Scripts.Add(new GameMakerScript { Name = data.Strings.MakeString("probe"), Code = data.Code.ByName("gml_GlobalScript_probe") });
        group.QueueReplace("gml_Object_obj_probe_Create_0", "value = probe(5);");
        group.QueueReplace("gml_GlobalScript_probe", "function probe(arg0) { return arg0 * 2; }");
        group.Import();

        Assert.Contains("gml_Script_probe", Calls(data.Code.ByName("gml_Object_obj_probe_Create_0")));
        Assert.Null(data.Functions.ByName("probe"));
    }

    [Fact]
    public void AFailedCompileLeavesEarlierCallsAlone()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        var caller = EarlyCaller(data, "probe");

        CodeImportGroup group = new(data);
        group.QueueReplace("gml_GlobalScript_probe", "function probe(arg0) { return arg0 * ; }");
        Assert.False(group.Import(throwOnFailedCompile: false).Successful);

        Assert.Contains("probe", Calls(caller));
        Assert.NotNull(data.Functions.ByName("probe"));
    }

    [Fact]
    public void ACallThatMeansSomethingElseKeepsItsMeaning()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        var caller = EarlyCaller(data, "probe", "gml_Script_");
        data.Functions.EnsureDefined("ext_probe", data.Strings);
        GameMakerExtensionFile file = new();
        file.Functions.Add(new GameMakerExtensionFunction { Name = data.Strings.MakeString("ext_probe") });
        GameMakerExtension extension = new();
        extension.Files.Add(file);
        data.Extensions.Add(extension);
        data.Functions.EnsureDefined("unknown_probe", data.Strings);

        CodeImportGroup group = new(data);
        group.QueueReplace("gml_GlobalScript_library", "function probe(arg0) { return 1; } function ext_probe() { return 2; } function unknown_probe() { return 3; }");
        group.Import();

        Assert.Contains("probe", Calls(caller));
        Assert.NotNull(data.Functions.ByName("probe"));
        Assert.NotNull(data.Functions.ByName("ext_probe"));
        Assert.NotNull(data.Functions.ByName("unknown_probe"));
    }
}

public sealed class CompileGroupMacroTests
{
    [Fact]
    public void AddMacrosJoinsContinuationsAndSkipsCommentsAndStrings()
    {
        using var data = GameMakerData.CreateNew2026LTS();
        CompileGroup group = new(data);
        group.AddMacros("#macro A 1 + \\\r\n 2\r\n// #macro B 3\r\ns = \"\n#macro C 4\n\";\r\n#macro D 5\r\n");
        Assert.Equal(["A", "D"], group.Macros.Keys.Order());
        Assert.Equal("1 +  2", group.Macros["A"].Trim());
    }
}
