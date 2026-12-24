using System.IO.Compression;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Files.Internal.Validation;

/// <summary>
/// A strict check of a PDF without a PDF library (spec FIL §6.3): scripts and launch actions are refused, in the file and
/// inside its compressed streams; what cannot be read (encryption, other filters) is refused too.
/// </summary>
internal sealed class PdfValidator : IFileValidator
{
    private const int MaxFileBytes = 64 * 1024 * 1024;
    private const int MaxStreams = 10_000;
    private const int MaxDepth = 100;
    private const int MaxDictionaryTokens = 10_000;
    private const long MinInflatedBytes = 8 * 1024 * 1024;
    private const long MaxInflatedBytes = 256 * 1024 * 1024;
    private const int InflateRatio = 30;

    private static readonly (string Name, string Check)[] _forbidden =
    [
        // A script needs an action (/S /JavaScript or /Rendition; RichMediaExecute runs Flash code) or a 3D stream's
        // OnInstantiate. Not /JS: three bytes turn up by chance in image data.
        ("JavaScript", "javascript"), ("Rendition", "javascript"), ("RichMediaExecute", "javascript"), ("OnInstantiate", "javascript"),
        ("Launch", "launch"), ("XFA", "xfa"), ("Encrypt", "encrypted"),

        // Encodings that could spell any of these out of sight.
        ("LZWDecode", "filter"), ("ASCII85Decode", "filter"), ("ASCIIHexDecode", "filter"), ("RunLengthDecode", "filter"), ("Crypt", "filter"),
    ];

    private static readonly HashSet<string> _imageFilters = new(StringComparer.Ordinal)
    {
        "/DCTDecode", "/DCT", "/CCITTFaxDecode", "/CCF", "/JBIG2Decode", "/JPXDecode",
    };

    public IReadOnlySet<string> ContentTypes { get; } = new HashSet<string>(StringComparer.Ordinal) { "application/pdf" };

    public async ValueTask<Result<ValidatedFile>> ValidateAsync(Stream content, NewFile file, CancellationToken ct)
    {
        if (content.Length > MaxFileBytes)
        {
            return ContentRefused.By("size");
        }

        var bytes = new byte[content.Length];
        await content.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        return Check(bytes, ct) is { } refused
            ? ContentRefused.By(refused)
            : new ValidatedFile(null, new Dictionary<string, string>());
    }

    private static string? Check(byte[] bytes, CancellationToken ct)
    {
        ReadOnlySpan<byte> pdf = bytes;
        var tail = pdf[Math.Max(0, pdf.Length - 1024)..];
        if (tail.IndexOf("%%EOF"u8) < 0 || pdf.LastIndexOf("startxref"u8) < 0)
        {
            return "structure";
        }

        if ((FindForbidden(pdf) ?? CheckDictionaries(pdf)) is { } found)
        {
            return found;
        }

        var budget = Math.Clamp((long)bytes.Length * InflateRatio, MinInflatedBytes, MaxInflatedBytes);
        var streams = 0;
        for (var at = 0; ; at += 6)
        {
            ct.ThrowIfCancellationRequested();
            var next = pdf[at..].IndexOf("stream"u8);
            if (next < 0)
            {
                return null;
            }

            at += next;

            // The keyword, not "endstream", and followed by an end of line.
            var data = at + 6;
            if (data < pdf.Length && pdf[data] == '\r')
            {
                data++;
            }

            if ((at >= 3 && pdf.Slice(at - 3, 3).SequenceEqual("end"u8)) || data >= pdf.Length || pdf[data] != '\n' && pdf[data - 1] != '\r')
            {
                continue;
            }

            if (pdf[data] == '\n')
            {
                data++;
            }

            // Every place that looks like a stream, whatever its dictionary says and wherever it sits.
            if (++streams > MaxStreams)
            {
                return "structure";
            }

            if (IsZlib(pdf[data..]) && Inflate(bytes, data, ref budget, ct) is { } inside)
            {
                return inside;
            }
        }
    }

    private static bool IsZlib(ReadOnlySpan<byte> data) => data.Length > 2 && (data[0] & 0x0F) == 8 && ((data[0] << 8) | data[1]) % 31 == 0;

    private static string? Inflate(byte[] bytes, int offset, ref long budget, CancellationToken ct)
    {
        using var zlib = new ZLibStream(new MemoryStream(bytes, offset, bytes.Length - offset), CompressionMode.Decompress);

        // Chunks overlap by more than a name, so one cut in two is still seen.
        const int Overlap = 64;
        var buffer = new byte[65536 + Overlap];
        var kept = 0;
        try
        {
            int read;
            while ((read = zlib.Read(buffer, kept, buffer.Length - kept)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                budget -= read;
                if (budget < 0)
                {
                    return "inflate_limit";
                }

                var length = kept + read;
                if (FindForbidden(buffer.AsSpan(0, length)) is { } found)
                {
                    return found;
                }

                kept = Math.Min(Overlap, length);
                buffer.AsSpan(length - kept, kept).CopyTo(buffer);
            }

            return null;
        }
        catch (InvalidDataException)
        {
            return "structure";
        }
    }

    // Every name in the bytes, with its #xx escapes undone.
    private static string? FindForbidden(ReadOnlySpan<byte> bytes)
    {
        Span<char> name = stackalloc char[20];
        for (var at = bytes.IndexOf((byte)'/'); at >= 0; at = Next(bytes, at))
        {
            var length = ReadName(bytes[(at + 1)..], name, out _);
            foreach (var (forbidden, check) in _forbidden)
            {
                if (length >= 0 && name[..length].SequenceEqual(forbidden))
                {
                    return check;
                }
            }
        }

        return null;

        static int Next(ReadOnlySpan<byte> bytes, int at)
        {
            var next = bytes[(at + 1)..].IndexOf((byte)'/');
            return next < 0 ? -1 : at + 1 + next;
        }
    }

    // The length of the name, or -1 when it is longer than any the caller looks for.
    private static int ReadName(ReadOnlySpan<byte> bytes, Span<char> name, out int consumed)
    {
        var length = 0;
        var tooLong = false;
        for (consumed = 0; consumed < bytes.Length && !IsDelimiter(bytes[consumed]); consumed++)
        {
            var c = (char)bytes[consumed];
            if (c == '#' && consumed + 2 < bytes.Length && char.IsAsciiHexDigit((char)bytes[consumed + 1]) && char.IsAsciiHexDigit((char)bytes[consumed + 2]))
            {
                c = (char)((HexValue(bytes[consumed + 1]) << 4) | HexValue(bytes[consumed + 2]));
                consumed += 2;
            }

            if (length < name.Length)
            {
                name[length++] = c;
            }
            else
            {
                tooLong = true;
            }
        }

        return tooLong ? -1 : length;
    }

    private static int HexValue(byte c) => c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10;

    private static bool IsSpace(byte c) => c is 0 or 9 or 10 or 12 or 13 or 32;

    private static bool IsDelimiter(byte c) => IsSpace(c) || c is (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']'
        or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%';

    // Reads the file as tokens, so that comments and strings cannot pose as structure, and checks every dictionary. The
    // data of a stream is stepped over; it is looked at above.
    private static string? CheckDictionaries(ReadOnlySpan<byte> pdf)
    {
        var open = new Stack<List<string>>();
        Span<char> name = stackalloc char[64];
        var i = 0;
        while (i < pdf.Length)
        {
            var c = pdf[i];
            string token;
            if (IsSpace(c))
            {
                i++;
                continue;
            }

            if (c == '%')
            {
                while (i < pdf.Length && pdf[i] is not ((byte)'\r' or (byte)'\n'))
                {
                    i++;
                }

                continue;
            }

            if (c == '(')
            {
                var depth = 0;
                do
                {
                    if (pdf[i] == '\\')
                    {
                        i++;
                    }
                    else if (pdf[i] == '(')
                    {
                        depth++;
                    }
                    else if (pdf[i] == ')')
                    {
                        depth--;
                    }

                    i++;
                }
                while (depth > 0 && i < pdf.Length);
                if (depth > 0)
                {
                    return "structure";
                }

                token = "()";
            }
            else if (c == '/')
            {
                var length = ReadName(pdf[(i + 1)..], name, out var consumed);
                token = "/" + (length < 0 ? "?" : new string(name[..length]));
                i += consumed + 1;
            }
            else if (i + 1 < pdf.Length && c is (byte)'<' or (byte)'>' && pdf[i + 1] == c)
            {
                i += 2;
                if (c == '<')
                {
                    if (open.Count >= MaxDepth)
                    {
                        return "structure";
                    }

                    open.Push([]);
                    continue;
                }

                if (!open.TryPop(out var dictionary))
                {
                    return "structure";
                }

                if (CheckDictionary(dictionary) is { } refused)
                {
                    return refused;
                }

                token = "<<>>";
            }
            else if (c is (byte)'[' or (byte)']' or (byte)'{' or (byte)'}' or (byte)')' or (byte)'>')
            {
                i++;
                token = ((char)c).ToString();
            }
            else if (c == '<')
            {
                var end = pdf[i..].IndexOf((byte)'>');
                if (end < 0)
                {
                    return "structure";
                }

                i += end + 1;
                token = "<>";
            }
            else
            {
                var start = i++;
                while (i < pdf.Length && !IsDelimiter(pdf[i]))
                {
                    i++;
                }

                var word = pdf[start..i];
                if (open.Count == 0 && word.SequenceEqual("stream"u8))
                {
                    var end = pdf[i..].IndexOf("endstream"u8);
                    if (end < 0)
                    {
                        return "structure";
                    }

                    i += end + "endstream".Length;
                    continue;
                }

                token = "x";
            }

            if (open.TryPeek(out var current))
            {
                if (current.Count >= MaxDictionaryTokens)
                {
                    return "structure";
                }

                current.Add(token);
            }
        }

        return open.Count == 0 ? null : "structure";
    }

    private static string? CheckDictionary(List<string> tokens)
    {
        var at = tokens.IndexOf("/Filter");
        if (at < 0)
        {
            return null;
        }

        if (at != tokens.LastIndexOf("/Filter") || at + 1 >= tokens.Count)
        {
            return "filter";
        }

        // Objects packed in a stream are only readable when nothing rearranges the bytes after inflating them.
        if (tokens.Contains("/ObjStm") && (tokens.Contains("/DecodeParms") || tokens.Contains("/DP")))
        {
            return "filter";
        }

        var values = tokens[at + 1] == "["
            ? tokens.Skip(at + 2).TakeWhile(t => t != "]").ToList()
            : [tokens[at + 1]];

        // Allowed: Flate, one image codec, or Flate then an image codec. An indirect reference is none of these.
        var flate = values.Count > 0 && values[0] is "/FlateDecode" or "/Fl";
        var rest = flate ? values.Skip(1).ToList() : values;
        return values.Count > 0 && (rest.Count == 0 || (rest.Count == 1 && _imageFilters.Contains(rest[0]))) ? null : "filter";
    }
}
