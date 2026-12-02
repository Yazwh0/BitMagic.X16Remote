namespace BitMagic.X16Remote.Ftp;

/// <summary>A file or folder, as the FTP server sees it.</summary>
public sealed record RemoteEntry(string Name, bool IsDirectory, long Size, DateTime? Modified);

/// <summary>
/// What the FTP server needs from the X16's SD card. Paths are absolute, '/' separated, with no
/// trailing '/' (the root is "/").
/// </summary>
public interface IRemoteFileSystem
{
    Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken cancellationToken = default);
    /// <summary>The entry at a path, or null if there's nothing there. The root is always a folder.</summary>
    Task<RemoteEntry?> GetAsync(string path, CancellationToken cancellationToken = default);
    Task ReadAsync(string path, Stream destination, CancellationToken cancellationToken = default);
    Task WriteAsync(string path, Stream source, bool append, CancellationToken cancellationToken = default);
    Task DeleteAsync(string path, CancellationToken cancellationToken = default);
    Task RenameAsync(string from, string to, CancellationToken cancellationToken = default);
    Task MakeDirectoryAsync(string path, CancellationToken cancellationToken = default);
    Task RemoveDirectoryAsync(string path, CancellationToken cancellationToken = default);
}

/// <summary>A failure to report to the FTP client with a particular reply code.</summary>
public class RemoteFileException(int code, string message) : Exception(message)
{
    /// <summary>450: try again later (no X16, or it's busy).</summary>
    public const int Unavailable = 450;
    /// <summary>451: the X16 or its SD card failed part way.</summary>
    public const int Failed = 451;
    /// <summary>550: no such file, or the DOS refused.</summary>
    public const int NotFound = 550;
    /// <summary>553: a name the SD card can't hold.</summary>
    public const int BadName = 553;

    public int Code { get; } = code;
}

/// <summary>Path helpers shared by the server and the file systems.</summary>
public static class RemotePath
{
    /// <summary>Resolves <paramref name="path"/> against <paramref name="current"/>, handling "." and "..".</summary>
    public static string Combine(string current, string path)
    {
        var parts = new List<string>();
        if (!path.StartsWith('/'))
            parts.AddRange(current.Split('/', StringSplitOptions.RemoveEmptyEntries));
        foreach (var part in path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".")
                continue;
            if (part == "..")
            {
                if (parts.Count > 0)
                    parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(part);
        }
        return "/" + string.Join('/', parts);
    }

    public static string Parent(string path)
    {
        var at = path.LastIndexOf('/');
        return at <= 0 ? "/" : path[..at];
    }

    public static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];
}
