using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Automations.Internal.History;
using Watchpoint.Automations.Internal.Triggers;
using Watchpoint.Commands.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Automations.Internal.Control;

/// <summary>
/// Starts automations for other systems (spec AUT §6, trigger <c>webhook</c>). Whoever cannot sign learns nothing: an automation that does not exist, one that is off, one
/// without a secret and a wrong signature have the same answer; the reason is in the log.
/// </summary>
/// <param name="catalog">The automations.</param>
/// <param name="runs">The runs.</param>
/// <param name="journal">Their log.</param>
/// <param name="history">The runs that ended.</param>
/// <param name="control">The rights of who makes a secret.</param>
/// <param name="vault">The secrets.</param>
/// <param name="proofs">Uses up proofs.</param>
/// <param name="names">The names of the users.</param>
/// <param name="time">The clock.</param>
/// <param name="logger">The logger.</param>
/// <param name="audit">The audit trail.</param>
internal sealed class AutomationHooks(AutomationCatalog catalog, RunStore runs, RunJournal journal, IRunHistoryStore history, AutomationControl control, ISecretVault vault,
    IStepUpProofs proofs, IUserNames names, TimeProvider time, ILogger<AutomationHooks> logger, IAuditSink? audit = null)
{
    /// <summary>The largest body.</summary>
    public const int MaxBody = 64 * 1024;

    /// <summary>How many signed requests an automation takes within a minute, on each node.</summary>
    public const int MaxPerMinute = 60;

    private const string Module = "Automations";
    private static readonly TimeSpan _window = TimeSpan.FromMinutes(1);
    private static readonly byte[] _nobody = RandomNumberGenerator.GetBytes(43);

    private readonly ConcurrentDictionary<AutomationId, Taken> _taken = new();
    private readonly ConcurrentDictionary<(AutomationId, string), DateTimeOffset> _told = new();

    /// <summary>The path other systems send to.</summary>
    /// <param name="id">The automation.</param>
    /// <returns>The path.</returns>
    public static string PathOf(AutomationId id) => $"/api/v1/automations/hooks/{id.Value:D}";

    /// <summary>
    /// Makes the secret of an automation, or another one in its place: the old one counts no more from this moment on. It is shown this once. Whoever has it can start the
    /// automation, so whoever makes it needs the right to, and a fresh proof.
    /// </summary>
    /// <param name="id">The automation.</param>
    /// <param name="proof">The proof.</param>
    /// <param name="caller">Who asks for it.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The secret.</returns>
    public async Task<Result<string>> MakeSecretAsync(AutomationId id, string? proof, Caller caller, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (catalog.All.GetValueOrDefault(id) is not { Automation: { } automation } live || !control.May(caller.User, AutomationPermissions.ConfigView, live))
        {
            return Error.NotFound(AutomationErrors.AutomationNotFound, ("id", id.Value));
        }

        foreach (var permission in new[] { AutomationPermissions.ConfigEdit, AutomationPermissions.Run })
        {
            if (!control.May(caller.User, permission, live))
            {
                return CommonErrors.Forbidden(PermissionCode.FromTrusted(permission));
            }
        }

        if (automation.Trigger is not Trigger.Webhook)
        {
            return Error.Conflict(AutomationErrors.HookNotWebhook);
        }

        if (proofs.Consume(proof, caller.Session, time.GetUtcNow()) is { IsSuccess: false } unproven)
        {
            return unproven.Error;
        }

        var secret = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var (owner, bytes) = (Owner(id), Encoding.UTF8.GetBytes(secret));
        if (await SecretOfAsync(id, ct).ConfigureAwait(false) is { } known)
        {
            if (await vault.ReplaceAsync(known, owner, bytes, null, ct).ConfigureAwait(false) is { IsSuccess: false } refused)
            {
                return refused.Error;
            }
        }
        else if (!(await vault.CreateAsync($"automations.hook.{id.Value:N}", SecretKind.Token, owner, bytes, null, ct).ConfigureAwait(false)).TryGetValue(out _, out var error))
        {
            return error;
        }

        if (audit is not null)
        {
            await audit.WriteAsync(new AuditRecord(new AuditAction("automations.hookSecretMade"), AuditOutcome.Success,
                AuditActor.User(caller.User.Value, names.NameOf(caller.User) ?? caller.User.Value.ToString("D"), Enum.Parse<AuditClientKind>(caller.Client.ToString()), caller.Workstation),
                [new AuditObjectRef("automations.automation", id.Value)], null, null, AuditSeverity.Sensitive), ct).ConfigureAwait(false);
        }

        return secret;
    }

    /// <summary>Takes a request of another system.</summary>
    /// <param name="id">The automation.</param>
    /// <param name="header">The signature header.</param>
    /// <param name="body">The body.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Success when the run was asked for, now or before.</returns>
    public async Task<Result> TakeAsync(AutomationId id, string? header, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var live = catalog.All.GetValueOrDefault(id);
        var signature = HookSignature.Parse(header);
        var reason = live?.Automation is not { Trigger: Trigger.Webhook } ? "no automation with a webhook" : signature is null ? "no signature of the right form"
            : (now - signature.At).Duration() > HookSignature.Tolerance ? "signed too long ago, or the clocks differ" : null;

        // Always compared: how long a wrong signature takes says nothing about a right one.
        using var secret = reason is null && await SecretOfAsync(id, ct).ConfigureAwait(false) is { } known
            && (await vault.ReadAsync(known, Owner(id), "webhook", ct).ConfigureAwait(false)).TryGetValue(out var value, out _) ? value : null;
        var compared = signature ?? new HookSignature("0", now, null, new byte[32]);
        var matches = secret?.Use(s => compared.Matches(s, body.Span)) ?? (compared.Matches(_nobody, body.Span) && false);
        reason ??= secret is null ? "no secret was made" : !matches ? "wrong signature" : !live!.Automation!.Enabled ? "the automation is off"
            : live.Compiled is null ? "the automation cannot run" : null;
        if (reason is not null)
        {
            Tell(live is null ? default : id, live?.Automation?.Key ?? "-", reason, now);
            return Result.Failure(CommonErrors.Unauthenticated());
        }

        // Only what is signed counts: nobody else can use up the requests of the one who may.
        if (!_taken.GetOrAdd(id, _ => new Taken()).Take(now))
        {
            Tell(id, live!.Automation!.Key, "too many requests", now);
            return Result.Failure(CommonErrors.RateLimited((int)_window.TotalSeconds));
        }

        List<FieldError> errors = [];
        var parameters = live!.Automation!.Trigger.Given;
        if (Declared(body, parameters) is not { } given)
        {
            return Result.Failure(CommonErrors.ValidationFailed([CommonErrors.InvalidFormatAt(string.Empty, "JSON object")]));
        }

        var values = GivenValues.Read(parameters, given, errors);
        if (errors.Count > 0)
        {
            // The body is the parameters.
            return Result.Failure(CommonErrors.ValidationFailed([.. errors.Select(e => e with { Path = e.Path["/parameters".Length..] })]));
        }

        values["time"] = WpValue.Timestamp(now.ToUniversalTime());
        values["request"] = WpValue.String(signature!.Id ?? string.Empty);

        // With an id of the sender, the same event is the same start whenever it is sent again; without one, the same request is.
        var run = signature.Id is { } own ? AutomationRecords.RunOf(id, "hook|id|" + own, DateTimeOffset.UnixEpoch)
            : AutomationRecords.RunOf(id, "hook|v1|" + Convert.ToHexString(signature.Mac), signature.At);
        return await control.WithinAsync<bool>(async token =>
        {
            await journal.CatchUpAsync(token).ConfigureAwait(false);
            if (!runs.Knows(run) && (signature.Id is null || await history.FindAsync(run.Value, token).ConfigureAwait(false) is null))
            {
                await journal.AskAsync(run, new StartRequestedBody(id, live.Version, now, values), token).ConfigureAwait(false);
            }

            return true;
        }, ct).ConfigureAwait(false) is { IsSuccess: false } failed ? Result.Failure(failed.Error) : Result.Success();
    }

    /// <summary>Deletes the secret of an automation that was deleted.</summary>
    /// <param name="id">The automation.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public async Task ForgetAsync(AutomationId id, CancellationToken ct)
    {
        foreach (var secret in await vault.ListAsync(Owner(id), ct).ConfigureAwait(false))
        {
            await vault.DeleteAsync(secret.Id, Owner(id), ct).ConfigureAwait(false);
        }
    }

    private static SecretOwner Owner(AutomationId id) => new(Module, id.Value);

    /// <summary>The secret; of two that were made in the same moment on two nodes, the last one.</summary>
    private async Task<SecretId?> SecretOfAsync(AutomationId id, CancellationToken ct) =>
        (await vault.ListAsync(Owner(id), ct).ConfigureAwait(false)).OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id.Value).FirstOrDefault()?.Id;

    /// <summary>The members of the body that are parameters: other systems send more than is wanted.</summary>
    private static JsonElement? Declared(ReadOnlyMemory<byte> body, IReadOnlyList<Parameter> parameters)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.ValueKind != JsonValueKind.Object ? null
                : JsonSerializer.SerializeToElement(json.RootElement.EnumerateObject().Where(m => parameters.Any(p => p.Name == m.Name)).DistinctBy(m => m.Name).ToDictionary(m => m.Name, m => m.Value));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Says why a request was refused, once a minute for each reason: whoever tries must not fill the log.</summary>
    private void Tell(AutomationId id, string key, string reason, DateTimeOffset now)
    {
        if (_told.TryGetValue((id, reason), out var last) && now - last < _window)
        {
            return;
        }

        _told[(id, reason)] = now;
        AutomationsLog.HookRefused(logger, key, reason);
    }

    /// <summary>The requests of the last minute.</summary>
    private sealed class Taken
    {
        private readonly Queue<DateTimeOffset> _at = new();

        public bool Take(DateTimeOffset now)
        {
            lock (_at)
            {
                while (_at.TryPeek(out var first) && first <= now - _window)
                {
                    _at.Dequeue();
                }

                if (_at.Count >= MaxPerMinute)
                {
                    return false;
                }

                _at.Enqueue(now);
                return true;
            }
        }
    }
}
