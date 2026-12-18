// Moves the downloaded models (speech model and the local Brain) when the
// person picks another models folder in Settings, issue #14. A destination that
// already exists is kept as is: switching to a folder with models in it never
// overwrites them.

namespace GigaPisar.App;

public static class ModelStorage
{
    private static readonly string[] Subdirs = ["model", "brain"];

    /// <summary>Moves model/ and brain/ from one models root to another. A missing source or an
    /// existing destination is skipped; on failure the half-copied destination is removed.</summary>
    public static void MoveModels(string fromRoot, string toRoot)
    {
        fromRoot = Path.GetFullPath(fromRoot);
        toRoot = Path.GetFullPath(toRoot);
        if (string.Equals(fromRoot, toRoot, StringComparison.OrdinalIgnoreCase)) return;
        foreach (var name in Subdirs)
        {
            var source = Path.Combine(fromRoot, name);
            var target = Path.Combine(toRoot, name);
            if (!Directory.Exists(source) || Directory.Exists(target) || File.Exists(target)) continue;
            Directory.CreateDirectory(toRoot);
            try
            {
                MoveDirectory(source, target);
            }
            catch
            {
                try { if (Directory.Exists(target)) Directory.Delete(target, true); } catch { }
                throw;
            }
        }
    }

    /// <summary>Directory.Move, falling back to copy-then-delete across volumes.</summary>
    public static void MoveDirectory(string source, string target)
    {
        try
        {
            Directory.Move(source, target);
        }
        catch (IOException)
        {
            CopyDirectory(source, target);
            Directory.Delete(source, true);
        }
    }

    /// <summary>Free space on the volume that holds <paramref name="path"/>; long.MaxValue when the
    /// volume cannot be asked (a UNC share or a path that does not exist yet).</summary>
    public static long AvailableFreeBytes(string path)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace; }
        catch { return long.MaxValue; }
    }

    public static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, dir)));
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var to = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to, overwrite: false);
        }
    }
}
