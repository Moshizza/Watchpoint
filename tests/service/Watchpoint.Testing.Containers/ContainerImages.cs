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

    /// <summary>PostgreSQL 16 with TimescaleDB 2.31.0 (nightly storage matrix only).</summary>
    public const string TimescaleDbPg16 =
        "timescale/timescaledb:2.31.0-pg16@sha256:322ae364eca3321cf2a48f1ef31213b87843413b3cf8feeebf54e999a26bb731";

    /// <summary>PostgreSQL 18 with TimescaleDB 2.31.0 (nightly storage matrix only).</summary>
    public const string TimescaleDbPg18 =
        "timescale/timescaledb:2.31.0-pg18@sha256:0fcff5761363809d1242f2261a3482197b5a5337407f8b97a976fb174206d579";

    /// <summary>The environment variable choosing the PostgreSQL major version of the fixture: <c>16</c>, <c>17</c> or <c>18</c>.</summary>
    public const string PostgresMajorVariable = "WATCHPOINT_TEST_POSTGRES_MAJOR";

    /// <summary>
    /// Gets the PostgreSQL image of the fixture: <see cref="TimescaleDb"/> (the bundled major) unless
    /// <see cref="PostgresMajorVariable"/> names another supported major (spec TST §5.1).
    /// </summary>
    /// <exception cref="InvalidOperationException">The variable names an unsupported major version.</exception>
    public static string Postgres => Environment.GetEnvironmentVariable(PostgresMajorVariable) switch
    {
        null or "" or "17" => TimescaleDb,
        "16" => TimescaleDbPg16,
        "18" => TimescaleDbPg18,
        var other => throw new InvalidOperationException($"{PostgresMajorVariable}={other}: supported majors are 16, 17 and 18."),
    };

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

    /// <summary>Mailpit (MIT), a MailHog-compatible SMTP test server with an HTTP API (spec NOT-I-001, NOT-I-004).</summary>
    public const string Mailpit =
        "axllent/mailpit:v1.34.1@sha256:1c0beb8db617aa61841cfcbb166529a6c246f606059038e3b0bf08d609fbfb3d";

    /// <summary>Eclipse Mosquitto 2.0.20, an MQTT broker (spec MQTT-I-001…MQTT-I-006).</summary>
    public const string Mosquitto =
        "eclipse-mosquitto:2.0.20@sha256:21421af7b32bf9ce508e9090c8eb13bb81f410ca778dc205506180a6f862d0eb";

    /// <summary>MediaMTX 1.23.0 (MIT), the RTSP server of a camera (RTSP-I-001).</summary>
    public const string MediaMtx =
        "bluenviron/mediamtx:1.23.0@sha256:f4834aaaae8fc4ddd120c19e2355d970a3d261202a9050c4fa69e56c55ef8b4a";
}
