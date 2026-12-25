using System.Text;

namespace Xke.Storage;

internal static class AtomicFile
{
    public static void WriteText(string path, string content)
        => Write(path, temporary => File.WriteAllText(temporary, content, new UTF8Encoding(false)));

    // Callers serialize the commit. Only the participating files may be restored on a failed write.
    public static T WithRollback<T>(IEnumerable<string> paths, Func<T> commit)
    {
        var before = paths.ToDictionary(path => path, path => File.Exists(path) ? File.ReadAllBytes(path) : null);
        try { return commit(); }
        catch
        {
            foreach (var (path, bytes) in before)
            {
                if (bytes is null)
                {
                    if (File.Exists(path)) File.Delete(path);
                }
                else if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
                    Write(path, temp => File.WriteAllBytes(temp, bytes));
            }
            throw;
        }
    }

    public static void Write(string path, Action<string> write)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            write(temporary);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
