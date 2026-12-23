using IOPath = System.IO.Path;

namespace Cinplex.Server.Sources;

public sealed record MediaFolder(long Id, string Path, bool Enabled)
{
    public bool Available => Enabled && CanUse(Path);

    internal static string? Normalize(string? input)
    {
        var path = input?.Trim().Trim('"').Replace('/', '\\');
        if (string.IsNullOrEmpty(path) || !HasDriveLetter(path))
            return null;

        try
        {
            var fullPath = IOPath.TrimEndingDirectorySeparator(IOPath.GetFullPath(path));
            if (fullPath.Length <= 3)
                return null;

            return fullPath;
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool HasDriveLetter(string path) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\';

    internal static bool CanUse(string path)
    {
        if (!HasDriveLetter(path) || path.Length <= 3)
            return false;

        try
        {
            if (new DriveInfo(path).DriveType is not (DriveType.Fixed or DriveType.Removable))
                return false;

            // Проверяем компоненты сверху вниз, не заходя в цель ссылки или junction.
            var current = path[..3];
            foreach (var part in path[3..].Split('\\'))
            {
                if (part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny(IOPath.GetInvalidFileNameChars()) >= 0)
                    return false;

                current = IOPath.Combine(current, part);
                var attributes = File.GetAttributes(current);
                if (!attributes.HasFlag(FileAttributes.Directory) || attributes.HasFlag(FileAttributes.ReparsePoint))
                    return false;
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    internal static bool Overlap(string a, string b) =>
        a.Equals(b, StringComparison.OrdinalIgnoreCase) ||
        a.StartsWith(b + '\\', StringComparison.OrdinalIgnoreCase) ||
        b.StartsWith(a + '\\', StringComparison.OrdinalIgnoreCase);
}
