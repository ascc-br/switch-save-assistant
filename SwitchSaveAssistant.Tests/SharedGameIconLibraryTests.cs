using SwitchSaveAssistant.Core.Emulators;

namespace SwitchSaveAssistant.Tests;

public sealed class SharedGameIconLibraryTests : IDisposable
{
    private const string Title = "010082400BCC6000";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("IconLibrary-");
    private string LibraryPath => Path.Combine(_root.FullName, "GameIcons");
    private SharedGameIconLibrary Library => new(LibraryPath);
    private static byte[] Png => Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAFklEQVR4nGMM6AlgYGBgYmBgYGBgAAAOOgEwNEFSnAAAAABJRU5ErkJggg==");

    [Fact] public void MissingReturnsNullWithoutCreatingDirectory()
    {
        Assert.Null(Library.Read(Title));
        Assert.False(Directory.Exists(LibraryPath));
    }
    [Fact] public void ImportPersistsByTitleAcrossInstances()
    {
        Library.ImportPng(Title.ToLowerInvariant(), Png);
        Assert.Equal(Png, Library.Read(Title));
        Assert.Null(Library.Read("010082400BCC6001"));
    }
    [Fact] public void DoesNotOverwriteWithoutPermission()
    {
        Library.ImportPng(Title, Png);
        Assert.Throws<IOException>(() => Library.ImportPng(Title, Png));
        Assert.Equal(Png, Library.Read(Title));
    }
    [Fact] public void ExplicitReplacementKeepsBackup()
    {
        Library.ImportPng(Title, Png);
        Library.ImportPng(Title, Png, replace: true);
        Assert.Equal(Png, File.ReadAllBytes(Assert.Single(Directory.GetFiles(LibraryPath, "*.bak"))));
        Assert.Equal(Png, Library.Read(Title));
        Assert.Empty(Directory.GetFiles(LibraryPath, "*.tmp"));
    }
    [Fact] public void RejectsInvalidTitleAndImage()
    {
        Assert.Throws<ArgumentException>(() => Library.ImportPng("../" + Title, Png));
        Assert.Throws<InvalidDataException>(() => Library.ImportPng(Title, [1, 2, 3]));
        Assert.False(Directory.Exists(LibraryPath));
    }
    [Fact] public void CorruptFileFallsBackWithoutOverwriting()
    {
        Directory.CreateDirectory(LibraryPath);
        var path = Path.Combine(LibraryPath, Title + ".png");
        File.WriteAllBytes(path, [1, 2, 3]);
        Assert.Null(Library.Read(Title));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
    }
    [Fact] public void SelectedImageMustMatchItsExtension()
    {
        var path = Path.Combine(_root.FullName, "wrong.jpg");
        File.WriteAllBytes(path, Png);
        Assert.Throws<InvalidDataException>(() => SharedGameIconLibrary.ReadSelectedImage(path));
        path = Path.Combine(_root.FullName, "chosen.png");
        File.WriteAllBytes(path, Png);
        Assert.Equal(Png, SharedGameIconLibrary.ReadSelectedImage(path));
    }
    [Fact] public void RemovalPreservesBackupAndOtherTitles()
    {
        const string other = "0100152000022000";
        Library.ImportPng(Title, Png);
        Library.ImportPng(other, Png);
        Assert.True(Library.HasCustomFile(Title));
        Assert.True(Library.RemoveToBackup(Title));
        Assert.False(Library.HasCustomFile(Title));
        Assert.Null(Library.Read(Title));
        Assert.Equal(Png, Library.Read(other));
        Assert.Equal(Png, File.ReadAllBytes(Assert.Single(Directory.GetFiles(LibraryPath, "*.bak"))));
    }
    [Fact] public void MissingRemovalDoesNotCreateDirectory()
    {
        Assert.False(Library.RemoveToBackup(Title));
        Assert.False(Directory.Exists(LibraryPath));
    }
    [Fact] public void CorruptCustomImageCanBeArchived()
    {
        Directory.CreateDirectory(LibraryPath);
        File.WriteAllBytes(Path.Combine(LibraryPath, Title + ".png"), [1, 2, 3]);
        Assert.True(Library.RemoveToBackup(Title));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Assert.Single(Directory.GetFiles(LibraryPath, "*.bak"))));
    }
    [Fact] public void ProtectedSaveRootRejectsImageWrites()
    {
        var library = new SharedGameIconLibrary(LibraryPath, [_root.FullName]);
        Assert.Throws<InvalidDataException>(() => library.ImportPng(Title, Png));
        Assert.False(Directory.Exists(LibraryPath));
    }
    public void Dispose() => _root.Delete(recursive: true);
}
