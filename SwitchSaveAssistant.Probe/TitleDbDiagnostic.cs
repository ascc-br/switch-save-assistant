using System.Diagnostics;
using System.Text.Json;
using SwitchSaveAssistant.Core.Emulators;
using SwitchSaveAssistant.Core.Settings;

internal static class TitleDbDiagnostic
{
    public static async Task RunAsync(string[] args)
    {
        var refresh = args[0].Equals("titledb-refresh", StringComparison.OrdinalIgnoreCase);
        if (refresh ? args.Length != 4 || args[3] != "--allow-online" : args.Length != 3)
            throw new ArgumentException("Uso: titledb-refresh <br|us> <index-dir> --allow-online OU titledb-coverage <br|us> <index-dir>");
        var region = args[1].ToLowerInvariant() switch
        {
            "br" => TitleDbRegion.Brazil,
            "us" => TitleDbRegion.UnitedStates,
            _ => throw new ArgumentException("Regiao invalida: use br ou us.")
        };
        // Do not use Load(), which silently substitutes defaults for damaged settings.
        var settingsPath = new AssistantSettingsService().SettingsPath;
        var settings = JsonSerializer.Deserialize<AssistantSettings>(File.ReadAllText(settingsPath))
            ?? throw new InvalidDataException("Configuracoes ausentes ou invalidas.");
        var folder = RequireAbsolute(settings.FolderPath, "FolderPath");
        var storage = RequireAbsolute(args[2], "index-dir");
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var standardEden = Path.Combine(roaming, "eden");
        var standardNx = Path.Combine(roaming, "nxemu");
        var edenRoots = new[] { settings.EdenRootPath, standardEden }.Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => RequireAbsolute(p, "EdenRootPath")).Select(NxEmuGameIdentificationService.ResolveEdenDataRoot)
            .OfType<string>();
        var protectedRoots = new[] { folder, standardEden, standardNx, settings.EdenRootPath, settings.NxEmuRootPath }
            .Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => RequireAbsolute(p, "save/emulator root"))
            .Concat(edenRoots).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var index = new TitleDbIndexStore(protectedRoots.Concat(new[] { Directory.GetCurrentDirectory(),
            Path.GetDirectoryName(settingsPath)! }), storage);
        var fileName = region == TitleDbRegion.Brazil ? "BR.pt.index.json" : "US.en.index.json";
        if (refresh)
        {
            Console.WriteLine("=== TITLEDB | REAL IMPORT (ISOLATED INDEX) ===");
            Console.WriteLine("One public regional GET; no image requests or save access.");
            using var provider = new TitleDbMetadataProvider();
            using var cancellation = new CancellationTokenSource();
            ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
            Console.CancelKeyPress += cancel;
            try
            {
                var watch = Stopwatch.StartNew();
                var snapshot = await index.RefreshAsync(provider, region, true, cancellation.Token);
                watch.Stop();
                PrintIndex(snapshot, Path.Combine(storage, fileName));
                Console.WriteLine($"ImportSeconds={watch.Elapsed.TotalSeconds:F2}");
            }
            finally { Console.CancelKeyPress -= cancel; }
            return;
        }
        Console.WriteLine("=== TITLEDB | OFFLINE FOLDER COVERAGE ===");
        var loaded = index.Load(region) ?? throw new InvalidDataException("Indice local ausente; execute a importacao primeiro.");
        PrintIndex(loaded, Path.Combine(storage, fileName));
        var discovered = new NxEmuFolderCatalogService().Read(folder, []);
        var manual = new NxEmuFolderMappingStore().Load(folder);
        // Read persisted evidence only. Do not call NxEmuGameIdentificationService.Read,
        // which can merge fresh evidence and write the shared catalog.
        var evidence = new SharedGameCatalogStore(protectedRoots).Load();
        var local = new SharedGameIdentityService().Resolve(discovered.Games.Select(g => g.GameName), evidence, manual);
        var report = TitleDbFolderCoverage.Analyze(loaded, local, manual);
        var directoryCounts = discovered.Games.GroupBy(g => g.GameName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        Console.WriteLine("Baseline: persisted local evidence + manual mappings; no fresh evidence collection.");
        Console.WriteLine($"Directories={discovered.Games.Count}; DistinctNames={report.Count}");
        foreach (var row in report)
        {
            Console.WriteLine($"{row.State} | {row.Local.State} | {row.Local.GameName} | directories={directoryCounts[row.Local.GameName]}");
            if (row.State == TitleDbCoverageState.Existing) Console.WriteLine($"  LOCAL ID={row.Local.TitleId}");
            foreach (var candidate in row.Candidates.Take(12))
                Console.WriteLine($"  {candidate.TitleId} | {candidate.Name} | record={candidate.SourceRecordId} | demo={candidate.IsDemo?.ToString() ?? "unknown"}");
            if (row.Candidates.Count > 12) Console.WriteLine($"  ... {row.Candidates.Count - 12} additional records (counted, not printed)");
        }
        foreach (var state in Enum.GetValues<TitleDbCoverageState>())
        {
            var rows = report.Where(r => r.State == state).ToArray();
            Console.WriteLine($"{state}: Names={rows.Length}; Directories={rows.Sum(r => directoryCounts[r.Local.GameName])}");
        }
        Console.WriteLine("External matches are suggestions only. No mappings, settings, images or saves changed.");
    }

    private static string RequireAbsolute(string? path, string field) =>
        !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path)
            ? Path.GetFullPath(path) : throw new ArgumentException($"Caminho absoluto obrigatorio: {field}.");

    private static void PrintIndex(TitleDbSnapshot snapshot, string file) => Console.WriteLine(
        $"Region={snapshot.Region}; RetrievedUtc={snapshot.RetrievedUtc:O}; SourceEntries={snapshot.SourceEntries}; " +
        $"Records={snapshot.Games.Length}; DistinctIds={snapshot.Games.Select(g => g.TitleId).Distinct(StringComparer.OrdinalIgnoreCase).Count()}; " +
        $"IndexBytes={new FileInfo(file).Length}");
}
