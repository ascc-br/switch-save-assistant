namespace SwitchSaveAssistant.Core.Emulators;

/// <summary>Explicitly imported artwork, independent of emulator caches. Does not resolve game identity.</summary>
public sealed class SharedGameIconLibrary
{
    private readonly string _directory;
    public SharedGameIconLibrary(string? storageDirectory = null)
    {
        _directory = Path.GetFullPath(storageDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SwitchSaveAssistant", "GameIcons"));
    }

    public static bool ValidTitle(string titleId) => titleId.Length == 16 && titleId.All(Uri.IsHexDigit);

    private string IconPath(string titleId)
    {
        if (!ValidTitle(titleId)) throw new ArgumentException("Invalid Title ID.", nameof(titleId));
        return Path.Combine(_directory, titleId.ToUpperInvariant() + ".png");
    }

    private static void RequireLocal(string path)
    {
        if (!Path.IsPathFullyQualified(path) || (OperatingSystem.IsWindows() &&
            (path.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(Path.GetPathRoot(path)!).DriveType
                is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))))
            throw new IOException("Image must be on a local drive.");
    }

    public static byte[] ReadSelectedImage(string path)
    {
        RequireLocal(path);
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is not (".png" or ".jpg" or ".jpeg")) throw new InvalidDataException("Unsupported image format.");
        if (!SharedGameMetadataFiles.RequireOptionalRegularFile(path)) throw new FileNotFoundException("Image not found.");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is <= 0 or > SharedGameIconReader.MaxBytes) throw new InvalidDataException("Invalid image size.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1 || !SharedGameIconReader.HasBoundedDimensions(bytes, extension == ".png"))
            throw new InvalidDataException("Invalid image header or dimensions.");
        return bytes;
    }

    public byte[]? Read(string titleId)
    {
        if (!ValidTitle(titleId)) return null;
        try { return ReadSelectedImage(IconPath(titleId)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or System.Security.SecurityException or InvalidDataException) { return null; }
    }

    // The caller decodes and re-encodes the chosen image before passing the PNG here.
    // Replacements require explicit permission and retain the previous file.
    public void ImportPng(string titleId, byte[] png, bool replace = false)
    {
        var path = IconPath(titleId);
        if (png.Length > SharedGameIconReader.MaxBytes || !SharedGameIconReader.HasBoundedDimensions(png, true))
            throw new InvalidDataException("Invalid PNG.");
        RequireLocal(_directory);
        SharedGameMetadataFiles.RequireOptionalDirectory(_directory);
        Directory.CreateDirectory(_directory);
        SharedGameMetadataFiles.RequireOptionalDirectory(_directory);
        var exists = SharedGameMetadataFiles.RequireOptionalRegularFile(path);
        if (exists && !replace) throw new IOException("Image already exists.");
        var suffix = Guid.NewGuid().ToString("N");
        var temp = Path.Combine(_directory, suffix + ".tmp");
        bool created = false;
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.Write(png);
                stream.Flush(flushToDisk: true);
            }
            SharedGameMetadataFiles.RequireOptionalDirectory(_directory);
            if (exists)
            {
                if (!SharedGameMetadataFiles.RequireOptionalRegularFile(path)) throw new IOException("Image changed during import.");
                File.Replace(temp, path, Path.Combine(_directory, titleId.ToUpperInvariant() + "." + suffix + ".bak"));
            }
            else File.Move(temp, path);
        }
        finally { if (created && File.Exists(temp)) File.Delete(temp); }
    }
}
