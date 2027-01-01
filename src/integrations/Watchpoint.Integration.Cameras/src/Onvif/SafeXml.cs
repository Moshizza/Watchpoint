using System.Xml;
using System.Xml.Linq;

namespace Watchpoint.Integration.Cameras.Onvif;

/// <summary>Reads XML of a camera: no DTD, no entity of its own, nothing fetched, and a limit for size and depth.</summary>
internal static class SafeXml
{
    /// <summary>How deep elements may lie in each other.</summary>
    public const int MaxDepth = 64;

    /// <summary>Reads a document.</summary>
    /// <exception cref="CameraException">It is no XML, or not such as is taken here.</exception>
    public static XElement Parse(ReadOnlyMemory<byte> document)
    {
        try
        {
            // The depth first: the tree is only made of what is known to be flat.
            using (var reader = Reader(document))
            {
                while (reader.Read())
                {
                    if (reader.Depth > MaxDepth)
                    {
                        throw new CameraException(CameraFailure.BadAnswer, "depth");
                    }
                }
            }

            using var again = Reader(document);
            return XElement.Load(again);
        }
        catch (Exception ex) when (ex is XmlException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            // Not as the inner exception: its text holds pieces of the document.
            throw new CameraException(CameraFailure.BadAnswer, "xml");
        }
    }

    private static XmlReader Reader(ReadOnlyMemory<byte> document) => XmlReader.Create(new MemoryStream(document.ToArray(), writable: false), new XmlReaderSettings
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = OnvifClient.MaxAnswer,
        MaxCharactersFromEntities = 1024,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
    });

    // Cameras differ in the prefixes and sometimes in the namespaces of their answers: elements are looked for by their local name.

    /// <summary>The first element below with this name, at any depth.</summary>
    public static XElement? First(this XElement? element, string name) => element?.Descendants().FirstOrDefault(e => e.Name.LocalName == name);

    /// <summary>The child with this name.</summary>
    public static XElement? Child(this XElement? element, string name) => element?.Elements().FirstOrDefault(e => e.Name.LocalName == name);

    /// <summary>The children with this name.</summary>
    public static IEnumerable<XElement> Children(this XElement? element, string name) => element?.Elements().Where(e => e.Name.LocalName == name) ?? [];

    /// <summary>The text of an element on one line, cut to a length that fits a name; <see langword="null"/> when there is none.</summary>
    public static string? Text(this XElement? element, int max = 64)
    {
        // Only its own text: an element with children can hold the whole document.
        var text = element?.Nodes().OfType<XText>().FirstOrDefault()?.Value.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var clean = string.Concat(text.Select(c => char.IsControl(c) ? ' ' : c));
        return clean.Length <= max ? clean : clean[..(char.IsHighSurrogate(clean[max - 1]) ? max - 1 : max)];
    }

    /// <summary>The number in an element.</summary>
    public static double? Number(this XElement? element) =>
        double.TryParse(element.Text(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
            ? number : null;

    /// <summary>A token of the camera (attribute <c>token</c>), which goes back to it as it is; <see langword="null"/> when it is missing or too long.</summary>
    public static string? Token(this XElement element) =>
        element.Attributes().FirstOrDefault(a => a.Name.LocalName == "token")?.Value is { Length: > 0 and <= 256 } token ? token : null;
}
