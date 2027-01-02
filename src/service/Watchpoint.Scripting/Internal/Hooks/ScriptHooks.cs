using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Audit.Contracts;
using Watchpoint.Automations.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Configuration;
using Watchpoint.Scripting.Internal.Storage;

namespace Watchpoint.Scripting.Internal.Hooks;

/// <summary>A question to the node that runs the scripts.</summary>
/// <param name="Script">The script.</param>
/// <param name="Hook">The name of the webhook.</param>
/// <param name="Header">The signature; <see langword="null"/> asks only whether there is such a webhook.</param>
/// <param name="Body">The body.</param>
internal sealed record HookQuestion(Guid Script, string Hook, string? Header, byte[] Body);

/// <summary>
/// The webhooks of scripts as other systems and administrators meet them, on every node (SCR §8). It looks at the signature, and lets the node that runs the scripts do the
/// rest. Whoever cannot sign learns nothing: no script, no such webhook, no secret and a wrong signature have the same answer; the reason is in the log.
/// </summary>
internal sealed partial class ScriptHooks(IScriptStore store, HookSecrets secrets, HookRuns runs, INodeCalls nodes, IRightsDelegation delegation, IStepUpProofs proofs, IUserNames names,
    TimeProvider time, ILogger<ScriptHooks> logger, IAuditSink? audit = null) : IAsyncDisposable
{
    /// <summary>The largest body.</summary>
    public const int MaxBody = 64 * 1024;

    /// <summary>How long the node that runs the scripts has to answer: the time of a handler, and a little.</summary>
    public static readonly TimeSpan AnsweredWithin = HookRuns.RunsFor + TimeSpan.FromSeconds(5);

    private static readonly TimeSpan _minute = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<(Guid, string), long> _told = new();
    private readonly AuditOutbox _audit = new(audit, time, ex => ScriptingLog.AuditFailed(logger, ex), (action, lost) => ScriptingLog.AuditLost(logger, action, lost));

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => _audit.DisposeAsync();

    /// <summary>The path other systems send to.</summary>
    /// <param name="key">The key of the script.</param>
    /// <param name="hook">The name of the webhook.</param>
    /// <returns>The path.</returns>
    public static string PathOf(string key, string hook) => $"/api/v1/scripts/hooks/{key}/{hook}";

    /// <summary>Takes a request of another system.</summary>
    /// <param name="key">The key of the script, as the path says.</param>
    /// <param name="hook">The name of the webhook, as the path says.</param>
    /// <param name="header">The signature header.</param>
    /// <param name="body">The bytes as they came.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The answer, or why there is none.</returns>
    public async Task<HookAnswer> TakeAsync(string key, string hook, string? header, byte[] body, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        var signature = HookSignature.Parse(header);
        if (signature is null || !signature.IsFresh(time.GetUtcNow()) || !HookName().IsMatch(hook))
        {
            Tell(default, "-", signature is null ? "no signature of the right form" : "signed too long ago, or the clocks differ, or no name of a webhook");
            return HookAnswer.Refused(StatusCodes.Status401Unauthorized, CommonErrorCodes.Unauthenticated.Value);
        }

        var script = await store.FindByKeyAsync(key, ct).ConfigureAwait(false);
        var matches = await secrets.MatchesAsync(script?.Id ?? default, hook, signature, body, ct).ConfigureAwait(false);
        if (script is null || matches != true || !IsEnabled(script))
        {
            Tell(script?.Id ?? default, script?.Key ?? "-", script is null ? "there is no such script" : matches is null ? "no secret was made" : matches == false ? "wrong signature" : "the script is off");
            return HookAnswer.Refused(StatusCodes.Status401Unauthorized, CommonErrorCodes.Unauthenticated.Value);
        }

        return await AskAsync(new HookQuestion(script.Id, hook, header, body), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Makes the secret of a webhook, or another one in its place: the old one counts no more from this moment on. It is shown this once. Whoever has it can start the script,
    /// so whoever makes it needs what a publish of the script needs: every right of its identity, and a fresh proof.
    /// </summary>
    /// <param name="id">The script.</param>
    /// <param name="hook">The name of the webhook.</param>
    /// <param name="proof">The proof.</param>
    /// <param name="user">Who asks for it.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The path and the secret.</returns>
    public async Task<Result<(string Path, string Secret)>> MakeSecretAsync(Guid id, string hook, string? proof, ICurrentUser user, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (await store.FindAsync(id, ct).ConfigureAwait(false) is not { } script)
        {
            return Error.NotFound(CommonErrorCodes.NotFound.Value, ("entity", "script"), ("id", id));
        }

        using var content = JsonDocument.Parse(script.Document);
        var identity = ScriptReader.IdentityOf(content.RootElement);
        if (delegation.Check(user.UserId, identity) is { } refusal)
        {
            return Error.Create(ErrorKind.Forbidden, ScriptErrors.IdentityDelegation, ("identity", names.NameOf(identity) ?? identity.Value.ToString("D")), ("permission", refusal.Permission?.Value), ("reason", refusal.Reason));
        }

        // Only the code of the script says which webhooks there are, when it runs.
        if (!HookName().IsMatch(hook) || await AskAsync(new HookQuestion(id, hook, null, []), ct).ConfigureAwait(false) is not { Status: StatusCodes.Status204NoContent })
        {
            return Error.Conflict(ScriptErrors.HookNotRegistered, ("hook", hook));
        }

        if (proofs.Consume(proof, user.SessionId, time.GetUtcNow()) is { IsSuccess: false } unproven)
        {
            return unproven.Error;
        }

        // From here on it is done, whether the caller still waits or not, and the audit does not take the answer away: the old secret is gone, and only the answer has the new one.
        var secret = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        if (await secrets.SetAsync(id, hook, Encoding.UTF8.GetBytes(secret), CancellationToken.None).ConfigureAwait(false) is { IsSuccess: false } refused)
        {
            return refused.Error;
        }

        if (_audit.IsActive)
        {
            _audit.Add(new AuditRecord(new AuditAction("scripts.hookSecretMade"), AuditOutcome.Success,
                AuditActor.User(user.UserId.Value, names.NameOf(user.UserId) ?? user.UserId.Value.ToString("D"), Enum.Parse<AuditClientKind>(user.ClientKind.ToString()), user.WorkstationId),
                [new AuditObjectRef(ScriptDocuments.Type, id)], null, JsonSerializer.SerializeToElement(new { hook }), AuditSeverity.Sensitive, null, time.GetUtcNow(), Guid.CreateVersion7()));
        }

        return (PathOf(script.Key, hook), secret);
    }

    /// <summary>Asks the node that runs the scripts: this one, if it does.</summary>
    private async Task<HookAnswer> AskAsync(HookQuestion question, CancellationToken ct)
    {
        if (runs.Has(question.Script, question.Hook))
        {
            return await runs.AnswerAsync(question).ConfigureAwait(false);
        }

        var asked = await nodes.CallAsync(HookRuns.Topic, HookRuns.Key, JsonSerializer.SerializeToUtf8Bytes(question), AnsweredWithin, ct).ConfigureAwait(false);
        return asked.TryGetValue(out var answer, out _) ? JsonSerializer.Deserialize<HookAnswer>(answer)! : HookAnswer.Refused(StatusCodes.Status503ServiceUnavailable, ScriptErrors.HostUnavailable);
    }

    private static bool IsEnabled(ScriptRecord script)
    {
        using var content = JsonDocument.Parse(script.Document);
        return ScriptReader.Enabled(content.RootElement);
    }

    /// <summary>Says why a request was refused, once a minute for each reason: whoever tries must not fill the log.</summary>
    private void Tell(Guid script, string key, string reason)
    {
        var now = time.GetTimestamp();
        if (_told.TryGetValue((script, reason), out var last) && time.GetElapsedTime(last, now) < _minute)
        {
            return;
        }

        _told[(script, reason)] = now;
        ScriptingLog.HookRefused(logger, key, reason);
    }

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,62}\z", RegexOptions.CultureInvariant)]
    private static partial Regex HookName();
}
