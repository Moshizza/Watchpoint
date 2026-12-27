namespace Watchpoint.Portal.Storage;

/// <summary>What a person types into a search field, for <c>ILIKE</c>: any part of the text, and the signs of patterns are only signs.</summary>
internal static class SearchText
{
    public const string Escape = "\\";

    public static string Pattern(string text) => $"%{text.Trim().Replace(Escape, Escape + Escape).Replace("%", Escape + "%").Replace("_", Escape + "_")}%";
}
