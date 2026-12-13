using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalExile.Client.Waypoint;

/// <summary>
/// Block encoding mode used inside <c>NMB1</c> mod bundles.
/// </summary>
public enum BundleCompressionMode
{
    /// <summary>Uncompressed Oodle-compatible stored blocks (<c>0xCC 0x06</c>).</summary>
    Stored = 0,
    /// <summary>RFC 1951 raw Deflate compressed blocks (<c>0xCC 0x07</c>).</summary>
    Deflate = 1,
    /// <summary>RFC 7932 Brotli compressed blocks (<c>0xCC 0x08</c>).</summary>
    Brotli = 2,
}

/// <summary>Metadata for a single file stored inside a NativeMods prototype bundle.</summary>
public sealed record BundleFileEntry(
    [property: JsonPropertyName("virtualPath")] string VirtualPath,
    [property: JsonPropertyName("offset")] long Offset,
    [property: JsonPropertyName("uncompressedSize")] int UncompressedSize,
    [property: JsonPropertyName("storedSize")] int StoredSize,
    [property: JsonPropertyName("blockCount")] int BlockCount,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("encoding")] string Encoding);

/// <summary>Companion <c>manifest.json</c> written beside <c>&lt;id&gt;-&lt;hash&gt;.bundle.bin</c>.</summary>
public sealed record ModBundleManifest(
    [property: JsonPropertyName("formatVersion")] int FormatVersion,
    [property: JsonPropertyName("modId")] string ModId,
    [property: JsonPropertyName("modVersion")] string ModVersion,
    [property: JsonPropertyName("bundleFile")] string BundleFile,
    [property: JsonPropertyName("bundleSha256")] string BundleSha256,
    [property: JsonPropertyName("blockSize")] int BlockSize,
    [property: JsonPropertyName("files")] IReadOnlyList<BundleFileEntry> Files,
    [property: JsonPropertyName("compression")] string Compression = "stored");

/// <summary>Result of packing a mod's <c>client/</c> directory into a deterministic bundle.</summary>
public sealed record PackedBundleResult(
    string BundlePath,
    string ManifestPath,
    ModBundleManifest Manifest);

/// <summary>Result of verifying a packed bundle against its companion <c>manifest.json</c>.</summary>
public sealed record BundleVerificationResult(
    bool IsValid,
    IReadOnlyList<string> Errors);

/// <summary>
/// Packs a mod's <c>client/</c> payload directory into a deterministic <c>&lt;id&gt;-&lt;hash&gt;.bundle.bin</c>
/// using Oodle-compatible uncompressed stored blocks (<c>0xCC 0x06</c> per 0x40000-byte chunk, as verified in
/// <c>10-verification.md</c> §2) plus a companion <c>manifest.json</c> with SHA-256 verification.
/// </summary>
public static class ModBundlePacker
{
    public const int FormatVersion = 1;
    public const int StoredBlockSize = 0x40000; // 256 KiB, matching PoE bundle granule size
    public static readonly byte[] Magic = "NMB1"u8.ToArray();
    private static readonly byte[] OodleStoredBlockHeader = [0xCC, 0x06];
    private static readonly byte[] DeflateBlockHeader = [0xCC, 0x07];
    private static readonly byte[] BrotliBlockHeader = [0xCC, 0x08];

    private static readonly Encoding Utf16LeNoBom = new UnicodeEncoding(bigEndian: false, byteOrderMark: false);

    private static readonly HashSet<string> ClientTextBomExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ui", ".ot", ".otc", ".ao", ".aoc", ".it", ".itc", ".act", ".epk", ".ddt", ".pet", ".trl", ".txt", ".xml"
    };

    private static readonly HashSet<string> ClientTextNoBomExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".sm", ".mat", ".amd"
    };

    /// <summary>
    /// Normalized virtual paths whose extension normally uses UTF-16LE BOM (e.g. <c>.txt</c>)
    /// but which Path of Exile 3.29 requires to be emitted without a BOM.
    /// </summary>
    private static readonly HashSet<string> ClientTextNoBomPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "art/uiimages1.txt"
    };

    /// <summary>
    /// Encodes a UTF-8 or UTF-16 text file to Path of Exile 3.29's expected BOM text format:
    /// UTF-16LE with BOM (<c>FF FE</c>) and CRLF line endings (matching <c>spikes/encode-overlay.py</c>).
    /// </summary>
    public static byte[] EncodeClientText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string stripped = text.TrimStart('\uFEFF');
        string crlf = stripped.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);
        byte[] payload = Encoding.Unicode.GetBytes(crlf);
        byte[] result = new byte[2 + payload.Length];
        result[0] = 0xFF;
        result[1] = 0xFE;
        payload.CopyTo(result, 2);
        return result;
    }

    /// <summary>
    /// Encodes a UTF-8 or UTF-16 text file to Path of Exile 3.29's BOM-less text format (<c>.sm</c>, <c>.mat</c>, <c>.amd</c>):
    /// UTF-16LE without BOM and CRLF line endings.
    /// </summary>
    public static byte[] EncodeClientTextNoBom(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string stripped = text.TrimStart('\uFEFF');
        string crlf = stripped.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);
        return Utf16LeNoBom.GetBytes(crlf);
    }

    /// <summary>Encodes text according to <paramref name="virtualPath"/> (UTF-16LE BOM, UTF-16LE no-BOM, or UTF-8).</summary>
    public static byte[] EncodeClientText(string text, string virtualPath)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(virtualPath);
        if (IsClientTextNoBomPath(virtualPath))
            return EncodeClientTextNoBom(text);
        string ext = Path.GetExtension(DualModPackageValidator.NormalizeVirtualPath(virtualPath));
        if (ClientTextBomExtensions.Contains(ext))
            return EncodeClientText(text);
        return Encoding.UTF8.GetBytes(text);
    }

    /// <summary>
    /// Returns true if <paramref name="virtualPath"/> must be encoded as BOM-less UTF-16LE CRLF
    /// (either by extension such as <c>.sm</c>/<c>.mat</c>/<c>.amd</c>, or by normalized path exception such as <c>art/uiimages1.txt</c>).
    /// </summary>
    public static bool IsClientTextNoBomPath(string virtualPath)
    {
        if (string.IsNullOrWhiteSpace(virtualPath))
            return false;

        string normalized = DualModPackageValidator.NormalizeVirtualPath(virtualPath);
        return ClientTextNoBomPaths.Contains(normalized)
            || ClientTextNoBomExtensions.Contains(Path.GetExtension(normalized));
    }

    public static bool IsClientTextNoBomExtension(string virtualPath) =>
        IsClientTextNoBomPath(virtualPath);

    public static bool IsClientTextExtension(string virtualPath)
    {
        if (string.IsNullOrWhiteSpace(virtualPath))
            return false;

        string normalized = DualModPackageValidator.NormalizeVirtualPath(virtualPath);
        if (ClientTextNoBomPaths.Contains(normalized))
            return true;

        string ext = Path.GetExtension(normalized);
        return ClientTextBomExtensions.Contains(ext) || ClientTextNoBomExtensions.Contains(ext);
    }

    /// <summary>
    /// Packs all files under <paramref name="sourceClientDir"/> into a deterministic
    /// <c>&lt;modId&gt;-&lt;shortHash&gt;.bundle.bin</c> and <c>manifest.json</c> in <paramref name="outputDir"/>.
    /// Supports Oodle-compatible stored blocks (<c>0xCC 0x06</c>), Deflate (<c>0xCC 0x07</c>), and Brotli (<c>0xCC 0x08</c>).
    /// </summary>
    public static PackedBundleResult Pack(
        string modId,
        string modVersion,
        string sourceClientDir,
        string outputDir,
        bool encodeTextAsUtf16Le = true,
        BundleCompressionMode compression = BundleCompressionMode.Stored)
    {
        if (!DualModManifest.IsValidId(modId))
            throw new ArgumentException($"Invalid mod id '{modId}'.", nameof(modId));
        if (!Directory.Exists(sourceClientDir))
            throw new DirectoryNotFoundException($"Source client directory not found: '{sourceClientDir}'.");

        Directory.CreateDirectory(outputDir);

        // Deterministic ordering by lower-case ordinal virtual path
        var sourceFiles = Directory.EnumerateFiles(sourceClientDir, "*", SearchOption.AllDirectories)
            .Select(fullPath => (
                FullPath: fullPath,
                VirtualPath: DualModPackageValidator.NormalizeVirtualPath(Path.GetRelativePath(sourceClientDir, fullPath)).ToLowerInvariant()))
            .OrderBy(item => item.VirtualPath, StringComparer.Ordinal)
            .ToList();

        foreach (var (_, vpath) in sourceFiles)
        {
            if (!DualModPackageValidator.IsSafeRelativeVirtualPath(vpath))
                throw new InvalidDataException($"Unsafe virtual path '{vpath}'.");
        }

        // Build bundle bytes in memory (bounded by Waypoint's 64 MB mod limit) for deterministic content hash naming
        using var bundleStream = new MemoryStream();
        WriteHeader(bundleStream, sourceFiles.Count);

        var entries = new List<BundleFileEntry>(sourceFiles.Count);
        foreach (var (fullPath, virtualPath) in sourceFiles)
        {
            byte[] payloadBytes;
            string encoding;
            if (encodeTextAsUtf16Le && IsClientTextExtension(virtualPath))
            {
                string text = DualModPackageValidator.ReadTextAutoEncoding(fullPath);
                bool noBom = IsClientTextNoBomExtension(virtualPath);
                payloadBytes = noBom ? EncodeClientTextNoBom(text) : EncodeClientText(text);
                encoding = noBom ? "utf-16le-nobom-crlf" : "utf-16le-bom-crlf";
            }
            else
            {
                payloadBytes = File.ReadAllBytes(fullPath);
                encoding = "binary";
            }

            string payloadSha = Convert.ToHexStringLower(SHA256.HashData(payloadBytes));
            long entryOffset = bundleStream.Position;
            int blockCount = WriteBlocks(bundleStream, payloadBytes, compression);
            int storedSize = checked((int)(bundleStream.Position - entryOffset));

            entries.Add(new BundleFileEntry(
                virtualPath,
                entryOffset,
                payloadBytes.Length,
                storedSize,
                blockCount,
                payloadSha,
                encoding));
        }

        byte[] bundleBytes = bundleStream.ToArray();
        string bundleSha256 = Convert.ToHexStringLower(SHA256.HashData(bundleBytes));
        string shortHash = bundleSha256[..12];
        string bundleFileName = $"{modId}-{shortHash}.bundle.bin";
        string bundlePath = Path.Combine(outputDir, bundleFileName);
        string manifestPath = Path.Combine(outputDir, "manifest.json");

        File.WriteAllBytes(bundlePath, bundleBytes);

        string compressionName = compression switch
        {
            BundleCompressionMode.Stored => "stored",
            BundleCompressionMode.Deflate => "deflate",
            BundleCompressionMode.Brotli => "brotli",
            _ => throw new ArgumentOutOfRangeException(nameof(compression)),
        };

        var manifest = new ModBundleManifest(
            FormatVersion,
            modId,
            modVersion,
            bundleFileName,
            bundleSha256,
            StoredBlockSize,
            entries,
            compressionName);

        File.WriteAllText(
            manifestPath,
            JsonSerializer.Serialize(manifest, DualModManifest.SerializerOptions),
            new UTF8Encoding(false));

        return new PackedBundleResult(bundlePath, manifestPath, manifest);
    }

    /// <summary>Loads a companion bundle <c>manifest.json</c>.</summary>
    public static ModBundleManifest LoadManifest(string manifestPath)
    {
        string json = File.ReadAllText(manifestPath);
        return JsonSerializer.Deserialize<ModBundleManifest>(json, DualModManifest.SerializerOptions)
            ?? throw new InvalidDataException("Bundle manifest is empty or invalid.");
    }

    /// <summary>
    /// Verifies the bundle binary header, overall SHA-256, and every entry's stored blocks and per-file SHA-256.
    /// </summary>
    public static BundleVerificationResult Verify(string bundlePath, string manifestPath)
    {
        var errors = new List<string>();
        if (!File.Exists(bundlePath))
        {
            errors.Add($"Bundle file not found: '{bundlePath}'.");
            return new(false, errors);
        }
        if (!File.Exists(manifestPath))
        {
            errors.Add($"Bundle manifest not found: '{manifestPath}'.");
            return new(false, errors);
        }

        ModBundleManifest manifest;
        try
        {
            manifest = LoadManifest(manifestPath);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
        {
            errors.Add($"Failed to parse bundle manifest: {ex.Message}");
            return new(false, errors);
        }

        if (manifest.FormatVersion != FormatVersion)
            errors.Add($"Unsupported bundle format version {manifest.FormatVersion}; expected {FormatVersion}.");

        byte[] bundleBytes = File.ReadAllBytes(bundlePath);
        string actualBundleSha = Convert.ToHexStringLower(SHA256.HashData(bundleBytes));
        if (!actualBundleSha.Equals(manifest.BundleSha256, StringComparison.OrdinalIgnoreCase))
            errors.Add($"Bundle SHA-256 mismatch: expected {manifest.BundleSha256}, actual {actualBundleSha}.");

        if (bundleBytes.Length < 16 || !bundleBytes.AsSpan(0, 4).SequenceEqual(Magic))
        {
            errors.Add("Invalid bundle magic header (expected 'NMB1').");
            return new(false, errors);
        }

        int headerVersion = BinaryPrimitives.ReadInt32LittleEndian(bundleBytes.AsSpan(4, 4));
        int headerEntryCount = BinaryPrimitives.ReadInt32LittleEndian(bundleBytes.AsSpan(8, 4));
        if (headerVersion != FormatVersion)
            errors.Add($"Header format version mismatch: {headerVersion}.");
        if (headerEntryCount != manifest.Files.Count)
            errors.Add($"Header file count ({headerEntryCount}) does not match manifest ({manifest.Files.Count}).");

        foreach (var entry in manifest.Files)
        {
            if (!DualModPackageValidator.IsSafeRelativeVirtualPath(entry.VirtualPath))
            {
                errors.Add($"Unsafe virtual path in manifest: '{entry.VirtualPath}'.");
                continue;
            }

            try
            {
                byte[] decoded = ReadEntryBytes(bundleBytes, entry);
                string actualEntrySha = Convert.ToHexStringLower(SHA256.HashData(decoded));
                if (!actualEntrySha.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                    errors.Add($"Entry '{entry.VirtualPath}' SHA-256 mismatch.");
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentOutOfRangeException)
            {
                errors.Add($"Entry '{entry.VirtualPath}' failed to decode: {ex.Message}");
            }
        }

        return new(errors.Count == 0, errors);
    }

    /// <summary>Reads a single virtual path directly from a packed bundle, verifying its SHA-256.</summary>
    public static byte[] ReadEntry(string bundlePath, string manifestPath, string virtualPath)
    {
        string normalized = DualModPackageValidator.NormalizeVirtualPath(virtualPath).ToLowerInvariant();
        var manifest = LoadManifest(manifestPath);
        var entry = manifest.Files.FirstOrDefault(f => f.VirtualPath.Equals(normalized, StringComparison.OrdinalIgnoreCase))
            ?? throw new FileNotFoundException($"Virtual path '{virtualPath}' not found in bundle '{manifest.BundleFile}'.");

        byte[] bundleBytes = File.ReadAllBytes(bundlePath);
        byte[] decoded = ReadEntryBytes(bundleBytes, entry);
        string actualSha = Convert.ToHexStringLower(SHA256.HashData(decoded));
        if (!actualSha.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Entry '{entry.VirtualPath}' failed SHA-256 verification.");

        return decoded;
    }

    /// <summary>
    /// Verifies and unpacks all files from a packed bundle into <paramref name="targetDir"/>.
    /// </summary>
    public static IReadOnlyList<string> Unpack(string bundlePath, string manifestPath, string targetDir)
    {
        var verification = Verify(bundlePath, manifestPath);
        if (!verification.IsValid)
            throw new InvalidDataException("Bundle verification failed: " + string.Join("; ", verification.Errors));

        var manifest = LoadManifest(manifestPath);
        byte[] bundleBytes = File.ReadAllBytes(bundlePath);
        Directory.CreateDirectory(targetDir);
        string fullRoot = Path.GetFullPath(targetDir);
        string rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;

        var extracted = new List<string>(manifest.Files.Count);
        foreach (var entry in manifest.Files)
        {
            string dest = Path.GetFullPath(Path.Combine(fullRoot, Path.Combine(entry.VirtualPath.Split('/'))));
            if (!dest.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Bundle entry '{entry.VirtualPath}' escapes target directory.");

            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            byte[] data = ReadEntryBytes(bundleBytes, entry);
            File.WriteAllBytes(dest, data);
            extracted.Add(dest);
        }

        return extracted;
    }

    private static void WriteHeader(Stream stream, int entryCount)
    {
        Span<byte> header = stackalloc byte[16];
        Magic.CopyTo(header[..4]);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..8], FormatVersion);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..12], entryCount);
        BinaryPrimitives.WriteInt32LittleEndian(header[12..16], StoredBlockSize);
        stream.Write(header);
    }

    /// <summary>
    /// Writes payload as 0x40000-byte chunks using stored (<c>0xCC 0x06</c>), Deflate (<c>0xCC 0x07</c>), or Brotli (<c>0xCC 0x08</c>) framing.
    /// Stored blocks use <c>[u32 rawLen][0xCC 0x06][raw...]</c>; compressed blocks use <c>[u32 compLen][0xCC 0x07|0x08][u32 rawLen][compressed...]</c>.
    /// </summary>
    private static int WriteBlocks(Stream stream, byte[] payload, BundleCompressionMode compression)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        if (payload.Length == 0)
        {
            BinaryPrimitives.WriteInt32LittleEndian(lenBuf, 0);
            stream.Write(lenBuf);
            stream.Write(OodleStoredBlockHeader);
            return 1;
        }

        int blocks = 0;
        int offset = 0;
        while (offset < payload.Length)
        {
            int chunkLen = Math.Min(StoredBlockSize, payload.Length - offset);
            if (compression == BundleCompressionMode.Stored)
            {
                BinaryPrimitives.WriteInt32LittleEndian(lenBuf, chunkLen);
                stream.Write(lenBuf);
                stream.Write(OodleStoredBlockHeader);
                stream.Write(payload, offset, chunkLen);
            }
            else
            {
                byte[] compressed = CompressChunk(payload.AsSpan(offset, chunkLen), compression);
                // Fall back to stored block if compression did not shrink the chunk.
                if (compressed.Length + 4 >= chunkLen)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(lenBuf, chunkLen);
                    stream.Write(lenBuf);
                    stream.Write(OodleStoredBlockHeader);
                    stream.Write(payload, offset, chunkLen);
                }
                else
                {
                    BinaryPrimitives.WriteInt32LittleEndian(lenBuf, compressed.Length);
                    stream.Write(lenBuf);
                    stream.Write(compression == BundleCompressionMode.Deflate ? DeflateBlockHeader : BrotliBlockHeader);
                    BinaryPrimitives.WriteInt32LittleEndian(lenBuf, chunkLen);
                    stream.Write(lenBuf);
                    stream.Write(compressed);
                }
            }

            offset += chunkLen;
            blocks++;
        }

        return blocks;
    }

    private static byte[] CompressChunk(ReadOnlySpan<byte> raw, BundleCompressionMode mode)
    {
        using var ms = new MemoryStream(raw.Length);
        if (mode == BundleCompressionMode.Deflate)
        {
            using var ds = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true);
            ds.Write(raw);
        }
        else if (mode == BundleCompressionMode.Brotli)
        {
            using var bs = new BrotliStream(ms, CompressionLevel.Optimal, leaveOpen: true);
            bs.Write(raw);
        }
        else
        {
            return raw.ToArray();
        }

        return ms.ToArray();
    }

    private static byte[] DecompressChunk(byte[] bundleBytes, int offset, int compLen, int expectedRawLen, byte markerSubType)
    {
        using var src = new MemoryStream(bundleBytes, offset, compLen, writable: false);
        using Stream decompressor = markerSubType switch
        {
            0x07 => new DeflateStream(src, CompressionMode.Decompress),
            0x08 => new BrotliStream(src, CompressionMode.Decompress),
            _ => throw new InvalidDataException($"Unsupported NMB1 compression block subtype 0x{markerSubType:X2}."),
        };

        byte[] dst = new byte[expectedRawLen];
        int totalRead = 0;
        while (totalRead < expectedRawLen)
        {
            int n = decompressor.Read(dst, totalRead, expectedRawLen - totalRead);
            if (n == 0)
            {
                break;
            }

            totalRead += n;
        }

        if (totalRead != expectedRawLen || decompressor.ReadByte() != -1)
        {
            throw new InvalidDataException(
                $"Compressed NMB1 block decompressed size mismatch (expected {expectedRawLen}, read {totalRead}).");
        }

        return dst;
    }

    private static byte[] ReadEntryBytes(byte[] bundleBytes, BundleFileEntry entry)
    {
        if (entry.Offset < 16 || entry.StoredSize < 0 || entry.Offset > bundleBytes.Length - entry.StoredSize)
            throw new InvalidDataException("Entry offset/size falls outside bundle bounds.");

        if (entry.BlockCount <= 0)
            throw new InvalidDataException($"Invalid NMB1 blockCount {entry.BlockCount}.");

        long maxAllowedUncompressed = (long)entry.BlockCount * StoredBlockSize;
        if (entry.UncompressedSize < 0 || entry.UncompressedSize > maxAllowedUncompressed)
            throw new InvalidDataException($"Invalid NMB1 uncompressedSize {entry.UncompressedSize} for {entry.BlockCount} block(s) (max {maxAllowedUncompressed}).");

        int initialCapacity = Math.Min(entry.UncompressedSize, Math.Max(entry.StoredSize, 65536));
        using var output = new MemoryStream(initialCapacity);
        long pos = entry.Offset;
        long end = entry.Offset + entry.StoredSize;
        int blocksRead = 0;

        while (pos < end)
        {
            if (pos + 6 > end)
                throw new InvalidDataException("Truncated NMB1 block header.");

            int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(bundleBytes.AsSpan((int)pos, 4));
            byte marker0 = bundleBytes[pos + 4];
            byte marker1 = bundleBytes[pos + 5];
            pos += 6;

            if (marker0 != 0xCC)
                throw new InvalidDataException($"Invalid NMB1 block marker 0x{marker0:X2} 0x{marker1:X2}.");

            if (marker1 == 0x06)
            {
                // Stored block: [u32 rawLen][0xCC 0x06][raw bytes]
                if (payloadLen < 0 || payloadLen > StoredBlockSize)
                    throw new InvalidDataException($"Invalid stored block length {payloadLen}.");
                if (payloadLen > end - pos)
                    throw new InvalidDataException("Truncated stored block payload.");

                output.Write(bundleBytes, (int)pos, payloadLen);
                pos += payloadLen;
            }
            else if (marker1 is 0x07 or 0x08)
            {
                // Compressed block: [u32 compLen][0xCC 0x07|0x08][u32 rawLen][compressed bytes]
                if (pos + 4 > end)
                    throw new InvalidDataException("Truncated compressed block raw-length header.");

                int rawLen = BinaryPrimitives.ReadInt32LittleEndian(bundleBytes.AsSpan((int)pos, 4));
                pos += 4;
                if (rawLen < 0 || rawLen > StoredBlockSize)
                    throw new InvalidDataException($"Invalid compressed block raw length {rawLen}.");
                if (payloadLen < 0 || payloadLen > end - pos)
                    throw new InvalidDataException("Truncated compressed block payload.");

                byte[] decompressed = DecompressChunk(bundleBytes, (int)pos, payloadLen, rawLen, marker1);
                output.Write(decompressed, 0, decompressed.Length);
                pos += payloadLen;
            }
            else
            {
                throw new InvalidDataException($"Invalid NMB1 block marker (expected 0xCC 0x06/0x07/0x08, got 0x{marker0:X2} 0x{marker1:X2}).");
            }

            if (output.Length > entry.UncompressedSize)
                throw new InvalidDataException($"NMB1 entry expanded beyond declared uncompressedSize ({entry.UncompressedSize}).");

            blocksRead++;
        }

        if (blocksRead == 0)
            throw new InvalidDataException("NMB1 entry contains no stored blocks.");

        if (blocksRead != entry.BlockCount)
            throw new InvalidDataException($"Block count mismatch: expected {entry.BlockCount}, read {blocksRead}.");

        byte[] result = output.ToArray();
        if (result.Length != entry.UncompressedSize)
            throw new InvalidDataException($"Uncompressed size mismatch: expected {entry.UncompressedSize}, got {result.Length}.");

        return result;
    }
}
