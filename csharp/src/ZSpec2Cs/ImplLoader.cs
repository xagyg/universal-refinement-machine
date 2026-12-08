// Compiles a C# implementation in memory with Roslyn and loads it, the C# counterpart of
// importing a Python module.
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace ZSpec2Cs;

public class CompileException(string message, IReadOnlyList<string> errors) : Exception(message)
{
    public IReadOnlyList<string> Errors { get; } = errors;
}

public static class ImplLoader
{
    // The same implicit usings a 'dotnet new console' project gets.
    const string GlobalUsings = """
        global using System;
        global using System.Collections.Generic;
        global using System.IO;
        global using System.Linq;
        global using System.Net.Http;
        global using System.Threading;
        global using System.Threading.Tasks;
        """;

    static readonly Lazy<List<MetadataReference>> References = new(() =>
    {
        var tpa = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        // framework assemblies only: the app's own dependencies are not the impl's business
        var fw = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        return tpa.Where(p => Path.GetDirectoryName(p) == fw)
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToList();
    });

    /// <summary>The .cs files of an implementation: a file, or every .cs under a directory
    /// (bin/ and obj/ excluded).</summary>
    public static List<string> SourceFiles(string path)
    {
        if (File.Exists(path)) return [path];
        if (Directory.Exists(path))
        {
            var sep = Path.DirectorySeparatorChar;
            return Directory.EnumerateFiles(path, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains($"{sep}bin{sep}") && !f.Contains($"{sep}obj{sep}"))
                .Order(StringComparer.Ordinal).ToList();
        }
        throw new FileNotFoundException($"no such file or directory: {path}");
    }

    public static Assembly Load(string path) =>
        Compile(SourceFiles(path).Select(f => (f, File.ReadAllText(f))).ToList());

    public static Assembly Compile(List<(string Path, string Text)> sources)
    {
        var opts = new CSharpParseOptions(LanguageVersion.Latest);
        var trees = sources.Select(s => CSharpSyntaxTree.ParseText(s.Text, opts, s.Path)).ToList();
        trees.Add(CSharpSyntaxTree.ParseText(GlobalUsings, opts, "GlobalUsings.g.cs"));
        var compilation = CSharpCompilation.Create(
            "impl_under_test_" + Guid.NewGuid().ToString("N"),
            trees, References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable,
                allowUnsafe: false));
        using var ms = new MemoryStream();
        var result = compilation.Emit(ms);
        if (!result.Success)
        {
            var errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
                .Take(20).Select(d => d.ToString()).ToList();
            throw new CompileException("the implementation does not compile", errors);
        }
        ms.Position = 0;
        var alc = new AssemblyLoadContext("impl", isCollectible: true);
        return alc.LoadFromStream(ms);
    }
}
