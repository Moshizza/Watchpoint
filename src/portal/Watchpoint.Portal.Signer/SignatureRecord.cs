using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Watchpoint.Portal.Signer;

/// <summary>One signature in the signer's file.</summary>
internal sealed record SignatureEntry(DateTimeOffset At, string KeyId, string LicenceId, int Version, string PayloadHash);

/// <summary>
/// Every signature that the signer made, one line of JSON each. The signer only adds to the file. With it the signer knows, also after a
/// restart, which content has which licence number, and how many signatures it made in the last hour.
/// </summary>
internal sealed class SignatureRecord : IDisposable
{
    private readonly FileStream _file;
    private readonly Dictionary<(string LicenceId, int Version), string> _signed = [];
    private readonly Queue<DateTimeOffset> _times = new();

    public SignatureRecord(string path)
    {
        IsNew = !File.Exists(path);

        // A second signer on the same file does not start. On Linux only None is a lock that keeps others out.
        _file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            var bytes = new byte[_file.Length];
            _file.ReadExactly(bytes);

            // A last line without its end was cut off while it was written, and its signature was never given away.
            var length = Array.LastIndexOf(bytes, (byte)'\n') + 1;
            _file.SetLength(length);
            foreach (var line in Encoding.UTF8.GetString(bytes, 0, length).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                Remember(JsonSerializer.Deserialize<SignatureEntry>(line, JsonSerializerOptions.Web) ?? throw new InvalidDataException("The signature file has an empty line."));
            }
        }
        catch
        {
            _file.Dispose();
            throw;
        }
    }

    /// <summary>Whether there was no file yet: right for the first start only.</summary>
    public bool IsNew { get; }

    public static string Hash(byte[] payload) => Convert.ToHexStringLower(SHA256.HashData(payload));

    /// <summary>Whether another content was signed under this number.</summary>
    public bool HasOther(string licenceId, int version, string hash) => _signed.TryGetValue((licenceId, version), out var known) && known != hash;

    public int Since(DateTimeOffset time) => _times.Count(t => t > time);

    /// <summary>Adds the entry; it is on the disk when this returns.</summary>
    public void Add(SignatureEntry entry)
    {
        _file.Seek(0, SeekOrigin.End);
        _file.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entry, JsonSerializerOptions.Web) + "\n"));
        _file.Flush(flushToDisk: true);
        Remember(entry);
    }

    public void Dispose() => _file.Dispose();

    private void Remember(SignatureEntry entry)
    {
        if (HasOther(entry.LicenceId, entry.Version, entry.PayloadHash))
        {
            throw new InvalidDataException($"The signature file has two contents for {entry.LicenceId} v{entry.Version}.");
        }

        _signed[(entry.LicenceId, entry.Version)] = entry.PayloadHash;
        _times.Enqueue(entry.At);
        while (_times.Peek() < entry.At.AddDays(-1))
        {
            _times.Dequeue();
        }
    }
}
