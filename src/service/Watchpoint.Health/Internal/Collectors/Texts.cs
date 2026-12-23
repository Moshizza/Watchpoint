using Watchpoint.Kernel.Text;

namespace Watchpoint.Health.Internal.Collectors;

/// <summary>The translatable labels and messages of health items (keys under <c>health.items.*</c> and <c>health.messages.*</c>).</summary>
internal static class Texts
{
    public static Message Item(string key, params (string Name, object? Value)[] args) => Make($"health.items.{key}", args);

    public static Message Says(string key, params (string Name, object? Value)[] args) => Make($"health.messages.{key}", args);

    public static Message Recommend(string rule, params (string Name, object? Value)[] args) => Make($"health.recommendations.{rule}", args);

    private static Message Make(string key, (string Name, object? Value)[] args) =>
        new(key, args.ToDictionary(a => a.Name, a => a.Value, StringComparer.Ordinal));
}
