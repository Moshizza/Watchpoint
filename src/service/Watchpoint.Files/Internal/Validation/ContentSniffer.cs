using System.Text;

namespace Watchpoint.Files.Internal.Validation;

/// <summary>Looks at the bytes of one upload as they pass (spec FIL §6.3): magic numbers, and whether all of it is text.</summary>
internal sealed class ContentSniffer
{
    private const int HeadSize = 512;
    private readonly byte[] _head = new byte[HeadSize];
    private readonly Decoder _utf8 = new UTF8Encoding(false, throwOnInvalidBytes: true).GetDecoder();
    private readonly char[] _chars = new char[4096];
    private int _headLength;
    private bool _text = true;
    private char _first;

    public void Append(ReadOnlySpan<byte> bytes)
    {
        var take = Math.Min(bytes.Length, HeadSize - _headLength);
        bytes[..take].CopyTo(_head.AsSpan(_headLength));
        _headLength += take;
        Decode(bytes, flush: false);
    }

    /// <summary>Call once, after the last byte: a character cut in half is not text.</summary>
    public void Complete() => Decode([], flush: true);

    /// <summary>Whether the content can be of <paramref name="contentType"/>; an unknown type never matches.</summary>
    public bool Matches(string contentType) => contentType switch
    {
        "image/png" => Head.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]),
        "image/jpeg" => Head.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]),
        "application/pdf" => Head.StartsWith("%PDF-"u8),
        "application/zip" or "application/vnd.watchpoint.package" or "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" =>
            Head.StartsWith((ReadOnlySpan<byte>)[0x50, 0x4B, 0x03, 0x04]) || Head.StartsWith((ReadOnlySpan<byte>)[0x50, 0x4B, 0x05, 0x06]),
        "video/mp4" => Head.Length >= 12 && Head[4..8].SequenceEqual("ftyp"u8),
        "image/svg+xml" => _text && _first == '<',
        "application/json" => _text && _first is '{' or '[',
        "text/html" => _text && _first == '<',
        "text/csv" => _text,
        "application/octet-stream" => true,
        _ => false,
    };

    /// <summary>The type the bytes show, when the caller declared none.</summary>
    public string? Detect()
    {
        foreach (var type in (ReadOnlySpan<string>)["image/png", "image/jpeg", "application/pdf", "application/zip", "video/mp4", "image/svg+xml"])
        {
            // Any XML starts like an SVG: without a declared type, one is only taken for it when the tag shows.
            if (Matches(type) && (type != "image/svg+xml" || Head.IndexOf("<svg"u8) >= 0))
            {
                return type;
            }
        }

        return null;
    }

    private ReadOnlySpan<byte> Head => _head.AsSpan(0, _headLength);

    private void Decode(ReadOnlySpan<byte> bytes, bool flush)
    {
        if (!_text)
        {
            return;
        }

        try
        {
            bool completed;
            do
            {
                _utf8.Convert(bytes, _chars, flush, out var used, out var count, out completed);
                bytes = bytes[used..];
                foreach (var c in _chars.AsSpan(0, count))
                {
                    if (c < ' ' && c is not ('\t' or '\r' or '\n' or '\f'))
                    {
                        _text = false;
                        return;
                    }

                    if (_first == default && c != '\uFEFF' && !char.IsWhiteSpace(c))
                    {
                        _first = c;
                    }
                }
            }
            while (!completed);
        }
        catch (DecoderFallbackException)
        {
            _text = false;
        }
    }
}
