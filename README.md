# mini-kv

[![CI](https://github.com/LogStormKing/mini-kv/actions/workflows/ci.yml/badge.svg)](https://github.com/LogStormKing/mini-kv/actions/workflows/ci.yml)

A small key-value database in C#, written to understand how databases keep data safe when a program or a computer stops
at the worst moment. It has no dependencies.

```csharp
using var store = KeyValueStore.Open("data.db");

store.Set("user:1", "Ada"u8);                       // on the disk when this returns
store.Write(new Batch()                             // all of these changes or none of them
    .Set("account:1", "50"u8)
    .Set("account:2", "150"u8)
    .Delete("transfer:7"));

if (store.TryGet("user:1", out var value)) { /* ... */ }
```

There is also a command line tool:

```sh
dotnet run --project src/MiniKv.Cli -- data.db set name Ada
dotnet run --project src/MiniKv.Cli -- data.db get name
```

## How it works

**Changes are only ever added to the end of one file.** Existing data is never overwritten, so an interrupted write
cannot damage it. The memory holds a dictionary from each key to the place of its newest value.

```
file:    | set a=1 | set b=2 | set a=3 | delete b |
memory:    a -> third record
```

**Every record has checksums.** Opening the file reads all records. What happens with a bad one depends on its place:

- *At the end of the file*, it is a write that was interrupted. It was never confirmed, so it is removed.
- *Before other good records*, saved data was damaged later. The store then refuses to open instead of quietly deleting
  data.

The length of a record has its own checksum. Otherwise, a damaged length would look like an interrupted write.

**Writes wait for the disk.** Operating systems first keep written data in memory. The store asks for a flush after every
write and only then reports success.

**Old values are cleaned up.** When more than half of a file larger than 4 MB is outdated, the current values are written
to a new file, which then replaces the old one in a single step.

## How it is tested

- One test cuts the file **after every single byte** and checks that exactly the confirmed changes are there.
- Another one damages **every byte** before the last record, one at a time, and checks that the store notices each time.
- `tools/CrashTest` kills a writing program again and again, and checks that nothing it had confirmed is lost.
  A run with 100 kills and 27,060 confirmed writes lost none.
  None of these kills hit a write in the middle, which is why the first test exists.

A real power cut was not tested, only imitated by cut files and by files that end with zeros.

## Speed

`dotnet run -c Release --project tools/Benchmark`, with values of 100 bytes:

| | |
| --- | ---: |
| Set, one at a time | 1,800 per second |
| Set, 1,000 per batch | 834,000 per second |
| Get, random keys | 111,000 per second |
| Open a file with 1,002,000 entries (118 MB) | 0.35 s |

Middle value of 3 runs on a Ryzen 9 7945HX with an SSD and Windows 11. The first two rows show the price of waiting for
the disk: a batch waits once for 1,000 changes. Reads came from the file cache of the operating system.

## Limits

- All keys must fit in memory. Values stay on the disk.
- A key can have 1 KB, a value 16 MB, and a batch 64 MB.
- Only one process can open a store at a time. Threads take turns, also for reading.
- Damage to the very last record cannot be told apart from an interrupted write, so that record is removed.
- Compaction stops other operations until it is done.

The design follows [Bitcask](https://riak.com/assets/bitcask-intro.pdf), the storage engine of the database Riak.
