namespace Watchpoint.Synoptics.Internal;

/// <summary>The names synoptics is known by elsewhere.</summary>
internal static class SynopticTypes
{
    public const string Module = "Synoptics";

    public const string Document = "synoptics.document";

    public const string SmartSymbol = "synoptics.smartSymbol";

    public const string Automation = "automations.automation";

    public const string PlanCategory = "synoptic.plan";

    public const string SymbolCategory = "synoptic.symbol";

    /// <summary>The tile archives made of plan pictures: larger than what may be uploaded.</summary>
    public const string TilesCategory = "synoptic.tiles";

    /// <summary>What an image of a plan may be: a picture sent for a plan, or a symbol of the site.</summary>
    public static IReadOnlyList<string> ImageCategories { get; } = [PlanCategory, SymbolCategory];

    /// <summary>The category a background of the given kind is in.</summary>
    public static string BackgroundCategory(string? kind) => kind == "tiles" ? TilesCategory : PlanCategory;
}
