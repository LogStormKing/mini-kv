using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;

namespace MiniKv;

/// <summary>
/// A file that only grows. After an 8-byte file header it contains records:
/// <code>checksum of the next 8 bytes (4) | payload length (4) | checksum of the payload (4) | payload</code>
/// The first checksum protects the length. Without it, a damaged length would look like an interrupted write.
/// </summary>
internal sealed class LogFile : IDisposable
{
    private const int HeaderSize = 12;
    private static ReadOnlySpan<byte> FileHeader => "MINIKV\0\x01"u8;

    private readonly SafeFileHandle _file;

    private LogFile(SafeFileHandle file) => _file = file;

    public delegate void RecordHandler(ReadOnlySpan<byte> payload, long payloadStart);

    public long Length { get; private set; }

    /// <summary>Bytes of an interrupted write that were removed when the file was opened.</summary>
    public long DiscardedBytes { get; private set; }

    /// <summary>Opens or creates a log and passes every record in it to <paramref name="onRecord"/>.</summary>
    public static LogFile Open(string path, RecordHandler onRecord)
    {
        var log = new LogFile(File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read));
        try
        {
            log.Recover(onRecord);
            return log;
        }
        catch
        {
            log.Dispose();
            throw;
        }
    }

    /// <summary>Adds a record and returns where its payload starts. It is only safe after <see cref="Flush"/>.</summary>
    public long Append(ReadOnlySpan<byte> payload)
    {
        // One write with everything is faster than two, and the header needs little space.
        var record = GC.AllocateUninitializedArray<byte>(HeaderSize + payload.Length);
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(4), payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(8), Crc32C.Compute(payload));
        BinaryPrimitives.WriteUInt32LittleEndian(record, Crc32C.Compute(record.AsSpan(4, 8)));
        payload.CopyTo(record.AsSpan(HeaderSize));

        RandomAccess.Write(_file, record, Length);
        var start = Length + HeaderSize;
        Length += record.Length;
        return start;
    }

    /// <summary>
    /// Waits until the data is on the disk. Without this, it would only be in the memory of the
    /// operating system, which survives a crash of the program but not a power cut.
    /// </summary>
    public void Flush() => RandomAccess.FlushToDisk(_file);

    public void Read(Span<byte> buffer, long position)
    {
        while (buffer.Length > 0)
        {
            var count = RandomAccess.Read(_file, buffer, position);
            if (count == 0) throw new CorruptDataException("The file is shorter than expected.");
            buffer = buffer[count..];
            position += count;
        }
    }

    public void Dispose() => _file.Dispose();

    private void Recover(RecordHandler onRecord)
    {
        Length = RandomAccess.GetLength(_file);
        if (!HasFileHeader())
        {
            RandomAccess.SetLength(_file, 0);
            RandomAccess.Write(_file, FileHeader, 0);
            Flush();
            Length = FileHeader.Length;
            return;
        }

        long position = FileHeader.Length;
        while (position < Length)
        {
            if (TryReadRecord(position) is { } payload)
            {
                onRecord(payload, position + HeaderSize);
                position += HeaderSize + payload.Length;
                continue;
            }

            // Every write is flushed before the next one starts, so an interrupted write can only be the last thing in
            // the file. A good record behind this one means that saved data was damaged. Deleting it would hide that.
            if (HasRecordAfter(position))
            {
                throw new CorruptDataException($"The data is damaged at byte {position}, but there is more data after it.");
            }
            DiscardedBytes = Length - position;
            RandomAccess.SetLength(_file, position);
            Flush();
            Length = position;
        }
    }

    /// <summary>Returns false for a new file, or one whose creation was interrupted.</summary>
    private bool HasFileHeader()
    {
        Span<byte> start = stackalloc byte[(int)Math.Min(Length, FileHeader.Length)];
        Read(start, 0);
        if (start.SequenceEqual(FileHeader)) return true;
        var interrupted = Length <= FileHeader.Length && (FileHeader.StartsWith(start) || !start.ContainsAnyExcept((byte)0));
        return interrupted ? false : throw new CorruptDataException("This is not a mini-kv file.");
    }

    private byte[]? TryReadRecord(long position)
    {
        if (Length - position < HeaderSize) return null;
        Span<byte> header = stackalloc byte[HeaderSize];
        Read(header, position);
        if (!IsHeader(header, position, out var length)) return null;

        var payload = GC.AllocateUninitializedArray<byte>(length);
        Read(payload, position + HeaderSize);
        return Crc32C.Compute(payload) == BinaryPrimitives.ReadUInt32LittleEndian(header[8..]) ? payload : null;
    }

    private bool IsHeader(ReadOnlySpan<byte> header, long position, out int length)
    {
        length = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
        return length is > 0 and <= Batch.MaxBytes
            && length <= Length - position - HeaderSize
            && Crc32C.Compute(header.Slice(4, 8)) == BinaryPrimitives.ReadUInt32LittleEndian(header);
    }

    private bool HasRecordAfter(long position)
    {
        var buffer = new byte[64 * 1024];
        for (var start = position + 1; Length - start >= HeaderSize; start += buffer.Length - HeaderSize + 1)
        {
            var window = buffer.AsSpan(0, (int)Math.Min(buffer.Length, Length - start));
            Read(window, start);
            for (var offset = 0; offset + HeaderSize <= window.Length; offset++)
            {
                if (IsHeader(window.Slice(offset, HeaderSize), start + offset, out _) && TryReadRecord(start + offset) is not null)
                {
                    return true;
                }
            }
        }
        return false;
    }
}
