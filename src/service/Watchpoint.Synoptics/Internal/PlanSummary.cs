using System.Text.Json;

namespace Watchpoint.Synoptics.Internal;

/// <summary>What lists and "may this user open it" need of a published plan, kept beside the document.</summary>
internal sealed record PlanSummary(string Kind, Dictionary<string, string> Name, Guid? Location, IReadOnlyList<Guid> Devices)
{
    /// <summary>Gets a value indicating whether the plan has a small picture of its background.</summary>
    public bool Thumbnail { get; init; }

    /// <summary>Gets the smart symbols of the site that the plan uses.</summary>
    public IReadOnlyList<Guid> Symbols { get; init; } = [];

    public static PlanSummary Of(JsonElement document) => new(
        Bindings.Text(document, "kind") ?? "plan",
        Bindings.Object(document, "name")?.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal) ?? [],
        Guid.TryParse(Bindings.Text(document, "location"), out var location) ? location : null,
        [.. Bindings.Of(document).Where(b => b.Kind == BindingKind.Device).Select(b => b.Id).Distinct()])
    {
        Symbols = [.. Bindings.Of(document).Where(b => b.Kind == BindingKind.SmartSymbol).Select(b => b.Id).Distinct()],
    };

    public string Write() => JsonSerializer.Serialize(this);

    public static PlanSummary Read(string json) => JsonSerializer.Deserialize<PlanSummary>(json)!;
}
