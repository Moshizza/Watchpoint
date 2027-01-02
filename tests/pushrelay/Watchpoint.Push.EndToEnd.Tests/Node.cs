using System.Globalization;
using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Watchpoint.Audit.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Licensing.Format;
using Watchpoint.Notifications;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Push;
using Watchpoint.Notifications.Internal;
using Watchpoint.Notifications.Internal.Channels.Push;
using Watchpoint.Notifications.Internal.Outbox;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.PushRelay.Tests;
using Watchpoint.Rights.Contracts;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Storage.Contracts;
using Watchpoint.Storage.Postgres;

namespace Watchpoint.Push.EndToEnd.Tests;

/// <summary>
/// The notifications of a node on a database of its own, as the product puts them together, with the real client of the relay. What it has from other
/// modules is played: one user, a vault in memory, the key of the installation.
/// </summary>
internal sealed class Node : IAsyncDisposable
{
    private readonly string _database;
    private readonly ServiceProvider _services;

    private Node(ServiceProvider services, string database, TestSite site) => (_services, _database, Site) = (services, database, site);

    public static UserId User { get; } = UserId.New();

    /// <summary>The installation: its number and its key.</summary>
    public TestSite Site { get; }

    public PushSite Push => _services.GetRequiredService<PushSite>();

    public IPushPhones Phones => _services.GetRequiredService<IPushPhones>();

    public PushKeeper Keeper => _services.GetRequiredService<PushKeeper>();

    public static async Task<Node> StartAsync(RelayDatabase database, RelayHarness relay)
    {
        var connection = new NpgsqlConnectionStringBuilder(await database.EmptyAsync(RelayHarness.Ct));
        var site = new TestSite(relay);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:Databases:default:Host"] = connection.Host,
            ["Database:Databases:default:Port"] = connection.Port.ToString(CultureInfo.InvariantCulture),
            ["Database:Databases:default:Name"] = connection.Database,
            ["Database:Databases:default:Username"] = connection.Username,
            ["Database:Databases:default:PasswordDev"] = connection.Password,
            ["Database:Databases:default:Tls"] = "Disable",
            ["Database:AllowInsecureRemote"] = "true",
            ["Notifications:Push:RelayUrl"] = RelayHarness.Address,
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(relay.Time);
        services.AddWatchpointStorage(configuration, isDevelopment: true);
        services.AddPostgresStorage();
        var user = new User(User, "nadia", "Nadia", null, null, "en", null, UserKind.Person, true, false, AuthSource.Local, null, null, null, null, new HashSet<ClientKind>(), [], SessionPolicy.Default,
            MfaPolicy.Inherit, null, false, null, null, 1);
        services.AddSingleton(Played<IUserDirectory>.By((method, _) => method == "Get" ? (Result<User>)user : (object?)null));
        services.AddSingleton(Played<IRightsEvaluator>.By((_, _) => new AuthorizationDecision(true, new GrantConstraints(), null)));
        services.AddSingleton(Played<IAuditSink>.By((_, _) => ValueTask.CompletedTask));
        services.AddSingleton<ISecretVault>(Vault());
        services.AddSingleton<IPushRelaySigner>(new Signer(site));
        services.AddSingleton(sp => new RelayClient(sp.GetRequiredService<IOptions<NotificationsOptions>>(), relay.Time, sp.GetRequiredService<IPushRelaySigner>(), relay.Handler()));
        services.AddWatchpointNotifications(configuration);
        var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IStorageStartup>().MigrateAsync(RelayHarness.Ct);
        await NotificationsModule.LoadAsync(provider, RelayHarness.Ct);
        return new Node(provider, connection.ConnectionString, site);
    }

    /// <summary>Tells the user of an alarm, and sends what is due.</summary>
    public async Task SendAsync(string title, NotificationPriority priority = NotificationPriority.Critical)
    {
        var model = System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            alarm = new { id = "a1", title, priority = 10, priorityBand = "critical", raisedAt = "2027-03-01T11:59:00Z", owner = "Karim" },
            source = new { name = "Door 1", locationPath = "HQ / Lobby" },
        });
        var sent = await _services.GetRequiredService<INotificationService>().SendAsync(new NotificationRequest(NotificationKind.AlarmRaised, [new RecipientRef.User(User)], [ChannelKind.Push], null, model, priority,
            new NotificationContext(Guid.NewGuid(), new NotificationIssuer("Tests"), AlarmId: AlarmId.New(), DeviceId: DeviceId.New())), RelayHarness.Ct);
        if (!sent.IsSuccess)
        {
            throw new InvalidOperationException(sent.Error.Code.Value);
        }

        await _services.GetRequiredService<DeliveryWorker>().RunOnceAsync(PushSite.Instance, RelayHarness.Ct);
    }

    /// <summary>What became of the messages, in their order.</summary>
    public async Task<string[]> OutcomesAsync()
    {
        await using var db = await _services.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<NotificationsDbContext>>().CreateDbContextAsync(RelayHarness.Ct);
        return [.. db.Messages.OrderBy(m => m.CreatedAt).ThenBy(m => m.Id).AsEnumerable().Select(m => $"{(MessageStatus)m.Status} {m.Error}".TrimEnd())];
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await using var connection = new NpgsqlConnection(_database);
        NpgsqlConnection.ClearPool(connection);
    }

    private static ISecretVault Vault()
    {
        var secrets = new Dictionary<SecretId, byte[]>();
        return Played<ISecretVault>.By((method, arguments) =>
        {
            switch (method)
            {
                case nameof(ISecretVault.CreateAsync):
                    var id = SecretId.New();
                    secrets[id] = ((ReadOnlyMemory<byte>)arguments[3]!).ToArray();
                    return Task.FromResult<Result<SecretId>>(id);
                case nameof(ISecretVault.ReadAsync):
                    return Task.FromResult(secrets.TryGetValue((SecretId)arguments[0]!, out var value) ? (Result<SecretValue>)SecretValue.Copy(value) : SecretsErrors.NotFound("secret"));
                case nameof(ISecretVault.DeleteAsync):
                    secrets.Remove((SecretId)arguments[0]!);
                    return Task.FromResult(Result.Success());
                default:
                    return null;
            }
        });
    }

    /// <summary>Signs as the licensing module does (PSH-U-022).</summary>
    private sealed class Signer(TestSite site) : IPushRelaySigner
    {
        public Task<Result<IReadOnlyDictionary<string, string>>> SignAsync(string method, string path, string? id, ReadOnlyMemory<byte> body, CancellationToken ct)
        {
            site.Relay.Time.Advance(TimeSpan.FromMilliseconds(1)); // The clock of the test stands still, and a signature counts once.
            var (sender, at) = (id ?? site.InstallationId, site.Relay.Time.GetUtcNow().ToUnixTimeMilliseconds());
            return Task.FromResult<Result<IReadOnlyDictionary<string, string>>>(new Dictionary<string, string>
            {
                [PushRelaySignature.SiteHeader] = sender,
                [PushRelaySignature.TimeHeader] = at.ToString(CultureInfo.InvariantCulture),
                [PushRelaySignature.SignatureHeader] = Convert.ToBase64String(Signatures.Sign(PushRelaySignature.Content(method, path, sender, at, body.Span), site.PrivateKey)),
            });
        }
    }
}

/// <summary>Plays a part of the product of which a test needs a method or two.</summary>
#pragma warning disable CA1852 // DispatchProxy derives from it.
internal class Played<T> : DispatchProxy
    where T : class
{
    private Func<string, object?[], object?> _answer = (_, _) => null;

    public static T By(Func<string, object?[], object?> answer)
    {
        var played = Create<T, Played<T>>();
        ((Played<T>)(object)played)._answer = answer;
        return played;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
        targetMethod!.Name.StartsWith("add_", StringComparison.Ordinal) || targetMethod.Name.StartsWith("remove_", StringComparison.Ordinal) ? null
        : _answer(targetMethod.Name, args ?? []) ?? throw new NotSupportedException(targetMethod.Name);
}
