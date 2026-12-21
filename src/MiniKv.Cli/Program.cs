using System.Text;
using MiniKv;

Console.OutputEncoding = Encoding.UTF8;
return Cli.Run(args, Console.Out, Console.Error);

public static class Cli
{
    private const string Usage = """
        Usage: mini-kv <file> <command>

          set <key> <value>   Save a value
          get <key>           Show a value
          delete <key>        Delete a value
          list [prefix]       Show all keys, or those that start with the prefix
          compact             Remove old values from the file
        """;

    /// <summary>Returns 0 for success, 1 if there is no such key, and 2 for errors.</summary>
    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        if (args is ["-h" or "--help"])
        {
            output.WriteLine(Usage);
            return 0;
        }
        try
        {
            return args switch
            {
                [var file, "set", var key, var value] => WithStore(file, store => Set(store, key, value)),
                [var file, "get", var key] => WithStore(file, store => Get(store, key)),
                [var file, "delete", var key] => WithStore(file, store => store.Delete(key) ? 0 : Missing(key)),
                [var file, "list"] => WithStore(file, store => List(store, "")),
                [var file, "list", var prefix] => WithStore(file, store => List(store, prefix)),
                [var file, "compact"] => WithStore(file, Compact),
                _ => Fail(Usage),
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Fail(exception.Message);
        }

        int WithStore(string file, Func<KeyValueStore, int> action)
        {
            // Only "set" creates a store. Otherwise, a mistyped name would leave an empty one behind.
            if (args[1] != "set" && !File.Exists(file)) return Fail($"There is no file \"{file}\".");
            using var store = KeyValueStore.Open(file);
            if (store.DiscardedBytes > 0)
            {
                error.WriteLine($"Removed {store.DiscardedBytes} bytes of a write that was interrupted.");
            }
            return action(store);
        }

        int Set(KeyValueStore store, string key, string value)
        {
            store.Set(key, Encoding.UTF8.GetBytes(value));
            return 0;
        }

        int Get(KeyValueStore store, string key)
        {
            if (!store.TryGet(key, out var value)) return Missing(key);
            output.WriteLine(Encoding.UTF8.GetString(value));
            return 0;
        }

        int List(KeyValueStore store, string prefix)
        {
            foreach (var key in store.Keys(prefix)) output.WriteLine(key);
            return 0;
        }

        int Compact(KeyValueStore store)
        {
            var before = store.FileSize;
            store.Compact();
            output.WriteLine($"{before} bytes before, {store.FileSize} bytes now");
            return 0;
        }

        int Missing(string key)
        {
            error.WriteLine($"There is no key \"{key}\".");
            return 1;
        }

        int Fail(string message)
        {
            error.WriteLine(message);
            return 2;
        }
    }
}
