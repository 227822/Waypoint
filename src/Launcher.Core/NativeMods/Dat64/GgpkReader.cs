using System.Buffers.Binary;
using System.Text;

namespace LocalExile.Client.AssetPipeline.Dat64;

/// <summary>
/// Metadata for a single <c>FILE</c> record indexed inside a Path of Exile <c>Content.ggpk</c> container.
/// </summary>
public sealed record GgpkFileEntry(
    string VirtualPath,
    long DataOffset,
    int DataLength,
    byte[] Sha256);

/// <summary>
/// Standalone pure-C# read-only <c>Content.ggpk</c> (<c>GGPK</c>/<c>PDIR</c>/<c>FILE</c>/<c>FREE</c>) container reader
/// implementing <see cref="IGameArchiveReader"/>.
/// Supports both direct GGPK tree reads and transparent <c>Bundles2/_.index.bin</c> bundle unwrapping when present inside the GGPK.
/// </summary>
public sealed class GgpkReader : IGameArchiveReader
{
    private const uint TagGgpk = 0x4B504747u; // "GGPK"
    private const uint TagPdir = 0x52494450u; // "PDIR"
    private const uint TagFile = 0x454C4946u; // "FILE"
    private const uint TagFree = 0x45455246u; // "FREE"

    private readonly Stream _stream;
    private readonly bool _ownsStream;
    private readonly object _ioLock;
    private readonly Dictionary<string, GgpkFileEntry> _files;
    private readonly List<string> _sortedRawPaths;
    private readonly Bundles2Reader? _embeddedBundles;

    /// <summary>GGPK container format version read from the root <c>GGPK</c> header.</summary>
    public uint Version { get; }

    /// <summary>Number of raw <c>FILE</c> records in the GGPK <c>PDIR</c>/<c>FILE</c> tree.</summary>
    public int RawFileCount => _files.Count;

    /// <summary>Number of <c>PDIR</c> directory records traversed while indexing the GGPK.</summary>
    public int DirectoryCount { get; }

    /// <summary>Whether an embedded <c>Bundles2/_.index.bin</c> index was mounted from inside this GGPK.</summary>
    public bool HasEmbeddedBundles => _embeddedBundles is not null;

    /// <inheritdoc/>
    public int FileCount => _embeddedBundles is not null
        ? Math.Max(_files.Count, _embeddedBundles.FileCount)
        : _files.Count;

    private GgpkReader(
        Stream stream,
        bool ownsStream,
        object ioLock,
        uint version,
        int directoryCount,
        Dictionary<string, GgpkFileEntry> files,
        Bundles2Reader? embeddedBundles)
    {
        _stream = stream;
        _ownsStream = ownsStream;
        _ioLock = ioLock;
        Version = version;
        DirectoryCount = directoryCount;
        _files = files;
        _sortedRawPaths = files.Values.Select(f => f.VirtualPath).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        _embeddedBundles = embeddedBundles;
    }

    /// <summary>
    /// Opens a <c>Content.ggpk</c> file in read-only share-friendly mode (<c>FileShare.ReadWrite | FileShare.Delete</c>).
    /// </summary>
    public static GgpkReader Open(
        string ggpkPath,
        bool mountEmbeddedBundles = true,
        string? oozWorkerScript = null,
        long bundleCacheBudgetBytes = Bundles2Reader.DefaultBundleCacheBudgetBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ggpkPath);
        if (!File.Exists(ggpkPath))
        {
            throw new FileNotFoundException($"GGPK archive not found: '{ggpkPath}'.", ggpkPath);
        }

        var fs = new FileStream(ggpkPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            return OpenStream(fs, ownsStream: true, mountEmbeddedBundles, oozWorkerScript, bundleCacheBudgetBytes);
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens a <c>Content.ggpk</c> container from any seekable <see cref="Stream"/> (ideal for unit tests and in-memory images).
    /// </summary>
    public static GgpkReader OpenStream(
        Stream stream,
        bool ownsStream = false,
        bool mountEmbeddedBundles = true,
        string? oozWorkerScript = null,
        long bundleCacheBudgetBytes = Bundles2Reader.DefaultBundleCacheBudgetBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanSeek || !stream.CanRead)
        {
            throw new ArgumentException("GGPK stream must support reading and seeking.", nameof(stream));
        }

        if (stream.Length < 12)
        {
            throw new InvalidDataException($"GGPK stream too short ({stream.Length} bytes).");
        }

        stream.Position = 0;
        Span<byte> rootHeader = stackalloc byte[12];
        stream.ReadExactly(rootHeader);

        uint rootLen = BinaryPrimitives.ReadUInt32LittleEndian(rootHeader[..4]);
        uint rootTag = BinaryPrimitives.ReadUInt32LittleEndian(rootHeader.Slice(4, 4));
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(rootHeader.Slice(8, 4));
        if (rootTag != TagGgpk)
        {
            throw new InvalidDataException($"Invalid GGPK root record tag 0x{rootTag:X8} (expected 'GGPK').");
        }

        if (rootLen < 12 || rootLen > stream.Length)
        {
            throw new InvalidDataException($"Invalid GGPK root record length {rootLen} (stream length {stream.Length}).");
        }

        int childCount = (int)((rootLen - 12) / 8);
        long[] childOffsets = new long[childCount];
        Span<byte> offBuf = stackalloc byte[8];
        for (int i = 0; i < childCount; i++)
        {
            stream.ReadExactly(offBuf);
            childOffsets[i] = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(offBuf));
        }

        var files = new Dictionary<string, GgpkFileEntry>(StringComparer.OrdinalIgnoreCase);
        int dirCount = 0;
        var visitedOffsets = new HashSet<long>();
        Span<byte> recHead = stackalloc byte[8];

        foreach (long offset in childOffsets)
        {
            if (offset <= 0 || offset + 8 > stream.Length || !visitedOffsets.Add(offset))
            {
                continue;
            }

            stream.Position = offset;
            stream.ReadExactly(recHead);
            uint recTag = BinaryPrimitives.ReadUInt32LittleEndian(recHead.Slice(4, 4));
            if (recTag == TagPdir)
            {
                TraversePdir(stream, offset, string.Empty, files, visitedOffsets, ref dirCount);
            }
        }

        var sharedIoLock = new object();
        Bundles2Reader? embeddedBundles = null;

        if (mountEmbeddedBundles && TryReadRawEntryLocked(stream, sharedIoLock, files, "Bundles2/_.index.bin", out byte[] indexBytes))
        {
            embeddedBundles = Bundles2Reader.OpenFromLoader(
                indexBytes,
                bundleVirtualPath => TryReadRawEntryLocked(stream, sharedIoLock, files, bundleVirtualPath, out byte[] raw) ? raw : null,
                oozWorkerScript,
                bundleCacheBudgetBytes);
        }

        return new GgpkReader(stream, ownsStream, sharedIoLock, version, dirCount, files, embeddedBundles);
    }

    private static bool TryReadRawEntryLocked(
        Stream stream,
        object ioLock,
        Dictionary<string, GgpkFileEntry> files,
        string virtualPath,
        out byte[] data)
    {
        if (string.IsNullOrWhiteSpace(virtualPath))
        {
            data = [];
            return false;
        }

        string normalized = NormalizePath(virtualPath);
        if (!files.TryGetValue(normalized, out GgpkFileEntry? entry))
        {
            data = [];
            return false;
        }

        byte[] buffer = new byte[entry.DataLength];
        lock (ioLock)
        {
            stream.Position = entry.DataOffset;
            stream.ReadExactly(buffer);
        }

        data = buffer;
        return true;
    }

    /// <summary>Returns metadata for a raw <c>FILE</c> record in the GGPK tree, or <see langword="null"/> if absent.</summary>
    public GgpkFileEntry? TryGetRawEntry(string virtualPath)
    {
        if (string.IsNullOrWhiteSpace(virtualPath))
        {
            return null;
        }

        string normalized = NormalizePath(virtualPath);
        return _files.TryGetValue(normalized, out GgpkFileEntry? entry) ? entry : null;
    }

    /// <summary>Reads a raw <c>FILE</c> record directly from the GGPK tree (bypassing <c>Bundles2</c>).</summary>
    public bool TryReadRawFile(string virtualPath, out byte[] data)
    {
        GgpkFileEntry? entry = TryGetRawEntry(virtualPath);
        if (entry is null)
        {
            data = [];
            return false;
        }

        byte[] buffer = new byte[entry.DataLength];
        lock (_ioLock)
        {
            _stream.Position = entry.DataOffset;
            _stream.ReadExactly(buffer);
        }

        data = buffer;
        return true;
    }

    /// <summary>Reads a raw <c>FILE</c> record directly from the GGPK tree or throws <see cref="FileNotFoundException"/>.</summary>
    public byte[] ReadRawFile(string virtualPath)
    {
        if (!TryReadRawFile(virtualPath, out byte[] data))
        {
            throw new FileNotFoundException($"Raw GGPK file '{virtualPath}' not found.", virtualPath);
        }

        return data;
    }

    /// <inheritdoc/>
    public bool FileExists(string virtualPath)
    {
        if (string.IsNullOrWhiteSpace(virtualPath))
        {
            return false;
        }

        string normalized = NormalizePath(virtualPath);
        if (_files.ContainsKey(normalized))
        {
            return true;
        }

        return _embeddedBundles?.FileExists(normalized) ?? false;
    }

    /// <inheritdoc/>
    public bool TryReadFile(string virtualPath, out byte[] data)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        string normalized = NormalizePath(virtualPath);

        if (_files.ContainsKey(normalized))
        {
            return TryReadRawFile(normalized, out data);
        }

        if (_embeddedBundles is not null && _embeddedBundles.TryReadFile(normalized, out data))
        {
            return true;
        }

        data = [];
        return false;
    }

    /// <inheritdoc/>
    public byte[] ReadFile(string virtualPath)
    {
        if (!TryReadFile(virtualPath, out byte[] data))
        {
            throw new FileNotFoundException($"File '{virtualPath}' not found in GGPK archive.", virtualPath);
        }

        return data;
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> ListPaths(string? prefix = null)
    {
        string normalizedPrefix = string.IsNullOrWhiteSpace(prefix)
            ? string.Empty
            : NormalizePath(prefix);

        if (_embeddedBundles is null)
        {
            return FilterPrefix(_sortedRawPaths, normalizedPrefix);
        }

        var combined = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string p in _sortedRawPaths)
        {
            if (normalizedPrefix.Length == 0 || p.StartsWith(normalizedPrefix, StringComparison.OrdinalIgnoreCase))
            {
                combined.Add(p);
            }
        }

        foreach (string p in _embeddedBundles.ListPaths(normalizedPrefix))
        {
            combined.Add(p);
        }

        return [.. combined];
    }

    /// <summary>Lists only the raw <c>FILE</c> records directly stored in the GGPK <c>PDIR</c>/<c>FILE</c> tree.</summary>
    public IReadOnlyList<string> ListRawPaths(string? prefix = null)
    {
        string normalizedPrefix = string.IsNullOrWhiteSpace(prefix)
            ? string.Empty
            : NormalizePath(prefix);
        return FilterPrefix(_sortedRawPaths, normalizedPrefix);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _embeddedBundles?.Dispose();
        if (_ownsStream)
        {
            _stream.Dispose();
        }
    }

    private static List<string> FilterPrefix(List<string> sortedPaths, string normalizedPrefix)
    {
        if (normalizedPrefix.Length == 0)
        {
            return sortedPaths;
        }

        var results = new List<string>();
        foreach (string path in sortedPaths)
        {
            if (path.StartsWith(normalizedPrefix, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(path);
            }
        }

        return results;
    }

    private static void TraversePdir(
        Stream stream,
        long pdirOffset,
        string parentPath,
        Dictionary<string, GgpkFileEntry> files,
        HashSet<long> visitedOffsets,
        ref int dirCount)
    {
        var stack = new Stack<(long Offset, string ParentPath)>();
        stack.Push((pdirOffset, parentPath));

        Span<byte> headerBuf = stackalloc byte[48];
        Span<byte> entryBuf = stackalloc byte[12];
        Span<byte> fileHeadBuf = stackalloc byte[44];
        Span<byte> probe = stackalloc byte[8];

        while (stack.Count > 0)
        {
            var (offset, curParent) = stack.Pop();
            if (offset + 48 > stream.Length)
            {
                throw new InvalidDataException($"Truncated PDIR record at offset 0x{offset:X}.");
            }

            stream.Position = offset;
            stream.ReadExactly(headerBuf);

            uint recLen = BinaryPrimitives.ReadUInt32LittleEndian(headerBuf[..4]);
            uint tag = BinaryPrimitives.ReadUInt32LittleEndian(headerBuf.Slice(4, 4));
            if (tag != TagPdir)
            {
                throw new InvalidDataException($"Expected 'PDIR' tag at offset 0x{offset:X}, got 0x{tag:X8}.");
            }

            uint rawNameLen = BinaryPrimitives.ReadUInt32LittleEndian(headerBuf.Slice(8, 4));
            uint rawEntryCount = BinaryPrimitives.ReadUInt32LittleEndian(headerBuf.Slice(12, 4));
            // bytes 16..48 = 32-byte SHA-256 digest

            // Validate name & entry table bounds BEFORE allocating any buffers.
            long pdirNameBytes = (long)rawNameLen * 2L;
            long pdirEntryBytes = (long)rawEntryCount * 12L;
            long entriesEnd = offset + 48L + pdirNameBytes + pdirEntryBytes;
            if (recLen < 48u || pdirNameBytes > recLen - 48L || entriesEnd > offset + recLen || entriesEnd > stream.Length)
            {
                throw new InvalidDataException($"PDIR at 0x{offset:X} declares out-of-bounds nameLen ({rawNameLen}) or entryCount ({rawEntryCount}) for record length {recLen}.");
            }

            int nameLen = checked((int)rawNameLen);
            int entryCount = checked((int)rawEntryCount);

            string dirName = ReadUtf16NullTerminated(stream, nameLen);
            string fullDirPath = string.IsNullOrEmpty(dirName)
                ? curParent
                : (string.IsNullOrEmpty(curParent) ? dirName : $"{curParent}/{dirName}");

            dirCount++;

            long[] childOffsets = new long[entryCount];
            for (int i = 0; i < entryCount; i++)
            {
                stream.ReadExactly(entryBuf);
                // entryBuf[0..4] = MurmurHash2-32 name hash
                childOffsets[i] = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(entryBuf.Slice(4, 8)));
            }

            for (int i = 0; i < childOffsets.Length; i++)
            {
                long childOff = childOffsets[i];
                if (childOff <= 0 || childOff + 8 > stream.Length || !visitedOffsets.Add(childOff))
                {
                    continue;
                }

                stream.Position = childOff;
                stream.ReadExactly(probe);
                uint childLen = BinaryPrimitives.ReadUInt32LittleEndian(probe[..4]);
                uint childTag = BinaryPrimitives.ReadUInt32LittleEndian(probe.Slice(4, 4));

                if (childTag == TagPdir)
                {
                    stack.Push((childOff, fullDirPath));
                }
                else if (childTag == TagFile)
                {
                    if (childOff + 44 > stream.Length || childOff + childLen > stream.Length)
                    {
                        throw new InvalidDataException($"Truncated FILE record at offset 0x{childOff:X}.");
                    }

                    stream.Position = childOff;
                    stream.ReadExactly(fileHeadBuf);
                    uint rawFileNameLen = BinaryPrimitives.ReadUInt32LittleEndian(fileHeadBuf.Slice(8, 4));
                    long headerSize = 44L + ((long)rawFileNameLen * 2L);
                    if (childLen < 44u || headerSize > childLen)
                    {
                        throw new InvalidDataException($"FILE record at 0x{childOff:X} header size ({headerSize}) exceeds record length ({childLen}).");
                    }

                    int fileNameLen = checked((int)rawFileNameLen);
                    byte[] sha256 = fileHeadBuf.Slice(12, 32).ToArray();
                    string fileName = ReadUtf16NullTerminated(stream, fileNameLen);

                    long dataOffset = childOff + headerSize;
                    int dataLength = checked((int)(childLen - headerSize));
                    string fullFilePath = string.IsNullOrEmpty(fullDirPath) ? fileName : $"{fullDirPath}/{fileName}";
                    string normalized = NormalizePath(fullFilePath);

                    files[normalized] = new GgpkFileEntry(normalized, dataOffset, dataLength, sha256);
                }
                else if (childTag == TagFree)
                {
                    // Skip FREE records cleanly.
                }
            }
        }
    }

    private static string ReadUtf16NullTerminated(Stream stream, int codeUnits)
    {
        if (codeUnits <= 0)
        {
            return string.Empty;
        }

        byte[] raw = new byte[checked(codeUnits * 2)];
        stream.ReadExactly(raw);
        int charLen = codeUnits;
        while (charLen > 0 && raw[(charLen - 1) * 2] == 0 && raw[((charLen - 1) * 2) + 1] == 0)
        {
            charLen--;
        }

        return Encoding.Unicode.GetString(raw, 0, charLen * 2);
    }

    private static string NormalizePath(string path) =>
        path.Replace('\\', '/').Trim().TrimStart('/');
}
