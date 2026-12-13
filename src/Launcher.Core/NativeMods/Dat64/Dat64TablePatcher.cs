using System.Buffers.Binary;
using System.Text;

namespace LocalExile.Client.AssetPipeline.Dat64;

/// <summary>
/// Non-destructive <c>.datc64</c> patcher: preserves every existing row and variable-section offset byte-for-byte
/// while appending brand-new rows, UTF-16LE strings (with PoE's 4-byte double-NUL terminator), and typed arrays.
/// </summary>
public sealed class Dat64TablePatcher
{
    private readonly int _originalRowCount;
    private readonly int _rowStride;
    private readonly List<byte> _fixedRows;
    private readonly List<byte> _variableSection;
    private int _rowCount;
    private ulong? _cachedEmptyStringOffset;

    public int RowCount => _rowCount;
    public int RowStride => _rowStride;
    public int OriginalRowCount => _originalRowCount;

    public Dat64TablePatcher(Dat64Table source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.RowStride <= 0)
        {
            throw new InvalidOperationException("Cannot append rows to a .datc64 table with RowStride == 0.");
        }

        _originalRowCount = source.RowCount;
        _rowCount = source.RowCount;
        _rowStride = source.RowStride;

        _fixedRows = new List<byte>(source.FixedRows.Length + (_rowStride * 4));
        _fixedRows.AddRange(source.FixedRows.Span);

        _variableSection = new List<byte>(source.VariableSection.Length + 1024);
        _variableSection.AddRange(source.VariableSection.Span);
    }

    /// <summary>
    /// Creates a mutable byte buffer initialized from an existing row so unknown/default columns stay valid.
    /// </summary>
    public byte[] CloneRow(int templateRowIndex)
    {
        if ((uint)templateRowIndex >= (uint)_rowCount)
        {
            throw new ArgumentOutOfRangeException(nameof(templateRowIndex), $"Template row {templateRowIndex} out of range (RowCount={_rowCount}).");
        }

        byte[] copy = new byte[_rowStride];
        _fixedRows.CopyTo(templateRowIndex * _rowStride, copy, 0, _rowStride);
        return copy;
    }

    /// <summary>
    /// Creates a mutable byte buffer initialized from an existing row AND deep-copies every schema-known
    /// variable-section slice (<c>foreignrow[]</c>, <c>row[]</c>, <c>string[]</c>, <c>i32[]</c>, <c>enumrow[]</c>,
    /// <c>f32[]</c>, <c>string</c>, and opaque <c>array</c>) into freshly allocated offsets so PoE 3.29's in-place
    /// loader resolution can NEVER alias across two rows.
    /// </summary>
    public byte[] CloneRowDeep(int templateRowIndex, Dat64TableSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (schema.RowStride != _rowStride)
        {
            throw new InvalidOperationException(
                $"Schema stride {schema.RowStride} for '{schema.Name}' does not match table stride {_rowStride}.");
        }

        byte[] copy = CloneRow(templateRowIndex);

        foreach (Dat64ColumnSchema col in schema.VariableSectionColumns)
        {
            if (col.IsOpaqueArray)
            {
                SetEmptyArrayHeader(copy, col.Offset);
            }
            else if (col.IsArray && col.IsInterval)
            {
                // Deep-copy 2-element interval array (each item is 2 * ElementSize bytes).
                if (col.Type == Dat64ColumnType.String)
                {
                    string[] rawStrings = ReadStringArrayFromRow(GetFixedRowSpan(templateRowIndex), col.Offset, multiplier: 2);
                    SetStringIntervalArray(copy, col.Offset, rawStrings);
                }
                else
                {
                    (ulong count, byte[] rawBytes) = ReadRawArrayFromRow(GetFixedRowSpan(templateRowIndex), col.Offset, col.ElementSize * 2);
                    SetRawArray(copy, col.Offset, rawBytes, count);
                }
            }
            else if (col.IsArray)
            {
                switch (col.Type)
                {
                    case Dat64ColumnType.ForeignRow:
                        SetForeignRowArray(copy, col.Offset, ReadForeignRowArray(templateRowIndex, col.Offset));
                        break;
                    case Dat64ColumnType.Row:
                        SetRowArray(copy, col.Offset, ReadRowArray(templateRowIndex, col.Offset));
                        break;
                    case Dat64ColumnType.String:
                        SetStringArray(copy, col.Offset, ReadStringArray(templateRowIndex, col.Offset));
                        break;
                    case Dat64ColumnType.Bool:
                        SetBoolArray(copy, col.Offset, ReadBoolArray(templateRowIndex, col.Offset));
                        break;
                    case Dat64ColumnType.I8:
                        SetSByteArray(copy, col.Offset, ReadSByteArray(templateRowIndex, col.Offset));
                        break;
                    case Dat64ColumnType.U8:
                        SetByteArray(copy, col.Offset, ReadByteArray(templateRowIndex, col.Offset));
                        break;
                    case Dat64ColumnType.I16:
                        SetInt16Array(copy, col.Offset, ReadInt16Array(templateRowIndex, col.Offset));
                        break;
                    case Dat64ColumnType.U16:
                        SetUInt16Array(copy, col.Offset, ReadUInt16Array(templateRowIndex, col.Offset));
                        break;
                    case Dat64ColumnType.I32:
                        SetInt32Array(copy, col.Offset, ReadInt32Array(templateRowIndex, col.Offset));
                        break;
                    case Dat64ColumnType.U32:
                        SetUInt32Array(copy, col.Offset, ReadUInt32Array(templateRowIndex, col.Offset));
                        break;
                    case Dat64ColumnType.I64:
                        SetInt64Array(copy, col.Offset, ReadInt64Array(templateRowIndex, col.Offset));
                        break;
                    case Dat64ColumnType.U64:
                        SetUInt64Array(copy, col.Offset, ReadUInt64Array(templateRowIndex, col.Offset));
                        break;
                    case Dat64ColumnType.EnumRow:
                        SetEnumRowArray(copy, col.Offset, ReadEnumRowArray(templateRowIndex, col.Offset));
                        break;
                    case Dat64ColumnType.F32:
                        SetSingleArray(copy, col.Offset, ReadSingleArray(templateRowIndex, col.Offset));
                        break;
                    case Dat64ColumnType.F64:
                        SetDoubleArray(copy, col.Offset, ReadDoubleArray(templateRowIndex, col.Offset));
                        break;
                    default:
                        SetEmptyArrayHeader(copy, col.Offset);
                        break;
                }
            }
            else if (col.Type == Dat64ColumnType.String)
            {
                string val = ReadString(templateRowIndex, col.Offset);
                SetStringFresh(copy, col.Offset, val);
                if (col.IsInterval)
                {
                    string val2 = ReadString(templateRowIndex, col.Offset + col.ElementSize);
                    SetStringFresh(copy, col.Offset + col.ElementSize, val2);
                }
            }
        }

        return copy;
    }

    public string ReadStringAtOffset(ulong varOffset)
    {
        if (varOffset > (ulong)_variableSection.Count)
        {
            throw new InvalidDataException($"String variable offset {varOffset} exceeds variable section length {_variableSection.Count}.");
        }

        ReadOnlySpan<byte> varSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_variableSection);
        int start = (int)varOffset;
        int end = start;
        while (end + 2 <= varSpan.Length)
        {
            if (BinaryPrimitives.ReadUInt16LittleEndian(varSpan.Slice(end, 2)) == 0)
            {
                break;
            }

            end += 2;
        }

        return Encoding.Unicode.GetString(varSpan.Slice(start, end - start));
    }

    public string ReadString(int rowIndex, int columnOffset)
    {
        ReadOnlySpan<byte> row = GetFixedRowSpan(rowIndex);
        return ReadStringAtOffset(BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset, 8)));
    }

    private ReadOnlySpan<byte> GetFixedRowSpan(int rowIndex)
    {
        if ((uint)rowIndex >= (uint)_rowCount)
        {
            throw new ArgumentOutOfRangeException(nameof(rowIndex), $"Row index {rowIndex} out of range (RowCount={_rowCount}).");
        }

        return System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_fixedRows).Slice(rowIndex * _rowStride, _rowStride);
    }

    public ulong[] ReadForeignRowArray(int rowIndex, int columnOffset) =>
        ReadForeignRowArrayFromRow(GetFixedRowSpan(rowIndex), columnOffset);

    public ulong[] ReadForeignRowArrayFromRow(ReadOnlySpan<byte> row, int columnOffset)
    {
        ulong count = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset, 8));
        ulong varOffset = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset + 8, 8));
        if (count == 0) return [];

        ReadOnlySpan<byte> varSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_variableSection);
        int n = checked((int)count);
        int start = checked((int)varOffset);
        ulong[] result = new ulong[n];
        for (int i = 0; i < n; i++)
        {
            result[i] = BinaryPrimitives.ReadUInt64LittleEndian(varSpan.Slice(start + (i * 16), 8));
        }

        return result;
    }

    public ulong[] ReadRowArray(int rowIndex, int columnOffset) =>
        ReadRowArrayFromRow(GetFixedRowSpan(rowIndex), columnOffset);

    public ulong[] ReadRowArrayFromRow(ReadOnlySpan<byte> row, int columnOffset)
    {
        ulong count = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset, 8));
        ulong varOffset = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset + 8, 8));
        if (count == 0) return [];

        ReadOnlySpan<byte> varSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_variableSection);
        int n = checked((int)count);
        int start = checked((int)varOffset);
        ulong[] result = new ulong[n];
        for (int i = 0; i < n; i++)
        {
            result[i] = BinaryPrimitives.ReadUInt64LittleEndian(varSpan.Slice(start + (i * 8), 8));
        }

        return result;
    }

    public string[] ReadStringArray(int rowIndex, int columnOffset) =>
        ReadStringArrayFromRow(GetFixedRowSpan(rowIndex), columnOffset);

    public string[] ReadStringArrayFromRow(ReadOnlySpan<byte> row, int columnOffset, int multiplier = 1)
    {
        ulong count = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset, 8));
        ulong varOffset = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset + 8, 8));
        if (count == 0) return [];

        ReadOnlySpan<byte> varSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_variableSection);
        int n = checked((int)count * multiplier);
        int start = checked((int)varOffset);
        ulong[] offsets = new ulong[n];
        for (int i = 0; i < n; i++)
        {
            offsets[i] = BinaryPrimitives.ReadUInt64LittleEndian(varSpan.Slice(start + (i * 8), 8));
        }

        string[] result = new string[n];
        for (int i = 0; i < n; i++)
        {
            result[i] = ReadStringAtOffset(offsets[i]);
        }

        return result;
    }

    public bool[] ReadBoolArray(int rowIndex, int columnOffset) =>
        ReadBoolArrayFromRow(GetFixedRowSpan(rowIndex), columnOffset);

    public bool[] ReadBoolArrayFromRow(ReadOnlySpan<byte> row, int columnOffset)
    {
        ulong count = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset, 8));
        ulong varOffset = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset + 8, 8));
        if (count == 0) return [];

        ReadOnlySpan<byte> varSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_variableSection);
        int n = checked((int)count);
        int start = checked((int)varOffset);
        bool[] result = new bool[n];
        for (int i = 0; i < n; i++)
        {
            result[i] = varSpan[start + i] != 0;
        }

        return result;
    }

    public sbyte[] ReadSByteArray(int rowIndex, int columnOffset) =>
        ReadSByteArrayFromRow(GetFixedRowSpan(rowIndex), columnOffset);

    public sbyte[] ReadSByteArrayFromRow(ReadOnlySpan<byte> row, int columnOffset)
    {
        ulong count = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset, 8));
        ulong varOffset = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset + 8, 8));
        if (count == 0) return [];

        ReadOnlySpan<byte> varSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_variableSection);
        int n = checked((int)count);
        int start = checked((int)varOffset);
        sbyte[] result = new sbyte[n];
        for (int i = 0; i < n; i++)
        {
            result[i] = unchecked((sbyte)varSpan[start + i]);
        }

        return result;
    }

    public byte[] ReadByteArray(int rowIndex, int columnOffset) =>
        ReadByteArrayFromRow(GetFixedRowSpan(rowIndex), columnOffset);

    public byte[] ReadByteArrayFromRow(ReadOnlySpan<byte> row, int columnOffset)
    {
        ulong count = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset, 8));
        ulong varOffset = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset + 8, 8));
        if (count == 0) return [];

        ReadOnlySpan<byte> varSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_variableSection);
        int n = checked((int)count);
        int start = checked((int)varOffset);
        return varSpan.Slice(start, n).ToArray();
    }

    public short[] ReadInt16Array(int rowIndex, int columnOffset) =>
        ReadInt16ArrayFromRow(GetFixedRowSpan(rowIndex), columnOffset);

    public short[] ReadInt16ArrayFromRow(ReadOnlySpan<byte> row, int columnOffset)
    {
        ulong count = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset, 8));
        ulong varOffset = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset + 8, 8));
        if (count == 0) return [];

        ReadOnlySpan<byte> varSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_variableSection);
        int n = checked((int)count);
        int start = checked((int)varOffset);
        short[] result = new short[n];
        for (int i = 0; i < n; i++)
        {
            result[i] = BinaryPrimitives.ReadInt16LittleEndian(varSpan.Slice(start + (i * 2), 2));
        }

        return result;
    }

    public ushort[] ReadUInt16Array(int rowIndex, int columnOffset) =>
        ReadUInt16ArrayFromRow(GetFixedRowSpan(rowIndex), columnOffset);

    public ushort[] ReadUInt16ArrayFromRow(ReadOnlySpan<byte> row, int columnOffset)
    {
        ulong count = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset, 8));
        ulong varOffset = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset + 8, 8));
        if (count == 0) return [];

        ReadOnlySpan<byte> varSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_variableSection);
        int n = checked((int)count);
        int start = checked((int)varOffset);
        ushort[] result = new ushort[n];
        for (int i = 0; i < n; i++)
        {
            result[i] = BinaryPrimitives.ReadUInt16LittleEndian(varSpan.Slice(start + (i * 2), 2));
        }

        return result;
    }

    public int[] ReadInt32Array(int rowIndex, int columnOffset) =>
        ReadInt32ArrayFromRow(GetFixedRowSpan(rowIndex), columnOffset);

    public int[] ReadInt32ArrayFromRow(ReadOnlySpan<byte> row, int columnOffset)
    {
        ulong count = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset, 8));
        ulong varOffset = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset + 8, 8));
        if (count == 0) return [];

        ReadOnlySpan<byte> varSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_variableSection);
        int n = checked((int)count);
        int start = checked((int)varOffset);
        int[] result = new int[n];
        for (int i = 0; i < n; i++)
        {
            result[i] = BinaryPrimitives.ReadInt32LittleEndian(varSpan.Slice(start + (i * 4), 4));
        }

        return result;
    }

    public uint[] ReadUInt32Array(int rowIndex, int columnOffset) =>
        ReadUInt32ArrayFromRow(GetFixedRowSpan(rowIndex), columnOffset);

    public uint[] ReadUInt32ArrayFromRow(ReadOnlySpan<byte> row, int columnOffset)
    {
        ulong count = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset, 8));
        ulong varOffset = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset + 8, 8));
        if (count == 0) return [];

        ReadOnlySpan<byte> varSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_variableSection);
        int n = checked((int)count);
        int start = checked((int)varOffset);
        uint[] result = new uint[n];
        for (int i = 0; i < n; i++)
        {
            result[i] = BinaryPrimitives.ReadUInt32LittleEndian(varSpan.Slice(start + (i * 4), 4));
        }

        return result;
    }

    public long[] ReadInt64Array(int rowIndex, int columnOffset) =>
        ReadInt64ArrayFromRow(GetFixedRowSpan(rowIndex), columnOffset);

    public long[] ReadInt64ArrayFromRow(ReadOnlySpan<byte> row, int columnOffset)
    {
        ulong count = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset, 8));
        ulong varOffset = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset + 8, 8));
        if (count == 0) return [];

        ReadOnlySpan<byte> varSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_variableSection);
        int n = checked((int)count);
        int start = checked((int)varOffset);
        long[] result = new long[n];
        for (int i = 0; i < n; i++)
        {
            result[i] = BinaryPrimitives.ReadInt64LittleEndian(varSpan.Slice(start + (i * 8), 8));
        }

        return result;
    }

    public ulong[] ReadUInt64Array(int rowIndex, int columnOffset) =>
        ReadUInt64ArrayFromRow(GetFixedRowSpan(rowIndex), columnOffset);

    public ulong[] ReadUInt64ArrayFromRow(ReadOnlySpan<byte> row, int columnOffset)
    {
        ulong count = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset, 8));
        ulong varOffset = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset + 8, 8));
        if (count == 0) return [];

        ReadOnlySpan<byte> varSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_variableSection);
        int n = checked((int)count);
        int start = checked((int)varOffset);
        ulong[] result = new ulong[n];
        for (int i = 0; i < n; i++)
        {
            result[i] = BinaryPrimitives.ReadUInt64LittleEndian(varSpan.Slice(start + (i * 8), 8));
        }

        return result;
    }

    public uint[] ReadEnumRowArray(int rowIndex, int columnOffset) =>
        ReadEnumRowArrayFromRow(GetFixedRowSpan(rowIndex), columnOffset);

    public uint[] ReadEnumRowArrayFromRow(ReadOnlySpan<byte> row, int columnOffset)
    {
        ulong count = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset, 8));
        ulong varOffset = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset + 8, 8));
        if (count == 0) return [];

        ReadOnlySpan<byte> varSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_variableSection);
        int n = checked((int)count);
        int start = checked((int)varOffset);
        uint[] result = new uint[n];
        for (int i = 0; i < n; i++)
        {
            result[i] = BinaryPrimitives.ReadUInt32LittleEndian(varSpan.Slice(start + (i * 4), 4));
        }

        return result;
    }

    public float[] ReadSingleArray(int rowIndex, int columnOffset) =>
        ReadSingleArrayFromRow(GetFixedRowSpan(rowIndex), columnOffset);

    public float[] ReadSingleArrayFromRow(ReadOnlySpan<byte> row, int columnOffset)
    {
        ulong count = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset, 8));
        ulong varOffset = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset + 8, 8));
        if (count == 0) return [];

        ReadOnlySpan<byte> varSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_variableSection);
        int n = checked((int)count);
        int start = checked((int)varOffset);
        float[] result = new float[n];
        for (int i = 0; i < n; i++)
        {
            result[i] = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(varSpan.Slice(start + (i * 4), 4)));
        }

        return result;
    }

    public double[] ReadDoubleArray(int rowIndex, int columnOffset) =>
        ReadDoubleArrayFromRow(GetFixedRowSpan(rowIndex), columnOffset);

    public double[] ReadDoubleArrayFromRow(ReadOnlySpan<byte> row, int columnOffset)
    {
        ulong count = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset, 8));
        ulong varOffset = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset + 8, 8));
        if (count == 0) return [];

        ReadOnlySpan<byte> varSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_variableSection);
        int n = checked((int)count);
        int start = checked((int)varOffset);
        double[] result = new double[n];
        for (int i = 0; i < n; i++)
        {
            result[i] = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(varSpan.Slice(start + (i * 8), 8)));
        }

        return result;
    }

    public (ulong Count, byte[] RawBytes) ReadRawArrayFromRow(ReadOnlySpan<byte> row, int columnOffset, int itemByteSize)
    {
        ulong count = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset, 8));
        ulong varOffset = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(columnOffset + 8, 8));
        if (count == 0) return (0UL, []);

        ReadOnlySpan<byte> varSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_variableSection);
        int totalBytes = checked((int)count * itemByteSize);
        int start = checked((int)varOffset);
        return (count, varSpan.Slice(start, totalBytes).ToArray());
    }

    /// <summary>
    /// Creates a blank schema-initialized row with null row/foreignrow/enumrow sentinels, fresh empty strings,
    /// and fresh empty array headers so no column references invalid or aliased variable-section memory.
    /// </summary>
    public byte[] CreateBlankRow(Dat64TableSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (schema.RowStride != _rowStride)
        {
            throw new InvalidOperationException(
                $"Schema stride {schema.RowStride} for '{schema.Name}' does not match table stride {_rowStride}.");
        }

        byte[] row = new byte[_rowStride];
        foreach (Dat64ColumnSchema col in schema.Columns)
        {
            if (col.IsArray || col.IsOpaqueArray)
            {
                SetEmptyArrayHeader(row, col.Offset);
                continue;
            }

            int slots = col.IsInterval ? 2 : 1;
            for (int s = 0; s < slots; s++)
            {
                int slotOff = col.Offset + (s * col.ElementSize);
                switch (col.Type)
                {
                    case Dat64ColumnType.String:
                        SetStringFresh(row, slotOff, string.Empty);
                        break;
                    case Dat64ColumnType.ForeignRow:
                        WriteForeignRow(row, slotOff, null);
                        break;
                    case Dat64ColumnType.Row:
                        WriteRow(row, slotOff, null);
                        break;
                    case Dat64ColumnType.EnumRow:
                        WriteEnumRow(row, slotOff, null);
                        break;
                }
            }
        }

        return row;
    }

    /// <summary>
    /// Overwrites an existing row's fixed bytes in place (used for safe <c>modify</c> operations).
    /// </summary>
    public void UpdateRow(int rowIndex, ReadOnlySpan<byte> rowBytes)
    {
        if ((uint)rowIndex >= (uint)_rowCount)
        {
            throw new ArgumentOutOfRangeException(nameof(rowIndex), $"Row index {rowIndex} out of range (RowCount={_rowCount}).");
        }

        if (rowBytes.Length != _rowStride)
        {
            throw new ArgumentException($"Row length {rowBytes.Length} does not match table RowStride {_rowStride}.", nameof(rowBytes));
        }

        int baseOffset = rowIndex * _rowStride;
        for (int i = 0; i < _rowStride; i++)
        {
            _fixedRows[baseOffset + i] = rowBytes[i];
        }
    }

    /// <summary>
    /// Appends a UTF-16LE string terminated by 4 zero bytes (<c>0x0000 0x0000</c>), matching real 3.29.3d <c>.datc64</c> tables.
    /// Returns its byte offset relative to the start of the variable-data sentinel.
    /// </summary>
    public ulong AppendString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        if (value.Length == 0 && _cachedEmptyStringOffset.HasValue)
        {
            return _cachedEmptyStringOffset.Value;
        }

        ulong offset = AppendStringFresh(value);

        if (value.Length == 0)
        {
            _cachedEmptyStringOffset = offset;
        }

        return offset;
    }

    /// <summary>
    /// Always appends a brand-new UTF-16LE string terminated by 4 zero bytes at a fresh variable-section offset
    /// without reusing any cached offset.
    /// </summary>
    public ulong AppendStringFresh(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        // Align string offsets to 2 bytes for clean UTF-16LE reads.
        if ((_variableSection.Count & 1) != 0)
        {
            _variableSection.Add(0);
        }

        ulong offset = (ulong)_variableSection.Count;
        if (value.Length > 0)
        {
            _variableSection.AddRange(Encoding.Unicode.GetBytes(value));
        }

        // PoE .datc64 strings are terminated by 4 zero bytes (double UTF-16LE NUL).
        _variableSection.Add(0);
        _variableSection.Add(0);
        _variableSection.Add(0);
        _variableSection.Add(0);

        return offset;
    }

    /// <summary>Appends a <c>bool[]</c> array (1 byte per element) to the variable section.</summary>
    public (ulong Count, ulong Offset) AppendBoolArray(ReadOnlySpan<bool> values)
    {
        if (values.IsEmpty)
        {
            return (0UL, (ulong)_variableSection.Count);
        }

        ulong offset = (ulong)_variableSection.Count;
        foreach (bool v in values)
        {
            _variableSection.Add(v ? (byte)1 : (byte)0);
        }

        return ((ulong)values.Length, offset);
    }

    /// <summary>Appends an <c>i8[]</c> array (1 byte per element) to the variable section.</summary>
    public (ulong Count, ulong Offset) AppendSByteArray(ReadOnlySpan<sbyte> values)
    {
        if (values.IsEmpty)
        {
            return (0UL, (ulong)_variableSection.Count);
        }

        ulong offset = (ulong)_variableSection.Count;
        foreach (sbyte v in values)
        {
            _variableSection.Add(unchecked((byte)v));
        }

        return ((ulong)values.Length, offset);
    }

    /// <summary>Appends a <c>u8[]</c> array (1 byte per element) to the variable section.</summary>
    public (ulong Count, ulong Offset) AppendByteArray(ReadOnlySpan<byte> values)
    {
        if (values.IsEmpty)
        {
            return (0UL, (ulong)_variableSection.Count);
        }

        ulong offset = (ulong)_variableSection.Count;
        _variableSection.AddRange(values);
        return ((ulong)values.Length, offset);
    }

    /// <summary>Appends a little-endian <c>i16[]</c> array to the variable section.</summary>
    public (ulong Count, ulong Offset) AppendInt16Array(ReadOnlySpan<short> values)
    {
        if (values.IsEmpty)
        {
            return (0UL, (ulong)_variableSection.Count);
        }

        ulong offset = (ulong)_variableSection.Count;
        Span<byte> buf = stackalloc byte[2];
        foreach (short v in values)
        {
            BinaryPrimitives.WriteInt16LittleEndian(buf, v);
            _variableSection.AddRange(buf);
        }

        return ((ulong)values.Length, offset);
    }

    /// <summary>Appends a little-endian <c>u16[]</c> array to the variable section.</summary>
    public (ulong Count, ulong Offset) AppendUInt16Array(ReadOnlySpan<ushort> values)
    {
        if (values.IsEmpty)
        {
            return (0UL, (ulong)_variableSection.Count);
        }

        ulong offset = (ulong)_variableSection.Count;
        Span<byte> buf = stackalloc byte[2];
        foreach (ushort v in values)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(buf, v);
            _variableSection.AddRange(buf);
        }

        return ((ulong)values.Length, offset);
    }

    /// <summary>
    /// Appends a little-endian <c>i32[]</c> array to the variable section and returns <c>(count, offset)</c>.
    /// </summary>
    public (ulong Count, ulong Offset) AppendInt32Array(ReadOnlySpan<int> values)
    {
        if (values.IsEmpty)
        {
            return (0UL, (ulong)_variableSection.Count);
        }

        ulong offset = (ulong)_variableSection.Count;
        Span<byte> buf = stackalloc byte[4];
        foreach (int v in values)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buf, v);
            _variableSection.AddRange(buf);
        }

        return ((ulong)values.Length, offset);
    }

    /// <summary>Appends a little-endian <c>u32[]</c> array to the variable section.</summary>
    public (ulong Count, ulong Offset) AppendUInt32Array(ReadOnlySpan<uint> values)
    {
        if (values.IsEmpty)
        {
            return (0UL, (ulong)_variableSection.Count);
        }

        ulong offset = (ulong)_variableSection.Count;
        Span<byte> buf = stackalloc byte[4];
        foreach (uint v in values)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf, v);
            _variableSection.AddRange(buf);
        }

        return ((ulong)values.Length, offset);
    }

    /// <summary>Appends a little-endian <c>i64[]</c> array to the variable section.</summary>
    public (ulong Count, ulong Offset) AppendInt64Array(ReadOnlySpan<long> values)
    {
        if (values.IsEmpty)
        {
            return (0UL, (ulong)_variableSection.Count);
        }

        ulong offset = (ulong)_variableSection.Count;
        Span<byte> buf = stackalloc byte[8];
        foreach (long v in values)
        {
            BinaryPrimitives.WriteInt64LittleEndian(buf, v);
            _variableSection.AddRange(buf);
        }

        return ((ulong)values.Length, offset);
    }

    /// <summary>Appends a little-endian <c>u64[]</c> array to the variable section.</summary>
    public (ulong Count, ulong Offset) AppendUInt64Array(ReadOnlySpan<ulong> values)
    {
        if (values.IsEmpty)
        {
            return (0UL, (ulong)_variableSection.Count);
        }

        ulong offset = (ulong)_variableSection.Count;
        Span<byte> buf = stackalloc byte[8];
        foreach (ulong v in values)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(buf, v);
            _variableSection.AddRange(buf);
        }

        return ((ulong)values.Length, offset);
    }

    /// <summary>Appends a little-endian <c>f64[]</c> array to the variable section.</summary>
    public (ulong Count, ulong Offset) AppendDoubleArray(ReadOnlySpan<double> values)
    {
        if (values.IsEmpty)
        {
            return (0UL, (ulong)_variableSection.Count);
        }

        ulong offset = (ulong)_variableSection.Count;
        Span<byte> buf = stackalloc byte[8];
        foreach (double v in values)
        {
            BinaryPrimitives.WriteInt64LittleEndian(buf, BitConverter.DoubleToInt64Bits(v));
            _variableSection.AddRange(buf);
        }

        return ((ulong)values.Length, offset);
    }

    /// <summary>Appends raw array bytes for an explicit logical element count (e.g. 2-element interval arrays).</summary>
    public (ulong Count, ulong Offset) AppendRawArray(ReadOnlySpan<byte> rawBytes, ulong elementCount)
    {
        if (elementCount == 0 || rawBytes.IsEmpty)
        {
            return (0UL, (ulong)_variableSection.Count);
        }

        ulong offset = (ulong)_variableSection.Count;
        _variableSection.AddRange(rawBytes);
        return (elementCount, offset);
    }

    /// <summary>
    /// Appends a <c>foreignrow[]</c> array (16 bytes per entry: <c>(rowIndex, 0)</c>) to the variable section.
    /// </summary>
    public (ulong Count, ulong Offset) AppendForeignRowArray(ReadOnlySpan<ulong> targetRowIndices)
    {
        if (targetRowIndices.IsEmpty)
        {
            return (0UL, (ulong)_variableSection.Count);
        }

        ulong offset = (ulong)_variableSection.Count;
        Span<byte> buf = stackalloc byte[16];
        foreach (ulong idx in targetRowIndices)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(buf[..8], idx);
            BinaryPrimitives.WriteUInt64LittleEndian(buf[8..16], idx == Dat64Table.NullForeignRow ? Dat64Table.NullForeignRow : 0UL);
            _variableSection.AddRange(buf);
        }

        return ((ulong)targetRowIndices.Length, offset);
    }

    public (ulong Count, ulong Offset) AppendRowArray(ReadOnlySpan<ulong> targetRowIndices)
    {
        if (targetRowIndices.IsEmpty)
        {
            return (0UL, (ulong)_variableSection.Count);
        }

        ulong offset = (ulong)_variableSection.Count;
        Span<byte> buf = stackalloc byte[8];
        foreach (ulong idx in targetRowIndices)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(buf, idx);
            _variableSection.AddRange(buf);
        }

        return ((ulong)targetRowIndices.Length, offset);
    }

    public (ulong Count, ulong Offset) AppendEnumRowArray(ReadOnlySpan<uint> values)
    {
        if (values.IsEmpty)
        {
            return (0UL, (ulong)_variableSection.Count);
        }

        ulong offset = (ulong)_variableSection.Count;
        Span<byte> buf = stackalloc byte[4];
        foreach (uint v in values)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf, v);
            _variableSection.AddRange(buf);
        }

        return ((ulong)values.Length, offset);
    }

    public (ulong Count, ulong Offset) AppendSingleArray(ReadOnlySpan<float> values)
    {
        if (values.IsEmpty)
        {
            return (0UL, (ulong)_variableSection.Count);
        }

        ulong offset = (ulong)_variableSection.Count;
        Span<byte> buf = stackalloc byte[4];
        foreach (float v in values)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buf, BitConverter.SingleToInt32Bits(v));
            _variableSection.AddRange(buf);
        }

        return ((ulong)values.Length, offset);
    }

    public (ulong Count, ulong Offset) AppendStringArray(IReadOnlyList<string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count == 0)
        {
            return (0UL, (ulong)_variableSection.Count);
        }

        ulong[] offsets = new ulong[values.Count];
        for (int i = 0; i < values.Count; i++)
        {
            offsets[i] = AppendStringFresh(values[i] ?? string.Empty);
        }

        ulong arrayOffset = (ulong)_variableSection.Count;
        Span<byte> buf = stackalloc byte[8];
        foreach (ulong off in offsets)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(buf, off);
            _variableSection.AddRange(buf);
        }

        return ((ulong)values.Count, arrayOffset);
    }

    /// <summary>
    /// Appends a complete fixed-size row and returns its new 0-based row index.
    /// </summary>
    public int AppendRow(ReadOnlySpan<byte> rowBytes)
    {
        if (rowBytes.Length != _rowStride)
        {
            throw new ArgumentException($"Row length {rowBytes.Length} does not match table RowStride {_rowStride}.", nameof(rowBytes));
        }

        int newIndex = _rowCount;
        _fixedRows.AddRange(rowBytes);
        _rowCount++;
        return newIndex;
    }

    public void SetString(Span<byte> row, int columnOffset, string value)
    {
        ulong offset = AppendString(value);
        BinaryPrimitives.WriteUInt64LittleEndian(row.Slice(columnOffset, 8), offset);
    }

    public void SetStringFresh(Span<byte> row, int columnOffset, string value)
    {
        ulong offset = AppendStringFresh(value);
        BinaryPrimitives.WriteUInt64LittleEndian(row.Slice(columnOffset, 8), offset);
    }

    public void SetBoolArray(Span<byte> row, int columnOffset, ReadOnlySpan<bool> values)
    {
        var (count, offset) = AppendBoolArray(values);
        WriteArrayHeader(row, columnOffset, count, offset);
    }

    public void SetSByteArray(Span<byte> row, int columnOffset, ReadOnlySpan<sbyte> values)
    {
        var (count, offset) = AppendSByteArray(values);
        WriteArrayHeader(row, columnOffset, count, offset);
    }

    public void SetByteArray(Span<byte> row, int columnOffset, ReadOnlySpan<byte> values)
    {
        var (count, offset) = AppendByteArray(values);
        WriteArrayHeader(row, columnOffset, count, offset);
    }

    public void SetInt16Array(Span<byte> row, int columnOffset, ReadOnlySpan<short> values)
    {
        var (count, offset) = AppendInt16Array(values);
        WriteArrayHeader(row, columnOffset, count, offset);
    }

    public void SetUInt16Array(Span<byte> row, int columnOffset, ReadOnlySpan<ushort> values)
    {
        var (count, offset) = AppendUInt16Array(values);
        WriteArrayHeader(row, columnOffset, count, offset);
    }

    public void SetInt32Array(Span<byte> row, int columnOffset, ReadOnlySpan<int> values)
    {
        var (count, offset) = AppendInt32Array(values);
        WriteArrayHeader(row, columnOffset, count, offset);
    }

    public void SetUInt32Array(Span<byte> row, int columnOffset, ReadOnlySpan<uint> values)
    {
        var (count, offset) = AppendUInt32Array(values);
        WriteArrayHeader(row, columnOffset, count, offset);
    }

    public void SetInt64Array(Span<byte> row, int columnOffset, ReadOnlySpan<long> values)
    {
        var (count, offset) = AppendInt64Array(values);
        WriteArrayHeader(row, columnOffset, count, offset);
    }

    public void SetUInt64Array(Span<byte> row, int columnOffset, ReadOnlySpan<ulong> values)
    {
        var (count, offset) = AppendUInt64Array(values);
        WriteArrayHeader(row, columnOffset, count, offset);
    }

    public void SetDoubleArray(Span<byte> row, int columnOffset, ReadOnlySpan<double> values)
    {
        var (count, offset) = AppendDoubleArray(values);
        WriteArrayHeader(row, columnOffset, count, offset);
    }

    public void SetRawArray(Span<byte> row, int columnOffset, ReadOnlySpan<byte> rawBytes, ulong elementCount)
    {
        var (count, offset) = AppendRawArray(rawBytes, elementCount);
        WriteArrayHeader(row, columnOffset, count, offset);
    }

    public void SetStringIntervalArray(Span<byte> row, int columnOffset, IReadOnlyList<string> flatPairs)
    {
        ArgumentNullException.ThrowIfNull(flatPairs);
        if ((flatPairs.Count & 1) != 0)
        {
            throw new ArgumentException("String interval array must contain an even number of elements (min/max pairs).", nameof(flatPairs));
        }

        if (flatPairs.Count == 0)
        {
            SetEmptyArrayHeader(row, columnOffset);
            return;
        }

        ulong[] offsets = new ulong[flatPairs.Count];
        for (int i = 0; i < flatPairs.Count; i++)
        {
            offsets[i] = AppendStringFresh(flatPairs[i] ?? string.Empty);
        }

        ulong arrayOffset = (ulong)_variableSection.Count;
        Span<byte> buf = stackalloc byte[8];
        foreach (ulong off in offsets)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(buf, off);
            _variableSection.AddRange(buf);
        }

        WriteArrayHeader(row, columnOffset, (ulong)(flatPairs.Count / 2), arrayOffset);
    }

    public void SetEnumRowArray(Span<byte> row, int columnOffset, ReadOnlySpan<uint> values)
    {
        var (count, offset) = AppendEnumRowArray(values);
        WriteArrayHeader(row, columnOffset, count, offset);
    }

    public void SetSingleArray(Span<byte> row, int columnOffset, ReadOnlySpan<float> values)
    {
        var (count, offset) = AppendSingleArray(values);
        WriteArrayHeader(row, columnOffset, count, offset);
    }

    public void SetForeignRowArray(Span<byte> row, int columnOffset, ReadOnlySpan<ulong> rowIndices)
    {
        var (count, offset) = AppendForeignRowArray(rowIndices);
        WriteArrayHeader(row, columnOffset, count, offset);
    }

    public void SetRowArray(Span<byte> row, int columnOffset, ReadOnlySpan<ulong> rowIndices)
    {
        var (count, offset) = AppendRowArray(rowIndices);
        WriteArrayHeader(row, columnOffset, count, offset);
    }

    public void SetStringArray(Span<byte> row, int columnOffset, IReadOnlyList<string> values)
    {
        var (count, offset) = AppendStringArray(values);
        WriteArrayHeader(row, columnOffset, count, offset);
    }

    public void SetEmptyArrayHeader(Span<byte> row, int columnOffset) =>
        WriteArrayHeader(row, columnOffset, 0UL, (ulong)_variableSection.Count);

    public static void WriteBool(Span<byte> row, int columnOffset, bool value) =>
        row[columnOffset] = value ? (byte)1 : (byte)0;

    public static void WriteSByte(Span<byte> row, int columnOffset, sbyte value) =>
        row[columnOffset] = unchecked((byte)value);

    public static void WriteByte(Span<byte> row, int columnOffset, byte value) =>
        row[columnOffset] = value;

    public static void WriteInt16(Span<byte> row, int columnOffset, short value) =>
        BinaryPrimitives.WriteInt16LittleEndian(row.Slice(columnOffset, 2), value);

    public static void WriteUInt16(Span<byte> row, int columnOffset, ushort value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(row.Slice(columnOffset, 2), value);

    public static void WriteInt32(Span<byte> row, int columnOffset, int value) =>
        BinaryPrimitives.WriteInt32LittleEndian(row.Slice(columnOffset, 4), value);

    public static void WriteUInt32(Span<byte> row, int columnOffset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(row.Slice(columnOffset, 4), value);

    public static void WriteInt64(Span<byte> row, int columnOffset, long value) =>
        BinaryPrimitives.WriteInt64LittleEndian(row.Slice(columnOffset, 8), value);

    public static void WriteSingle(Span<byte> row, int columnOffset, float value) =>
        BinaryPrimitives.WriteInt32LittleEndian(row.Slice(columnOffset, 4), BitConverter.SingleToInt32Bits(value));

    public static void WriteDouble(Span<byte> row, int columnOffset, double value) =>
        BinaryPrimitives.WriteInt64LittleEndian(row.Slice(columnOffset, 8), BitConverter.DoubleToInt64Bits(value));

    public static void WriteUInt64(Span<byte> row, int columnOffset, ulong value) =>
        BinaryPrimitives.WriteUInt64LittleEndian(row.Slice(columnOffset, 8), value);

    public static void WriteRow(Span<byte> row, int columnOffset, ulong? targetRowIndex) =>
        BinaryPrimitives.WriteUInt64LittleEndian(row.Slice(columnOffset, 8), targetRowIndex ?? Dat64Table.NullForeignRow);

    public static void WriteEnumRow(Span<byte> row, int columnOffset, uint? enumValue) =>
        BinaryPrimitives.WriteUInt32LittleEndian(row.Slice(columnOffset, 4), enumValue ?? Dat64Table.NullEnumRow);

    public static void WriteForeignRow(Span<byte> row, int columnOffset, ulong? targetRowIndex)
    {
        ulong first = targetRowIndex ?? Dat64Table.NullForeignRow;
        ulong second = targetRowIndex.HasValue ? 0UL : Dat64Table.NullForeignRow;
        BinaryPrimitives.WriteUInt64LittleEndian(row.Slice(columnOffset, 8), first);
        BinaryPrimitives.WriteUInt64LittleEndian(row.Slice(columnOffset + 8, 8), second);
    }

    public static void WriteArrayHeader(Span<byte> row, int columnOffset, ulong count, ulong varOffset)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(row.Slice(columnOffset, 8), count);
        BinaryPrimitives.WriteUInt64LittleEndian(row.Slice(columnOffset + 8, 8), varOffset);
    }

    /// <summary>
    /// Finalizes the patched table and performs a full binary round-trip verification.
    /// </summary>
    public Dat64Table BuildAndVerify()
    {
        var candidate = new Dat64Table(_rowCount, _rowStride, _fixedRows.ToArray(), _variableSection.ToArray());
        byte[] serialized = candidate.Serialize();
        Dat64Table roundTripped = Dat64Table.Parse(serialized);

        if (roundTripped.RowCount != _rowCount || roundTripped.RowStride != _rowStride)
        {
            throw new InvalidOperationException(
                $"Dat64 round-trip mismatch: expected ({_rowCount} rows, stride {_rowStride}), got ({roundTripped.RowCount} rows, stride {roundTripped.RowStride}).");
        }

        if (!roundTripped.FixedRows.Span.SequenceEqual(candidate.FixedRows.Span) ||
            !roundTripped.VariableSection.Span.SequenceEqual(candidate.VariableSection.Span))
        {
            throw new InvalidOperationException("Dat64 round-trip byte comparison failed.");
        }

        return roundTripped;
    }
}
