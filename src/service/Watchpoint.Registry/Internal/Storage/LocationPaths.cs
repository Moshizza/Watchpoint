namespace Watchpoint.Registry.Internal.Storage;

internal static class LocationPaths
{
    public const string Separator = "/";

    public static string BuildPath(string? parentPath, string segment)
    {
        if (string.IsNullOrEmpty(parentPath))
            return segment;

        return parentPath.EndsWith(Separator, StringComparison.Ordinal)
            ? parentPath + segment
            : parentPath + Separator + segment;
    }
}
