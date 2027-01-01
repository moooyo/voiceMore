using System.Text;

namespace VoiceMore.Tests;

internal static class TestPaths
{
    public static string RepoRoot { get; } = LocateRepoRoot();

    public static string SharedDirectory => Path.Combine(RepoRoot, "shared");
    public static string SharedSpecsDirectory => Path.Combine(SharedDirectory, "specs");
    public static string SharedSqlDirectory => Path.Combine(SharedDirectory, "sql");
    public static string TestVectorsDirectory => Path.Combine(SharedDirectory, "test-vectors");
    public static string MacSourcesDirectory => Path.Combine(RepoRoot, "Sources");

    public static string ReadTestVectorJson(string filename)
    {
        string path = Path.Combine(TestVectorsDirectory, filename);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Golden test vector file not found: {path}", path);
        }

        return File.ReadAllText(path, Encoding.UTF8);
    }

    public static string ReadSharedSpecText(string filename)
    {
        string path = Path.Combine(SharedSpecsDirectory, filename);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Shared spec file not found: {path}", path);
        }

        return File.ReadAllText(path, Encoding.UTF8);
    }

    public static string ReadSharedSchemaSql()
    {
        string path = Path.Combine(SharedSqlDirectory, "schema.sql");
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Shared schema.sql not found: {path}", path);
        }

        return File.ReadAllText(path, Encoding.UTF8);
    }

    public static string ReadMacSwiftSource(params string[] relativeSegments)
    {
        string path = Path.Combine([MacSourcesDirectory, .. relativeSegments]);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"macOS Swift source not found: {path}", path);
        }

        return File.ReadAllText(path, Encoding.UTF8);
    }

    private static string LocateRepoRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (Directory.Exists(Path.Combine(current.FullName, "shared", "test-vectors"))
                && Directory.Exists(Path.Combine(current.FullName, "Sources")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        const string fallback = @"D:\Code\voiceMore";
        if (Directory.Exists(Path.Combine(fallback, "shared", "test-vectors")))
        {
            return fallback;
        }

        throw new DirectoryNotFoundException("Unable to locate Voice More repository root containing 'shared/test-vectors' and 'Sources'.");
    }
}
