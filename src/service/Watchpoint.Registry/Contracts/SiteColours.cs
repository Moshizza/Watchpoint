using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Registry.Contracts;

/// <summary>
/// The colours a site may choose on top of its skin (spec REG §4): areas of the screen, states and priorities, for dark and for light.
/// The user interface has the same rules (<c>colours.ts</c>); <c>own-colours.json</c> holds the cases both are tested with.
/// </summary>
public static partial class SiteColours
{
    private const double Text = 4.5;
    private const double Sign = 3;

    private static readonly string[] _themes = ["dark", "light"];
    private static readonly string[] _areas = [.. Skins.Root.GetProperty("areas").EnumerateArray().Select(a => a.GetString()!)];

    private static readonly FrozenDictionary<string, (string Name, string Sign, string Fg)[]> _signals = _themes.ToFrozenDictionary(t => t, SignalsOf);

    /// <summary>Gets the names a colour can have: <c>ground</c>, <c>side</c>…, <c>state-alarm</c>…, <c>prio-critical</c>….</summary>
    public static IReadOnlyList<string> Names { get; } = [.. _areas, .. _signals["dark"].Select(s => s.Name)];

    /// <summary>
    /// Checks what is new. A colour that could not be used before already, under the same skin, stands in the way of nothing: the clients
    /// show the one of the skin for it, and the page says so.
    /// </summary>
    /// <param name="chosen">The appearance to check.</param>
    /// <param name="stored">The appearance of the site until now.</param>
    /// <param name="path">The JSON pointer of the appearance.</param>
    /// <returns>What cannot be used.</returns>
    public static IReadOnlyList<FieldError> Check(SiteAppearance? chosen, SiteAppearance? stored, string path)
    {
        var errors = new List<FieldError>();
        foreach (var (theme, colours) in chosen?.Colours ?? FrozenDictionary<string, IReadOnlyDictionary<string, string>>.Empty)
        {
            var before = stored?.Colours?.GetValueOrDefault(theme);
            bool Same(string name) => before?.GetValueOrDefault(name) is { } old && old.Equals(colours[name], StringComparison.OrdinalIgnoreCase);
            string At(string name) => $"{path}/colours/{theme}/{name}";

            if (!_themes.Contains(theme))
            {
                if (before is null)
                {
                    errors.Add(CommonErrors.NotAllowedAt($"{path}/colours/{theme}", _themes));
                }

                continue;
            }

            errors.AddRange(colours.Keys.Where(name => !Names.Contains(name) && !Same(name)).Select(name => CommonErrors.NotAllowedAt(At(name), Names)));
            errors.AddRange(colours.Where(c => Names.Contains(c.Key) && !Format().IsMatch(c.Value) && !Same(c.Key)).Select(c => CommonErrors.InvalidFormatAt(At(c.Key), "#rrggbb")));

            var known = chosen!.Skin == stored?.Skin ? Poor(stored.Skin, theme, Known(before)).Select(p => p.Name).ToHashSet(StringComparer.Ordinal) : [];
            errors.AddRange(Poor(chosen.Skin, theme, Known(colours)).Where(p => !known.Contains(p.Name) || !Same(p.Name))
                .Select(p => RegistryErrors.ColourUnreadableAt(At(p.Name), p.Ratio, p.Needed)));
        }

        return errors;
    }

    /// <summary>The colour of every state and priority at the site, as its screens show it: the one of the skin where the site has none that can be used.</summary>
    /// <param name="appearance">The appearance of the site.</param>
    /// <param name="theme"><c>dark</c> or <c>light</c>.</param>
    /// <returns><c>#rrggbb</c> by name.</returns>
    public static IReadOnlyDictionary<string, string> Signals(SiteAppearance? appearance, string theme)
    {
        var usable = Usable(appearance?.Skin, theme, appearance?.Colours?.GetValueOrDefault(theme));
        return _signals[theme].ToDictionary(s => s.Name, s => usable.GetValueOrDefault(s.Name, s.Sign), StringComparer.Ordinal);
    }

    internal static Dictionary<string, string> Usable(string? skin, string theme, IReadOnlyDictionary<string, string>? own)
    {
        var left = Known(own);
        while (Poor(skin, theme, left) is { Count: > 0 } poor)
        {
            foreach (var (name, _, _) in poor)
            {
                left.Remove(name);
            }
        }

        return left;
    }

    /// <summary>The colours that cannot be used, each with its worst pair; areas first. A state is not blamed for an area that cannot be used itself.</summary>
    internal static IReadOnlyList<(string Name, double Ratio, double Needed)> Poor(string? skin, string theme, IReadOnlyDictionary<string, string> own)
    {
        if (own.Count == 0)
        {
            return [];
        }

        var look = Skins.Root.GetProperty("skins").GetProperty(skin is not null && Skins.Names.Contains(skin) ? skin : Skins.Standard).GetProperty(theme);
        string Of(string name) => look.GetProperty("colours").GetProperty(name).GetString()!;
        var on = Backgrounds(look, own);
        var poor = new List<(string Name, double Ratio, double Needed)>();
        void Check(string name, (string Colour, double Needed)[] pairs, string[] areas)
        {
            var failed = pairs.SelectMany(p => areas.Select(a => (Ratio: Contrast(p.Colour, a), p.Needed))).Where(p => p.Ratio < p.Needed).OrderBy(p => p.Ratio / p.Needed).ToList();
            if (failed.Count > 0)
            {
                poor.Add((name, failed[0].Ratio, failed[0].Needed));
            }
        }

        (string, double)[] inked = [(Of("text"), Text), (Of("text-muted"), Text), (Of("accent"), Text), (Of("control"), Sign),
            .. _signals[theme].Where(s => !own.ContainsKey(s.Name)).SelectMany(s => new[] { (s.Fg, Text), (s.Sign, Sign) })];
        foreach (var area in _areas.Where(own.ContainsKey))
        {
            Check(area, inked, on[area]);
        }

        var left = own.Where(c => !poor.Exists(p => p.Name == c.Key)).ToDictionary(c => c.Key, c => c.Value, StringComparer.Ordinal);
        string[] everywhere = [.. Backgrounds(look, left).Values.SelectMany(a => a)];
        foreach (var (name, _, _) in _signals[theme].Where(s => own.ContainsKey(s.Name)))
        {
            Check(name, [(own[name], Sign)], everywhere);
        }

        return poor;
    }

    /// <summary>Everything text and signs lie on, by the area it belongs to; empty for what a site cannot change (cards, tables, menus).</summary>
    private static Dictionary<string, string[]> Backgrounds(JsonElement look, IReadOnlyDictionary<string, string> own)
    {
        string Of(string name) => look.GetProperty("colours").GetProperty(name).GetString()!;
        string[] grounds = own.TryGetValue("ground", out var chosen)
            ? [chosen]
            : [.. Colour().Matches(look.GetProperty("ground").GetString()!).Select(m => m.Value).Where(c => c.Length == 7)];
        string[] cards = [Of("surface"), Of("surface-raised"), Of("selected")];
        string[] frame = [.. grounds.Select(g => Over(Of("frame"), g))];
        var on = _areas.ToDictionary(a => a, a => own.TryGetValue(a, out var colour) ? [colour] : frame, StringComparer.Ordinal);
        on["ground"] = [.. grounds, .. frame, .. grounds.Select(g => Over(Of("menu"), g))];
        on[string.Empty] = [.. cards, .. cards.Append(Of("text")).Select(c => Over(Of("menu"), c))];
        return on;
    }

    private static (string Name, string Sign, string Fg)[] SignalsOf(string theme) =>
        [.. new[] { ("states", "state-"), ("priorities", "prio-") }.SelectMany(kind => Skins.Root.GetProperty("signals").GetProperty(theme).GetProperty(kind.Item1)
            .EnumerateObject().Select(s => (kind.Item2 + s.Name, s.Value.GetProperty("sign").GetString()!, s.Value.GetProperty("fg").GetString()!)))];

    /// <summary>The names this version knows, with a colour it can read.</summary>
    private static Dictionary<string, string> Known(IReadOnlyDictionary<string, string>? own) =>
        (own ?? FrozenDictionary<string, string>.Empty).Where(c => Names.Contains(c.Key) && Format().IsMatch(c.Value)).ToDictionary(c => c.Key, c => c.Value, StringComparer.Ordinal);

    /// <summary>A colour that may be see-through (<c>#rrggbbaa</c>) over an opaque one.</summary>
    private static string Over(string colour, string under)
    {
        var share = colour.Length == 9 ? Part(colour, 7) / 255d : 1;
        int Mixed(int at) => (int)Math.Floor((Part(colour, at) * share) + (Part(under, at) * (1 - share)) + 0.5);
        return $"#{Mixed(1):x2}{Mixed(3):x2}{Mixed(5):x2}";
    }

    private static double Contrast(string a, string b)
    {
        var (x, y) = (Luminance(a), Luminance(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private static double Luminance(string colour)
    {
        double Linear(int at)
        {
            var c = Part(colour, at) / 255d;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Linear(1)) + (0.7152 * Linear(3)) + (0.0722 * Linear(5));
    }

    private static int Part(string colour, int at) => int.Parse(colour.AsSpan(at, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    [GeneratedRegex("^#[0-9a-fA-F]{6}\\z")]
    private static partial Regex Format();

    [GeneratedRegex("#[0-9a-fA-F]+")]
    private static partial Regex Colour();
}
