using System.Runtime.CompilerServices;
using System.Text.Json;

[assembly: InternalsVisibleTo("SwitchSaveAssistant.Probe")]

namespace SwitchSaveAssistant.Core.Emulators;

// 15K.4A only: copy two explicitly selected payloads into a new isolated session.
// The operator must confirm game/player equivalence; paths alone do not establish identity.
// No transfer, baseline update, emulator configuration or original save write is performed.
internal sealed class NxEmuValidSaveLabPreparation
{
    internal sealed record Session(string Root, string NxRoot, string FolderRoot, string BackupRoot,
        string NxPayload, string FolderPayload, string TitleId, string Layout, string NativeId,
        string FolderAlias, int NxFiles, int FolderFiles, int Differences, string Receipt);

    private readonly Func<bool> _emulatorRunning;
    internal NxEmuValidSaveLabPreparation(Func<bool>? emulatorRunning = null) =>
        _emulatorRunning = emulatorRunning ?? NxEmuSyncOperationGuard.IsEmulatorRunning;

    internal Session Prepare(string nxRoot, string nxPayload, string folderRoot, string folderPayload,
        string titleId, CancellationToken token = default) => NxEmuFolderSyncExecutor.Exclusive(() =>
            PrepareCore(nxRoot, nxPayload, folderRoot, folderPayload, titleId, token));

    private Session PrepareCore(string nxRoot, string nxPayload, string folderRoot, string folderPayload,
        string titleId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        NxEmuSyncOperationGuard.RequireStopped(_emulatorRunning);
        nxRoot = NxEmuFolderSyncExecutor.SafeRoot(nxRoot);
        nxPayload = NxEmuFolderSyncExecutor.SafeRoot(nxPayload);
        folderRoot = NxEmuFolderSyncExecutor.SafeRoot(folderRoot);
        folderPayload = NxEmuFolderSyncExecutor.SafeRoot(folderPayload);
        if (NxEmuFolderSyncExecutor.Overlap(nxRoot, folderRoot) ||
            !NxEmuFolderSyncExecutor.StrictChild(nxRoot, nxPayload) ||
            !NxEmuFolderSyncExecutor.StrictChild(folderRoot, folderPayload))
            throw new InvalidDataException("Original roots must be disjoint and contain their respective payloads.");
        var nxRelative = Path.GetRelativePath(nxRoot, nxPayload);
        var folderRelative = Path.GetRelativePath(folderRoot, folderPayload);
        var nx = nxRelative.Split(Path.DirectorySeparatorChar);
        var folder = folderRelative.Split(Path.DirectorySeparatorChar);
        // Personal account and personal legacy layouts only for this pilot. No device saves.
        var layout = nx.Length == 7 && Eq(nx[3], "account") && Eq(nx[6], "0") ? "account" :
            nx.Length == 6 && Eq(nx[3], "0000000000000000") ? "Legado" :
            throw new InvalidDataException("Expected a personal NxEmu account or legacy payload.");
        if (!Eq(nx[0], "nand") || !Eq(nx[1], "user") || !Eq(nx[2], "save") ||
            !Hex(nx[4], 32) || nx[4].All(c => c == '0') || !Hex(titleId, 16) ||
            titleId.All(c => c == '0') || !Eq(nx[5], titleId) || folder.Length != 3 ||
            !(Eq(folder[0], "Installed games") || Eq(folder[0], "Uninstalled games")) || Eq(folder[2], "Device"))
            throw new InvalidDataException("Invalid title, personal profile or recognized save hierarchy.");
        titleId = titleId.ToUpperInvariant();
        var native = layout == "Legado" ? Convert.ToHexString(Convert.FromHexString(nx[4]).Reverse().ToArray()) : nx[4].ToUpperInvariant();
        var alias = folder[2];
        NxEmuFolderComparison Pair(string n, string f) => new(titleId, "lab-explicit-pair", alias,
            [new NxEmuSaveEntry(titleId, alias, layout, 0) { NativeId = native, SavePath = n }],
            [new NxEmuFolderSaveEntry(titleId, alias, f)], NxEmuFolderState.Divergent);
        var planner = new NxEmuFolderSyncPlanner();
        var pair = Pair(nxPayload, folderPayload);
        var original = planner.Build(pair, pair, nxRoot, folderRoot, NxEmuFolderSyncDirection.NxEmuToFolder, token);
        var temp = NxEmuFolderSyncExecutor.SafeRoot(Path.GetTempPath());
        if (NxEmuFolderSyncPlanner.Contains(nxRoot, temp) || NxEmuFolderSyncPlanner.Contains(folderRoot, temp))
            throw new InvalidDataException("Temporary directory is inside an original root.");
        NxEmuSyncOperationGuard.RequireStopped(_emulatorRunning);
        var root = Directory.CreateTempSubdirectory("SSA-NxEmu-ValidLab-").FullName;
        // Never delete an incomplete session. Only a verified session receives a receipt.
        try
        {
            root = NxEmuFolderSyncExecutor.SafeRoot(root);
            if (NxEmuFolderSyncExecutor.Overlap(root, nxRoot) || NxEmuFolderSyncExecutor.Overlap(root, folderRoot))
                throw new InvalidDataException("Laboratory overlaps an original root.");
            var nRoot = Path.Combine(root, "nx");
            var fRoot = Path.Combine(root, "folder");
            var backup = Path.Combine(root, "backups");
            var n = Path.Combine(nRoot, nxRelative);
            var f = Path.Combine(fRoot, folderRelative);
            Directory.CreateDirectory(Path.GetDirectoryName(n)!);
            Directory.CreateDirectory(Path.GetDirectoryName(f)!);
            Directory.CreateDirectory(backup);
            NxEmuFolderSyncExecutor.CopyTree(nxPayload, n, original.SourceManifest, token);
            NxEmuFolderSyncExecutor.CopyTree(folderPayload, f, original.DestinationManifest, token);
            NxEmuFolderSyncExecutor.Verify(n, original.SourceManifest, token);
            NxEmuFolderSyncExecutor.Verify(f, original.DestinationManifest, token);
            var copies = Pair(n, f);
            var copied = planner.Build(copies, copies, nRoot, fRoot, NxEmuFolderSyncDirection.NxEmuToFolder, token);
            if (!NxEmuFolderSyncPlanner.Same(original.SourceManifest, copied.SourceManifest) ||
                !NxEmuFolderSyncPlanner.Same(original.DestinationManifest, copied.DestinationManifest))
                throw new IOException("Laboratory copies diverged from original manifests.");
            NxEmuSyncOperationGuard.RequireStopped(_emulatorRunning);
            NxEmuFolderSyncExecutor.Verify(nxPayload, original.SourceManifest, token);
            NxEmuFolderSyncExecutor.Verify(folderPayload, original.DestinationManifest, token);
            token.ThrowIfCancellationRequested();
            var receipt = Path.Combine(root, "preparation.json");
            var session = new Session(root, nRoot, fRoot, backup, n, f, titleId, layout, native, alias,
                copied.SourceManifest.Count, copied.DestinationManifest.Count, copied.Changes.Count, receipt);
            // The receipt is local and descriptive, not a transfer authorization or signature.
            using (var stream = new FileStream(receipt, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, new { Version = 1, PreparedUtc = DateTimeOffset.UtcNow,
                    Session = session, OriginalNxRoot = nxRoot, OriginalFolderRoot = folderRoot,
                    OriginalNxPayload = nxPayload, OriginalFolderPayload = folderPayload,
                    NxManifest = original.SourceManifest, FolderManifest = original.DestinationManifest },
                    new JsonSerializerOptions { WriteIndented = true });
                stream.Flush(flushToDisk: true);
            }
            NxEmuFolderSyncExecutor.Mark(root, "preparation-completed");
            return session;
        }
        catch (Exception ex)
        {
            throw new IOException("Preparation failed; do not use the incomplete session: " + root, ex);
        }
    }

    private static bool Eq(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static bool Hex(string value, int length) => value.Length == length && value.All(Uri.IsHexDigit);
}
