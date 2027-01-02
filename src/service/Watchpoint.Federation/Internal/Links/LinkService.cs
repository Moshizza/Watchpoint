using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Federation.Contracts;
using Watchpoint.Federation.Internal.Pairing;
using Watchpoint.Federation.Internal.Storage;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Secrets.Contracts;

namespace Watchpoint.Federation.Internal.Links;

/// <summary>An invitation just made: <paramref name="Text"/> is shown once and not stored.</summary>
internal sealed record CreatedInvitation(FederationLink Link, string Text);

/// <summary>Invites, pairs, confirms, suspends and revokes links (spec FED §4).</summary>
internal sealed class LinkService(
    LinkStore links,
    LocalSite site,
    ISiteCertificateService certificates,
    IPairingClient client,
    IFederationListener listener,
    IFederationLicence licence,
    FederationOptions options,
    IUserDirectory users,
    IAuditSink audit,
    TimeProvider time,
    ILogger<LinkService> logger)
{
    private const int PairRequestsPerMinute = 10;
    private readonly RequestWindows _windows = new(PairRequestsPerMinute, time);

    /// <summary>Invites another site. This site will listen, the other one will dial.</summary>
    public async Task<Result<CreatedInvitation>> InviteAsync(string? name, FederationRole role, UserId actor, CancellationToken ct)
    {
        if (!Invitation.IsName(name))
        {
            return InvalidName(name);
        }

        if (role == FederationRole.Central && !licence.AllowsCentral)
        {
            return FedErrors.CentralNotLicensed();
        }

        var now = time.GetUtcNow();
        var invitation = new Invitation(FederationLinkId.From(Guid.CreateVersion7(now)), Opposite(role), site.Id, Shown(site.Name), FederationListener.PublicAddresses(options),
            certificates.GetCaCertificate().RawData, RandomNumberGenerator.GetBytes(Invitation.SecretSize), now + options.InvitationLifetime);
        var added = await links.AddAsync(new LinkRecord
        {
            Id = invitation.Link.Value,
            Name = name!.Trim(),
            Role = (short)role,
            Status = (short)FederationLinkStatus.Invited,
            Addresses = JsonSerializer.Serialize(invitation.Addresses),
            SecretHash = Invitation.Hash(invitation.Secret),
            InvitationExpiresAt = invitation.ExpiresAt,
            CreatedAt = now,
            CreatedBy = actor.Value,
        }, ct).ConfigureAwait(false);
        if (!added.TryGetValue(out var link, out var error))
        {
            return error;
        }

        await listener.SyncAsync(ct).ConfigureAwait(false);
        FederationLog.Invited(logger, link.Id.Value, invitation.ExpiresAt);
        await AuditAsync("linkInvited", link, Person(actor), ct).ConfigureAwait(false);
        return new CreatedInvitation(link, invitation.Write());
    }

    public Result<Invitation> Read(string? text) => Invitation.TryRead(text, time.GetUtcNow(), out var invitation) ? invitation : FedErrors.InvitationInvalid();

    /// <summary>Pairs this site with the one that made the invitation, once the administrator has compared its fingerprint.</summary>
    public async Task<Result<FederationLink>> AcceptAsync(string? text, string? name, string? fingerprint, UserId actor, CancellationToken ct)
    {
        if (!Read(text).TryGetValue(out var invitation, out var unreadable))
        {
            return unreadable;
        }

        if (!Invitation.IsName(name))
        {
            return InvalidName(name);
        }

        if (!Same(fingerprint, LinkTrust.Fingerprint(invitation.Ca)))
        {
            return FedErrors.FingerprintMismatch();
        }

        if (invitation.Role == FederationRole.Central && !licence.AllowsCentral)
        {
            return FedErrors.CentralNotLicensed();
        }

        var own = certificates.GetCaCertificate().RawData;
        if (CheckPeer(invitation.Link, invitation.Site.Value, invitation.SiteName, invitation.Ca) is { } refused)
        {
            return refused;
        }

        var answered = await client.PairAsync(invitation, new PairRequest(invitation.Link.Value, invitation.Secret, site.Id.Value, Shown(site.Name), own), ct).ConfigureAwait(false);
        if (!answered.TryGetValue(out var answer, out var unreachable))
        {
            return unreachable;
        }

        if (answer.Error is { } code)
        {
            return code switch
            {
                FedErrors.InvitationExpiredCode => FedErrors.InvitationExpired(),
                FedErrors.LoopDetectedCode => FedErrors.LoopDetected(),
                FedErrors.LinkExistsCode => FedErrors.LinkExists(invitation.SiteName),
                FedErrors.RateLimitedCode => FedErrors.RateLimited(Math.Clamp(answer.RetryAfterSeconds ?? 60, 1, 3600)),
                _ => FedErrors.InvitationInvalid(),
            };
        }

        // From here the other site knows this one. When something fails here, the same invitation gets the same answer again.
        UserId? identity = null;
        if (invitation.Role == FederationRole.Child)
        {
            var ensured = await EnsureIdentityAsync(invitation.Link, invitation.SiteName, actor, ct).ConfigureAwait(false);
            if (!ensured.TryGetValue(out var user, out var error))
            {
                return error;
            }

            identity = user;
        }

        var now = time.GetUtcNow();
        var added = await links.AddAsync(new LinkRecord
        {
            Id = invitation.Link.Value,
            Name = name!.Trim(),
            Role = (short)invitation.Role,
            Status = (short)FederationLinkStatus.Paired,
            Dials = true,
            Addresses = JsonSerializer.Serialize(invitation.Addresses),
            PeerSiteId = invitation.Site.Value,
            PeerName = invitation.SiteName,
            PeerCa = invitation.Ca,
            IdentityUserId = identity?.Value,
            CreatedAt = now,
            CreatedBy = actor.Value,
            PairedAt = now,
        }, ct).ConfigureAwait(false);
        if (added.TryGetValue(out var link, out _))
        {
            await PairedAsync(link, Person(actor), ct).ConfigureAwait(false);
        }

        return added;
    }

    /// <summary>The other site uses an invitation of this one. Before the secret is right, every refusal is the same.</summary>
    public async Task<PairAnswer> PairAsync(PairRequest? request, IPAddress? from, CancellationToken ct)
    {
        var address = RequestWindows.NameOf(from);
        if (_windows.Refuse(address) is { } seconds)
        {
            FederationLog.PairRefused(logger, address, FedErrors.RateLimitedCode);
            return new PairAnswer(FedErrors.RateLimitedCode, null, seconds);
        }

        var now = time.GetUtcNow();
        var again = false;
        var changed = request is not { Secret.Length: Invitation.SecretSize }
            ? FedErrors.InvitationInvalid()
            : await links.ChangeAsync(FederationLinkId.From(request.Link), null, record =>
            {
                var status = (FederationLinkStatus)record.Status;
                if (record is not { SecretHash: { } hash, InvitationExpiresAt: { } expires, Dials: false }
                    || status is not (FederationLinkStatus.Invited or FederationLinkStatus.Unconfirmed or FederationLinkStatus.Paired)
                    || !CryptographicOperations.FixedTimeEquals(Invitation.Hash(request.Secret), hash))
                {
                    return FedErrors.InvitationInvalid();
                }

                if (expires <= now)
                {
                    return FedErrors.InvitationExpired();
                }

                if (status != FederationLinkStatus.Invited)
                {
                    // Used already: only the same site gets its answer again, which the network may have lost.
                    again = record.PeerSiteId == request.Site && record.PeerCa is { } known && request.Ca is { } sent && known.AsSpan().SequenceEqual(sent);
                    return again ? Result.Success() : FedErrors.InvitationInvalid();
                }

                if (request.Site == Guid.Empty || !Invitation.IsName(request.Name) || !LinkTrust.IsAuthority(request.Ca, now))
                {
                    return FedErrors.InvitationInvalid();
                }

                if (CheckPeer(FederationLinkId.From(record.Id), request.Site, request.Name!, request.Ca!) is { } refused)
                {
                    return refused;
                }

                // A central site only reads what the child decides to send. A child lets somebody in: a person looks at who it is first.
                record.Status = (short)((FederationRole)record.Role == FederationRole.Child ? FederationLinkStatus.Unconfirmed : FederationLinkStatus.Paired);
                record.PeerSiteId = request.Site;
                record.PeerName = request.Name;
                record.PeerCa = request.Ca;
                record.PairedAt = now;
                return Result.Success();
            }, ct).ConfigureAwait(false);

        if (!changed.TryGetValue(out var link, out var error))
        {
            FederationLog.PairRefused(logger, address, error.Code.Value);
            // Whether there is such a link is nobody's business who does not know its secret.
            return new PairAnswer(error.Kind == ErrorKind.NotFound ? FedErrors.InvitationInvalidCode : error.Code.Value, null, null);
        }

        if (!again)
        {
            await PairedAsync(link, AuditActor.System("site:" + link.Peer!.Name), ct).ConfigureAwait(false);
        }

        return new PairAnswer(null, Shown(site.Name), null);
    }

    /// <summary>An administrator of this child has compared the fingerprint of the central site that used the invitation.</summary>
    public async Task<Result<FederationLink>> ConfirmAsync(FederationLinkId id, string? fingerprint, UserId actor, CancellationToken ct)
    {
        if (links.Find(id)?.Link is not { } link)
        {
            return FedErrors.LinkNotFound(id);
        }

        if (link.Status != FederationLinkStatus.Unconfirmed || link.Peer is not { } peer)
        {
            return FedErrors.LinkStatus(link.Status);
        }

        if (!Same(fingerprint, peer.CaFingerprint))
        {
            return FedErrors.FingerprintMismatch();
        }

        var ensured = await EnsureIdentityAsync(id, peer.Name, actor, ct).ConfigureAwait(false);
        if (!ensured.TryGetValue(out var identity, out var error))
        {
            return error;
        }

        return await SetStatusAsync(id, FederationLinkStatus.Paired, "linkConfirmed", actor, [FederationLinkStatus.Unconfirmed], r => r.IdentityUserId = identity.Value, ct)
            .ConfigureAwait(false);
    }

    public Task<Result<FederationLink>> SuspendAsync(FederationLinkId id, UserId actor, CancellationToken ct) =>
        SetStatusAsync(id, FederationLinkStatus.Suspended, "linkSuspended", actor, [FederationLinkStatus.Paired], null, ct);

    public Task<Result<FederationLink>> ResumeAsync(FederationLinkId id, UserId actor, CancellationToken ct) =>
        SetStatusAsync(id, FederationLinkStatus.Paired, "linkResumed", actor, [FederationLinkStatus.Suspended], null, ct);

    /// <summary>Ends the trust in the other site for good, and the identity it acted as.</summary>
    public async Task<Result<FederationLink>> RevokeAsync(FederationLinkId id, UserId actor, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var revoked = await SetStatusAsync(id, FederationLinkStatus.Revoked, "linkRevoked", actor,
            [FederationLinkStatus.Unconfirmed, FederationLinkStatus.Paired, FederationLinkStatus.Suspended], r =>
            {
                r.RevokedAt = now;
                r.SecretHash = null;
            }, ct).ConfigureAwait(false);
        if (revoked.TryGetValue(out var link, out _) && link.Identity is { } identity && users.Get(identity).TryGetValue(out var user, out _) && user.Enabled)
        {
            var disabled = await users.UpdateAsync(identity, new UserUpdate(Enabled: false), user.Version, Context(actor), ct).ConfigureAwait(false);
            if (!disabled.IsSuccess)
            {
                return disabled.Error;
            }
        }

        return revoked;
    }

    public async Task<Result<FederationLink>> UpdateAsync(FederationLinkId id, string? name, IReadOnlyList<string>? addresses, long version, UserId actor, CancellationToken ct)
    {
        if (name is not null && !Invitation.IsName(name))
        {
            return InvalidName(name);
        }

        if (addresses is not null && (addresses.Count is 0 or > 16 || !addresses.All(Invitation.IsAddress)))
        {
            return CommonErrors.ValidationFailed([CommonErrors.InvalidFormatAt("/addresses", "https://host:port")]);
        }

        var changed = await links.ChangeAsync(id, version, record =>
        {
            if (addresses is not null && !record.Dials)
            {
                return CommonErrors.ValidationFailed([CommonErrors.NotAllowedAt("/addresses", [])]);
            }

            record.Name = name?.Trim() ?? record.Name;
            record.Addresses = addresses is null ? record.Addresses : JsonSerializer.Serialize(addresses);
            return Result.Success();
        }, ct).ConfigureAwait(false);
        if (changed.TryGetValue(out var link, out _))
        {
            await AuditAsync("linkChanged", link, Person(actor), ct).ConfigureAwait(false);
        }

        return changed;
    }

    /// <summary>Takes back an invitation, or forgets a revoked link and its identity.</summary>
    public async Task<Result> DeleteAsync(FederationLinkId id, UserId actor, CancellationToken ct)
    {
        var link = links.Find(id)?.Link;
        var deleted = await links.DeleteAsync(id, r => (FederationLinkStatus)r.Status is FederationLinkStatus.Invited or FederationLinkStatus.Revoked
            ? Result.Success()
            : FedErrors.LinkStatus((FederationLinkStatus)r.Status), ct).ConfigureAwait(false);
        if (!deleted.IsSuccess || link is null)
        {
            return deleted;
        }

        await AuditAsync("linkDeleted", link, Person(actor), ct).ConfigureAwait(false);
        return link.Identity is { } identity && users.Get(identity).IsSuccess ? await users.DeleteAsync(identity, Context(actor), ct).ConfigureAwait(false) : deleted;
    }

    private async Task<Result<FederationLink>> SetStatusAsync(FederationLinkId id, FederationLinkStatus status, string verb, UserId actor, FederationLinkStatus[] from,
        Action<LinkRecord>? also, CancellationToken ct)
    {
        var changed = await links.ChangeAsync(id, null, record =>
        {
            if (!from.Contains((FederationLinkStatus)record.Status))
            {
                return FedErrors.LinkStatus((FederationLinkStatus)record.Status);
            }

            record.Status = (short)status;
            also?.Invoke(record);
            return Result.Success();
        }, ct).ConfigureAwait(false);
        if (changed.TryGetValue(out var link, out _))
        {
            FederationLog.StatusChanged(logger, id.Value, status);
            await AuditAsync(verb, link, Person(actor), ct).ConfigureAwait(false);
        }

        return changed;
    }

    /// <summary>Another site, no link with it yet, and not this one under another address or a copy of it.</summary>
    private Error? CheckPeer(FederationLinkId link, Guid peer, string name, byte[] ca)
    {
        if (peer == site.Id.Value || certificates.GetCaCertificate().RawDataMemory.Span.SequenceEqual(ca))
        {
            return FedErrors.LoopDetected();
        }

        return links.Entries.Any(e => e.Link.Id == link ? e.Link.Peer is not null : e.Link.Status != FederationLinkStatus.Revoked && e.Link.Peer?.Site.Value == peer)
            ? FedErrors.LinkExists(name)
            : null;
    }

    /// <summary>The identity of the link: one for each, without any right until somebody gives it some, and never another account.</summary>
    private async Task<Result<UserId>> EnsureIdentityAsync(FederationLinkId link, string peer, UserId actor, CancellationToken ct)
    {
        var login = "federation-" + link.Value.ToString("N");
        return users.FindByLogin(login).TryGetValue(out var existing, out _) && existing is { Kind: UserKind.Federation, Enabled: true }
            ? existing.Id
            : await users.CreateAsync(new NewUser(login, peer, Kind: UserKind.Federation, AuthSource: AuthSource.None), null, Context(actor), ct).ConfigureAwait(false);
    }

    private async Task PairedAsync(FederationLink link, AuditActor actor, CancellationToken ct)
    {
        FederationLog.Paired(logger, link.Id.Value, link.Peer!.Site.Value, link.Peer.CaFingerprint, link.Status);
        await AuditAsync("linkPaired", link, actor, ct).ConfigureAwait(false);
    }

    private async Task AuditAsync(string verb, FederationLink link, AuditActor actor, CancellationToken ct) =>
        await audit.WriteAsync(new AuditRecord(new AuditAction("federation." + verb), AuditOutcome.Success, actor, [new AuditObjectRef("federation.link", link.Id.Value)], null,
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["name"] = link.Name,
                ["role"] = JsonNamingPolicy.CamelCase.ConvertName(link.Role.ToString()),
                ["peer"] = link.Peer?.Name,
                ["peerSite"] = link.Peer?.Site.Value,
                ["fingerprint"] = link.Peer?.CaFingerprint,
                ["addresses"] = link.Addresses,
            }), AuditSeverity.Sensitive), ct).ConfigureAwait(false);

    private AuditActor Person(UserId id) => AuditActor.User(id.Value, users.Get(id).TryGetValue(out var user, out _) ? user.DisplayName : id.Value.ToString("D"));

    private static ChangeContext Context(UserId actor) => new(actor, "federation");

    private static FederationRole Opposite(FederationRole role) => role == FederationRole.Central ? FederationRole.Child : FederationRole.Central;

    /// <summary>The name of this site as another one accepts it.</summary>
    private static string Shown(string name)
    {
        var clean = string.Concat(name.Where(c => !char.IsControl(c)).Take(Invitation.MaxName));
        return string.IsNullOrWhiteSpace(clean) ? "Watchpoint" : clean;
    }

    /// <summary>People may copy a fingerprint with spaces or colons.</summary>
    private static bool Same(string? typed, string fingerprint) =>
        typed is not null && string.Equals(string.Concat(typed.Where(char.IsAsciiLetterOrDigit)), fingerprint, StringComparison.OrdinalIgnoreCase);

    private static Error InvalidName(string? name) =>
        CommonErrors.ValidationFailed([string.IsNullOrWhiteSpace(name) ? CommonErrors.RequiredAt("/name") : CommonErrors.TooLongAt("/name", Invitation.MaxName)]);
}
