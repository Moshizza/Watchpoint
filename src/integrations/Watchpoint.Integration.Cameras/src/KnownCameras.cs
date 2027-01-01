using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Cameras.Onvif;

namespace Watchpoint.Integration.Cameras;

/// <summary>
/// What is known of the cameras, in the store of the connection: after a restart the inventory is complete before the first camera
/// answers. A few cameras share a key; 2,000 cameras stay below the limits of the store (64 KB for a key, 1 MB in all).
/// </summary>
internal sealed class KnownCameras(IConnectionStore store)
{
    private const int Buckets = 64;
    private const int MaxText = 64;
    private static readonly JsonSerializerOptions _json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly ConcurrentDictionary<string, byte[]> _stored = new(StringComparer.Ordinal);

    /// <summary>Reads what is known.</summary>
    public async ValueTask<IReadOnlyDictionary<string, CameraFacts>> LoadAsync(CancellationToken ct)
    {
        var known = new Dictionary<string, CameraFacts>(StringComparer.Ordinal);
        for (var i = 0; i < Buckets; i++)
        {
            if (await store.GetAsync(Key(i), ct).ConfigureAwait(false) is not { } value)
            {
                continue;
            }

            _stored[Key(i)] = value;
            try
            {
                foreach (var (id, facts) in JsonSerializer.Deserialize<Dictionary<string, CameraFacts>>(value, _json) ?? [])
                {
                    known[id] = facts;
                }
            }
            catch (JsonException)
            {
                // The cameras say it again.
            }
        }

        return known;
    }

    /// <summary>Writes what has changed. Cameras that are gone from the settings go from the store.</summary>
    public async ValueTask SaveAsync(IEnumerable<(string Id, CameraFacts Facts)> cameras, CancellationToken ct)
    {
        var buckets = cameras.Where(c => c.Facts != new CameraFacts()).ToLookup(c => Bucket(c.Id));
        for (var i = 0; i < Buckets; i++)
        {
            var value = JsonSerializer.SerializeToUtf8Bytes(buckets[i].OrderBy(c => c.Id, StringComparer.Ordinal).ToDictionary(c => c.Id, c => c.Facts), _json);
            if (buckets[i].Any() ? _stored.TryGetValue(Key(i), out var before) && before.AsSpan().SequenceEqual(value) : !_stored.ContainsKey(Key(i)))
            {
                continue;
            }

            if (buckets[i].Any())
            {
                await store.SetAsync(Key(i), value, ct).ConfigureAwait(false);
                _stored[Key(i)] = value;
            }
            else
            {
                await store.DeleteAsync(Key(i), ct).ConfigureAwait(false);
                _stored.TryRemove(Key(i), out _);
            }
        }
    }

    /// <summary>A text of a camera as it is kept: one line, of at most 64 bytes.</summary>
    public static string? Text(string? text)
    {
        var clean = new StringBuilder();
        var bytes = 0;
        foreach (var rune in (text ?? string.Empty).EnumerateRunes())
        {
            if (Rune.IsControl(rune) || rune == Rune.ReplacementChar)
            {
                continue;
            }

            if ((bytes += rune.Utf8SequenceLength) > MaxText)
            {
                break;
            }

            clean.Append(rune);
        }

        var result = clean.ToString().Trim();
        return result.Length == 0 ? null : result;
    }

    /// <summary>What a camera said of itself, as it is kept.</summary>
    public static DeviceInformation Clean(DeviceInformation information) =>
        new(Text(information.Manufacturer), Text(information.Model), Text(information.Firmware), Text(information.Serial));

    private static string Key(int bucket) => $"cameras.{bucket:00}";

    private static int Bucket(string id) => SHA256.HashData(Encoding.UTF8.GetBytes(id))[0] % Buckets;
}
