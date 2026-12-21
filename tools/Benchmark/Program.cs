// Usage: dotnet run -c Release --project tools/Benchmark

using System.Diagnostics;
using MiniKv;

var folder = Directory.CreateTempSubdirectory("mini-kv-benchmark-").FullName;
var path = Path.Combine(folder, "benchmark.db");
var value = new byte[100];
new Random(1).NextBytes(value);
const int entries = 1_000_000;
const int batchSize = 1_000;

using (var store = KeyValueStore.Open(path))
{
    Measure("Set, one at a time", 2_000, count =>
    {
        for (var number = 0; number < count; number++) store.Set($"single{number}", value);
    });
    Measure($"Set, {batchSize} per batch", entries, count =>
    {
        for (var first = 0; first < count; first += batchSize)
        {
            var batch = new Batch();
            for (var number = first; number < first + batchSize; number++) batch.Set($"key{number}", value);
            store.Write(batch);
        }
    });
    Measure("Get, random keys", entries, count =>
    {
        var random = new Random(2);
        for (var number = 0; number < count; number++)
        {
            if (!store.TryGet($"key{random.Next(entries)}", out _)) throw new InvalidOperationException("A key is missing.");
        }
    });
}
var timer = Stopwatch.StartNew();
using (var store = KeyValueStore.Open(path))
{
    Console.WriteLine($"{"Open",-24} {timer.Elapsed.TotalSeconds:F2} s for {store.Count:N0} entries, {store.FileSize / 1e6:F0} MB");
}
Directory.Delete(folder, recursive: true);

static void Measure(string name, int count, Action<int> action)
{
    var timer = Stopwatch.StartNew();
    action(count);
    Console.WriteLine($"{name,-24} {count / timer.Elapsed.TotalSeconds,12:N0} per second");
}
