using System.Collections.Immutable;
using System.IO;
using System.Text;
using G3MLib.DataFile.Legacy;
using G3MLib.DataFile.Util;
using Microsoft.CodeAnalysis;
#if !MOBILE
using Microsoft.CodeAnalysis.CSharp.Scripting;
#endif
using Microsoft.CodeAnalysis.Scripting;

namespace G3MLib.DataFile.Scripting;

/// <summary>The outcome of running a script. <see cref="Error"/> is a message ready to show to a user.</summary>
public sealed record ScriptRunResult(bool Success, string? Error = null)
{
    /// <summary>True when the run stopped because its token was cancelled or its timeout passed. <see cref="Success"/> is false then.</summary>
    public bool Cancelled { get; init; }
}

/// <summary>
/// Compiles and runs <c>.csx</c> scripts against <see cref="ScriptGlobals"/>. Every host (CLI, GUI, project imports) goes through here,
/// so scripts written for UndertaleModTool are translated and see the same options everywhere.
/// </summary>
public static class ScriptRunner
{
    /// <summary>Script options for <paramref name="scriptPath"/>: the standard imports and references, with <c>#load</c> and <c>#r</c> resolved next to the script.</summary>
    public static ScriptOptions CreateOptions(string scriptPath)
    {
        var directory = Path.GetDirectoryName(scriptPath) ?? Environment.CurrentDirectory;
        return ScriptingUtil.CreateDefaultScriptOptions()
            .WithFilePath(scriptPath)
            .WithFileEncoding(Encoding.UTF8)
            .WithSourceResolver(new TranslatingSourceResolver(ScriptSourceResolver.Default.WithBaseDirectory(directory)))
#if MOBILE
            .WithMetadataResolver(new InMemoryMetadataResolver(ScriptMetadataResolver.Default.WithBaseDirectory(directory)));
#else
            .WithMetadataResolver(ScriptMetadataResolver.Default.WithBaseDirectory(directory));
#endif
    }

#if MOBILE
    /// <summary>Compiles a script without running it and returns what runs it. Throws <see cref="CompilationErrorException"/> when it does not compile.</summary>
    /// <remarks>
    /// Roslyn's script API always references the core library through its file, and the assemblies of an Android app have none,
    /// so the script is compiled as a script compilation over the in-memory references and run through its submission factory.
    /// </remarks>
    public static Func<ScriptGlobals, Task<object>> Compile(string scriptPath)
    {
        var options = CreateOptions(scriptPath);
        var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(UTMTScriptTranslator.Translate(File.ReadAllText(scriptPath, Encoding.UTF8)),
            new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(Microsoft.CodeAnalysis.CSharp.LanguageVersion.Latest, kind: SourceCodeKind.Script), scriptPath, Encoding.UTF8);
        var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.CreateScriptCompilation(Path.GetFileNameWithoutExtension(scriptPath), tree, options.MetadataReferences,
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, usings: options.Imports,
                sourceReferenceResolver: options.SourceResolver, metadataReferenceResolver: options.MetadataResolver, allowUnsafe: options.AllowUnsafe),
            returnType: typeof(object), globalsType: typeof(ScriptGlobals));
        using var image = new MemoryStream();
        using var symbols = new MemoryStream();
        var emitted = compilation.Emit(image, symbols);
        ImmutableArray<Diagnostic> errors = [.. emitted.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)];
        if (!errors.IsEmpty)
        {
            throw new CompilationErrorException(string.Join(Environment.NewLine, errors), errors);
        }
        // Roslyn emits nothing, and no error, for a script without any statement
        if (!emitted.Success)
        {
            return _ => Task.FromResult<object>(null);
        }

        // The script and its #r files get a context of their own, so no later script sees them. Only #r files have a path: the in-memory references come from the app.
        var context = new System.Runtime.Loader.AssemblyLoadContext(scriptPath);
        string[] files = [.. compilation.References.OfType<PortableExecutableReference>().Select(reference => reference.FilePath).OfType<string>()];
        context.Resolving += (_, name) => files.Select(file => Path.Combine(Path.GetDirectoryName(file) ?? string.Empty, name.Name + ".dll")).FirstOrDefault(File.Exists) is { } beside
            ? context.LoadFromAssemblyPath(beside) : null;
        foreach (var file in files)
        {
            context.LoadFromAssemblyPath(file);
        }

        const string broken = "The compiled script has no submission factory.";
        var entry = compilation.GetEntryPoint(CancellationToken.None) ?? throw new InvalidOperationException(broken);
        image.Position = 0;
        symbols.Position = 0;
        var factory = context.LoadFromStream(image, symbols).GetType(entry.ContainingType.MetadataName, throwOnError: true)?
            .GetMethod(entry.MetadataName, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
            ?? throw new InvalidOperationException(broken);
        // The submission array holds the globals first, then one slot for this submission
        return globals => factory.Invoke(null, [new object?[] { globals, null }]) as Task<object> ?? throw new InvalidOperationException(broken);
    }
#else
    /// <summary>Compiles a script without running it. Throws <see cref="CompilationErrorException"/> when it does not compile.</summary>
    public static Script<object> Compile(string scriptPath)
    {
        var script = Create(scriptPath);
        ImmutableArray<Diagnostic> errors = [.. script.Compile().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)];
        if (!errors.IsEmpty)
        {
            throw new CompilationErrorException(string.Join(Environment.NewLine, errors), errors);
        }

        return script;
    }
#endif

    /// <summary>
    /// Runs a script and reports failures as a result instead of throwing. Cancellation is cooperative: the script sees the token as <see cref="ScriptGlobals.CancellationToken"/>,
    /// and <see cref="ScriptGlobals"/> members, progress calls and the library's bulk operations stop with an <see cref="OperationCanceledException"/> once it is cancelled,
    /// so a script that never checks it still ends at its next library call. The token also ends when <paramref name="timeout"/> passes, when a nested run's parent is cancelled,
    /// or when the operation that started the script (such as a project import) is cancelled. The timeout also counts the time spent waiting for the data gate; <see cref="Timeout.InfiniteTimeSpan"/> or null means no limit. A cancelled run (a nested one included) returns <see cref="ScriptRunResult.Cancelled"/>.
    /// </summary>
    /// <remarks>
    /// The run holds the write gate of the <see cref="ScriptGlobals.Data"/> that is set when it starts. With no data (a script may call <c>MakeNewDataFile</c>) nothing is held, and a data
    /// object a script creates or assigns itself is not gated. The gate scope is bound to the thread that <see cref="ScriptGlobals.MainThreadAction"/> runs the script on and stays bound
    /// until the script ends, so code that runs on that thread meanwhile (a click handler handled while the script shows a dialog) is inside the scope and passes the gate.
    /// A host must not save, import or start another script from such a callback while a script runs.
    /// </remarks>
    public static Task<ScriptRunResult> RunAsync(string scriptPath, ScriptGlobals globals, CancellationToken cancellationToken = default, TimeSpan? timeout = null)
        => Task.FromResult(Run(scriptPath, globals, cancellationToken, timeout));

    /// <summary>The synchronous core of <see cref="RunAsync"/>: the script runs on the calling thread (or on the host's main thread) and the result is ready when this returns.</summary>
    internal static ScriptRunResult Run(string scriptPath, ScriptGlobals globals, CancellationToken cancellationToken = default, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(globals);
        TimeSpan? limit = timeout == Timeout.InfiniteTimeSpan ? null : timeout;
        if (limit is { } checkedLimit && checkedLimit <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "The timeout must be positive, or Timeout.InfiniteTimeSpan for no limit.");
        }

        var fullPath = Path.GetFullPath(scriptPath);
        var previousPath = globals.ScriptPath;
        var previousToken = globals.CancellationToken;
        using var timeoutSource = new CancellationTokenSource();
        if (limit is { } after)
        {
            timeoutSource.CancelAfter(after);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, ModdingCancellation.Token, previousToken, timeoutSource.Token);
        var token = linked.Token;
        try
        {
            globals.CancellationToken = token;
            globals.ScriptPath = fullPath;
            globals.ClearScriptError();
            globals.ScriptRootPath ??= Path.GetDirectoryName(fullPath);
            var script = Compile(fullPath);
            // The gate is taken here, so a busy gate never blocks the host's main thread; the scope is bound to the thread that runs the script
            using var gate = globals.Data?.Gate.Acquire(write: true, cancellationToken: token);
            // The ambient token is set inside the action because a host may run it on another thread
            globals.MainThreadAction(() =>
            {
                using var scope = ModdingCancellation.Begin(token);
                gate?.Bind();
                try
                {
                    // Roslyn has no synchronous run and MainThreadAction takes a synchronous Action: the script must end before the gate is released
                    script.RunAsync(globals, token).GetAwaiter().GetResult();
                }
                finally
                {
                    gate?.Unbind();
                }
            });
            return new ScriptRunResult(true);
        }
        catch (CompilationErrorException e)
        {
            globals.SetScriptError(e);
            return new ScriptRunResult(false, DescribeCompilationError(e.Diagnostics));
        }
        catch (Exception e) when (token.IsCancellationRequested && ModdingCancellation.IsCancellation(e))
        {
            var timedOut = timeoutSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
            return new ScriptRunResult(false, timedOut ? $"Script timed out after {timeout}." : "Script was cancelled.") { Cancelled = true };
        }
        catch (Exception e)
        {
            if (e is not ScriptException || globals.ScriptErrorMessage.Length == 0)
            {
                globals.SetScriptError(e);
            }
            var inner = e is AggregateException { InnerExceptions: [Exception single] } ? single : e;
            return new ScriptRunResult(false, inner is ScriptException ? inner.Message : "Script execution failed: " + ScriptingUtil.PrettifyException(in inner));
        }
        finally
        {
            globals.ScriptPath = previousPath;
            globals.CancellationToken = previousToken;
        }
    }

    /// <summary>Runs a script started by another script. The path is relative to the calling script and must stay inside the globals' root directory.</summary>
    internal static bool RunNested(string path, ScriptGlobals globals)
    {
        var root = globals.ScriptRootPath ?? Environment.CurrentDirectory;
        var directory = Path.GetDirectoryName(globals.ScriptPath) ?? root;
        var fullPath = Path.GetFullPath(path, directory);
        var relative = Path.GetRelativePath(root, fullPath);
        if (Path.IsPathRooted(relative) || relative.Equals("..", StringComparison.Ordinal) || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new ScriptException("Nested script path escapes the script directory.");
        }

        if (!File.Exists(fullPath))
        {
            throw new ScriptException("Script was not found: " + fullPath);
        }

        var result = Run(fullPath, globals);
        if (result.Cancelled)
        {
            // A ScriptException would make the outer run report a failure instead of a cancellation
            throw new OperationCanceledException(globals.CancellationToken);
        }

        if (!result.Success)
        {
            throw new ScriptException(result.Error);
        }

        return true;
    }

    // Namespaces of the Windows-only UI that UndertaleModTool scripts use to build their own windows
    private static readonly string[] WindowToolkitNamespaces = ["System.Windows", "System.Drawing"];

    /// <summary>The compiler errors, led by a plain reason when the script needs UndertaleModTool's Windows-only UI.</summary>
    internal static string DescribeCompilationError(ImmutableArray<Diagnostic> diagnostics)
    {
        const int shown = 20;
        var details = string.Join(Environment.NewLine, diagnostics.Take(shown));
        if (diagnostics.Length > shown)
            details += Environment.NewLine + $"... and {diagnostics.Length - shown} more errors";
        // A missing type counts as a UI need only when the script itself names one of those namespaces
        var needsWindows = diagnostics.Any(diagnostic => diagnostic.Id is "CS0234" or "CS0246" or "CS0103"
            && diagnostic.Location.SourceTree?.GetText().ToString() is { } source
            && WindowToolkitNamespaces.Any(name => source.Contains(name, StringComparison.Ordinal)));
        return (needsWindows
            ? "This script opens its own window with the Windows-only UI of UndertaleModTool (Windows Forms, WPF or System.Drawing). This tool does not have that UI, so the script cannot run here. Use a version of the script without its own window."
            : "Compilation error:") + Environment.NewLine + details;
    }

#if !MOBILE
    private static Script<object> Create(string scriptPath) =>
        CSharpScript.Create(UTMTScriptTranslator.Translate(File.ReadAllText(scriptPath, Encoding.UTF8)), CreateOptions(scriptPath), typeof(ScriptGlobals));
#endif
}

#if MOBILE
internal static class MobileScriptExtensions
{
    internal static Task<object> RunAsync(this Func<ScriptGlobals, Task<object>> script, ScriptGlobals globals, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return script(globals);
    }
}

/// <summary>Resolves <c>#r</c> like the default resolver, and the libraries of the app and the framework from memory, because an Android app has no files of them.</summary>
internal sealed class InMemoryMetadataResolver(MetadataReferenceResolver inner) : MetadataReferenceResolver
{
    private readonly MetadataReferenceResolver inner = inner;

    public override ImmutableArray<PortableExecutableReference> ResolveReference(string reference, string? baseFilePath, MetadataReferenceProperties properties)
    {
        // A name with .dll may be a file beside the script, which comes first as on desktop
        var isFile = reference.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        if (isFile && inner.ResolveReference(reference, baseFilePath, properties) is { IsDefaultOrEmpty: false } file)
        {
            return file;
        }

        return ScriptingUtil.FindInMemoryReference(isFile ? reference[..^4] : reference) is { } known ? [known]
            : isFile ? [] : inner.ResolveReference(reference, baseFilePath, properties);
    }

    public override bool Equals(object? obj) => obj is InMemoryMetadataResolver other && inner.Equals(other.inner);

    public override int GetHashCode() => inner.GetHashCode();
}
#endif

/// <summary>Resolves <c>#load</c> like the default resolver and translates the loaded file, so helpers written for UndertaleModTool compile as the main script does.</summary>
internal sealed class TranslatingSourceResolver(SourceReferenceResolver inner) : SourceReferenceResolver
{
    private readonly SourceReferenceResolver inner = inner;

    public override string? NormalizePath(string path, string? baseFilePath) => inner.NormalizePath(path, baseFilePath);

    public override string? ResolveReference(string path, string? baseFilePath) => inner.ResolveReference(path, baseFilePath);

    public override Stream OpenRead(string resolvedPath)
    {
        using var reader = new StreamReader(inner.OpenRead(resolvedPath), Encoding.UTF8);
        return new MemoryStream(Encoding.UTF8.GetBytes(UTMTScriptTranslator.Translate(reader.ReadToEnd())));
    }

    public override bool Equals(object? obj) => obj is TranslatingSourceResolver other && inner.Equals(other.inner);

    public override int GetHashCode() => inner.GetHashCode();
}
