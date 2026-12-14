using NUnit.Framework;

namespace Odin.Test.Helpers;

/// <summary>The repository's source tree, for tests that read the code itself.</summary>
public static class SourceTree
{
    /// <summary>The folder holding odin-core.sln, found upwards from the test's own folder.</summary>
    public static string Root()
    {
        var dir = TestContext.CurrentContext.TestDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "odin-core.sln")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        return dir ?? throw new InvalidOperationException("Could not find the solution root (odin-core.sln)");
    }
}
