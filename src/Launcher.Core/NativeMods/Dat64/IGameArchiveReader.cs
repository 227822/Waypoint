namespace LocalExile.Client.AssetPipeline.Dat64;

/// <summary>
/// Common read-only archive abstraction implemented by both <see cref="Bundles2Reader"/> (Steam loose <c>Bundles2/</c>)
/// and <see cref="GgpkReader"/> (standalone <c>Content.ggpk</c> PDIR/FILE container).
/// </summary>
public interface IGameArchiveReader : IDisposable
{
    /// <summary>Total number of addressable files in the archive.</summary>
    int FileCount { get; }

    /// <summary>Returns <see langword="true"/> when <paramref name="virtualPath"/> exists in this archive.</summary>
    bool FileExists(string virtualPath);

    /// <summary>Attempts to read the full bytes of <paramref name="virtualPath"/>.</summary>
    bool TryReadFile(string virtualPath, out byte[] data);

    /// <summary>Reads the full bytes of <paramref name="virtualPath"/> or throws <see cref="FileNotFoundException"/>.</summary>
    byte[] ReadFile(string virtualPath);

    /// <summary>
    /// Enumerates virtual file paths in the archive, optionally filtered by a case-insensitive
    /// forward-slash <paramref name="prefix"/> (e.g. <c>"Data/"</c> or <c>"Art/2DItems/"</c>).
    /// </summary>
    IReadOnlyList<string> ListPaths(string? prefix = null);
}

/// <summary>
/// Factory helper opening either a standalone <c>Content.ggpk</c> or a Steam <c>Bundles2/</c> client directory
/// as a unified <see cref="IGameArchiveReader"/>.
/// </summary>
public static class GameArchiveReader
{
    /// <summary>
    /// Opens a PoE 3.29 archive from either a <c>Content.ggpk</c> file path, a client directory containing
    /// <c>Content.ggpk</c>, or a Steam client directory containing <c>Bundles2/_.index.bin</c>.
    /// </summary>
    public static IGameArchiveReader Open(string clientPathOrGgpk, string? oozWorkerScript = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientPathOrGgpk);

        if (File.Exists(clientPathOrGgpk))
        {
            return GgpkReader.Open(clientPathOrGgpk, oozWorkerScript: oozWorkerScript);
        }

        if (!Directory.Exists(clientPathOrGgpk))
        {
            throw new FileNotFoundException($"Client directory or GGPK archive not found: '{clientPathOrGgpk}'.", clientPathOrGgpk);
        }

        string ggpkPath = Path.Combine(clientPathOrGgpk, "Content.ggpk");
        if (File.Exists(ggpkPath))
        {
            return GgpkReader.Open(ggpkPath, oozWorkerScript: oozWorkerScript);
        }

        string indexPath = Path.Combine(clientPathOrGgpk, "Bundles2", "_.index.bin");
        if (File.Exists(indexPath))
        {
            return Bundles2Reader.Open(clientPathOrGgpk, oozWorkerScript);
        }

        throw new FileNotFoundException(
            $"Directory '{clientPathOrGgpk}' contains neither 'Content.ggpk' nor 'Bundles2/_.index.bin'.",
            clientPathOrGgpk);
    }
}
