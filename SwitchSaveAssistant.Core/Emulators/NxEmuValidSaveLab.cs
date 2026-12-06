using System.Security.Cryptography;
using System.Text.Json;

namespace SwitchSaveAssistant.Core.Emulators;

// The normal catalog must not receive an executable laboratory instance.
internal interface INxEmuSyncLab
{
    string Root { get; }
    string NxRoot { get; }
    string FolderRoot { get; }
    string BackupRoot { get; }
    bool IsValidSaveLab { get; }
    NxEmuFolderSyncPlan Build(NxEmuFolderSyncDirection direction, CancellationToken token);
    NxEmuFolderSyncExecutionResult Execute(NxEmuFolderSyncPlan approved, CancellationToken token);
}

/// <summary>Local pilot, one attempted transfer per prepared session. Receipts are not signatures.
/// Only direct, non-reparse children of the current temporary directory are accepted.
/// No original payload is opened by this class. Close NxEmu and any process editing the lab.
/// This is a cooperative safety boundary, not a sandbox against hostile local filesystem edits.</summary>
internal sealed class NxEmuValidSaveLab : INxEmuSyncLab
{
    private sealed record Receipt(int Version, DateTimeOffset PreparedUtc,
        NxEmuValidSaveLabPreparation.Session Session, string OriginalNxRoot, string OriginalFolderRoot,
        string OriginalNxPayload, string OriginalFolderPayload,
        Dictionary<string, string> NxManifest, Dictionary<string, string> FolderManifest);

    private readonly Receipt _receipt;
    private readonly byte[] _receiptHash;
    private readonly byte[] _completionHash;
    private readonly Func<bool> _emulatorRunning;
    private const string ClaimName = "transfer-attempted";
    public string Root { get; }
    public string NxRoot => Path.Combine(Root, "nx");
    public string FolderRoot => Path.Combine(Root, "folder");
    public string BackupRoot => Path.Combine(Root, "backups");
    public bool IsValidSaveLab => true;
    internal string TitleId => _receipt.Session.TitleId;
    internal string FolderAlias => _receipt.Session.FolderAlias;
    internal string GameName { get; }
    private string NxPayload { get; }
    private string FolderPayload { get; }

    private NxEmuValidSaveLab(string root, Receipt receipt, byte[] receiptHash, byte[] completionHash,
        Func<bool> emulatorRunning)
    {
        Root = root;
        _receipt = receipt;
        _receiptHash = receiptHash;
        _completionHash = completionHash;
        _emulatorRunning = emulatorRunning;
        var s = receipt.Session ?? throw new InvalidDataException("Missing session.");
        if (receipt.Version != 1 || receipt.PreparedUtc == default ||
            !Eq(s.Root, Root) || !Eq(s.NxRoot, NxRoot) || !Eq(s.FolderRoot, FolderRoot) ||
            !Eq(s.BackupRoot, BackupRoot) || !Eq(s.Receipt, Path.Combine(Root, "preparation.json")) ||
            !Hex(s.TitleId, 16) || s.TitleId.All(c => c == '0') || !Hex(s.NativeId, 32) || s.NativeId.All(c => c == '0'))
            throw new InvalidDataException("Invalid preparation receipt or session identity.");
        var on = NxEmuFolderSyncPlanner.Normalize(receipt.OriginalNxRoot);
        var of = NxEmuFolderSyncPlanner.Normalize(receipt.OriginalFolderRoot);
        var np = NxEmuFolderSyncPlanner.Normalize(receipt.OriginalNxPayload);
        var fp = NxEmuFolderSyncPlanner.Normalize(receipt.OriginalFolderPayload);
        if (NxEmuFolderSyncExecutor.Overlap(on, of) || NxEmuFolderSyncExecutor.Overlap(Root, on) ||
            NxEmuFolderSyncExecutor.Overlap(Root, of) || !NxEmuFolderSyncExecutor.StrictChild(on, np) ||
            !NxEmuFolderSyncExecutor.StrictChild(of, fp))
            throw new InvalidDataException("Original paths overlap the lab or each other.");
        var n = Path.GetRelativePath(on, np);
        var f = Path.GetRelativePath(of, fp);
        var parts = f.Split(Path.DirectorySeparatorChar);
        if (parts.Length != 3 || !(Eq(parts[0], "Installed games") || Eq(parts[0], "Uninstalled games")) ||
            !Eq(parts[2], s.FolderAlias) || Eq(s.FolderAlias, "Device"))
            throw new InvalidDataException("Invalid Folder identity.");
        GameName = parts[1];
        var expected = s.Layout switch
        {
            "account" => Path.Combine("nand", "user", "save", "account", s.NativeId, s.TitleId, "0"),
            "Legado" => Path.Combine("nand", "user", "save", "0000000000000000",
                Convert.ToHexString(Convert.FromHexString(s.NativeId).Reverse().ToArray()), s.TitleId),
            _ => throw new InvalidDataException("Only personal account/legacy saves are supported.")
        };
        if (!Eq(n, expected)) throw new InvalidDataException("Invalid NxEmu identity.");
        // Derive both payloads from the fixed session roots, never trust receipt write targets.
        NxPayload = Path.Combine(NxRoot, n);
        FolderPayload = Path.Combine(FolderRoot, f);
        if (!Eq(s.NxPayload, NxPayload) || !Eq(s.FolderPayload, FolderPayload) ||
            receipt.NxManifest is null || receipt.FolderManifest is null ||
            receipt.NxManifest.Count != s.NxFiles || receipt.FolderManifest.Count != s.FolderFiles ||
            s.NxFiles <= 0 || s.FolderFiles <= 0)
            throw new InvalidDataException("Invalid payload paths or manifests.");
    }

    internal static NxEmuValidSaveLab Open(string path, Func<bool>? emulatorRunning = null)
    {
        var root = ValidateRoot(path);
        var receiptBytes = ReadRecord(root, "preparation.json");
        var completion = ReadRecord(root, "preparation-completed.json");
        using (var doc = JsonDocument.Parse(completion))
        {
            if (!doc.RootElement.TryGetProperty("AtUtc", out var at) || !at.TryGetDateTimeOffset(out var date) || date == default)
                throw new InvalidDataException("Invalid completion marker.");
        }
        var receipt = JsonSerializer.Deserialize<Receipt>(receiptBytes) ?? throw new InvalidDataException("Missing preparation receipt.");
        var lab = new NxEmuValidSaveLab(root, receipt, SHA256.HashData(receiptBytes), SHA256.HashData(completion),
            emulatorRunning ?? NxEmuSyncOperationGuard.IsEmulatorRunning);
        _ = lab.Build(NxEmuFolderSyncDirection.NxEmuToFolder, default);
        return lab;
    }

    public NxEmuFolderSyncPlan Build(NxEmuFolderSyncDirection direction, CancellationToken token) => BuildCore(direction, token, false);

    private NxEmuFolderSyncPlan BuildCore(NxEmuFolderSyncDirection direction, CancellationToken token, bool claimed)
    {
        token.ThrowIfCancellationRequested();
        NxEmuSyncOperationGuard.RequireStopped(_emulatorRunning);
        ValidateRoot(Root);
        if (!SHA256.HashData(ReadRecord(Root, "preparation.json")).SequenceEqual(_receiptHash) ||
            !SHA256.HashData(ReadRecord(Root, "preparation-completed.json")).SequenceEqual(_completionHash))
            throw new InvalidDataException("Preparation records changed; create a new session.");
        NxEmuFolderSyncExecutor.SafeRoot(NxRoot);
        NxEmuFolderSyncExecutor.SafeRoot(FolderRoot);
        NxEmuFolderSyncExecutor.SafeRoot(BackupRoot);
        if (!claimed)
        {
            NxEmuFolderSyncExecutor.EnsureAbsent(Path.Combine(Root, ClaimName + ".json"));
            if (Directory.EnumerateFileSystemEntries(BackupRoot).Any() ||
                Directory.EnumerateFileSystemEntries(Root, ".ssa-nxemu-transaction-*").Any())
                throw new InvalidDataException("Session already contains transfer artifacts; prepare a fresh session.");
        }
        var s = _receipt.Session;
        var row = new NxEmuFolderComparison(s.TitleId, "lab-explicit-pair", s.FolderAlias,
            [new NxEmuSaveEntry(s.TitleId, s.FolderAlias, s.Layout, 0) { NativeId = s.NativeId, SavePath = NxPayload }],
            [new NxEmuFolderSaveEntry(s.TitleId, s.FolderAlias, FolderPayload)], NxEmuFolderState.Divergent);
        var plan = new NxEmuFolderSyncPlanner().Build(row, row, NxRoot, FolderRoot, direction, token);
        var fromNx = direction == NxEmuFolderSyncDirection.NxEmuToFolder;
        if (!NxEmuFolderSyncPlanner.Same(_receipt.NxManifest, fromNx ? plan.SourceManifest : plan.DestinationManifest) ||
            !NxEmuFolderSyncPlanner.Same(_receipt.FolderManifest, fromNx ? plan.DestinationManifest : plan.SourceManifest) ||
            plan.Changes.Count != s.Differences)
            throw new InvalidDataException("Copies differ from the preparation manifests; prepare a fresh session.");
        return plan;
    }

    public NxEmuFolderSyncExecutionResult Execute(NxEmuFolderSyncPlan approved, CancellationToken token)
    {
        var fresh = Build(approved.Direction, token);
        if (!NxEmuFolderSyncPlanner.SamePlan(approved, fresh) || fresh.Changes.Count == 0)
            throw new InvalidDataException("No valid divergent approved plan.");
        token.ThrowIfCancellationRequested();
        // CreateNew is the durable, cross-process one-attempt claim. Never clear on failure.
        NxEmuFolderSyncExecutor.Mark(Root, ClaimName);
        return new NxEmuFolderSyncExecutor(emulatorRunning: _emulatorRunning).Execute(fresh, NxRoot, FolderRoot, BackupRoot,
            ct => BuildCore(fresh.Direction, ct, true), token);
    }

    private static string ValidateRoot(string path)
    {
        var root = NxEmuFolderSyncExecutor.SafeRoot(path);
        var temp = NxEmuFolderSyncExecutor.SafeRoot(Path.GetTempPath());
        if (!Eq(Path.GetDirectoryName(root), temp) || !Path.GetFileName(root).StartsWith("SSA-NxEmu-ValidLab-", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Expected a prepared session directly under the current temporary directory.");
        return root;
    }

    private static byte[] ReadRecord(string root, string name)
    {
        var path = Path.Combine(root, name);
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new InvalidDataException("Unsafe session record: " + name);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length <= 0 || stream.Length > 64 * 1024 * 1024) throw new InvalidDataException("Invalid session record length.");
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }

    private static bool Eq(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static bool Hex(string? value, int length) => value is not null && value.Length == length && value.All(Uri.IsHexDigit);
}
