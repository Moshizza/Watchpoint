namespace Watchpoint.Testing.Containers;

/// <summary>
/// Container images used by the test fixtures, pinned by digest (spec TST §5.1). Updated only by the
/// dependency-upgrade task, never ad hoc; keep the PostgreSQL major version equal to the bundled one.
/// </summary>
public static class ContainerImages
{
    /// <summary>PostgreSQL 17 with TimescaleDB 2.31.0.</summary>
    public const string TimescaleDb =
        "timescale/timescaledb:2.31.0-pg17@sha256:b56a3f51991df1f79d0c1a0841cad5c5fa8058fdd6a3ee6886394a6d4c174538";

    /// <summary>NATS server 2.15.2 (started with JetStream enabled).</summary>
    public const string Nats =
        "nats:2.15.2-alpine@sha256:afae2fdbe2e326c65e1246cb83b9d05d319188734f3bd577ac8072daae78a10f";

    /// <summary>Toxiproxy 2.13.0, to cut the network between a remote integration host and the node (IHO-I-011).</summary>
    public const string Toxiproxy =
        "ghcr.io/shopify/toxiproxy:2.13.0@sha256:5d3dae09bc185dcc5ff6cf43abf6062a4a720aff0c4306a471e773acdcd107aa";

    /// <summary>OpenLDAP 2.4 (osixia/openldap 1.5.0), for the directory sign-in tests (IDN-I-007…IDN-I-012).</summary>
    public const string OpenLdap =
        "osixia/openldap:1.5.0@sha256:18742e9c449c9c1afe129d3f2f3ee15fb34cc43e5f940a20f3399728f41d7c28";

    /// <summary>Keycloak 26.8.2, the OpenID provider of the OIDC sign-in tests (IDN-I-009, IDN-I-010).</summary>
    public const string Keycloak =
        "keycloak/keycloak:26.8.2@sha256:b12c63c23040beff917078db3d32acfefae21383dc96362cd4b47dd7a9e3ec43";
}
