using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Files.Internal.Validation;

/// <summary>
/// The own allow-list sanitiser (spec FIL §6.4): a new document is built from the allowed elements and attributes only; what
/// is not on a list is left out with everything below it.
/// </summary>
internal sealed partial class SvgSanitizer : IFileValidator
{
    private const int MaxDepth = 200;
    private const int MaxElements = 200_000;
    private const long MaxExpandedElements = 1_000_000;

    private static readonly XNamespace _svg = "http://www.w3.org/2000/svg";
    private static readonly XNamespace _xlink = "http://www.w3.org/1999/xlink";

    private static readonly HashSet<string> _elements = new(StringComparer.Ordinal)
    {
        "svg", "g", "defs", "symbol", "use", "path", "rect", "circle", "ellipse", "line", "polyline", "polygon", "text", "tspan",
        "title", "desc", "linearGradient", "radialGradient", "stop", "clipPath", "mask", "pattern", "image", "style",
    };

    private static readonly HashSet<string> _attributes = new(StringComparer.Ordinal)
    {
        "id", "class", "style", "x", "y", "x1", "y1", "x2", "y2", "cx", "cy", "r", "rx", "ry", "fx", "fy", "fr", "width", "height",
        "d", "points", "transform", "viewBox", "preserveAspectRatio", "version", "fill", "fill-opacity", "fill-rule", "stroke",
        "stroke-width", "stroke-opacity", "stroke-linecap", "stroke-linejoin", "stroke-miterlimit", "stroke-dasharray",
        "stroke-dashoffset", "opacity", "color", "display", "visibility", "overflow", "clip-path", "clip-rule", "mask",
        "font-family", "font-size", "font-weight", "font-style", "font-variant", "text-anchor", "dominant-baseline",
        "alignment-baseline", "baseline-shift", "letter-spacing", "word-spacing", "text-decoration", "direction", "unicode-bidi",
        "writing-mode", "dx", "dy", "rotate", "textLength", "lengthAdjust", "offset", "stop-color", "stop-opacity",
        "gradientUnits", "gradientTransform", "spreadMethod", "clipPathUnits", "maskUnits", "maskContentUnits", "patternUnits",
        "patternContentUnits", "patternTransform", "vector-effect", "shape-rendering", "text-rendering", "image-rendering",
        "paint-order",
    };

    // CSS functions that cannot load anything; url() is checked on its own.
    private static readonly HashSet<string> _functions = new(StringComparer.OrdinalIgnoreCase)
    {
        "url", "rgb", "rgba", "hsl", "hsla", "hwb", "lab", "lch", "var", "calc", "translate", "translateX", "translateY", "rotate",
        "scale", "scaleX", "scaleY", "skewX", "skewY", "matrix", "not", "nth-child", "nth-of-type",
    };

    public IReadOnlySet<string> ContentTypes { get; } = new HashSet<string>(StringComparer.Ordinal) { "image/svg+xml" };

    public async ValueTask<Result<ValidatedFile>> ValidateAsync(Stream content, NewFile file, CancellationToken ct)
    {
        var removed = 0;
        var output = new MemoryStream();
        try
        {
            // First without building anything: a deeply nested or huge document must not reach the tree.
            if (!await WithinLimitsAsync(content, ct).ConfigureAwait(false))
            {
                return ContentRefused.By("limits");
            }

            content.Position = 0;
            using var reader = Reader(content);
            var source = await XDocument.LoadAsync(reader, LoadOptions.PreserveWhitespace, ct).ConfigureAwait(false);
            var root = source.Root!;
            if (root.Name.LocalName != "svg" || (root.Name.Namespace != _svg && root.Name.Namespace != XNamespace.None))
            {
                return ContentRefused.By("root");
            }

            var clean = Copy(root, ref removed)!;
            if (!Expands(clean))
            {
                return ContentRefused.By("expansion");
            }

            var settings = new XmlWriterSettings { Async = true, OmitXmlDeclaration = true, Encoding = new UTF8Encoding(false) };
            var writer = XmlWriter.Create(output, settings);
            await using (writer.ConfigureAwait(false))
            {
                await clean.WriteToAsync(writer, ct).ConfigureAwait(false);
            }
        }

        // What the XML reader, tree and writer throw for input they cannot take: a refusal, never a failed request.
        catch (Exception ex) when (ex is XmlException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return ContentRefused.By("xml");
        }

        output.Position = 0;
        return new ValidatedFile(output, new Dictionary<string, string>
        {
            ["sanitised"] = "true",
            ["removed"] = removed.ToString(CultureInfo.InvariantCulture),
        });
    }

    private static XmlReader Reader(Stream content) => XmlReader.Create(content,
        new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, CloseInput = false });

    private static async Task<bool> WithinLimitsAsync(Stream content, CancellationToken ct)
    {
        using var reader = Reader(content);
        var elements = 0;
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (reader.NodeType == XmlNodeType.Element && (++elements > MaxElements || reader.Depth > MaxDepth))
            {
                return false;
            }
        }

        return true;
    }

    private static XElement? Copy(XElement element, ref int removed)
    {
        var name = element.Name.LocalName;
        if ((element.Name.Namespace != _svg && element.Name.Namespace != XNamespace.None) || !_elements.Contains(name)
            || (name == "style" && (element.HasElements || !IsSafeCss(element.Value))))
        {
            removed++;
            return null;
        }

        var copy = new XElement(_svg + name);
        foreach (var attribute in element.Attributes().Where(a => !a.IsNamespaceDeclaration))
        {
            if (Allowed(name, attribute) is not { } kept)
            {
                removed++;
            }
            else if (copy.Attribute(kept.Name) is not { } earlier)
            {
                copy.Add(kept);
            }
            else
            {
                // href and xlink:href both become href; the plain one wins, as in browsers.
                removed++;
                if (attribute.Name.Namespace == XNamespace.None)
                {
                    earlier.Value = kept.Value;
                }
            }
        }

        // An image with nothing left to show is dropped.
        if (name == "image" && copy.Attribute("href") is null)
        {
            removed++;
            return null;
        }

        foreach (var node in element.Nodes())
        {
            if (node is XElement child)
            {
                if (Copy(child, ref removed) is { } kept)
                {
                    copy.Add(kept);
                }
            }
            else if (node is XText text)
            {
                copy.Add(new XText(text.Value));
            }
        }

        return copy;
    }

    private static XAttribute? Allowed(string element, XAttribute attribute)
    {
        var name = attribute.Name;
        var value = attribute.Value;
        if (name == XNamespace.Xml + "space" || name == XNamespace.Xml + "lang")
        {
            return new XAttribute(name, value);
        }

        if (name.LocalName == "href" && (name.Namespace == XNamespace.None || name.Namespace == _xlink))
        {
            var allowed = element switch
            {
                "use" or "pattern" or "linearGradient" or "radialGradient" => LocalReference().IsMatch(value),
                "image" => IsSafeRaster(value),
                _ => false,
            };
            return allowed ? new XAttribute("href", value) : null;
        }

        return name.Namespace == XNamespace.None && _attributes.Contains(name.LocalName) && IsSafeCss(value)
            ? new XAttribute(name, value)
            : null;
    }

    // Escapes and comments can spell url() in ways no list sees, so a value with one is refused; so are at-rules, and every
    // function that is not listed. url() may only point into the document.
    private static bool IsSafeCss(string value)
    {
        if (value.Contains('\\') || value.Contains('@') || value.Contains("/*", StringComparison.Ordinal)
            || value.Contains("javascript:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        for (var open = value.IndexOf('('); open >= 0; open = value.IndexOf('(', open + 1))
        {
            var start = open;
            while (start > 0 && (char.IsAsciiLetterOrDigit(value[start - 1]) || value[start - 1] is '-' or '_'))
            {
                start--;
            }

            var function = value[start..open];
            if (function.Length > 0 && !_functions.Contains(function))
            {
                return false;
            }

            if (function.Equals("url", StringComparison.OrdinalIgnoreCase)
                && !value.AsSpan(open + 1).TrimStart().TrimStart("\"'").StartsWith("#"))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSafeRaster(string value)
    {
        var match = RasterData().Match(value);
        if (!match.Success)
        {
            return false;
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(match.Groups[1].Value);
        }
        catch (FormatException)
        {
            return false;
        }

        return ImageValidator.Read(new MemoryStream(bytes)) is var (width, height) && ImageValidator.Check(width, height) is null;
    }

    // What a renderer builds: every use repeats its target. A cycle or an explosion is refused.
    private static bool Expands(XElement root)
    {
        var byId = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var element in root.DescendantsAndSelf())
        {
            if (element.Attribute("id")?.Value is { } id)
            {
                byId.TryAdd(id, element);
            }
        }

        var sizes = new Dictionary<XElement, long>();
        var open = new HashSet<XElement>();
        long Size(XElement element, int depth)
        {
            if (sizes.TryGetValue(element, out var known))
            {
                return known;
            }

            if (depth > MaxDepth * 2 || !open.Add(element))
            {
                return MaxExpandedElements + 1;
            }

            long size = 1;
            if (element.Name == _svg + "use" && element.Attribute("href")?.Value is { } href && byId.TryGetValue(href[1..], out var target))
            {
                size += Size(target, depth + 1);
            }

            foreach (var child in element.Elements())
            {
                if (size > MaxExpandedElements)
                {
                    break;
                }

                size += Size(child, depth + 1);
            }

            open.Remove(element);
            sizes[element] = size;
            return size;
        }

        return Size(root, 0) <= MaxExpandedElements;
    }

    [GeneratedRegex(@"^#[^\s#()'""]+\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex LocalReference();

    [GeneratedRegex(@"^data:image/(?:png|jpeg);base64,([A-Za-z0-9+/=\s]+)\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 5000)]
    private static partial Regex RasterData();
}
