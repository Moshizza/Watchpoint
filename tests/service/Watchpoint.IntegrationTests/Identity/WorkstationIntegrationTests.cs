using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;
using Watchpoint.Identity.Contracts;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Identity;

/// <summary>Workstations on PostgreSQL (spec IDN §12.1).</summary>
[Trait("layer", "I")]
[Trait("spec", "IDN")]
public sealed class WorkstationIntegrationTests(PostgresContainerFixture postgres) : IAsyncDisposable
{
    private readonly string _data = Directory.CreateTempSubdirectory("wp-wks-i-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync()
    {
        try
        {
            Directory.Delete(_data, recursive: true);
        }
        catch (IOException)
        {
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task IDN_I_014_Workstations_on_PostgreSQL()
    {
        await using var db = await postgres.CreateDatabaseAsync(nameof(WorkstationIntegrationTests), Ct);
        await using var node = await IdentityIntegrationTests.NodeAsync(db, configure: services => services.AddWatchpointSecrets(new ConfigurationBuilder().Build(), o =>
        {
            o.DataDirectory = _data;
            o.NodeId = "node-1";
            o.SiteName = "Workstation site";
            o.MasterKeyProvider = "file";
        }));
        var users = node.Services.GetRequiredService<IUserDirectory>();
        var workstations = node.Services.GetRequiredService<IWorkstationService>();
        var admin = (await users.CreateAsync(new NewUser("wks.admin", "Admin", Administrator: true), "StrongPass123!", new ChangeContext(null, "integration"), Ct)).Value;

        // Code: stored hashed in wp_identity.workstation_enrolment_codes.
        var code = (await workstations.CreateEnrolmentCodeAsync("Control room", 60, admin, Ct)).Value;
        (await ScalarAsync<long>(db.ConnectionString, "SELECT count(*) FROM wp_identity.workstation_enrolment_codes WHERE used_at IS NULL")).ShouldBe(1);

        // Enrolment: the code is consumed once.
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = new CertificateRequest("CN=PC", key, HashAlgorithmName.SHA256).CreateSigningRequestPem();
        var request = new WorkstationEnrolment(code.Code, csr, "PC-1", "linux", "6.8", "1.4.0", Guid.NewGuid().ToString());
        var attempts = await Task.WhenAll(workstations.EnrollAsync(request, Ct), workstations.EnrollAsync(request, Ct));
        attempts.Count(a => a.IsSuccess).ShouldBe(1);
        attempts.Single(a => !a.IsSuccess).Error.Code.Value.ShouldBe("workstation.enrol.invalid_code");
        var enrolled = attempts.Single(a => a.IsSuccess).Value;
        (await ScalarAsync<long>(db.ConnectionString, "SELECT count(*) FROM wp_identity.workstations")).ShouldBe(1);
        (await ScalarAsync<Guid>(db.ConnectionString, "SELECT workstation_id FROM wp_identity.workstation_enrolment_codes")).ShouldBe(enrolled.WorkstationId);

        // List and certificate check.
        var listed = (await workstations.ListAsync(Ct)).ShouldHaveSingleItem();
        (listed.Id, listed.Name, listed.EnrolledBy).ShouldBe((enrolled.WorkstationId, "Control room", admin));
        using var certificate = X509Certificate2.CreateFromPem(enrolled.CertificatePem);
        (await workstations.AuthenticateAsync(certificate, "1.5.0", Ct)).Value.ShouldBe(enrolled.WorkstationId);
        var seen = (await workstations.ListAsync(Ct)).Single();
        seen.LastSeenAt.ShouldNotBeNull();
        seen.ShellVersion.ShouldBe("1.5.0");

        // Revoke.
        (await workstations.RevokeAsync(enrolled.WorkstationId, admin, Ct)).IsSuccess.ShouldBeTrue();
        (await workstations.NamesAsync([enrolled.WorkstationId, Guid.NewGuid()], Ct)).ShouldHaveSingleItem().ShouldBe(new(enrolled.WorkstationId, listed.Name), "also of a revoked one");
        (await ScalarAsync<long>(db.ConnectionString, "SELECT count(*) FROM wp_identity.workstations WHERE revoked_at IS NOT NULL")).ShouldBe(1);
        (await workstations.AuthenticateAsync(certificate, null, Ct)).Error.Code.Value.ShouldBe("identity.signin.workstation_certificate_invalid");
    }

    private static async Task<T> ScalarAsync<T>(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }
}
