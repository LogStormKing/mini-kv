using System.ComponentModel;
using System.Runtime.InteropServices;

namespace MiniKv;

internal static partial class DurableFile
{
    /// <summary>Replaces a file in one step: at any moment, the old or the new content is there, never a mix.</summary>
    public static void Replace(string source, string target)
    {
        File.Move(source, target, overwrite: true);
        SyncFolder(Path.GetDirectoryName(target)!);
    }

    /// <summary>
    /// On Linux and macOS, the name of a file belongs to its folder and has to be flushed separately.
    /// .NET has no method for that. Windows does not offer it for folders.
    /// </summary>
    public static void SyncFolder(string folder)
    {
        if (OperatingSystem.IsWindows()) return;
        const int readOnly = 0;
        var descriptor = Open(folder, readOnly);
        if (descriptor < 0) throw new IOException($"Cannot open {folder}", new Win32Exception());
        try
        {
            if (Sync(descriptor) != 0) throw new IOException($"Cannot flush {folder}", new Win32Exception());
        }
        finally
        {
            _ = Close(descriptor);
        }
    }

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Open(string path, int flags);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int Sync(int descriptor);

    [LibraryImport("libc", EntryPoint = "close")]
    private static partial int Close(int descriptor);
}
