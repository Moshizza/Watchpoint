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
        ["Connections_DownloadProtocolTrace"] = "a text file",
        ["Events_ExportFile"] = "a file of the chosen format",
        ["Files_Download"] = "the file itself",
        ["Health_DownloadBundle"] = "a ZIP file",
        ["Licensing_RequestFile"] = "a file to send to the portal",
        ["Packages_GetPackageDocument"] = "a Markdown file",
        ["Privacy_ExportFile"] = "a JSON file about one person",
        ["Scripts_Hook"] = "what the script answers",
        ["Synoptics_Thumbnail"] = "a PNG image",
        ["Synoptics_Tile"] = "a PNG image",
        ["Types_GetSymbol"] = "an SVG image",
    };
}
