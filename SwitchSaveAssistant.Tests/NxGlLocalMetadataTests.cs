using System.Text;
using SwitchSaveAssistant.Core.Emulators;

namespace SwitchSaveAssistant.Tests;

public sealed class NxGlLocalMetadataTests : IDisposable
{
    private const ulong Id = 0x0100000000002000UL, Other = 0x0100000000004000UL;
    private const string Hex = "0100000000002000", Name = "Synthetic Game";
    private readonly string _root = Directory.CreateTempSubdirectory("NxGlMetadata-").FullName;
    private string Nx => Path.Combine(_root, "nx");
    private string Folder => Path.Combine(_root, "folder");
    private string Store => Path.Combine(_root, "metadata");
    private static byte[] Header => [255,216,255,192,0,8,8,1,0,1,0,0,255,217];
    private static NxGlProgram Program => new(5, 0, Id, 0, [Id], 0, Name, 0, Header, 0,
        "1.0", "Synthetic", false, 0, "", [], "");
    private static NxGlFile FileOf(NxGlProgram p) => new("sample.dnsp", 100, 200, true, [p], []);
    private static NxGlLocalMetadata Collect(params NxGlFile[] files) =>
        NxGlLocalMetadata.FromSnapshot(new NxGlSnapshot(17, 100, "synthetic", files, []));
    public void Dispose() => Directory.Delete(_root, true);

    [Fact] public void ValidNativeMetadataProvidesEvidenceAndDefensiveImageCopy()
    {
        var m = Collect(FileOf(Program)); var e = Assert.Single(m.Evidence);
        Assert.Equal(Hex, e.TitleId); Assert.Equal(Name, e.Name); Assert.Equal(GameIdentityEvidenceKind.ValidatedMetadata, e.Kind);
        Assert.Contains("NXGL", e.Source); var image = Assert.IsType<byte[]>(m.Image(Hex)); Assert.Equal(Header, image);
        image[0] = 0; Assert.Equal(Header, m.Image(Hex));
    }
    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)]
    [InlineData(6)] [InlineData(7)] [InlineData(8)] [InlineData(9)] [InlineData(10)]
    public void RejectsIneligibleRecords(int variation)
    {
        var p = Program; var f = FileOf(p);
        f = variation switch
        {
            0 => FileOf(p with { TitleId = 0, RelatedIds = [0] }),
            1 => FileOf(p with { IdStatus = 2 }),
            2 => FileOf(p with { TitleStatus = 42 }),
            3 => FileOf(p with { RelatedIdsStatus = 2 }),
            4 => FileOf(p with { RelatedIds = [Other] }),
            5 => FileOf(p with { TitleId = Id + 0x800, RelatedIds = [Id + 0x800] }),
            6 => FileOf(p with { TitleId = Id + 0x1001, RelatedIds = [Id + 0x1001] }),
            7 => FileOf(p with { Type = 3 }),
            8 => f with { IsGame = false },
            9 => f with { SourcePath = "sample.nro" },
            _ => FileOf(p with { Name = "bad\nname" })
        };
        var m = Collect(f); Assert.Empty(m.Evidence); Assert.Null(m.Image(Hex));
    }
    [Fact] public void DoesNotPromoteAdditionalContent()
    { Assert.Empty(Collect(FileOf(Program) with { Programs = [], IsGame = false, AdditionalContent = [new(Id + 0x800,129,0,1)] }).Evidence); }
    [Fact] public void MissingOrInvalidImageDoesNotInvalidateIdentity()
    { var m = Collect(FileOf(Program with { Image = [0] })); Assert.Single(m.Evidence); Assert.Null(m.Image(Hex)); }
    [Fact] public void UpdatePresentationDoesNotReplaceBaseMetadata()
    { var m = Collect(FileOf(Program with { UpdateValid = true, UpdateName = "Different edition", UpdateImage = Header, Image = [] })); Assert.Equal(Name, Assert.Single(m.Evidence).Name); Assert.Null(m.Image(Hex)); }
    [Fact] public void ConflictingNamesRetainedButNoImageOrEffectivePair()
    {
        var m = Collect(FileOf(Program), FileOf(Program with { Name = "Different Game" }));
        Assert.Equal(2, m.Evidence.Count); Assert.Null(m.Image(Hex));
        var r = new SharedGameIdentityService().Resolve([Name], m.Evidence, []);
        Assert.Equal(FolderGameIdentityState.Ambiguous, Assert.Single(r.Games).State); Assert.Empty(r.EffectiveMappings);
    }
    [Fact] public void DifferentImagesDoNotChooseArbitrarily()
    { var other = Header; other[11] = 1; var m = Collect(FileOf(Program), FileOf(Program with { Image = other })); Assert.Single(m.Evidence); Assert.Null(m.Image(Hex)); }
    [Fact] public void DuplicateIdenticalRecordsDeduplicate()
    { var m = Collect(FileOf(Program), FileOf(Program)); Assert.Single(m.Evidence); Assert.Equal(Header, m.Image(Hex)); }
    [Fact] public void ContradictoryEdenOrManualClaimsDoNotAuthorizePairs()
    {
        var m = Collect(FileOf(Program)); var r = new SharedGameIdentityService();
        Assert.Empty(r.Resolve([Name], m.Evidence.Append(new(Other.ToString("X16"), Name,"eden",GameIdentityEvidenceKind.ValidatedMetadata)), []).EffectiveMappings);
        Assert.Equal(FolderGameIdentityState.ManualConflict, Assert.Single(r.Resolve([Name],m.Evidence,[new(Name, Other.ToString("X16"))]).Games).State);
    }
    private string WriteCache(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "nand")); Directory.CreateDirectory(Path.Combine(root, "cache"));
        var path = Path.Combine(root,"cache","game_list.bin");
        using var w = new BinaryWriter(System.IO.File.Create(path));
        void Text(string s) { var b = Encoding.UTF8.GetBytes(s); w.Write((uint)b.Length); w.Write(b); }
        void Block(byte[] b) { w.Write((uint)b.Length); w.Write(b); }
        w.Write("NXGL"u8); w.Write(6u); w.Write(17u); w.Write(1u);
        Text("nonexistent.dnsp"); w.Write(100ul); w.Write(200ul); w.Write(1u); w.Write(1u);
        w.Write(5u); w.Write(0u); w.Write(Id); w.Write(0u); w.Write(1u); w.Write(Id); w.Write(0u); Text(Name);
        w.Write(0u); Block(Header); w.Write(0u); Text("1.0"); Text("Synthetic");
        w.Write(0u); w.Write(0ul); Text(""); Block([]); Text(""); w.Write(0u); w.Write(0u);
        return path;
    }
    [Fact] public void ReadsPortableAndDirectDataRootWithoutOpeningRom()
    { var data = Path.Combine(Nx,"user"); var path = WriteCache(data); var original = System.IO.File.ReadAllBytes(path);
        Assert.Single(NxGlLocalMetadata.Read(Nx,[Folder]).Evidence); Assert.Single(NxGlLocalMetadata.Read(data,[Folder]).Evidence);
        Assert.Equal(original,System.IO.File.ReadAllBytes(path)); }
    [Fact] public void MissingCacheDoesNotReusePriorNativeClaims()
    { var path = WriteCache(Nx); Assert.Single(NxGlLocalMetadata.Read(Nx,[Folder]).Evidence); System.IO.File.Delete(path);
        Assert.Empty(NxGlLocalMetadata.Read(Nx,[Folder]).Evidence); }
    [Fact] public void RejectsOverlappingRoot()
    { WriteCache(Nx); Assert.Throws<InvalidDataException>(() => NxGlLocalMetadata.Read(Nx,[Nx])); }
    [Fact] public void MalformedCacheFailsClosed()
    { var path = WriteCache(Nx); System.IO.File.WriteAllBytes(path,[0]); Assert.Throws<InvalidDataException>(() => NxGlLocalMetadata.Read(Nx,[Folder])); }
    [Fact] public void IdentificationServiceUsesNativeEvidenceWithoutPersistingIt()
    {
        var path = WriteCache(Nx); var original = System.IO.File.ReadAllBytes(path);
        var save = Path.Combine(Folder,"Installed games",Name,"Device"); Directory.CreateDirectory(save);
        System.IO.File.WriteAllText(Path.Combine(save,"save.dat"),"payload");
        var mappings = new NxEmuFolderMappingStore(Path.Combine(_root,"mappings"));
        var service = new NxEmuGameIdentificationService(mappings, Store);
        var result = service.Read(Folder,Nx,null,Path.Combine(_root,"eden"));
        Assert.Equal(Hex,Assert.Single(result.Folder!.IdentifiedSaves).TitleId);
        Assert.Equal(Header,result.NativeMetadata.Image(Hex)); Assert.Empty(mappings.Load(Folder));
        Assert.False(System.IO.File.Exists(Path.Combine(Store,"catalog.json")));
        Assert.Equal(original,System.IO.File.ReadAllBytes(path));
        System.IO.File.Delete(path); Assert.Empty(service.Read(Folder,Nx,null,Path.Combine(_root,"eden")).Folder!.IdentifiedSaves);
        Assert.Equal("payload",System.IO.File.ReadAllText(Path.Combine(save,"save.dat")));
    }
}
