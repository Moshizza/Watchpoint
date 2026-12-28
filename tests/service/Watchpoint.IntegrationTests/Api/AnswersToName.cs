namespace Watchpoint.IntegrationTests.Api;

/// <summary>What <see cref="OpenApiDocumentTests"/> lets pass: operations of which the document does not say what they answer (spec API §5.7).</summary>
internal static class AnswersToName
{
    /// <summary>Operations that stay without a type, each for its reason.</summary>
    public static readonly IReadOnlyDictionary<string, string> Never = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Audit_Export"] = "a CSV file",
        ["Auth_OidcCallback"] = "a redirect to the client",
        ["Auth_StartOidc"] = "a redirect to the provider",
        ["Config_Export"] = "a JSON file, or a ZIP when the documents use files",
        ["Config_ExportTable"] = "a CSV or XLSX file",
        ["Events_ExportFile"] = "a file of the chosen format",
        ["Files_Download"] = "the file itself",
        ["Health_DownloadBundle"] = "a ZIP file",
        ["Licensing_RequestFile"] = "a file to send to the portal",
        ["Privacy_ExportFile"] = "a JSON file about one person",
        ["Synoptics_Thumbnail"] = "a PNG image",
        ["Synoptics_Tile"] = "a PNG image",
        ["Types_GetSymbol"] = "an SVG image",
    };

    /// <summary>
    /// Operations that do not name their answer yet (T1.27, #829), by area. The list only gets shorter: a new operation names its answer, and one that
    /// does is taken out.
    /// </summary>
    public static IReadOnlySet<string> NotYet { get; } = Read("""
        Connections: ApproveUpgradeBatch CancelUpgrade CancelUpgradeBatch CheckUpgrade CreateConnection CreateUpgradeBatch DeleteConnection
            DiscoverConnection DownloadProtocolTrace GetConnection GetDiagnostics GetUpgrade GetUpgradeBatch ListConnectionEvents ListConnections
            ListUpgradeBatches RediscoverConnection RejectUpgradeBatch RestartConnection RunDiagnosticAction StartConnection StartProtocolTrace
            StartUpgrade StopConnection TestConnection UpdateConnection
        Hosts: CreatePairingCode DeleteHost GetHost ListHostTimeline ListHosts Pair RestartHost UpdateHost
        Packages: DisablePackageVersion EnablePackageVersion GetPackageDocument GetPackageVersion GetSettingsSchema InstallPackage ListPackages
            RemovePackageVersion
        """);

    private static HashSet<string> Read(string text)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var area = string.Empty;
        foreach (var word in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (word.EndsWith(':'))
            {
                area = word[..^1];
            }
            else
            {
                names.Add($"{area}_{word}");
            }
        }

        return names;
    }
}
