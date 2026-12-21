// Kills a program while it writes, again and again, and checks that nothing it had confirmed is lost.
// Usage: dotnet run -c Release --project tools/CrashTest -- [rounds]

using System.Diagnostics;
using System.Text;
using MiniKv;

const int keys = 100;
if (args is ["write", var file]) return Write(file);

var rounds = args.Length > 0 ? int.Parse(args[0]) : 50;
var folder = Directory.CreateTempSubdirectory("mini-kv-crash-").FullName;
var path = Path.Combine(folder, "crash.db");
var random = new Random(1);
var interrupted = 0;
long saved = 0;

for (var round = 1; round <= rounds; round++)
{
    var start = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true };
    // "dotnet CrashTest.dll" and "CrashTest.exe" need different arguments.
    if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet") start.ArgumentList.Add(typeof(Program).Assembly.Location);
    start.ArgumentList.Add("write");
    start.ArgumentList.Add(path);

    long confirmed = saved;
    using (var writer = Process.Start(start)!)
    {
        var reading = Task.Run(() =>
        {
            // The last line can be cut in the middle, so only lines with an end count.
            var text = new StringBuilder();
            for (int next; (next = writer.StandardOutput.Read()) >= 0;)
            {
                if (next != '\n') text.Append((char)next);
                else
                {
                    confirmed = long.Parse(text.ToString());
                    text.Clear();
                }
            }
        });
        Thread.Sleep(random.Next(150, 500));
        writer.Kill();
        writer.WaitForExit();
        await reading;
    }

    using var store = KeyValueStore.Open(path);
    if (store.DiscardedBytes > 0) interrupted++;
    saved = store.TryGet("last", out var value) ? BitConverter.ToInt64(value) : 0;
    // One more than confirmed is fine: the program was killed after saving, before it could say so.
    if (saved < confirmed || saved > confirmed + 1) return Fail($"round {round}: confirmed {confirmed}, found {saved}");
    for (var key = 0; key < keys; key++)
    {
        var expected = saved - (saved - key) % keys;
        if (saved < keys) break;
        if (!store.TryGet($"key{key}", out value) || BitConverter.ToInt64(value) != expected)
        {
            return Fail($"round {round}: key{key} does not belong to write {saved}");
        }
    }
}
Directory.Delete(folder, recursive: true);
Console.WriteLine($"{rounds} kills, {saved} confirmed writes, 0 lost. {interrupted} kills hit a write in the middle.");
return 0;

int Fail(string message)
{
    Console.Error.WriteLine($"FAILED in {message}. The files are in {folder}.");
    return 1;
}

// Counts up. Every number is saved under two keys in one batch, and only confirmed when that is done.
static int Write(string path)
{
    using var store = KeyValueStore.Open(path);
    using var output = Console.OpenStandardOutput();
    var number = store.TryGet("last", out var last) ? BitConverter.ToInt64(last) : 0;
    var value = new byte[20_000];
    while (true)
    {
        number++;
        BitConverter.TryWriteBytes(value, number);
        store.Write(new Batch().Set($"key{number % keys}", value).Set("last", value.AsSpan(0, sizeof(long))));
        output.Write(Encoding.ASCII.GetBytes($"{number}\n"));
    }
}
