using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using Watchpoint.Identity.Contracts;
using Watchpoint.Identity.Internal.Audit;
using Watchpoint.Identity.Internal.Directory;
using Watchpoint.Identity.Internal.Oidc;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Identity.Internal.Providers;

/// <summary>
/// The test of a provider (spec IDN §8.1): the same connections, searches and documents as a sign-in, without a password of a person and without
/// an account at the end. Every server is tried, also when the first one works.
/// </summary>
internal sealed class ProviderTester(IdentityProviderStore store, ILdapConnector connector, OidcHttp http, IdentityAuditor auditor, TimeProvider clock) : IIdentityProviderTester
{
    private const int MaxGroups = 100;

    /// <summary>The most tests of one person in a minute: each one knocks at servers.</summary>
    internal const int PerMinute = 10;

    private static readonly TimeSpan _perServer = TimeSpan.FromSeconds(10);
    private readonly Dictionary<Guid, Queue<DateTimeOffset>> _tests = [];

    public async Task<Result<ProviderTestResult>> TestAsync(Guid? id, IdentityProviderDraft draft, string? secret, string? login, ChangeContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(ctx);
        if (store.RequireAdministrator(ctx) is { } denied)
        {
            return denied;
        }

        if (ctx.Actor is { } actor && Wait(actor.Value) is { } seconds)
        {
            return CommonErrors.RateLimited(seconds);
        }

        IdentityProvider? saved = null;
        if (id is { } known && !(await store.GetAsync(known, ct).ConfigureAwait(false)).TryGetValue(out saved, out var missing))
        {
            return missing;
        }

        var stored = string.IsNullOrEmpty(secret) && saved is { HasSecret: true } && IdentityProviderStore.SameTarget(saved, draft);
        var valid = await store.ValidateAsync(draft, stored || !string.IsNullOrEmpty(secret), ct).ConfigureAwait(false);
        if (!valid.IsSuccess)
        {
            return valid.Error;
        }

        List<ProviderTestServer> servers = [];
        ProviderTestPerson? person = null;
        if (draft.Ldap is { } ldap)
        {
            foreach (var address in ldap.Servers)
            {
                using var limit = Limit(ct);
                var (steps, found) = await DirectoryAsync(new Uri(address), ldap, draft.Mappings ?? [], stored ? saved : null, secret, login?.Trim(), limit.Token, ct).ConfigureAwait(false);
                servers.Add(new ProviderTestServer(address, steps));
                person ??= found;
            }
        }
        else
        {
            using var limit = Limit(ct);
            servers.Add(new ProviderTestServer(draft.Oidc!.Issuer, await OpenIdAsync(draft.Oidc, limit.Token, ct).ConfigureAwait(false)));
        }

        var result = new ProviderTestResult(servers.All(s => s.Steps.All(p => p.Outcome != ProviderTestOutcome.Failed)), servers, person);
        await auditor.RecordAsync("identity.providerTested", result.Passed ? IdentityAuditOutcome.Success : IdentityAuditOutcome.Failure, ctx.Actor, null, IdentityAuditSeverity.Sensitive, ct, null,
            ("providerId", id?.ToString()), ("servers", string.Join(", ", servers.Select(s => s.Address))), ("origin", ctx.Origin)).ConfigureAwait(false);
        return result;
    }

    private static CancellationTokenSource Limit(CancellationToken ct)
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_perServer);
        return limit;
    }

    /// <summary>Counts a test; the seconds to wait when the person had the most of this minute.</summary>
    private int? Wait(Guid user)
    {
        var now = clock.GetUtcNow();
        lock (_tests)
        {
            foreach (var (other, times) in _tests.ToList())
            {
                while (times.TryPeek(out var first) && now - first >= TimeSpan.FromMinutes(1))
                {
                    times.Dequeue();
                }

                if (times.Count == 0)
                {
                    _tests.Remove(other);
                }
            }

            if (!_tests.TryGetValue(user, out var mine))
            {
                _tests[user] = mine = new Queue<DateTimeOffset>();
            }

            if (mine.Count >= PerMinute)
            {
                return (int)Math.Ceiling((mine.Peek() + TimeSpan.FromMinutes(1) - now).TotalSeconds);
            }

            mine.Enqueue(now);
            return null;
        }
    }

    private async Task<(IReadOnlyList<ProviderTestStep> Steps, ProviderTestPerson? Person)> DirectoryAsync(
        Uri server, LdapProviderSettings settings, IReadOnlyList<DirectoryGroupMapping> mappings, IdentityProvider? stored, string? secret, string? login,
        CancellationToken limit, CancellationToken ct)
    {
        var steps = new Steps(string.IsNullOrEmpty(login) ? ["connect", "account", "users"] : ["connect", "account", "users", "person"]);
        try
        {
            var connection = await connector.ConnectAsync(server, settings, limit).ConfigureAwait(false);
            await using (connection.ConfigureAwait(false))
            {
                steps.Passed();
                int bound;
                if (stored is null)
                {
                    bound = await connection.BindAsync(settings.BindDn, secret!, limit).ConfigureAwait(false);
                }
                else if ((await store.UseSecretAsync(stored, "ldap-test", s => connection.BindAsync(settings.BindDn, s, limit), limit).ConfigureAwait(false)).TryGetValue(out var binding, out _))
                {
                    bound = await binding.ConfigureAwait(false);
                }
                else
                {
                    return (steps.Failed("credentials"), null);
                }

                if (bound != LdapResultCodes.Success)
                {
                    return (steps.Failed(bound == LdapResultCodes.InvalidCredentials ? "credentials" : "refused"), null);
                }

                steps.Passed();

                // Without a login: whether the base is there and may be read. The filter is one that no login matches.
                var search = await connection.SearchAsync(settings.UserSearchBase, LdapScope.Subtree,
                    LdapAuthenticator.UserFilter(settings, string.IsNullOrEmpty(login) ? "watchpoint-" + Guid.NewGuid().ToString("N") : login), LdapAuthenticator.Wanted(settings), 2, limit)
                    .ConfigureAwait(false);
                if (search.ResultCode is not (LdapResultCodes.Success or LdapResultCodes.SizeLimitExceeded))
                {
                    return (steps.Failed(search.ResultCode == LdapResultCodes.NoSuchObject ? "baseUnknown" : "refused"), null);
                }

                steps.Passed();
                if (string.IsNullOrEmpty(login))
                {
                    return (steps.All, null);
                }

                if (search.Entries.Count != 1)
                {
                    return (steps.Failed(search.Entries.Count == 0 ? "notFound" : "ambiguous"), null);
                }

                var entry = search.Entries[0];
                var (code, groups, _) = await LdapAuthenticator.GroupsAsync(connection, settings, entry, limit).ConfigureAwait(false);
                if (code is not (LdapResultCodes.Success or LdapResultCodes.SizeLimitExceeded))
                {
                    return (steps.Failed(code == LdapResultCodes.NoSuchObject ? "baseUnknown" : "refused"), null);
                }

                steps.Passed();
                var attributes = settings.EffectiveAttributes;
                var matching = ExternalAccountProvisioner.Matching(IdentityProviderKind.Ldap, mappings, groups);
                return (steps.All, new ProviderTestPerson(entry.First(attributes.DisplayName), entry.First(attributes.Email), entry.First(attributes.Phone),
                    [.. groups.Take(MaxGroups)], groups.Count, matching));
            }
        }
        catch (LdapTransportException ex)
        {
            return (steps.Failed(Reason(ex.InnerException ?? ex)), null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (steps.Failed("timeout"), null);
        }
    }

    private async Task<IReadOnlyList<ProviderTestStep>> OpenIdAsync(OidcProviderSettings settings, CancellationToken limit, CancellationToken ct)
    {
        // Whether the provider knows the client shows only when somebody signs in.
        var steps = new Steps(["discovery", "keys", "client"]);
        try
        {
            using var discovery = await ReadAsync(OidcSignInService.DiscoveryUrl(settings), limit).ConfigureAwait(false);
            if (OidcSignInService.Metadata(settings, discovery.RootElement) is not { } metadata)
            {
                return steps.Failed("invalidAnswer");
            }

            steps.Passed();
            using var keys = await ReadAsync(metadata.JwksUri, limit).ConfigureAwait(false);
            return OidcSignInService.SigningKeys(keys.RootElement).Length == 0 ? steps.Failed("invalidAnswer") : steps.Passed();
        }
        catch (JsonException)
        {
            return steps.Failed("invalidAnswer");
        }
        catch (ArgumentException)
        {
            return steps.Failed("invalidAnswer");
        }
        catch (HttpRequestException ex)
        {
            return steps.Failed(ex.StatusCode is null ? Reason(ex.InnerException ?? ex) : "refused");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return steps.Failed("timeout");
        }
    }

    private async Task<JsonDocument> ReadAsync(Uri url, CancellationToken ct)
    {
        using var response = await http.Client.GetAsync(url, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }

    private static string Reason(Exception cause) => cause switch
    {
        AuthenticationException => "certificate",
        OperationCanceledException => "timeout",
        SocketException => "unreachable",
        LdapTransportException => "refused",
        _ => "unreachable",
    };

    /// <summary>The steps of one server; those after a failure stay "not checked".</summary>
    private sealed class Steps(string[] names)
    {
        private readonly ProviderTestStep[] _steps = [.. names.Select(n => new ProviderTestStep(n, ProviderTestOutcome.NotChecked))];
        private int _next;

        public ProviderTestStep[] All => _steps;

        public ProviderTestStep[] Passed()
        {
            _steps[_next] = _steps[_next] with { Outcome = ProviderTestOutcome.Passed };
            _next++;
            return _steps;
        }

        public ProviderTestStep[] Failed(string reason)
        {
            _steps[_next] = _steps[_next] with { Outcome = ProviderTestOutcome.Failed, Reason = reason };
            return _steps;
        }
    }
}
