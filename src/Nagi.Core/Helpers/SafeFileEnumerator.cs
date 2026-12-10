using System.IO;

namespace Nagi.Core.Helpers;

/// <summary>
///     Enumerates files without allowing an inaccessible directory, transient filesystem error,
///     or directory reparse-point cycle to abort or hang the whole traversal.
/// </summary>
public static class SafeFileEnumerator
{
    private static readonly HashSet<string> ExcludedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "$RECYCLE.BIN",
        "RECYCLED",
        "RECYCLER",
        "System Volume Information",
        "@eaDir",
        "@Recycle",
        "#recycle",
        ".Trashes",
        ".Trash",
        ".Trash-1000",
        "lost+found",
        ".fseventsd",
        ".Spotlight-V100"
    };

    public static IEnumerable<(string Path, DateTime LastWriteTimeUtc)> EnumerateFilesWithLastWriteTime(
        string rootPath,
        string searchPattern,
        SearchOption searchOption,
        ICollection<string>? unlistedDirectories = null)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) yield break;

        var pending = new Stack<DirectoryInfo>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        pending.Push(new DirectoryInfo(rootPath));

        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            void MarkUnlisted() => unlistedDirectories?.Add(directory.FullName);
            var identity = TryGetDirectoryIdentity(directory);
            if (identity is null)
            {
                MarkUnlisted();
                continue;
            }
            if (!visited.Add(identity)) continue;

            foreach (var file in EnumerateSafely(() => directory.EnumerateFiles(searchPattern), MarkUnlisted))
            {
                string path;
                DateTime lastWriteTimeUtc;
                try
                {
                    path = file.FullName;
                    lastWriteTimeUtc = file.LastWriteTimeUtc;
                }
                catch (Exception ex) when (IsRecoverableFileSystemException(ex))
                {
                    MarkUnlisted();
                    continue;
                }

                yield return (path, lastWriteTimeUtc);
            }

            if (searchOption == SearchOption.TopDirectoryOnly) continue;

            foreach (var child in EnumerateSafely(() => directory.EnumerateDirectories(), MarkUnlisted))
            {
                if (IsExcludedDirectory(child, unlistedDirectories)) continue;
                pending.Push(child);
            }
        }
    }

    internal static bool IsExcludedDirectory(DirectoryInfo directory, ICollection<string>? unlistedDirectories = null)
    {
        if (ExcludedDirectoryNames.Contains(directory.Name)) return true;
        if (directory.Name.Length > 0 && directory.Name[0] == '$') return true;

        try
        {
            var attributes = directory.Attributes;
            if (attributes == (FileAttributes)(-1))
            {
                // FileSystemInfo can return -1, rather than throw, when a discovered
                // directory disappears or becomes inaccessible before it is inspected.
                unlistedDirectories?.Add(directory.FullName);
                return true;
            }
            return IsExcludedAttributes(attributes);
        }
        catch (Exception ex) when (IsRecoverableFileSystemException(ex))
        {
            // If a child cannot be classified safely, skip it for this scan. Treating an
            // unreadable reparse point as ordinary could reintroduce a traversal cycle.
            unlistedDirectories?.Add(directory.FullName);
            return true;
        }
    }

    internal static bool IsExcludedAttributes(FileAttributes attributes)
    {
        // Following junctions/symbolic links makes ancestor cycles possible. The selected root may
        // itself be a link, but nested links are deliberately skipped during traversal.
        if ((attributes & FileAttributes.ReparsePoint) != 0) return true;

        // Hidden alone is allowed for user-hidden music. Hidden + System is a strong OS-directory signal.
        return (attributes & (FileAttributes.Hidden | FileAttributes.System))
               == (FileAttributes.Hidden | FileAttributes.System);
    }

    private static string? TryGetDirectoryIdentity(DirectoryInfo directory)
    {
        try
        {
            return Path.GetFullPath(directory.FullName)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (IsRecoverableFileSystemException(ex) || ex is ArgumentException)
        {
            return null;
        }
    }

    internal static IEnumerable<T> EnumerateSafely<T>(Func<IEnumerable<T>> enumerate, Action onFailure)
    {
        IEnumerator<T> enumerator;
        try
        {
            enumerator = enumerate().GetEnumerator();
        }
        catch (Exception ex) when (IsRecoverableFileSystemException(ex))
        {
            onFailure();
            yield break;
        }

        using (enumerator)
        {
            while (true)
            {
                T item;
                try
                {
                    if (!enumerator.MoveNext()) yield break;
                    item = enumerator.Current;
                }
                catch (Exception ex) when (IsRecoverableFileSystemException(ex))
                {
                    // An iterator that throws is not guaranteed to advance. Stop this directory
                    // instead of retrying the same failing MoveNext forever.
                    onFailure();
                    yield break;
                }

                yield return item;
            }
        }
    }

    private static bool IsRecoverableFileSystemException(Exception exception) =>
        exception is UnauthorizedAccessException
            or DirectoryNotFoundException
            or IOException
            or System.Security.SecurityException;
}
