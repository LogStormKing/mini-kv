using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace MiniKv;

/// <summary>Changes that are saved together: after a crash, either all of them are there or none.</summary>
public sealed class Batch
{
    public const int MaxKeyBytes = 1024;
    public const int MaxValueBytes = 16 * 1024 * 1024;
    internal const int MaxBytes = 64 * 1024 * 1024;

    // Fails for text that is not valid Unicode. The default would silently replace it, and keys could collide.
    private static readonly UTF8Encoding Utf8 = new(false, throwOnInvalidBytes: true);

    private readonly ArrayBufferWriter<byte> _payload = new();

    internal ReadOnlySpan<byte> Payload => _payload.WrittenSpan;

    public Batch Set(string key, ReadOnlySpan<byte> value)
    {
        if (value.Length > MaxValueBytes) throw new ArgumentException($"A value can have {MaxValueBytes} bytes.", nameof(value));
        WriteKey(Operation.Set, key, sizeof(int) + value.Length);
        WriteLength(value.Length);
        _payload.Write(value);
        return this;
    }

    public Batch Delete(string key)
    {
        WriteKey(Operation.Delete, key, 0);
        return this;
    }

    internal void Clear() => _payload.ResetWrittenCount();

    private void WriteKey(Operation operation, string key, int bytesAfterKey)
    {
        var length = Utf8.GetByteCount(key);
        if (length is 0 or > MaxKeyBytes) throw new ArgumentException($"A key needs 1 to {MaxKeyBytes} bytes.", nameof(key));
        // Checked before anything is written, so that a refused change leaves the batch as it was.
        if ((long)_payload.WrittenCount + 1 + sizeof(int) + length + bytesAfterKey > MaxBytes)
        {
            throw new InvalidOperationException($"A batch can have {MaxBytes} bytes.");
        }
        _payload.Write([(byte)operation]);
        WriteLength(length);
        Utf8.GetBytes(key, _payload);
    }

    private void WriteLength(int length)
    {
        BinaryPrimitives.WriteInt32LittleEndian(_payload.GetSpan(sizeof(int)), length);
        _payload.Advance(sizeof(int));
    }

    internal enum Operation : byte
    {
        Set = 1,
        Delete = 2,
    }

    /// <summary>One change inside a payload. The value is given by its place, not copied.</summary>
    internal readonly record struct Change(Operation Operation, string Key, int ValueStart, int ValueLength);

    /// <summary>Reads a payload that this class has written.</summary>
    internal static List<Change> Read(ReadOnlySpan<byte> payload)
    {
        var changes = new List<Change>();
        var position = 0;
        try
        {
            while (position < payload.Length)
            {
                var operation = (Operation)payload[position++];
                var keyLength = BinaryPrimitives.ReadInt32LittleEndian(payload[position..]);
                position += sizeof(int);
                var key = Utf8.GetString(payload.Slice(position, keyLength));
                position += keyLength;
                switch (operation)
                {
                    case Operation.Set:
                        var valueLength = BinaryPrimitives.ReadInt32LittleEndian(payload[position..]);
                        position += sizeof(int);
                        changes.Add(new(operation, key, position, payload.Slice(position, valueLength).Length));
                        position += valueLength;
                        break;
                    case Operation.Delete:
                        changes.Add(new(operation, key, 0, 0));
                        break;
                    default:
                        throw new CorruptDataException($"Unknown operation {(byte)operation}.");
                }
            }
        }
        catch (ArgumentException error)
        {
            // Slices outside of the payload or invalid text, although the checksum was right.
            throw new CorruptDataException($"A record cannot be read: {error.Message}");
        }
        return changes;
    }
}
