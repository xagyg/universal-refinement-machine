namespace ZSpec2Cs.Tests;

static class Paths
{
    /// <summary>The repository root (the folder with zspec2cs.sln).</summary>
    public static readonly string Root = FindRoot();
    public static string Example(string name) => Path.Combine(Root, "..", "examples", name);
    public static string Impl(string name) => Path.Combine(Root, "tests", "impls", name);

    static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "zspec2cs.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("cannot find zspec2cs.sln above " + AppContext.BaseDirectory);
    }

    public static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "zspec2cs-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }
}
