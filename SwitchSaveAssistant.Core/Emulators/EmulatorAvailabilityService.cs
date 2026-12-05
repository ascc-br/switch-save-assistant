using SwitchSaveAssistant.Core.Settings;

namespace SwitchSaveAssistant.Core.Emulators;

public enum EmulatorRootState { Missing, Standard, Configured }

public sealed record EmulatorAvailability(string Name, EmulatorRootState State, string? Root)
{
    public bool IsAvailable => Root is not null;
}

/// <summary>Bounded directory-structure checks only: no save enumeration, hashes, or executable discovery.</summary>
public sealed class EmulatorAvailabilityService
{
    private const string AccountSlot = "0000000000000000";

    public IReadOnlyList<EmulatorAvailability> Detect(AssistantSettings settings, string applicationDataRoot) =>
    [
        DetectOne("Eden", settings.EdenRootPath, Path.Combine(applicationDataRoot, "eden"), ResolveEden),
        DetectOne("NxEmu", settings.NxEmuRootPath, Path.Combine(applicationDataRoot, "nxemu"), ResolveNxEmu)
    ];

    public static EmulatorAvailability SelectPreferred(string? preference, IReadOnlyList<EmulatorAvailability> availability)
    {
        ArgumentNullException.ThrowIfNull(availability);
        return availability.FirstOrDefault(item => item.Name == preference)
            ?? availability.FirstOrDefault(item => item.IsAvailable)
            ?? availability.First();
    }

    public static string ValidateSelection(string name, string selection, AssistantSettings settings, string appData, IEnumerable<string> activeRoots)
    {
        var resolve = name switch
        {
            "Eden" => (Func<string, string?>)ResolveEden,
            "NxEmu" => (Func<string, string?>)ResolveNxEmu,
            _ => throw new ArgumentException("Unsupported emulator.", nameof(name))
        };
        var root = TryResolve(selection, resolve) ?? throw new InvalidDataException("Unsupported emulator data directory.");
        if (!SharedGameMetadataFiles.RequireOptionalDirectory(root)) throw new DirectoryNotFoundException(root);
        var old = name == "Eden" ? settings.EdenRootPath : settings.NxEmuRootPath;
        var standard = Path.Combine(appData, name == "Eden" ? "eden" : "nxemu");
        var own = new[] { old, TryResolve(old, resolve), standard, TryResolve(standard, resolve) }
            .Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => Path.GetFullPath(p!)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var other = name == "Eden" ? settings.NxEmuRootPath : settings.EdenRootPath;
        var otherStandard = Path.Combine(appData, name == "Eden" ? "nxemu" : "eden");
        var protectedRoots = activeRoots.Where(p => !own.Contains(Path.GetFullPath(p)))
            .Concat(new[] { settings.FolderPath, other, otherStandard,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SwitchSaveAssistant") }
                .Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!));
        PresentationPaths.RequireSeparate(root, protectedRoots);
        return root;
    }

    private static EmulatorAvailability DetectOne(string name, string? configured, string standard,
        Func<string, string?> resolve)
    {
        var saved = TryResolve(configured, resolve);
        var automatic = TryResolve(standard, resolve);
        if (saved is not null)
            return new(name, string.Equals(saved, automatic, StringComparison.OrdinalIgnoreCase)
                ? EmulatorRootState.Standard : EmulatorRootState.Configured, saved);
        return automatic is not null
            ? new(name, EmulatorRootState.Standard, automatic)
            : new(name, EmulatorRootState.Missing, null);
    }

    private static string? TryResolve(string? path, Func<string, string?> resolve)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
        try { return resolve(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        { return null; }
    }

    // Same supported input shapes and ordering as the existing Eden window.
    private static string? ResolveEden(string selected)
    {
        var portable = Path.Combine(selected, "user");
        if (Directory.Exists(Path.Combine(selected, "nand", "user", "save", AccountSlot))) return selected;
        if (Directory.Exists(Path.Combine(portable, "nand", "user", "save", AccountSlot))) return portable;
        if (Directory.Exists(Path.Combine(selected, "user", "save", AccountSlot))) return selected;
        if (Path.GetFileName(selected).Equals("save", StringComparison.OrdinalIgnoreCase)
            && Directory.Exists(Path.Combine(selected, AccountSlot)))
            return Directory.GetParent(selected)?.Parent?.FullName;
        if (Path.GetFileName(selected).Equals(AccountSlot, StringComparison.OrdinalIgnoreCase) && Directory.Exists(selected))
            return Directory.GetParent(selected)?.Parent?.Parent?.FullName;
        return null;
    }

    private static string? ResolveNxEmu(string selected)
    {
        // Mirror the NxEmu reader's root selection; never recurse into the payload.
        var root = Directory.Exists(Path.Combine(selected, "nand")) ? selected : Path.Combine(selected, "user");
        NxEmuFolderCatalogService.RequireSafeDirectory(new DirectoryInfo(Path.Combine(root, "nand", "user", "save")));
        return root;
    }
}
