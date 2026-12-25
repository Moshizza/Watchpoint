using Watchpoint.Kernel.Results;

namespace Watchpoint.Identity.Contracts;

/// <summary>What a step of the test of a provider gave.</summary>
public enum ProviderTestOutcome
{
    /// <summary>The step worked.</summary>
    Passed,

    /// <summary>The step did not work.</summary>
    Failed,

    /// <summary>Nothing is known about it: a step before failed, or it cannot be tested without a person who signs in.</summary>
    NotChecked,
}

/// <summary>One step of the test (spec IDN §8.1).</summary>
/// <param name="Step"><c>connect</c>, <c>account</c>, <c>users</c>, <c>person</c> (LDAP); <c>discovery</c>, <c>keys</c>, <c>client</c> (OpenID Connect).</param>
/// <param name="Outcome">What it gave.</param>
/// <param name="Reason">Why it failed: <c>unreachable</c>, <c>timeout</c>, <c>certificate</c>, <c>refused</c>, <c>credentials</c>, <c>baseUnknown</c>, <c>notFound</c>, <c>ambiguous</c>, <c>invalidAnswer</c>.</param>
public sealed record ProviderTestStep(string Step, ProviderTestOutcome Outcome, string? Reason = null);

/// <summary>The steps on one server of a provider.</summary>
/// <param name="Address">Its address.</param>
/// <param name="Steps">The steps, in order.</param>
public sealed record ProviderTestServer(string Address, IReadOnlyList<ProviderTestStep> Steps);

/// <summary>What the directory says about a person, as a sign-in would read it.</summary>
/// <param name="DisplayName">The name.</param>
/// <param name="Email">The e-mail address.</param>
/// <param name="Phone">The telephone number.</param>
/// <param name="Groups">The groups, at most 100.</param>
/// <param name="GroupCount">How many groups there are.</param>
/// <param name="Mappings">The positions of the mappings that match, from 0.</param>
public sealed record ProviderTestPerson(string? DisplayName, string? Email, string? Phone, IReadOnlyList<string> Groups, int GroupCount, IReadOnlyList<int> Mappings);

/// <summary>The result of a test.</summary>
/// <param name="Passed">Whether no step of any server failed.</param>
/// <param name="Servers">The servers, in the order of the settings; one for OpenID Connect.</param>
/// <param name="Person">The person looked for, when one was found.</param>
public sealed record ProviderTestResult(bool Passed, IReadOnlyList<ProviderTestServer> Servers, ProviderTestPerson? Person);

/// <summary>Tests the settings of an identity provider, saved or not, without a sign-in and without changing anything (spec IDN §8.1).</summary>
public interface IIdentityProviderTester
{
    /// <summary>Runs the test. Administrators only; audited <c>identity.providerTested</c>.</summary>
    /// <param name="id">The saved provider the settings belong to, or <see langword="null"/> for a new one.</param>
    /// <param name="draft">The settings.</param>
    /// <param name="secret">The secret; <see langword="null"/> for the stored one, which is used only with the addresses and the account it was stored with.</param>
    /// <param name="login">A login to look for in a directory, or <see langword="null"/>.</param>
    /// <param name="ctx">Who tests.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The result, or an error when the settings are not valid or the caller is no administrator.</returns>
    Task<Result<ProviderTestResult>> TestAsync(Guid? id, IdentityProviderDraft draft, string? secret, string? login, ChangeContext ctx, CancellationToken ct);
}
