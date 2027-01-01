using System.Text;
using System.Text.Json;
using Watchpoint.Kernel.Results;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Storage;

namespace Watchpoint.Scripting.Internal.Gateway;

/// <summary>What a script keeps (SCR §7 <c>storage</c>, §8). It belongs to the script and needs no right of the identity.</summary>
internal sealed class StorageArea(IScriptStorage storage) : IScriptApiArea
{
    /// <summary>The most bytes of one value, as JSON.</summary>
    public const int MaxValueBytes = 256 * 1024;

    /// <summary>The most keys of one answer.</summary>
    public const int MaxKeys = 1_000;

    /// <summary>A write takes more of the calls than a read: each one is a transaction on the disk that the alarms use too.</summary>
    private const int CostOfWrite = 5;

    public IReadOnlyList<ScriptApiMethod> Methods =>
    [
        new("storage.get", GetAsync),
        new("storage.set", SetAsync, CostOfWrite),
        new("storage.delete", DeleteAsync, CostOfWrite),
        new("storage.list", ListAsync),
    ];

    private async Task<Result<string>> GetAsync(ScriptCall call, CancellationToken ct) =>
        Key(call.Arguments[0], "/0").TryGetValue(out var key, out var error) ? await storage.GetAsync(call.Call.ScriptId, key, ct).ConfigureAwait(false) ?? "null" : error;

    private async Task<Result<string>> SetAsync(ScriptCall call, CancellationToken ct)
    {
        if (!Key(call.Arguments[0], "/0").TryGetValue(out var key, out var error))
        {
            return error;
        }

        var value = call.Arguments[1].GetRawText();
        if (Encoding.UTF8.GetByteCount(value) > MaxValueBytes)
        {
            return Error.Create(ErrorKind.Unprocessable, ScriptErrors.LimitStorageValue, ("kilobytes", MaxValueBytes / 1024));
        }

        return await storage.SetAsync(call.Call.ScriptId, key, value, ct).ConfigureAwait(false)
            ? "null"
            : Error.Create(ErrorKind.Unprocessable, ScriptErrors.LimitStorage, ("megabytes", ScriptStorage.MaxBytes / (1024 * 1024)));
    }

    private async Task<Result<string>> DeleteAsync(ScriptCall call, CancellationToken ct)
    {
        if (!Key(call.Arguments[0], "/0").TryGetValue(out var key, out var error))
        {
            return error;
        }

        await storage.DeleteAsync(call.Call.ScriptId, key, ct).ConfigureAwait(false);
        return "null";
    }

    private async Task<Result<string>> ListAsync(ScriptCall call, CancellationToken ct)
    {
        string? prefix = null;
        string? after = null;
        if (call.Argument(0) is { } first && !Key(first, "/0").TryGetValue(out prefix, out var error))
        {
            return error;
        }

        if (call.Argument(1) is { } options && options.TryGetProperty("after", out var given) && !Key(given, "/1/after").TryGetValue(out after, out error))
        {
            return error;
        }

        return JsonSerializer.Serialize(await storage.ListAsync(call.Call.ScriptId, prefix ?? string.Empty, after, MaxKeys, ct).ConfigureAwait(false));
    }

    /// <summary>A key as the database can keep it: text without a NUL.</summary>
    private static Result<string> Key(JsonElement given, string path) =>
        given.GetString() is { } key && !key.Contains('\0', StringComparison.Ordinal)
            ? key
            : Error.Validation(ScriptErrors.ApiInvalidArguments, [FieldError.Create(path, CommonErrorCodes.ValueInvalidFormat)]);
}
