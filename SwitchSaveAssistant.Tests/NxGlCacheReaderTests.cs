using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using SwitchSaveAssistant.Core.Emulators;

namespace SwitchSaveAssistant.Tests;

public sealed class NxGlCacheReaderTests
{
    private const ulong A = 0x0100000000002000, B = 0x0100000000004000;
    // Synthetic marker-only JPEG, intentionally NOT a fully decodable image.
    private static byte[] JpegHeader => [255,216,255,192,0,8,8,1,0,1,0,0,255,217];
    private static void Text(BinaryWriter w, string value) => Block(w, Encoding.UTF8.GetBytes(value));
    private static void Block(BinaryWriter w, byte[] value) { w.Write((uint)value.Length); w.Write(value); }
    private static void Header(BinaryWriter w, uint files)
    {
        w.Write("NXGL"u8); w.Write(6u); w.Write(17u); w.Write(files);
    }
    private static void FileHeader(BinaryWriter w, uint game, uint programs)
    {
        Text(w, @"X:\synthetic\sample.dnsp"); w.Write(123ul); w.Write(456ul); w.Write(game); w.Write(programs);
    }
    private static void Program(BinaryWriter w, ulong id = A, uint status = 0, byte[]? image = null,
        bool update = false, uint iconStatus = 0, string name = "Synthetic Game")
    {
        w.Write(5u); w.Write(status); w.Write(id); w.Write(id == 0 ? 2u : 0u);
        w.Write(id == 0 ? 0u : 1u); if (id != 0) w.Write(id);
        w.Write(0u); Text(w, name); w.Write(iconStatus); Block(w, image ?? JpegHeader);
        w.Write(0u); Text(w, "1.0"); Text(w, "Synthetic Studio");
        w.Write(update ? 1u : 0u); w.Write(789ul); Text(w, update ? "Updated Name" : "");
        Block(w, update ? JpegHeader : []); Text(w, update ? "1.1" : "");
    }
    private static byte[] Build(Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream); write(w); w.Flush(); return stream.ToArray();
    }
    private static byte[] Single(ulong id = A, uint status = 0, byte[]? image = null,
        bool update = false, uint iconStatus = 0, string name = "Synthetic Game") => Build(w =>
    {
        Header(w, 1); FileHeader(w, 1, 1); Program(w, id, status, image, update, iconStatus, name);
        w.Write(0u); w.Write(1u); Text(w, @"X:\synthetic"); w.Write(1u);
    });
    private static NxGlProgram One(byte[] bytes) => Assert.Single(Assert.Single(NxGlCacheReader.Parse(bytes).Files).Programs);
    private static byte[] Set32(byte[] bytes, int offset, uint value)
    { BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), value); return bytes; }

    [Fact] public void ReadsNativeMetadataAndExactHash()
    {
        var bytes = Single(); var s = NxGlCacheReader.Parse(bytes);
        Assert.Equal(17u, s.Language); Assert.Equal(bytes.Length, s.ByteLength);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), s.Sha256);
        var f = Assert.Single(s.Files); Assert.True(f.IsGame); Assert.Equal(123ul, f.FileSize); Assert.Equal(456ul, f.ModificationStamp);
        var p = Assert.Single(f.Programs); Assert.Equal(A, p.TitleId); Assert.Equal(A, Assert.Single(p.RelatedIds));
        Assert.Equal("Synthetic Game", p.Name); Assert.Equal("1.0", p.Version); Assert.Equal("Synthetic Studio", p.Developer);
        Assert.Equal(JpegHeader, p.Image); Assert.True(p.HasBoundedBaseJpeg); Assert.True(Assert.Single(s.Directories).ScanSubfolders);
    }
    [Fact] public void ReadsZeroProgramsAndAdditionalRecordsWithoutInventingIdentity()
    {
        var bytes = Build(w => { Header(w, 1); FileHeader(w, 0, 0); w.Write(2u);
            for (uint i = 0; i < 2; i++) { w.Write(A + 0x800); w.Write(129u); w.Write(i); w.Write(65536u); } w.Write(0u); });
        var f = Assert.Single(NxGlCacheReader.Parse(bytes).Files); Assert.False(f.IsGame); Assert.Empty(f.Programs);
        Assert.Equal(2, f.AdditionalContent.Count); Assert.All(f.AdditionalContent, a => Assert.Equal(A + 0x800, a.TitleId));
    }
    [Fact] public void ReadsMultipleProgramsAndFollowingFile()
    {
        var bytes = Build(w => { Header(w, 2); FileHeader(w, 1, 2); Program(w); Program(w, B); w.Write(0u);
            FileHeader(w, 1, 1); Program(w, 0); w.Write(0u); w.Write(0u); });
        var s = NxGlCacheReader.Parse(bytes); Assert.Equal(2, s.Files.Count);
        Assert.Equal(new[] { A, B }, s.Files[0].Programs.Select(p => p.TitleId).ToArray());
        Assert.Equal(0ul, Assert.Single(s.Files[1].Programs).TitleId);
    }
    [Fact] public void PreservesHomebrewZeroIdAndUnavailableRelatedIds()
    { var p = One(Single(0)); Assert.Equal(0ul, p.TitleId); Assert.Equal(2u, p.RelatedIdsStatus); Assert.Empty(p.RelatedIds); }
    [Fact] public void RetainsUnknownStatusWithoutPromotingIt()
    { Assert.Equal(42u, One(Single(status: 42)).IdStatus); }
    [Fact] public void KeepsUpdatePresentationSeparate()
    { var p = One(Single(update: true)); Assert.True(p.UpdateValid); Assert.Equal("Updated Name", p.UpdateName); Assert.Equal("1.1", p.UpdateVersion);
        Assert.True(p.HasBoundedUpdateJpeg); Assert.Equal("Synthetic Game", p.Name); Assert.Equal(789ul, p.UpdateFingerprint); }
    [Fact] public void MissingImageDoesNotDiscardMetadata()
    { var p = One(Single(image: [])); Assert.False(p.HasBoundedBaseJpeg); Assert.Equal(A, p.TitleId); }
    [Fact] public void InvalidImageDoesNotDiscardMetadata()
    { var p = One(Single(image: [255,216,255,217])); Assert.False(p.HasBoundedBaseJpeg); Assert.Equal(A, p.TitleId); }
    [Fact] public void ImageStatusMustBeSuccessfulForPreliminaryHeaderCheck()
    { Assert.False(One(Single(iconStatus: 2)).HasBoundedBaseJpeg); }
    [Fact] public void AcceptsEmptyLibrary()
    { var s = NxGlCacheReader.Parse(Build(w => { Header(w, 0); w.Write(0u); })); Assert.Empty(s.Files); Assert.Empty(s.Directories); }
    [Fact] public void RejectsTrailingBytes()
    { Assert.Throws<InvalidDataException>(() => NxGlCacheReader.Parse([..Single(), 0])); }
    [Theory]
    [InlineData(0, 0u)] // magic
    [InlineData(4, 7u)] // version
    [InlineData(12, 10001u)] // file count
    [InlineData(16, 65537u)] // first string length
    public void RejectsInvalidHeaderOrField(int offset, uint value) =>
        Assert.Throws<InvalidDataException>(() => NxGlCacheReader.Parse(Set32(Single(), offset, value)));
    [Theory]
    [InlineData(1)] [InlineData(4)] [InlineData(20)] [InlineData(50)]
    public void RejectsTruncation(int missing) => Assert.Throws<InvalidDataException>(() => NxGlCacheReader.Parse(Single()[..^missing]));
    [Fact] public void RejectsInvalidUtf8()
    { var bytes = Single(); bytes[20] = 0xff; Assert.Throws<InvalidDataException>(() => NxGlCacheReader.Parse(bytes)); }
    [Fact] public void RejectsInvalidFileFlag()
    { var bytes = Single(); int offset = 20 + (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(16)) + 16;
        Assert.Throws<InvalidDataException>(() => NxGlCacheReader.Parse(Set32(bytes, offset, 2))); }
    [Fact] public void RejectsOversizedImage()
    { Assert.Throws<InvalidDataException>(() => NxGlCacheReader.Parse(Single(image: new byte[2 * 1024 * 1024 + 1]))); }
    [Fact] public void ReadsLocalFileWithoutChangesOrOpeningReferencedPaths()
    {
        var root = Directory.CreateTempSubdirectory("NxGlReader-");
        try { string path = Path.Combine(root.FullName, "sample.bin"); var bytes = Single(); File.WriteAllBytes(path, bytes);
            Assert.Equal(A, Assert.Single(Assert.Single(NxGlCacheReader.Read(path).Files).Programs).TitleId);
            Assert.Equal(bytes, File.ReadAllBytes(path)); Assert.Single(root.GetFiles()); }
        finally { root.Delete(true); }
    }
    [Fact] public void RejectsRelativePath() => Assert.Throws<ArgumentException>(() => NxGlCacheReader.Read("sample.bin"));
}
