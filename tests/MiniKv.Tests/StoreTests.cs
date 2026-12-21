using System.Text;

namespace MiniKv.Tests;

public sealed class StoreTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("mini-kv-").FullName;

    private string DataPath => Path.Combine(_folder, "test.db");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    private static string? Text(KeyValueStore store, string key) =>
        store.TryGet(key, out var value) ? Encoding.UTF8.GetString(value) : null;

    private static Dictionary<string, string> Content(KeyValueStore store) =>
        store.Keys().ToDictionary(key => key, key => Text(store, key)!);

    [Fact]
    public void KeepsDataAfterReopening()
    {
        using (var store = KeyValueStore.Open(DataPath))
        {
            store.Set("şehir", Bytes("İstanbul"));
            store.Set("empty", []);
            store.Set("changed", Bytes("old"));
            store.Set("changed", Bytes("new"));
            store.Set("deleted", Bytes("x"));
            Assert.True(store.Delete("deleted"));
            Assert.False(store.Delete("deleted"));
        }

        using var reopened = KeyValueStore.Open(DataPath);
        Assert.Equal(new() { ["changed"] = "new", ["empty"] = "", ["şehir"] = "İstanbul" }, Content(reopened));
        Assert.Equal(0, reopened.DiscardedBytes);
        Assert.Equal(["changed"], reopened.Keys("ch"));
    }

    /// <summary>Cuts the file at every single byte, as if the computer had stopped right there.</summary>
    [Fact]
    public void InterruptedWriteLosesNothingElse()
    {
        var states = new List<(long Size, Dictionary<string, string> Content)>();
        using (var store = KeyValueStore.Open(DataPath))
        {
            states.Add((store.FileSize, Content(store)));
            Action[] steps =
            [
                () => store.Set("a", Bytes("first")),
                () => store.Write(new Batch().Set("b", Bytes("both")).Set("c", Bytes("both")).Delete("a")),
                () => store.Set("b", Bytes("changed")),
                () => store.Delete("c"),
            ];
            foreach (var step in steps)
            {
                step();
                states.Add((store.FileSize, Content(store)));
            }
        }
        var complete = File.ReadAllBytes(DataPath);

        for (var size = 0; size <= complete.Length; size++)
        {
            File.WriteAllBytes(DataPath, complete[..size]);
            var expected = states.LastOrDefault(state => state.Size <= size, states[0]).Content;
            using (var store = KeyValueStore.Open(DataPath))
            {
                Assert.Equal(expected, Content(store));
                store.Set("after", Bytes("ok"));
            }
            using var again = KeyValueStore.Open(DataPath);
            Assert.Equal(0, again.DiscardedBytes);
            Assert.Equal("ok", Text(again, "after"));
        }
    }

    /// <summary>After a power cut, a file can have its new length while the new bytes are still zero.</summary>
    [Fact]
    public void ZerosAtTheEndAreDiscarded()
    {
        using (var store = KeyValueStore.Open(DataPath)) store.Set("a", Bytes("1"));
        using (var file = File.OpenWrite(DataPath)) file.SetLength(file.Length + 100_000);

        using var reopened = KeyValueStore.Open(DataPath);
        Assert.Equal("1", Text(reopened, "a"));
        Assert.Equal(100_000, reopened.DiscardedBytes);
    }

    /// <summary>Changes every byte before the last record. No change may go unnoticed or delete data.</summary>
    [Fact]
    public void DamagedDataIsReportedAndKept()
    {
        long lastRecord;
        using (var store = KeyValueStore.Open(DataPath))
        {
            store.Set("a", Bytes("1"));
            store.Set("b", Bytes("2"));
            lastRecord = store.FileSize;
            store.Set("c", Bytes("3"));
        }
        var good = File.ReadAllBytes(DataPath);

        for (var position = 0; position < lastRecord; position++)
        {
            var damaged = good.ToArray();
            damaged[position] ^= 0x10;
            File.WriteAllBytes(DataPath, damaged);
            Assert.Throws<CorruptDataException>(() => KeyValueStore.Open(DataPath));
            Assert.Equal(damaged, File.ReadAllBytes(DataPath));
        }
    }

    [Fact]
    public void RefusesOtherFiles()
    {
        File.WriteAllText(DataPath, "My important notes");
        Assert.Throws<CorruptDataException>(() => KeyValueStore.Open(DataPath));
        Assert.Equal("My important notes", File.ReadAllText(DataPath));
    }

    [Fact]
    public void CompactionRemovesOldValues()
    {
        Dictionary<string, string> expected;
        using (var store = KeyValueStore.Open(DataPath))
        {
            for (var round = 0; round < 50; round++) store.Set($"key{round % 5}", Bytes($"value {round}"));
            store.Delete("key0");
            expected = Content(store);
            var before = store.FileSize;

            store.Compact();

            Assert.True(store.FileSize < before / 5, $"{before} -> {store.FileSize}");
            Assert.Equal(expected, Content(store));
            store.Set("later", Bytes("works"));
            expected["later"] = "works";
        }
        using var reopened = KeyValueStore.Open(DataPath);
        Assert.Equal(expected, Content(reopened));
    }

    [Fact]
    public void CompactsByItself()
    {
        using var store = KeyValueStore.Open(DataPath);
        var value = new byte[500_000];
        for (var round = 0; round < 100; round++)
        {
            value[0] = (byte)round;
            store.Set("same", value);
        }
        Assert.InRange(store.FileSize, 500_000, 5_000_000);
        Assert.True(store.TryGet("same", out var last));
        Assert.Equal(99, last[0]);
    }

    [Fact]
    public void IgnoresUnfinishedCompaction()
    {
        using (var store = KeyValueStore.Open(DataPath)) store.Set("a", Bytes("1"));
        File.WriteAllText(DataPath + ".compact", "half a file");

        using var reopened = KeyValueStore.Open(DataPath);
        Assert.Equal("1", Text(reopened, "a"));
        reopened.Compact();
        Assert.Equal("1", Text(reopened, "a"));
    }

    [Fact]
    public void OnlyOneOwnerAtATime()
    {
        using (KeyValueStore.Open(DataPath)) Assert.Throws<IOException>(() => KeyValueStore.Open(DataPath));
        using var free = KeyValueStore.Open(DataPath);
    }

    [Fact]
    public void WorksFromSeveralThreads()
    {
        using (var store = KeyValueStore.Open(DataPath))
        {
            Parallel.For(0, 200, number =>
            {
                store.Set($"key{number}", Bytes($"{number}"));
                Assert.Equal($"{number}", Text(store, $"key{number}"));
                if (number % 50 == 0) store.Compact();
            });
        }
        using var reopened = KeyValueStore.Open(DataPath);
        Assert.Equal(200, reopened.Count);
        Assert.All(Enumerable.Range(0, 200), number => Assert.Equal($"{number}", Text(reopened, $"key{number}")));
    }

    [Fact]
    public void RefusesInvalidKeys()
    {
        using var store = KeyValueStore.Open(DataPath);
        Assert.Throws<ArgumentException>(() => store.Set("", []));
        Assert.Throws<ArgumentException>(() => store.Set(new string('x', Batch.MaxKeyBytes + 1), []));
        Assert.ThrowsAny<ArgumentException>(() => store.Set("\ud800", []));
        Assert.Throws<ArgumentException>(() => store.Set("big", new byte[Batch.MaxValueBytes + 1]));
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void ChecksumIsTheStandardOne() => Assert.Equal(0xE3069283, Crc32C.Compute("123456789"u8));

    [Fact]
    public void CommandLine()
    {
        Assert.Equal(2, Run("get", "name").Code);
        Assert.False(File.Exists(DataPath));
        Assert.Equal((0, "", ""), Run("set", "name", "Ada"));
        Assert.Equal((0, "Ada\n", ""), Run("get", "name"));
        Assert.Equal((0, "name\n", ""), Run("list", "na"));
        Assert.Equal((0, "", ""), Run("delete", "name"));
        Assert.Equal((1, "", "There is no key \"name\".\n"), Run("get", "name"));
        Assert.Equal(2, Run("unknown").Code);
        Assert.Equal(2, Run("set", "", "x").Code);

        (int Code, string Output, string Error) Run(params string[] command)
        {
            var (output, error) = (new StringWriter { NewLine = "\n" }, new StringWriter { NewLine = "\n" });
            return (Cli.Run([DataPath, .. command], output, error), output.ToString(), error.ToString());
        }
    }
}
