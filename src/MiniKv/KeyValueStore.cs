using System.Diagnostics.CodeAnalysis;

namespace MiniKv;

/// <summary>
/// Stores values under keys. Changes are added to the end of a file, and the memory only knows where the newest value
/// of each key is. When a method that changes something returns, the change is on the disk.
/// Can be used from several threads, but only by one process at a time.
/// </summary>
public sealed class KeyValueStore : IDisposable
{
    private const long MinBytesToCompact = 4 * 1024 * 1024;
    private const int CompactionBatchBytes = 1024 * 1024;

    private readonly record struct Location(long Start, int Length);

    private readonly Lock _lock = new();
    private readonly string _path;
    private readonly FileStream _processLock;
    private Dictionary<string, Location> _index = new(StringComparer.Ordinal);
    private LogFile _log;
    private long _compactAt = MinBytesToCompact;
    private bool _failed;
    private bool _disposed;

    private KeyValueStore(string path, FileStream processLock)
    {
        _path = path;
        _processLock = processLock;
        // An unfinished compaction. The log itself is still complete.
        File.Delete(CompactionPath);
        _log = LogFile.Open(path, (payload, start) => Apply(_index, payload, start));
        DurableFile.SyncFolder(Path.GetDirectoryName(path)!);
        DiscardedBytes = _log.DiscardedBytes;
        _compactAt = Math.Max(MinBytesToCompact, 2 * LiveBytes());
    }

    private string CompactionPath => _path + ".compact";

    /// <summary>Bytes of an interrupted write that were removed when the store was opened. Usually 0.</summary>
    public long DiscardedBytes { get; }

    public int Count
    {
        get { lock (_lock) return _index.Count; }
    }

    public long FileSize
    {
        get { lock (_lock) return _log.Length; }
    }

    /// <summary>Opens a store or creates a new one.</summary>
    /// <exception cref="CorruptDataException">Saved data was damaged later, for example by a failing disk.</exception>
    /// <exception cref="IOException">The file cannot be used, for example because another process has it open.</exception>
    public static KeyValueStore Open(string path)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // A separate file, because compaction replaces the log while the store stays locked.
        var processLock = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            return new KeyValueStore(path, processLock);
        }
        catch
        {
            processLock.Dispose();
            throw;
        }
    }

    public void Set(string key, ReadOnlySpan<byte> value) => Write(new Batch().Set(key, value));

    /// <summary>Returns false if there was no such key.</summary>
    public bool Delete(string key)
    {
        var batch = new Batch().Delete(key);
        lock (_lock)
        {
            if (!_index.ContainsKey(key)) return false;
            Write(batch);
            return true;
        }
    }

    public bool TryGet(string key, [NotNullWhen(true)] out byte[]? value)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            value = _index.TryGetValue(key, out var location) ? ReadValue(location) : null;
            return value is not null;
        }
    }

    /// <summary>All keys that start with <paramref name="prefix"/>, in order.</summary>
    public IReadOnlyList<string> Keys(string prefix = "")
    {
        lock (_lock)
        {
            return [.. _index.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal)];
        }
    }

    /// <summary>Saves all changes of a batch, or none of them.</summary>
    public void Write(Batch batch)
    {
        lock (_lock)
        {
            ThrowIfUnusable();
            if (batch.Payload.IsEmpty) return;
            try
            {
                var start = _log.Append(batch.Payload);
                _log.Flush();
                Apply(_index, batch.Payload, start);
            }
            catch
            {
                // Nobody knows how much is on the disk now. Opening the store again finds out.
                _failed = true;
                throw;
            }
            if (_log.Length >= _compactAt) CompactIfWorthwhile();
        }
    }

    /// <summary>Writes a new file without old values and replaces the log with it.</summary>
    public void Compact()
    {
        lock (_lock)
        {
            ThrowIfUnusable();
            var index = new Dictionary<string, Location>(_index.Count, StringComparer.Ordinal);
            try
            {
                using var compacted = LogFile.Open(CompactionPath, (_, _) => throw new IOException("The file should be new."));
                var batch = new Batch();
                foreach (var (key, location) in _index)
                {
                    batch.Set(key, ReadValue(location));
                    if (batch.Payload.Length >= CompactionBatchBytes) Save(batch);
                }
                if (!batch.Payload.IsEmpty) Save(batch);
                compacted.Flush();

                void Save(Batch full)
                {
                    Apply(index, full.Payload, compacted.Append(full.Payload));
                    full.Clear();
                }
            }
            catch
            {
                // The log was not touched, so the store can go on without compaction.
                File.Delete(CompactionPath);
                throw;
            }

            try
            {
                _log.Dispose();
                DurableFile.Replace(CompactionPath, _path);
                _log = LogFile.Open(_path, (_, _) => { });
                _index = index;
                _compactAt = Math.Max(MinBytesToCompact, 2 * _log.Length);
            }
            catch
            {
                _failed = true;
                throw;
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _log.Dispose();
            _processLock.Dispose();
        }
    }

    private void CompactIfWorthwhile()
    {
        var live = LiveBytes();
        if (_log.Length < 2 * live)
        {
            _compactAt = 2 * live;
            return;
        }
        try
        {
            Compact();
        }
        catch (IOException) when (!_failed)
        {
            // For example, the disk has no space for a second file. The change itself is saved, so try again later.
            _compactAt = 2 * _log.Length;
        }
    }

    private long LiveBytes() => _index.Sum(entry => (long)entry.Key.Length + entry.Value.Length + 9);

    private byte[] ReadValue(Location location)
    {
        var value = GC.AllocateUninitializedArray<byte>(location.Length);
        _log.Read(value, location.Start);
        return value;
    }

    private void ThrowIfUnusable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_failed) throw new InvalidOperationException("An earlier write failed. Open the store again.");
    }

    private static void Apply(Dictionary<string, Location> index, ReadOnlySpan<byte> payload, long payloadStart)
    {
        foreach (var change in Batch.Read(payload))
        {
            if (change.Operation == Batch.Operation.Set)
            {
                index[change.Key] = new Location(payloadStart + change.ValueStart, change.ValueLength);
            }
            else
            {
                index.Remove(change.Key);
            }
        }
    }
}
