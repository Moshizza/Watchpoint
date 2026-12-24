namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>
/// This installation's id (spec LIC §4 <c>site.installationId</c>): <c>Site:Id</c>, shared by every node of the site.
/// Older versions generated an id per node and kept it in a file; it is read, never written, so that a licence accepted
/// with it stays valid.
/// </summary>
/// <param name="siteId">The site id (<c>Site:Id</c>).</param>
/// <param name="legacyFilePath">The file of the older per-node id.</param>
internal sealed class InstallationIdProvider(Guid siteId, string legacyFilePath)
{
    /// <summary>Gets the installation id.</summary>
    public string Current { get; } = siteId.ToString();

    /// <summary>Reads the id an older version generated on this node.</summary>
    /// <returns>The id, or <see langword="null"/> when this node never had one or it cannot be read.</returns>
    public string? ReadLegacy()
    {
        try
        {
            var id = File.Exists(legacyFilePath) ? File.ReadAllText(legacyFilePath).Trim() : string.Empty;
            return id.Length > 0 ? id : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
