using GameHitch.Platform;
using Xunit;

namespace GameHitch.Tests;

public class AppPathsTests
{
    [Fact]
    public void MovesTheOldDataFolderOnceAndKeepsItsFiles()
    {
        var local = Directory.CreateTempSubdirectory("gh-paths-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(local, "GameBench", "recordings"));
            File.WriteAllText(Path.Combine(local, "GameBench", "settings.json"), "{}");

            var root = AppPaths.DefaultRoot(local);

            Assert.Equal(Path.Combine(local, "GameHitch"), root);
            Assert.True(File.Exists(Path.Combine(root, "settings.json")));
            Assert.True(Directory.Exists(Path.Combine(root, "recordings")));
            Assert.False(Directory.Exists(Path.Combine(local, "GameBench")));
            Assert.Equal(root, AppPaths.DefaultRoot(local));
        }
        finally { Directory.Delete(local, true); }
    }
}
