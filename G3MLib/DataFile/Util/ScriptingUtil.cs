using Microsoft.CodeAnalysis.Scripting;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using G3MLib.DataFile.Scripting;

namespace G3MLib.DataFile.Util;

/// <summary>
/// Standard scripting utility functions.
/// </summary>
public static class ScriptingUtil
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Creates default scripting options for CSX scripts, with all standard imports/references.
    /// </summary>
    public static ScriptOptions CreateDefaultScriptOptions()
    {
        var options = ScriptOptions.Default
            .AddImports("G3MLib.DataFile", "G3MLib.DataFile.Models", "G3MLib.DataFile.Decompiler",
                        "G3MLib.DataFile.Scripting", "G3MLib.DataFile.Compiler",
                        "G3MLib.DataFile.Util",
                        "System", "System.IO", "System.Collections.Generic", "System.Linq", "System.Text",
                        "System.Text.Json", "System.Text.RegularExpressions", "System.Threading.Tasks",
                        "ImageMagick");
        Assembly[] references = [typeof(GameMakerObject).GetTypeInfo().Assembly,
                            typeof(Regex).GetTypeInfo().Assembly,
                            typeof(System.Text.Json.JsonSerializer).GetTypeInfo().Assembly,
                            typeof(ParallelEnumerable).GetTypeInfo().Assembly,
                            typeof(Microsoft.CSharp.RuntimeBinder.Binder).Assembly, // for "dynamic"
                            typeof(System.Timers.Timer).GetTypeInfo().Assembly,
                            typeof(ImageMagick.MagickImage).GetTypeInfo().Assembly,
                            typeof(Analyzer.Decompiler.DecompileContext).Assembly,
                            // UndertaleModTool references Newtonsoft.Json for its scripts, and many community scripts read JSON with it
                            typeof(Newtonsoft.Json.JsonConvert).Assembly];
#if MOBILE
        // The assemblies of an Android app have no file and the framework has no reference pack: every assembly is referenced from its metadata in memory.
        options = options.WithReferences(WithDependencies(options, references).Where(a => !a.IsDynamic).Select(a => InMemoryReferences.GetOrAdd(a, InMemoryReference)).OfType<Microsoft.CodeAnalysis.MetadataReference>());
#else
        options = options.AddReferences(references);
#endif
        return options.WithEmitDebugInformation(true); // When script throws an exception, adds an exception location (line number)
    }

#if MOBILE
    // Kept, because reading the metadata again for every script takes longer than compiling most of them
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Assembly, Microsoft.CodeAnalysis.PortableExecutableReference?> InMemoryReferences = new();

    // Roslyn's own default references by name, the assemblies of the app (not those of earlier scripts) and everything those refer to: what a script can use on desktop
    private static HashSet<Assembly> WithDependencies(ScriptOptions options, Assembly[] references)
    {
        HashSet<Assembly> found = [.. System.Runtime.Loader.AssemblyLoadContext.Default.Assemblies, .. references];
        Queue<Assembly> open = new(found);
        HashSet<string> tried = [];
        foreach (var name in options.MetadataReferences.OfType<Microsoft.CodeAnalysis.UnresolvedMetadataReference>())
            Add(new AssemblyName(name.Reference));
        while (open.TryDequeue(out var assembly))
        {
            foreach (var name in assembly.GetReferencedAssemblies())
                Add(name);
        }
        return found;

        void Add(AssemblyName name)
        {
            if (!tried.Add(name.Name)) return;
            try
            {
                var assembly = Assembly.Load(name);
                if (found.Add(assembly)) open.Enqueue(assembly);
            }
            catch (Exception ex) when (ex is IOException or BadImageFormatException)
            {
                // Not part of the app, so no script can use it either
            }
        }
    }

    /// <summary>A library of the app or the framework by its name, with or without version; null when there is none.</summary>
    internal static Microsoft.CodeAnalysis.PortableExecutableReference? FindInMemoryReference(string name)
    {
        try
        {
            return InMemoryReferences.GetOrAdd(Assembly.Load(new AssemblyName(new AssemblyName(name).Name ?? name)), InMemoryReference);
        }
        catch (Exception ex) when (ex is IOException or BadImageFormatException or ArgumentException)
        {
            return null;
        }
    }

    private static unsafe Microsoft.CodeAnalysis.PortableExecutableReference? InMemoryReference(Assembly assembly) =>
        System.Reflection.Metadata.AssemblyExtensions.TryGetRawMetadata(assembly, out var blob, out var length)
            ? Microsoft.CodeAnalysis.AssemblyMetadata.Create(Microsoft.CodeAnalysis.ModuleMetadata.CreateFromMetadata((IntPtr)blob, length)).GetReference()
            : null;
#endif

    /// <summary>
    /// Prettifies/stringifies a scripting-caused exception object, dealing with script stack traces and aggregate exceptions.
    /// </summary>
    public static string PrettifyException(in Exception exc)
    {
        ArgumentNullException.ThrowIfNull(exc);
        // If this is a simple script exception, return its message
        if (exc is ScriptException)
        {
            return exc.Message;
        }

        // Collect all original trace lines that we want to parse
        List<string> traceLines = [];
        void AddTraceLines(Exception exception)
        {
            if (exception.StackTrace is string stackTrace)
                traceLines.AddRange(stackTrace.Split(Environment.NewLine));
        }

        Dictionary<string, int>? exTypesDict = null;
        if (exc is AggregateException aggregateException)
        {
            List<string> exTypes = [];

            // Collect trace lines of inner exceptions, and track their exception type names
            foreach (var ex in aggregateException.InnerExceptions)
            {
                AddTraceLines(ex);
                exTypes.Add(ex.GetType().FullName);
            }

            // Create a mapping of each exception type to the number of its occurrences
            if (exTypes.Count > 1)
            {
                exTypesDict = exTypes.GroupBy(x => x)
                                     .Select(x => new { Name = x.Key, Count = x.Count() })
                                     .OrderByDescending(x => x.Count)
                                     .ToDictionary(x => x.Name, x => x.Count);
            }
        }
        else if (exc.InnerException is not null)
        {
            // Collect trace lines of single inner exception
            AddTraceLines(exc.InnerException);
        }
        AddTraceLines(exc);

        // Iterate over all lines in the stack trace, finding their line numbers and file names
        List<(string SourceFile, int LineNum)> loadedScriptLineNums = [];
        var expectedNumScriptTraceLines = 0;
        try
        {
            foreach (var traceLine in traceLines)
            {
                // Only handle trace lines that come from a script
                if (traceLine.TrimStart().StartsWith("at Submission", StringComparison.Ordinal))
                {
                    // Add to total count of expected script trace lines
                    expectedNumScriptTraceLines++;

                    // Get full path of the script file, within the line
                    var sourceFile = Regex.Match(traceLine, @"(?<=in ).*\.csx(?=:line \d+)", RegexOptions.CultureInvariant, RegexTimeout).Value;
                    if (!File.Exists(sourceFile))
                        continue;

                    // Try to find line number from the line
                    const string pattern = ":line ";
                    var linePos = traceLine.IndexOf(pattern, StringComparison.Ordinal);
                    if (linePos > 0 && int.TryParse(traceLine[(linePos + pattern.Length)..], out var lineNum))
                    {
                        loadedScriptLineNums.Add((sourceFile, lineNum));
                    }
                }
            }
        }
        catch (Exception e)
        {
            var excString = exc.ToString();

            var endOfPrevStack = excString.IndexOf("--- End of stack trace from previous location ---", StringComparison.Ordinal);
            if (endOfPrevStack != -1)
            {
                // Keep only stack trace of the script
                excString = excString[..endOfPrevStack];
            }

            return $"An error occurred while processing the exception text.\nError message - \"{e.Message}\"\nThe unprocessed text is below.\n\n" + excString;
        }

        // Generate final exception text to show.
        // If we found the expected number of script trace lines, then use them; otherwise, use the regular exception text.
        string excText;
        if (loadedScriptLineNums.Count == expectedNumScriptTraceLines)
        {
            // Read the code for the files to know what the code line associated with the stack trace is
            Dictionary<string, List<string>> scriptsCode = [];
            foreach ((var sourceFile, var _) in loadedScriptLineNums)
            {
                if (!scriptsCode.ContainsKey(sourceFile))
                {
                    string? scriptCode = null;
                    try
                    {
                        scriptCode = File.ReadAllText(sourceFile, Encoding.UTF8);
                    }
                    catch (Exception e)
                    {
                        var excString = exc.ToString();

                        return $"An error occurred while processing the exception text.\nError message - \"{e.Message}\"\nThe unprocessed text is below.\n\n" + excString;
                    }
                    scriptsCode.Add(sourceFile, [.. scriptCode.Split('\n')]);
                }
            }

            if (loadedScriptLineNums.Any(pair => pair.LineNum is <= 0 || pair.LineNum > scriptsCode[pair.SourceFile].Count))
                return exc.ToString();

            // Generate custom stack trace
            var excLines = string.Join('\n', loadedScriptLineNums.Select(pair =>
            {
                var scriptName = Path.GetFileName(pair.SourceFile);
                var scriptLine = scriptsCode[pair.SourceFile][pair.LineNum - 1]; // - 1 because line numbers start from 1
                return $"Line {pair.LineNum} in script {scriptName}: {scriptLine}";
            }));

            if (exTypesDict is not null)
            {
                var exTypesStr = string.Join(",\n", exTypesDict.Select(x => $"{x.Key}{((x.Value > 1) ? " (x" + x.Value + ")" : string.Empty)}"));
                excText = $"{exc.GetType().FullName}: One or more errors occurred:\n{exTypesStr}\n\nThe current stacktrace:\n{excLines}";
            }
            else
            {
                excText = $"{exc.GetType().FullName}: {exc.Message}\n\nThe current stacktrace:\n{excLines}";
            }
        }
        else
        {
            var excString = exc.ToString();

            var endOfPrevStack = excString.IndexOf("--- End of stack trace from previous location ---", StringComparison.Ordinal);
            if (endOfPrevStack != -1)
            {
                // Keep only stack trace of the script
                excString = excString[..endOfPrevStack];
            }

            excText = excString;
        }

        return excText;
    }
}
