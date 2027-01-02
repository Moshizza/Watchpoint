using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Audit.Contracts;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Storage;
using Watchpoint.Licensing.Internal.UsageCalculation;
using Watchpoint.Licensing.Internal.Validation;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Licensing.Internal.Requests;

/// <summary>What the user fills in.</summary>
internal sealed record RequestForm(RequestKind Kind, string? ActivationCode, string? Message, string? Country);

/// <summary>A request as the user sees it: the very text that would leave the site.</summary>
internal sealed record PreparedRequest(Guid Id, RequestKind Kind, string Document, string Sha256, string Status, DateTimeOffset CreatedAt)
{
    /// <summary>The nodes it names with fewer than five parts.</summary>
    public IReadOnlyList<WeakNode> WeakNodes { get; } = WeakNode.In(Document);
}

/// <summary>One line of the request history.</summary>
internal sealed record RequestSummary(Guid Id, RequestKind Kind, string Status, DateTimeOffset CreatedAt, Guid CreatedBy, string? Message);

/// <summary>
/// Licence requests (spec LIC §8). The text is made once, shown, stored, and from then on only copied: what the user
/// saw is what is signed.
/// </summary>
internal sealed class LicenceRequests(
    IDbContextFactory<LicensingDbContext> dbFactory,
    NodeFootprints footprints,
    UsageCalculator usage,
    InstallationIdProvider installation,
    IRegistryReader registry,
    InstallationKey key,
    IAuditSink audit,
    TimeProvider time,
    IClusterMembership? cluster = null)
{
    public const int MaxCode = 100;
    public const int MaxMessage = 2000;

    public const string Prepared = "prepared";
    public const string Saved = "saved";
    public const string Submitted = "submitted";
    public const string Issued = "issued";
    public const string Rejected = "rejected";
    public const string NeedsCorrection = "needsCorrection";
    public const string Refused = "importRefused";
    public const string Abandoned = "abandoned";

    private static readonly string _version =
        typeof(LicenceRequests).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "0.0.0";

    public async Task<Result<PreparedRequest>> PrepareAsync(RequestForm form, UserId user, CancellationToken ct)
    {
        var code = Clean(form.ActivationCode);
        var message = Clean(form.Message);
        var country = Clean(form.Country)?.ToUpperInvariant();
        var field = !Enum.IsDefined(form.Kind) ? "kind"
            : code is not null && (code.Length > MaxCode || code.Any(char.IsControl)) ? "activationCode"
            : message is not null && (message.Length > MaxMessage || message.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))) ? "message"
            : country is not null && (country.Length != 2 || !country.All(char.IsAsciiLetterUpper)) ? "country"
            : null;
        if (field is not null)
        {
            return Error.Create(ErrorKind.Validation, LicensingErrors.RequestInvalid, ("field", field));
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var current = await db.Licences.Where(l => l.Current).Select(l => l.LicenceId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var used = await usage.ComputeAsync(ct).ConfigureAwait(false);
        await footprints.RecordAsync(ct).ConfigureAwait(false);
        // Every member of the cluster is named; one that has written no footprint is said, never left out.
        var members = cluster is null
            ? [(Id: footprints.Self, Name: footprints.Self)]
            : cluster.Members.Where(m => m.State != NodeState.Left).Select(m => (Id: m.Id.ToString(), m.Name)).ToList();
        var known = await footprints.ReadAsync([.. members.Select(m => m.Id)], ct).ConfigureAwait(false);
        var unknown = members.Where(m => !known.ContainsKey(m.Id)).Select(m => m.Name).ToList();
        if (unknown.Count > 0)
        {
            return Error.Create(ErrorKind.Unprocessable, LicensingErrors.RequestNodeUnknown, ("nodes", string.Join(", ", unknown)));
        }

        var now = time.GetUtcNow();
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond));
        var id = Guid.CreateVersion7();
        var site = registry.Site;
        var document = LicenceRequestFile.Canonical(new LicenceRequestDocument(
            LicenceRequestFile.DocumentFormat, id, form.Kind, code, current,
            new RequestSite(site.Name.Default, installation.Current, site.DefaultTimezone, country),
            [.. members.Select(m => known[m.Id])],
            new RequestUsage(used.DeviceUnits, used.DesktopSeats, used.WebSeats, used.MobileUsers, used.Nodes, used.RemoteHosts,
                used.FeaturesKnown ? [.. used.Features.Order(StringComparer.Ordinal)] : null),
            _version, now, message));
        var row = new LicenceRequestRecord
        {
            Id = id,
            Kind = form.Kind.ToString(),
            Document = document,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(document))),
            Status = Prepared,
            CreatedAt = now,
            CreatedBy = user.Value,
        };

        // A preview that was never saved or sent is not history.
        db.Requests.RemoveRange(await db.Requests.Where(r => r.Status == Prepared && r.CreatedBy == user.Value).ToListAsync(ct).ConfigureAwait(false));
        db.Requests.Add(row);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return View(row);
    }

    /// <summary>The <c>.wprq</c> file of a prepared request, signed; every time it is saved is audited.</summary>
    public async Task<Result<string>> SaveFileAsync(Guid id, UserId user, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await db.Requests.AsTracking().FirstOrDefaultAsync(r => r.Id == id, ct).ConfigureAwait(false);
        if (row is null)
        {
            return NotFound();
        }

        var file = await key.SignFileAsync(row.Document, user, ct).ConfigureAwait(false);
        if (!file.IsSuccess)
        {
            return file;
        }

        // Saving a copy of a request that was sent changes nothing of what became of it.
        await db.Requests.Where(r => r.Id == id && r.Status == Prepared)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.Status, Saved), ct).ConfigureAwait(false);
        await audit.WriteAsync(new AuditRecord(new AuditAction("licence.requested"), AuditOutcome.Success,
            AuditActor.User(user.Value, user.ToString()), [], null,
            Element(new JsonObject { ["requestId"] = row.Id, ["kind"] = row.Kind, ["sha256"] = row.Sha256, ["mode"] = "file" }),
            AuditSeverity.Sensitive), CancellationToken.None).ConfigureAwait(false);
        return file;
    }

    public async Task<Result<PreparedRequest>> GetAsync(Guid id, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await db.Requests.FirstOrDefaultAsync(r => r.Id == id, ct).ConfigureAwait(false);
        return row is null ? NotFound() : View(row);
    }

    public async Task<IReadOnlyList<RequestSummary>> ListAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await db.Requests.Select(r => new { r.Id, r.Kind, r.Status, r.CreatedAt, r.CreatedBy, r.Message }).ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id)
            .Select(r => new RequestSummary(r.Id, Enum.Parse<RequestKind>(r.Kind), r.Status, r.CreatedAt, r.CreatedBy, r.Message))];
    }

    private static PreparedRequest View(LicenceRequestRecord row) =>
        new(row.Id, Enum.Parse<RequestKind>(row.Kind), row.Document, row.Sha256, row.Status, row.CreatedAt);

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static Error NotFound() => Error.Create(ErrorKind.NotFound, LicensingErrors.RequestNotFound);

    internal static JsonElement Element(JsonObject details)
    {
        using var document = JsonDocument.Parse(details.ToJsonString());
        return document.RootElement.Clone();
    }
}
