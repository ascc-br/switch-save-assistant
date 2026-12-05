using System.Buffers.Binary;
using SwitchSaveAssistant.Core.Emulators;

namespace SwitchSaveAssistant.Tests;

public sealed class EdenShortcutIconReaderTests : IDisposable
{
    private const string Title = "0100000000123000";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("EdenShortcutIcon-");
    private string Root => _root.FullName;
    private string PathFor(string root, string name = "eden-" + Title + ".ico") =>
        Path.Combine(Directory.CreateDirectory(Path.Combine(root, "icons")).FullName, name);
    private static byte[] Png => Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAFklEQVR4nGMM6AlgYGBgYmBgYGBgAAAOOgEwNEFSnAAAAABJRU5ErkJggg==");

    private static void W16(byte[] bytes, int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset), value);
    private static void W32(byte[] bytes, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), value);
    private static uint R32(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
    private static byte[] Dib(int size, int bits = 32)
    {
        int xor = ((size * bits + 31) / 32) * 4 * size;
        int mask = ((size + 31) / 32) * 4 * size;
        var p = new byte[40 + xor + mask];
        W32(p, 0, 40); W32(p, 4, (uint)size); W32(p, 8, (uint)(size * 2));
        W16(p, 12, 1); W16(p, 14, (ushort)bits); W32(p, 20, (uint)xor);
        // Synthetic opaque pixels; no commercial artwork.
        Array.Fill(p, (byte)255, 40, xor);
        return p;
    }

    private static byte[] Ico(params (int Size, byte[] Payload)[] frames)
    {
        int offset = 6 + frames.Length * 16;
        var bytes = new byte[offset + frames.Sum(f => f.Payload.Length)];
        W16(bytes, 2, 1); W16(bytes, 4, (ushort)frames.Length);
        for (int i = 0; i < frames.Length; i++)
        {
            int e = 6 + i * 16;
            bytes[e] = bytes[e + 1] = (byte)(frames[i].Size % 256);
            W16(bytes, e + 4, 1);
            W16(bytes, e + 6, R32(frames[i].Payload, 0) == 40 ?
                BinaryPrimitives.ReadUInt16LittleEndian(frames[i].Payload.AsSpan(14)) : (ushort)32);
            W32(bytes, e + 8, (uint)frames[i].Payload.Length); W32(bytes, e + 12, (uint)offset);
            frames[i].Payload.CopyTo(bytes, offset);
            offset += frames[i].Payload.Length;
        }
        return bytes;
    }

    private byte[][] Read(byte[] data)
    {
        File.WriteAllBytes(PathFor(Root), data);
        return EdenShortcutIconReader.ReadFrames(Title, [Root]).ToArray();
    }

    [Fact]
    public void ReadsExactPrefixedIconWithoutChangingIt()
    {
        var bytes = Ico((32, Dib(32)));
        File.WriteAllBytes(PathFor(Root), bytes);
        Assert.Equal(bytes, Assert.Single(EdenShortcutIconReader.ReadFrames(Title.ToLowerInvariant(), [Root])));
        Assert.Equal(bytes, File.ReadAllBytes(PathFor(Root)));
    }

    [Fact]
    public void OrdersLargestFrameFirstAndRewritesOffsets()
    {
        var frames = Read(Ico((16, Dib(16)), (256, Dib(256)), (64, Dib(64))));
        Assert.Equal(new byte[] { 0, 64, 16 }, frames.Select(f => f[6]).ToArray());
        Assert.All(frames, f => { Assert.Equal((uint)22, R32(f, 18)); Assert.Equal(1, f[4]); Assert.Equal((uint)(f.Length - 22), R32(f, 14)); });
    }

    [Fact]
    public void AcceptsEmbeddedPng()
    {
        Assert.Single(Read(Ico((2, Png))));
    }

    [Fact]
    public void AcceptsUncompressed24BitDib()
    {
        Assert.Single(Read(Ico((32, Dib(32, 24)))));
    }

    [Fact]
    public void SkipsInvalidLargeFrameAndKeepsSmallerValidFrame()
    {
        var broken = Dib(64); W32(broken, 8, 999);
        var frame = Assert.Single(Read(Ico((64, broken), (16, Dib(16)))));
        Assert.Equal(16, frame[6]);
    }

    [Theory]
    [InlineData("0000000000000000")]
    [InlineData("../0100000000123000")]
    [InlineData("0100000000123001")]
    [InlineData("010000000012300Z")]
    public void RejectsInvalidOrUnmatchedId(string id)
    {
        File.WriteAllBytes(PathFor(Root), Ico((16, Dib(16))));
        Assert.Empty(EdenShortcutIconReader.ReadFrames(id, [Root]));
    }

    [Fact]
    public void IgnoresUnprefixedIconAndDoesNotSearchRecursively()
    {
        var bytes = Ico((16, Dib(16)));
        File.WriteAllBytes(PathFor(Root, Title + ".ico"), bytes);
        File.WriteAllBytes(PathFor(Path.Combine(Root, "other")), bytes);
        Assert.Empty(EdenShortcutIconReader.ReadFrames(Title, [Root]));
    }

    [Fact]
    public void MissingOrInvalidFirstRootDoesNotPreventNextRoot()
    {
        var other = Path.Combine(Root, "other");
        File.WriteAllBytes(PathFor(Root), [0, 0, 1]);
        File.WriteAllBytes(PathFor(other), Ico((16, Dib(16))));
        Assert.Single(EdenShortcutIconReader.ReadFrames(Title, [Root, other]));
    }

    [Theory]
    [InlineData(0)] // reserved header
    [InlineData(2)] // cursor instead of icon
    [InlineData(4)] // too many entries
    [InlineData(9)] // reserved entry byte
    [InlineData(14)] // excessive payload length
    [InlineData(18)] // invalid offset
    public void RejectsMalformedHeaderOrDirectory(int offset)
    {
        var bytes = Ico((16, Dib(16)));
        bytes[offset] = 255;
        Assert.Empty(Read(bytes));
    }

    [Fact]
    public void RejectsTruncatedPayload()
    {
        Assert.Empty(Read(Ico((16, Dib(16)))[..^1]));
    }

    [Fact]
    public void RejectsOverlappingFrames()
    {
        var bytes = Ico((16, Dib(16)), (16, Dib(16)));
        W32(bytes, 34, R32(bytes, 18));
        Assert.Empty(Read(bytes));
    }

    [Fact]
    public void RejectsPngDimensionsDifferentFromDirectory()
    {
        Assert.Empty(Read(Ico((16, Png))));
    }

    [Fact]
    public void RejectsOversizedFile()
    {
        using (var stream = File.Create(PathFor(Root))) stream.SetLength(2 * 1024 * 1024 + 1);
        Assert.Empty(EdenShortcutIconReader.ReadFrames(Title, [Root]));
    }

    [Fact]
    public void RejectsRelativeAndOverlappingRoots()
    {
        var eden = Path.Combine(Root, "eden");
        var nx = Path.Combine(Root, "nx");
        Assert.Equal(new[] { eden }, EdenShortcutIconReader.SelectRoots(["relative", nx, eden, Path.Combine(nx, "user"), Root], [nx]));
    }

    public void Dispose() => _root.Delete(true);
}
