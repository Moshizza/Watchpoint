namespace Watchpoint.Api.Contracts;

/// <summary>Node facts for <c>GET /api/v1/system/info</c> (spec API §6), registered by the host.</summary>
/// <param name="NodeId">The node id.</param>
/// <param name="NodeName">The node name.</param>
/// <param name="Environment">The environment, lower case.</param>
/// <param name="Version">The product version.</param>
/// <param name="Features">The enabled modules.</param>
/// <param name="Urls">The node's public URLs (client failover).</param>
/// <param name="DesktopSignInPort">
/// The port of the desktop mTLS sign-in listener (HST §4.1 <c>Http:DesktopSignIn:Port</c>), or <see langword="null"/> when the node has
/// none; <c>POST /api/v1/auth/desktop/sign-in</c> is served on that port only (DSK §11.1).
/// </param>
public sealed record SystemInfo(Guid NodeId, string NodeName, string Environment, string Version, IReadOnlyList<string> Features, IReadOnlyList<string> Urls,
    int? DesktopSignInPort = null);

/// <summary>Supplies the site name of <c>/system/info</c> (registered by the registry module; absent → <see langword="null"/>).</summary>
public interface ISiteNameProvider
{
    /// <summary>The site name in the default culture, or <see langword="null"/> before the site exists.</summary>
    /// <returns>The name.</returns>
    string? GetSiteName();
}

/// <summary>How the product looks at the site.</summary>
/// <param name="Skin">The name of the skin.</param>
/// <param name="Colours">The colours the site has chosen on top of it, by theme and name (spec REG §4).</param>
public sealed record AppearanceInfo(string Skin, IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? Colours = null);

/// <summary>Supplies how the product looks at the site (registered by the host; absent → the standard look).</summary>
public interface ISiteAppearanceProvider
{
    /// <summary>The look of the site, or <see langword="null"/> for the standard one.</summary>
    /// <returns>The look.</returns>
    AppearanceInfo? GetAppearance();
}
