using System.Net;
using System.Text;
using SwitchSaveAssistant.Core.Emulators;

namespace SwitchSaveAssistant.Tests;

public sealed class TitleDbCatalogTests : IDisposable
{
    private const string Title = "01006F8002326000";
    private const string Goose = "010082400BCC6000";
    private const string Sample = """
        {"100":{"id":"01006f8002326000","name":"Animal Crossing™: New Horizons","isDemo":false,"iconUrl":"https://example.invalid/image"},
         "101":{"id":"01006F8002326000","name":"Animal Crossing™: New Horizons – Nintendo Switch™ 2 Edition","isDemo":false},
         "102":{"id":"010082400BCC6000","name":"Untitled Goose Game","isDemo":true},
         "103":{"id":null,"name":"Missing ID"},"104":{"id":"0000000000000000","name":"Invalid"},
         "105":{"id":"010082400BCC6001","name":""}}
        """;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("TitleDbTests-");
    private string IndexDirectory => Path.Combine(_root.FullName, "Index");
    private string SaveRoot => Path.Combine(_root.FullName, "Saves");
    private TitleDbIndexStore Store => new([SaveRoot], IndexDirectory);

    [Fact] public async Task RequiresExplicitConsentBeforeSendingRequest()
    {
        var handler = new FakeHandler(Sample);
        using var provider = new TitleDbMetadataProvider(handler);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Store.RefreshAsync(provider, TitleDbRegion.Brazil, false));
        Assert.Equal(0, handler.Requests);
        Assert.False(Directory.Exists(IndexDirectory));
    }

    [Theory]
    [InlineData(TitleDbRegion.Brazil, "BR.pt")]
    [InlineData(TitleDbRegion.UnitedStates, "US.en")]
    public async Task UsesOnlyFixedRegionalEndpoint(TitleDbRegion region, string file)
    {
        var handler = new FakeHandler(Sample);
        using var provider = new TitleDbMetadataProvider(handler);
        var snapshot = await provider.FetchAsync(region, true);
        Assert.Equal(new Uri("https://raw.githubusercontent.com/blawar/titledb/master/" + file + ".json"), handler.LastUri);
        Assert.Equal(1, handler.Requests);
        Assert.Equal(region, snapshot.Region);
    }

    [Fact] public async Task KeepsMultipleEditionsAndSkipsInvalidRecords()
    {
        using var provider = new TitleDbMetadataProvider(new FakeHandler(Sample));
        var snapshot = await provider.FetchAsync(TitleDbRegion.Brazil, true);
        Assert.Equal(6, snapshot.SourceEntries);
        Assert.Equal(3, snapshot.Games.Length);
        var entries = snapshot.FindByTitleId(Title.ToLowerInvariant());
        Assert.Equal(2, entries.Count);
        Assert.Equal(new[] { "100", "101" }, entries.Select(x => x.SourceRecordId));
        Assert.True(entries[0].HasIconReference);
        Assert.False(entries[1].HasIconReference);
        Assert.Equal(false, entries[0].IsDemo);
        Assert.Equal(true, Assert.Single(snapshot.FindByTitleId(Goose)).IsDemo);
    }

    [Fact] public async Task NormalizedNameSearchDoesNotCollapseEditionSuffixes()
    {
        using var provider = new TitleDbMetadataProvider(new FakeHandler(Sample));
        var snapshot = await provider.FetchAsync(TitleDbRegion.Brazil, true);
        Assert.Equal("100", Assert.Single(snapshot.FindNameCandidates("Animal Crossing New Horizons")).SourceRecordId);
        Assert.Equal("101", Assert.Single(snapshot.FindNameCandidates("Animal Crossing New Horizons Nintendo Switch 2 Edition")).SourceRecordId);
        Assert.Empty(snapshot.FindNameCandidates("Animal Crossing"));
        Assert.Empty(snapshot.FindNameCandidates("™"));
    }

    [Fact] public async Task PersistsCompactIndexWithoutExternalImageUrlAndLoadsOffline()
    {
        using var provider = new TitleDbMetadataProvider(new FakeHandler(Sample));
        var initial = await Store.RefreshAsync(provider, TitleDbRegion.Brazil, true);
        var stored = Assert.IsType<TitleDbSnapshot>(Store.Load(TitleDbRegion.Brazil));
        Assert.Equal(initial.Games, stored.Games);
        Assert.Equal(initial.RetrievedUtc, stored.RetrievedUtc);
        Assert.Null(Store.Load(TitleDbRegion.UnitedStates));
        var raw = File.ReadAllText(Path.Combine(IndexDirectory, "BR.pt.index.json"));
        Assert.DoesNotContain("example.invalid", raw);
        Assert.DoesNotContain("iconUrl", raw);
    }

    [Fact] public async Task SuccessfulRefreshPreservesPreviousVersion()
    {
        using var first = new TitleDbMetadataProvider(new FakeHandler(Sample));
        await Store.RefreshAsync(first, TitleDbRegion.Brazil, true);
        var path = Path.Combine(IndexDirectory, "BR.pt.index.json");
        var original = File.ReadAllBytes(path);
        using var second = new TitleDbMetadataProvider(new FakeHandler(Sample.Replace("Untitled Goose Game", "Goose Game")));
        await Store.RefreshAsync(second, TitleDbRegion.Brazil, true);
        Assert.Equal(original, File.ReadAllBytes(Assert.Single(Directory.GetFiles(IndexDirectory, "*.bak"))));
        Assert.Equal("Goose Game", Assert.Single(Store.Load(TitleDbRegion.Brazil)!.FindByTitleId(Goose)).Name);
        Assert.Empty(Directory.GetFiles(IndexDirectory, "*.tmp"));
    }

    [Fact] public async Task InvalidRefreshLeavesLastValidIndexUntouched()
    {
        using var first = new TitleDbMetadataProvider(new FakeHandler(Sample));
        await Store.RefreshAsync(first, TitleDbRegion.Brazil, true);
        var path = Path.Combine(IndexDirectory, "BR.pt.index.json");
        var before = File.ReadAllBytes(path);
        using var failed = new TitleDbMetadataProvider(new FakeHandler("{}"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Store.RefreshAsync(failed, TitleDbRegion.Brazil, true));
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(IndexDirectory, "*.bak"));
    }

    [Theory]
    [InlineData(HttpStatusCode.Redirect)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task RejectsNonOkResponseWithoutCreatingIndex(HttpStatusCode status)
    {
        var handler = new FakeHandler(Sample, status);
        using var provider = new TitleDbMetadataProvider(handler);
        await Assert.ThrowsAsync<HttpRequestException>(() => Store.RefreshAsync(provider, TitleDbRegion.Brazil, true));
        Assert.Equal(1, handler.Requests);
        Assert.False(Directory.Exists(IndexDirectory));
    }

    [Fact] public async Task RejectsOversizedContentLength()
    {
        using var provider = new TitleDbMetadataProvider(new FakeHandler(Sample, declaredLength: TitleDbMetadataProvider.MaxResponseBytes + 1L));
        await Assert.ThrowsAsync<InvalidDataException>(() => provider.FetchAsync(TitleDbRegion.Brazil, true));
    }

    [Fact] public async Task RejectsDuplicateSourceKeys()
    {
        var json = "{\"1\":{\"id\":\"" + Goose + "\",\"name\":\"A\"},\"1\":{\"id\":\"" + Goose + "\",\"name\":\"B\"}}";
        using var provider = new TitleDbMetadataProvider(new FakeHandler(json));
        await Assert.ThrowsAsync<InvalidDataException>(() => provider.FetchAsync(TitleDbRegion.Brazil, true));
    }

    [Fact] public void RefusesIndexInsideProtectedRoot()
    {
        Assert.Throws<InvalidDataException>(() => new TitleDbIndexStore([SaveRoot], Path.Combine(SaveRoot, "Index")));
    }

    [Fact] public async Task CorruptExistingIndexIsNotOverwritten()
    {
        Directory.CreateDirectory(IndexDirectory);
        var path = Path.Combine(IndexDirectory, "BR.pt.index.json");
        File.WriteAllText(path, "{}");
        using var provider = new TitleDbMetadataProvider(new FakeHandler(Sample));
        await Assert.ThrowsAsync<InvalidDataException>(() => Store.RefreshAsync(provider, TitleDbRegion.Brazil, true));
        Assert.Equal("{}", File.ReadAllText(path));
    }

    [Fact] public async Task CancellationDoesNotPersistIndex()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        using var provider = new TitleDbMetadataProvider(new FakeHandler(Sample));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Store.RefreshAsync(provider, TitleDbRegion.Brazil, true, cancellation.Token));
        Assert.False(Directory.Exists(IndexDirectory));
    }

    private sealed class FakeHandler(string json, HttpStatusCode status = HttpStatusCode.OK, long? declaredLength = null) : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public Uri? LastUri { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests++;
            LastUri = request.RequestUri;
            var content = new StringContent(json, Encoding.UTF8, "application/json");
            if (declaredLength.HasValue) content.Headers.ContentLength = declaredLength.Value;
            return Task.FromResult(new HttpResponseMessage(status) { Content = content });
        }
    }
    public void Dispose() => _root.Delete(recursive: true);
}
