namespace Watchpoint.Federation.Contracts;

/// <summary>The settings of the federation (<c>Federation:*</c>, spec FED §11).</summary>
public sealed record FederationOptions
{
    /// <summary>
    /// Gets the listeners for other sites (<c>Federation:Urls</c>): https only. They open only while a link of this site needs them, so a site without
    /// links has no open port.
    /// </summary>
    public IReadOnlyList<string> Urls { get; init; } = ["https://0.0.0.0:7445"];

    /// <summary>
    /// Gets the addresses other sites reach this one by (<c>Federation:PublicAddresses</c>), in the order they try them, of every node. Empty:
    /// <c>https://&lt;machine&gt;:&lt;port&gt;</c> of each listener; in a cluster of several nodes it must be set before this site can invite.
    /// </summary>
    public IReadOnlyList<string> PublicAddresses { get; init; } = [];

    /// <summary>Gets how long an invitation is valid (<c>Federation:InvitationLifetime</c>).</summary>
    public TimeSpan InvitationLifetime { get; init; } = TimeSpan.FromHours(24);
}
