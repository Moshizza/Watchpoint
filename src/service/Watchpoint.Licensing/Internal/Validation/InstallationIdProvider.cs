namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>
/// Provides this installation's id (spec LIC §4 <c>site.installationId</c>, matched for
/// <see cref="Format.LicenceType.OnlineValidated"/> licences): generated once and persisted locally.
/// </summary>
/// <param name="filePath">The file the id is persisted to.</param>
internal sealed class InstallationIdProvider(string filePath)
{
    private string? _cached;

    /// <summary>Gets the installation id, generating and persisting one on first use.</summary>
    /// <returns>The installation id.</returns>
    public string GetOrCreate()
    {
        if (_cached is not null)
        {
            return _cached;
        }

        if (File.Exists(filePath))
        {
            var existing = File.ReadAllText(filePath).Trim();
            if (existing.Length > 0)
            {
                _cached = existing;
                return existing;
            }
        }

        var id = Guid.CreateVersion7().ToString();
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(filePath, id);
        _cached = id;
        return id;
    }
}
