using GigaPisar.App;
using Xunit;

namespace GigaPisar.Tests;

/// <summary>Folder resolution for installed/portable builds, moving models (#14), portable flag (#27).</summary>
public class StorageTests
{
    [Fact]
    public void PortableKeepsDataNextToTheExe()
    {
        Assert.Equal(@"C:\Apps\GigaPisar", AppPaths.ResolveAppDataDir(@"C:\Apps\GigaPisar\", true));
        Assert.Equal(@"C:\Apps\GigaPisar", AppPaths.ResolveLocalDataDir(@"C:\Apps\GigaPisar\", true));
        Assert.Equal(AppPaths.DefaultAppDataDir, AppPaths.ResolveAppDataDir(@"C:\Apps\GigaPisar", false));
        Assert.Equal(AppPaths.DefaultLocalDataDir, AppPaths.ResolveLocalDataDir(@"C:\Apps\GigaPisar", false));
    }

    [Fact]
    public void MoveModelsMovesBothFoldersAndKeepsExistingDestination()
    {
        var root = Path.Combine(Path.GetTempPath(), "gigapisar-models-" + Guid.NewGuid().ToString("N"));
        var from = Path.Combine(root, "old");
        var to = Path.Combine(root, "new");
        try
        {
            Directory.CreateDirectory(Path.Combine(from, "model"));
            File.WriteAllText(Path.Combine(from, "model", "v4_rnnt.yaml"), "cfg");
            Directory.CreateDirectory(Path.Combine(from, "brain"));
            File.WriteAllText(Path.Combine(from, "brain", "old.gguf"), "old");
            Directory.CreateDirectory(Path.Combine(to, "brain"));
            File.WriteAllText(Path.Combine(to, "brain", "new.gguf"), "new");

            ModelStorage.MoveModels(from, to);

            Assert.True(File.Exists(Path.Combine(to, "model", "v4_rnnt.yaml")));
            Assert.False(Directory.Exists(Path.Combine(from, "model")));
            Assert.Equal("new", File.ReadAllText(Path.Combine(to, "brain", "new.gguf")));
            Assert.Equal("old", File.ReadAllText(Path.Combine(from, "brain", "old.gguf")));   // existing destination wins
            Assert.False(File.Exists(Path.Combine(to, "brain", "old.gguf")));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void MoveModelsOfMissingFoldersIsANoOp()
    {
        var root = Path.Combine(Path.GetTempPath(), "gigapisar-empty-" + Guid.NewGuid().ToString("N"));
        var from = Path.Combine(root, "a");
        var to = Path.Combine(root, "b");
        try
        {
            Directory.CreateDirectory(from);
            ModelStorage.MoveModels(from, to);
            Assert.False(Directory.Exists(to));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }
}

/// <summary>Cloud service selection and the Gemini default-model fixes (#9).</summary>
public class BrainProvidersTests
{
    [Theory]
    [InlineData("AQ.abc123")]
    [InlineData("AIzaSySomething")]
    public void GeminiKeysAreRecognized(string key) => Assert.Equal(BrainProviders.Gemini, BrainProviders.FromKey(key));

    [Fact]
    public void StaleSavedModelIsReplacedByACurrentOne()
    {
        string[] listed = ["gemini-2.5-flash", "gemini-2.0-flash", "gemini-3.5-flash", "gemini-3.8-flash"];
        var offered = BrainProviders.UsableModels(BrainProviders.Gemini, listed).ToList();
        Assert.Equal(["gemini-3.5-flash", "gemini-3.8-flash"], offered);
        Assert.Equal("gemini-3.8-flash", BrainProviders.PickModelAfterLoad(BrainProviders.Gemini, "gemini-2.5-flash", offered, pickDefault: false));
        Assert.Equal("gemini-3.5-flash", BrainProviders.PickModelAfterLoad(BrainProviders.Gemini, "gemini-3.5-flash", offered, pickDefault: false));
        Assert.DoesNotContain("gemini-2.5-flash", BrainProviders.Gemini.PreferredModels);
    }

    [Fact]
    public void DefaultGeminiModelPrefersTheNewestFlash()
    {
        string[] offeredAlphabetical = ["gemini-3.5-flash", "gemini-3.8-flash"];
        Assert.Equal("gemini-3.8-flash", BrainProviders.PickDefault(BrainProviders.Gemini, offeredAlphabetical));
        Assert.Equal("gemini-3.8-flash", BrainProviders.PickModelAfterLoad(BrainProviders.Gemini, "", offeredAlphabetical, pickDefault: true));
    }

    [Fact]
    public void ChatModelsStripPrefixAndDropNonChatModels()
    {
        string[] ids = ["models/gemini-3.8-flash", "text-embedding-004", "whisper-1", "gemini-3.5-flash-lite"];
        Assert.Equal(["gemini-3.8-flash", "gemini-3.5-flash-lite"], BrainProviders.ChatModels(ids));
    }
}
