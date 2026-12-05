using System.Diagnostics;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;

namespace SwitchSaveAssistant.Core.Emulators;

/// <summary>The external tool returned only container information.</summary>
public sealed class RomConvertoIncompleteMetadataException : IOException
{
    public RomConvertoIncompleteMetadataException() : base("External inspection returned no complete metadata.") { }
}

/// <summary>Optional inspection provider. No conversion or credential-content handling by SSA.</summary>
public static class RomConvertoMetadataReader
{
    public const int MaxFiles = 4096;
    public const int MaxScanEntries = 100_000;

    public static string[] DiscoverInputs(string directory, bool recursive, IEnumerable<string> protectedRoots, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(directory) || (OperatingSystem.IsWindows() &&
            (directory.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(Path.GetPathRoot(directory)!).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))))
            throw new InvalidDataException("Expected a local library directory.");
        var root = Path.GetFullPath(directory);
        var roots = protectedRoots.ToArray();
        PresentationPaths.RequireSeparate(root, roots);
        if (!SharedGameMetadataFiles.RequireOptionalDirectory(root)) throw new DirectoryNotFoundException(root);
        var files = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        int visited = 0;
        while (pending.TryPop(out var current))
        {
            token.ThrowIfCancellationRequested();
            if (!SharedGameMetadataFiles.RequireOptionalDirectory(current)) throw new DirectoryNotFoundException(current);
            foreach (var entry in Directory.EnumerateFileSystemEntries(current))
            {
                token.ThrowIfCancellationRequested();
                if (++visited > MaxScanEntries) throw new InvalidDataException("Library scan exceeds entry limit.");
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (recursive) pending.Push(entry);
                    continue;
                }
                if (!new[] { ".nsp", ".xci", ".dnsp", ".dxci" }.Contains(Path.GetExtension(entry), StringComparer.OrdinalIgnoreCase)) continue;
                PresentationPaths.RequireSeparate(entry, roots);
                if (files.Count == MaxFiles) throw new InvalidDataException("Library scan exceeds game limit.");
                files.Add(entry);
            }
        }
        return files.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
    }
    public const string SupportedVersion = "rom-converto 0.25.0";
    public const string EvidenceSource = "RomConverto CLI 0.25.0 (local inspection)";

    public static ProcessStartInfo InfoStartInfo(string executable, string input, string? accessPath = null)
    {
        var info = StartInfo(LocalPath(executable, ".exe"));
        info.ArgumentList.Add("nx");
        info.ArgumentList.Add("info");
        info.ArgumentList.Add(LocalPath(input, ".nsp", ".xci", ".dnsp", ".dxci"));
        info.ArgumentList.Add("--json");
        info.ArgumentList.Add("--no-update-check");
        // Forward only an explicitly selected local access-file path. The SSA does not read,
        // generate, copy, obtain or distribute its contents.
        if (!string.IsNullOrWhiteSpace(accessPath))
        {
            info.ArgumentList.Add("--keys");
            info.ArgumentList.Add(LocalPath(accessPath, ".keys"));
        }
        return info;
    }

    private static ProcessStartInfo StartInfo(string executable) => new(executable)
    {
        UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
        RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(executable)!
    };

    private static string LocalPath(string path, params string[] extensions)
    {
        if (!Path.IsPathFullyQualified(path) || !extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase) ||
            (OperatingSystem.IsWindows() && (path.StartsWith(@"\\", StringComparison.Ordinal) ||
            new DriveInfo(Path.GetPathRoot(path)!).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))))
            throw new InvalidDataException("Expected supported local file.");
        return Path.GetFullPath(path);
    }

    private static FileStream LockInput(string path, IEnumerable<string> protectedRoots)
    {
        PresentationPaths.RequireSeparate(path, protectedRoots);
        if (!SharedGameMetadataFiles.RequireOptionalRegularFile(path)) throw new FileNotFoundException("Selected file unavailable.");
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    public static async Task<byte[]> VerifyVersionAsync(string executable, IEnumerable<string> protectedRoots, CancellationToken token)
    {
        executable = LocalPath(executable, ".exe");
        using var guard = LockInput(executable, protectedRoots);
        var digest = await SHA256.HashDataAsync(guard, token).ConfigureAwait(false);
        var info = StartInfo(executable);
        info.ArgumentList.Add("--version");
        info.ArgumentList.Add("--no-update-check");
        if (!string.Equals((await ExecuteAsync(info, 4096, token).ConfigureAwait(false)).Trim(), SupportedVersion, StringComparison.Ordinal))
            throw new InvalidDataException("Unsupported RomConverto CLI version.");
        return digest;
    }

    public static async Task<LocalGameMetadataImport> ReadAsync(string executable, string input,
        IEnumerable<string> protectedRoots, byte[] expectedSha256, CancellationToken token, string? accessPath = null)
    {
        var info = InfoStartInfo(executable, input, accessPath);
        if (info.ArgumentList.Count == 7 && !SharedGameMetadataFiles.RequireOptionalRegularFile(info.ArgumentList[6]))
            throw new FileNotFoundException("Selected access file unavailable.");
        using var toolGuard = LockInput(info.FileName, protectedRoots);
        using var inputGuard = LockInput(info.ArgumentList[2], protectedRoots);
        var digest = await SHA256.HashDataAsync(toolGuard, token).ConfigureAwait(false);
        if (!digest.AsSpan().SequenceEqual(expectedSha256)) throw new InvalidDataException("External executable changed after verification.");
        var text = await ExecuteAsync(info, LocalGameMetadataImport.MaxJsonBytes, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return ParseOutput(text);
    }

    public static LocalGameMetadataImport ParseOutput(string text)
    {
        if (Encoding.UTF8.GetByteCount(text) > LocalGameMetadataImport.MaxJsonBytes)
            throw new InvalidDataException("JSON export too large.");
        using (var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 32 }))
        {
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("kind", out var kind) &&
                kind.ValueKind == JsonValueKind.String && kind.GetString() == "nx" &&
                root.TryGetProperty("full", out var full) && full.ValueKind == JsonValueKind.Null)
                throw new RomConvertoIncompleteMetadataException();
        }
        return LocalGameMetadataImport.Parse(text);
    }

    public static async Task<string> ReadBoundedTextAsync(Stream stream, int maxBytes, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(chunk.AsMemory(), token).ConfigureAwait(false)) != 0)
        {
            if (buffer.Length + count > maxBytes) throw new InvalidDataException("External output exceeds limit.");
            buffer.Write(chunk, 0, count);
        }
        return new UTF8Encoding(false, true).GetString(buffer.ToArray()).TrimStart('\uFEFF');
    }

    private static async Task<string> ExecuteAsync(ProcessStartInfo info, int maxBytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        using var process = Process.Start(info) ?? throw new IOException("Could not start external tool.");
        void Stop()
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
        }
        using var registration = timeout.Token.Register(Stop);
        async Task<string> Drain(Stream stream, int limit)
        {
            try { return await ReadBoundedTextAsync(stream, limit, timeout.Token).ConfigureAwait(false); }
            catch { Stop(); throw; }
        }
        var output = Drain(process.StandardOutput.BaseStream, maxBytes);
        var error = Drain(process.StandardError.BaseStream, 256 * 1024);
        try
        {
            await Task.WhenAll(output, error, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
            if (process.ExitCode != 0) throw new IOException("External metadata inspection failed.");
            return await output.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException("External metadata inspection timed out.");
        }
        finally { Stop(); }
    }
}
