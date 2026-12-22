namespace Watchpoint.Licensing.Tests.Internal.Footprints;

/// <summary>A temporary directory standing in for <c>/</c>, with helpers to write fixture files under it.</summary>
internal sealed class TempRoot : IDisposable
{
    public TempRoot()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "wp-lic-fp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    /// <summary>Writes a file at <c>Path/relative...</c>, creating parent directories as needed.</summary>
    public string Write(string content, params string[] relative)
    {
        var full = System.IO.Path.Combine([Path, .. relative]);
        var directory = System.IO.Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(full, content);
        return full;
    }

    /// <summary>Creates an empty directory at <c>Path/relative...</c>.</summary>
    public string MakeDir(params string[] relative)
    {
        var full = System.IO.Path.Combine([Path, .. relative]);
        Directory.CreateDirectory(full);
        return full;
    }

    public void Dispose()
    {
        if (Directory.Exists(Path))
        {
            Directory.Delete(Path, recursive: true);
        }
    }
}
