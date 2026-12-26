using System.Globalization;
using System.Text;
using System.Text.Json;
using Watchpoint.Audit.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Storage;
using Watchpoint.Video.Internal.Streams;

namespace Watchpoint.Video.Internal.Exports;

/// <summary>What people ask about exports (spec VID §10): rights first, then what the grant asks for, then the row; <see cref="ExportWorker"/> does the rest.</summary>
internal sealed class ExportService(
    VideoRights rights, ICameras cameras, IStepUpProofs proofs, ExportStore store, ExportPasswords passwords, ExportChanges changes, ExportAudit audit, VideoSettings settings, TimeProvider time)
{
    /// <summary>The most cameras of an export.</summary>
    public const int MaxCameras = 16;

    /// <summary>The most exports of a person that did not end.</summary>
    public const int MaxOpen = 20;

    private const int MaxReason = 500;
    private const int MaxPassword = 128;

    public async Task<Result<ExportRecord>> RequestAsync(ExportRequest request, VideoRequester requester, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var now = time.GetUtcNow();
        if (Wrong(request, now) is { } wrong)
        {
            return wrong;
        }

        var ids = request.Cameras.Distinct().Select(DeviceId.From).ToList();
        if (!rights.CheckExport(ids, requester, request.From, now).TryGetValue(out var asks, out var error))
        {
            return error;
        }

        if (request.To - request.From > settings.MaxExportDuration)
        {
            return VideoErrors.ExportTooLongError(settings.MaxExportDuration);
        }

        if (asks.RequireReason && string.IsNullOrWhiteSpace(request.Reason))
        {
            return CommonErrors.ValidationFailed([FieldError.Create("/reason", CommonErrorCodes.ValueRequired)]);
        }

        if (!(await CheckAsync(ids, request, ct).ConfigureAwait(false)).TryGetValue(out var connection, out error))
        {
            return error;
        }

        if (await store.CountOpenAsync(requester.User, ct).ConfigureAwait(false) >= MaxOpen)
        {
            return VideoErrors.ExportLimitReachedError(MaxOpen);
        }

        // Last: a proof is good once.
        if (asks.RequireStepUp && proofs.Consume(request.StepUpToken, requester.Session, now) is { IsSuccess: false } unproven)
        {
            return unproven.Error;
        }

        var export = new ExportRecord
        {
            Id = Guid.CreateVersion7(now),
            Connection = connection.Value,
            Cameras = [.. ids.Select(i => i.Value)],
            From = request.From.ToUniversalTime(),
            To = request.To.ToUniversalTime(),
            Format = request.Format,
            Requester = requester.User.Value,
            Client = requester.Client?.ToString(),
            Reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim(),
            HasPassword = request.Password is not null,
            RequestedAt = now,
        };
        var added = false;
        try
        {
            if (request.Password is { } password)
            {
                if (!(await passwords.KeepAsync(export.Id, password, ct).ConfigureAwait(false)).TryGetValue(out var secret, out error))
                {
                    return error;
                }

                export.Password = secret;
            }

            // Before it can begin: nothing leaves the recorder without a trace.
            await audit.RequestedAsync(export, requester).ConfigureAwait(false);
            await store.AddAsync(export, ct).ConfigureAwait(false);
            added = true;
        }
        finally
        {
            if (!added)
            {
                await passwords.ForgetAsync(export).ConfigureAwait(false);
            }
        }

        changes.Wake();
        return export;
    }

    public Task<Result<Page<ExportRecord>>> ListAsync(VideoRequester requester, PageRequest page, CancellationToken ct) => store.ListAsync(requester.User, page, ct);

    /// <summary>One of the person; those of others are not there.</summary>
    public async Task<Result<ExportRecord>> GetAsync(Guid id, VideoRequester requester, CancellationToken ct) =>
        await store.FindAsync(id, ct).ConfigureAwait(false) is { } export && export.Requester == requester.User.Value ? export : VideoErrors.ExportNotFoundError(id);

    /// <summary>Ends one that did not end yet. The system goes on with it: a connector cannot call one back.</summary>
    public async Task<Result> CancelAsync(Guid id, VideoRequester requester, CancellationToken ct)
    {
        if (!(await GetAsync(id, requester, ct).ConfigureAwait(false)).TryGetValue(out var export, out var error))
        {
            return error;
        }

        if (await store.EndAsync(id, CameraExportState.Cancelled, null, time.GetUtcNow(), ct).ConfigureAwait(false))
        {
            await audit.EndedAsync(export, "video.exportCancelled", null, requester).ConfigureAwait(false);
            changes.Wake();
        }

        return Result.Success();
    }

    public static ExportDto Shown(ExportRecord e) =>
        new(e.Id, e.Cameras, e.From, e.To, e.Format, e.HasPassword, e.Reason, e.State, e.Progress, e.RequestedAt, e.FinishedAt, e.File, e.Name, e.Bytes, e.Sha256, e.Error);

    private static Error? Wrong(ExportRequest request, DateTimeOffset now)
    {
        List<FieldError> wrong = [];
        if (request.Cameras is not { Count: > 0 and <= MaxCameras } ids || ids.Contains(Guid.Empty))
        {
            wrong.Add(FieldError.Create("/cameras", CommonErrorCodes.ValueOutOfRange, ("min", 1L), ("max", (long)MaxCameras)));
        }

        if (request.To <= request.From || request.To > now)
        {
            wrong.Add(FieldError.Create("/to", CommonErrorCodes.ValueOutOfRange));
        }

        if (string.IsNullOrEmpty(request.Format))
        {
            wrong.Add(FieldError.Create("/format", CommonErrorCodes.ValueRequired));
        }

        if (request.Password is { Length: 0 or > MaxPassword })
        {
            wrong.Add(FieldError.Create("/password", CommonErrorCodes.ValueOutOfRange, ("min", 1L), ("max", (long)MaxPassword)));
        }

        if (request.Reason is { Length: > MaxReason })
        {
            wrong.Add(CommonErrors.TooLongAt("/reason", MaxReason));
        }

        return wrong.Count > 0 ? CommonErrors.ValidationFailed(wrong) : null;
    }

    /// <summary>Whether one system can make it.</summary>
    private async Task<Result<ConnectionId>> CheckAsync(IReadOnlyList<DeviceId> ids, ExportRequest request, CancellationToken ct)
    {
        ConnectionId? connection = null;
        foreach (var id in ids)
        {
            if (!cameras.Find(id).TryGetValue(out var found, out var error) || !(await found.Provider.GetCapabilitiesAsync(found.Handle, ct).ConfigureAwait(false)).TryGetValue(out var can, out error))
            {
                return cameras.Shown(id, error);
            }

            if (!can.ExportFormats.Contains(request.Format, StringComparer.Ordinal) || (request.Password is not null && !can.ExportPassword))
            {
                return VideoProviderErrors.UnsupportedError(can.ExportFormats.Contains(request.Format, StringComparer.Ordinal) ? "exportPassword" : "export");
            }

            if ((connection ??= found.Connection) != found.Connection)
            {
                return VideoErrors.ExportSeveralSystemsError();
            }
        }

        return connection!.Value;
    }
}

/// <summary>The password of an export between the request and the start: in the vault, never in the row, and gone once the system has it.</summary>
internal sealed class ExportPasswords(ISecretVault vault, ExportStore store, TimeProvider time)
{
    private const string Module = "video";
    private const string Prefix = "video.export.";

    /// <summary>A request that is being answered, here or on another node, has its password before its row.</summary>
    private static readonly TimeSpan _answered = TimeSpan.FromMinutes(10);

    /// <summary>Longer than an export may wait.</summary>
    private static readonly TimeSpan _life = TimeSpan.FromDays(2);

    public async Task<Result<Guid>> KeepAsync(Guid export, string password, CancellationToken ct) =>
        (await vault.CreateAsync($"{Prefix}{export:N}", SecretKind.Password, new SecretOwner(Module, export), Encoding.UTF8.GetBytes(password), time.GetUtcNow() + _life, ct).ConfigureAwait(false))
            .TryGetValue(out var id, out var error) ? id.Value : error;

    /// <summary>The password, or <see langword="null"/> for an export without one.</summary>
    public async Task<Result<string?>> ReadAsync(ExportRecord export, CancellationToken ct)
    {
        if (!export.HasPassword)
        {
            return Result.Success<string?>(null);
        }

        if (export.Password is not { } id
            || !(await vault.ReadAsync(SecretId.From(id), new SecretOwner(Module, export.Id), "video.export", ct).ConfigureAwait(false)).TryGetValue(out var value, out _))
        {
            return VideoProviderErrors.SourceFailedError();
        }

        using (value)
        {
            return Result.Success<string?>(value.UseAsString(text => text));
        }
    }

    /// <summary>Deletes those that no export has: a node that stopped between the two left them.</summary>
    /// <param name="open">The exports that did not end.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public async Task ClearAsync(IReadOnlyCollection<ExportRecord> open, CancellationToken ct)
    {
        foreach (var secret in await vault.ListAsync(null, ct).ConfigureAwait(false))
        {
            if (secret.Owner.Module == Module && secret.Name.StartsWith(Prefix, StringComparison.Ordinal) && time.GetUtcNow() - secret.CreatedAt > _answered && !open.Any(e => e.Password == secret.Id.Value))
            {
                await vault.DeleteAsync(secret.Id, secret.Owner, ct).ConfigureAwait(false);
            }
        }
    }

    public async Task ForgetAsync(ExportRecord export)
    {
        if (export.Password is { } id)
        {
            await vault.DeleteAsync(SecretId.From(id), new SecretOwner(Module, export.Id), CancellationToken.None).ConfigureAwait(false);
            await store.PasswordGoneAsync(export.Id, CancellationToken.None).ConfigureAwait(false);
        }
    }
}

/// <summary>What the audit trail says about exports: who, which cameras, which time, and the SHA-256 of what they got. Whether there is a password, never which.</summary>
internal sealed class ExportAudit(IAuditSink sink, IUserNames names, ICameras cameras)
{
    public Task RequestedAsync(ExportRecord export, VideoRequester requester) =>
        WriteAsync(export, "video.exportRequested", requester, new() { ["format"] = export.Format, ["password"] = export.HasPassword ? "true" : "false", ["reason"] = export.Reason ?? string.Empty });

    public Task ReadyAsync(ExportRecord export, Files.Contracts.FileInfo file) =>
        WriteAsync(export, "video.exportReady", null, new() { ["file"] = file.Id.Value.ToString("D"), ["bytes"] = file.Size.ToString(CultureInfo.InvariantCulture), ["sha256"] = file.Sha256 });

    public Task EndedAsync(ExportRecord export, string action, string? error, VideoRequester? requester = null) =>
        WriteAsync(export, action, requester, error is null ? [] : new() { ["error"] = error });

    private async Task WriteAsync(ExportRecord export, string action, VideoRequester? requester, Dictionary<string, string> details)
    {
        details["export"] = export.Id.ToString("D");
        details["from"] = export.From.ToString("o", CultureInfo.InvariantCulture);
        details["to"] = export.To.ToString("o", CultureInfo.InvariantCulture);
        var user = UserId.From(export.Requester);
        AuditClientKind? client = Enum.TryParse<AuditClientKind>(export.Client, out var kind) ? kind : null;
        await sink.WriteAsync(new AuditRecord(new AuditAction(action), action == "video.exportFailed" ? AuditOutcome.Failure : AuditOutcome.Success,
            AuditActor.User(user.Value, names.NameOf(user) ?? user.Value.ToString("D"), client, requester?.Workstation, requester?.Address),
            [.. export.Cameras.Select(c => new AuditObjectRef("registry.device", c, cameras.NameOf(DeviceId.From(c))))], null,
            JsonSerializer.SerializeToElement(details, VideoJson.Default.DictionaryStringString)), CancellationToken.None).ConfigureAwait(false);
    }
}
