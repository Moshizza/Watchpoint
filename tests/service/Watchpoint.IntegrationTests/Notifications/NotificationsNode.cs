using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Watchpoint.Audit.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Notifications;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Internal.Channels;
using Watchpoint.Notifications.Internal.Channels.Sms.Modem;
using Watchpoint.Notifications.Internal.Channels.Webhook;
using Watchpoint.Notifications.Internal.Outbox;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Rights.Contracts;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Storage.Contracts;
using Watchpoint.Storage.Postgres;
using Watchpoint.Testing.Containers;
using IdentityChangeContext = Watchpoint.Identity.Contracts.ChangeContext;

namespace Watchpoint.IntegrationTests.Notifications;

/// <summary>
/// The notifications module on a real PostgreSQL database (spec NOT §15): storage, migrations, router, outbox and the real channels. Users and
/// rights are empty fakes (the tests address contacts and ad-hoc recipients); the log, audit and maintenance are absent.
/// </summary>
internal sealed class NotificationsNode : IAsyncDisposable
{
    private NotificationsNode(ServiceProvider provider) => Provider = provider;

    public ServiceProvider Provider { get; }

    public INotificationService Notifications => Provider.GetRequiredService<INotificationService>();

    public NotificationConfigStore Config => Provider.GetRequiredService<NotificationConfigStore>();

    public OutboxStore Outbox => Provider.GetRequiredService<OutboxStore>();

    public DeliveryWorker Worker => Provider.GetRequiredService<DeliveryWorker>();

    public ModemDesk Modems => Provider.GetRequiredService<ModemDesk>();

    public MemoryVault Vault => (MemoryVault)Provider.GetRequiredService<ISecretVault>();

    /// <summary>Builds a node on the database and runs the migrations (hosted services are not started).</summary>
    public static async Task<NotificationsNode> StartAsync(PostgresDatabase db, TimeProvider time, CancellationToken ct, IDictionary<string, string?>? settings = null,
        Action<IServiceCollection>? configure = null, MemoryVault? vault = null)
    {
        var cs = new NpgsqlConnectionStringBuilder(db.ConnectionString);
        var values = new Dictionary<string, string?>
        {
            ["Database:Databases:default:Host"] = cs.Host,
            ["Database:Databases:default:Port"] = cs.Port.ToString(CultureInfo.InvariantCulture),
            ["Database:Databases:default:Name"] = cs.Database,
            ["Database:Databases:default:Username"] = cs.Username,
            ["Database:Databases:default:PasswordDev"] = cs.Password,
            ["Database:Databases:default:Tls"] = "Disable",
            ["Database:AllowInsecureRemote"] = "true",
        };
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            values[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(time);
        services.AddWatchpointStorage(configuration, isDevelopment: true);
        services.AddPostgresStorage();
        services.AddSingleton<IUserDirectory, NoUsers>();
        services.AddSingleton<IRightsEvaluator, NoRights>();
        services.AddSingleton<IAuditSink, NoAudit>();
        services.AddSingleton<ISecretVault>(vault ?? new MemoryVault());
        services.AddWatchpointNotifications(configuration);
        configure?.Invoke(services);
        var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IStorageStartup>().MigrateAsync(ct);
        await NotificationsModule.LoadAsync(provider, ct);
        return new NotificationsNode(provider);
    }

    /// <summary>Starts the delivery loops (the module's <see cref="DeliveryService"/>).</summary>
    public async Task<IAsyncDisposable> StartWorkersAsync(CancellationToken ct)
    {
        var service = Provider.GetServices<IHostedService>().OfType<DeliveryService>().Single();
        await service.StartAsync(ct);
        return new Stopper(service);
    }

    public async Task<Guid> AddEmailChannelAsync(MailpitContainer mailpit, CancellationToken ct)
    {
        var id = Guid.CreateVersion7();
        await Config.SaveChannelAsync(id, new Watchpoint.Notifications.Internal.ChannelDocument("email-default", ChannelKind.Email,
            Email: new Watchpoint.Notifications.Internal.EmailSettings(mailpit.Host, "alerts@watchpoint.test", Port: mailpit.SmtpPort,
                Security: Watchpoint.Notifications.Internal.SmtpSecurity.None, AllowInsecure: true, FromName: "Watchpoint", MessageIdDomain: "watchpoint.test")), ct);
        return id;
    }

    public async Task AddWebhookAsync(string instance, Uri url, SecretId? secret, CancellationToken ct) =>
        await Config.SaveChannelAsync(Guid.CreateVersion7(), new Watchpoint.Notifications.Internal.ChannelDocument(instance, ChannelKind.Webhook,
            Webhook: new Watchpoint.Notifications.Internal.WebhookSettings(url.ToString(), AllowHttp: true, SigningSecret: secret)), ct);

    public async Task<ContactId> AddContactAsync(string name, string email, string language, CancellationToken ct)
    {
        var id = ContactId.New();
        await Config.SaveContactAsync(id, new Watchpoint.Notifications.Internal.ContactDocument(name, email, null, language, "UTC", [ChannelKind.Email], null), null, ct);
        return id;
    }

    public async ValueTask DisposeAsync() => await Provider.DisposeAsync();

    private sealed class Stopper(DeliveryService service) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await service.StopAsync(cts.Token);
            service.Dispose();
        }
    }

    private sealed class NoUsers : IUserDirectory
    {
#pragma warning disable CS0067
        public event EventHandler<UserChangedEventArgs>? Changed;
#pragma warning restore CS0067

        public Result<User> Get(UserId id) => Error.NotFound("identity.user.not_found", ("id", id));

        public Result<User> FindByLogin(string login) => Error.NotFound("identity.user.not_found", ("login", login));

        public Page<User> Query(UserQuery query, PageRequest page) => new([], null);

        public Task<Result<UserId>> CreateAsync(NewUser user, string? initialPassword, IdentityChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> UpdateAsync(UserId id, UserUpdate update, long expectedVersion, IdentityChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> DeleteAsync(UserId id, IdentityChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> SetPasswordAsync(UserId id, string newPassword, bool mustChange, IdentityChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result> ChangeOwnPasswordAsync(UserId id, string current, string newPassword, SessionId? currentSession, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class NoRights : IRightsEvaluator
    {
        public bool HasPermission(UserId user, PermissionCode permission, DateTimeOffset now) => false;

        public AuthorizationDecision Authorize(UserId user, PermissionCode permission, AuthorizationTarget target, DateTimeOffset now, ClientKind? client = null) =>
            throw new NotSupportedException();

        public IVisibleScope GetVisibleScope(UserId user, PermissionCode permission, DateTimeOffset now) => throw new NotSupportedException();

        public IReadOnlyList<PriorityScope> GetPriorityScopes(UserId user, PermissionCode permission, DateTimeOffset now) => throw new NotSupportedException();

        public IReadOnlyList<GrantExplanation> Explain(UserId user, PermissionCode permission, AuthorizationTarget target, DateTimeOffset now) => throw new NotSupportedException();
    }

    private sealed class NoAudit : IAuditSink
    {
        public ValueTask WriteAsync(AuditRecord record, CancellationToken ct = default) => ValueTask.CompletedTask;
    }
}

/// <summary>An in-memory secret vault.</summary>
internal sealed class MemoryVault : ISecretVault
{
    private readonly ConcurrentDictionary<SecretId, byte[]> _secrets = new();
    private readonly ConcurrentDictionary<SecretId, SecretMetadata> _created = new();

    public IReadOnlyList<string> Names => [.. _created.Values.Select(m => m.Name).Order(StringComparer.Ordinal)];

    public SecretId Add(string value)
    {
        var id = SecretId.New();
        _secrets[id] = Encoding.UTF8.GetBytes(value);
        return id;
    }

    public Task<Result<SecretId>> CreateAsync(string name, SecretKind kind, SecretOwner owner, ReadOnlyMemory<byte> value, DateTimeOffset? expiresAt, CancellationToken ct)
    {
        var id = SecretId.New();
        _secrets[id] = value.ToArray();
        _created[id] = new SecretMetadata(id, name, kind, owner, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, expiresAt, 1);
        return Task.FromResult<Result<SecretId>>(id);
    }

    public Task<Result> ReplaceAsync(SecretId id, SecretOwner caller, ReadOnlyMemory<byte> value, DateTimeOffset? expiresAt, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<SecretValue>> ReadAsync(SecretId id, SecretOwner caller, string purpose, CancellationToken ct) =>
        Task.FromResult(_secrets.TryGetValue(id, out var v) ? (Result<SecretValue>)SecretValue.Copy(v) : Error.NotFound("secrets.secret.not_found", ("id", id)));

    public Task<Result> DeleteAsync(SecretId id, SecretOwner caller, CancellationToken ct)
    {
        _secrets.TryRemove(id, out _);
        _created.TryRemove(id, out _);
        return Task.FromResult(Result.Success());
    }

    public Task<Result<SecretMetadata>> GetMetadataAsync(SecretId id, CancellationToken ct) => throw new NotSupportedException();

    public Task<IReadOnlyList<SecretMetadata>> ListAsync(SecretOwner? owner, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<SecretMetadata>>([.. _created.Values.Where(m => owner is null || m.Owner == owner)]);

    public Task<Result<int>> RewrapAllAsync(CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>
/// A webhook receiver on a loopback port: verifies the signature, answers with the statuses queued in <see cref="Failures"/> first (then 200),
/// and counts each <c>X-Watchpoint-Message-Id</c> it accepted.
/// </summary>
internal sealed class WebhookReceiver : IAsyncDisposable
{
    private readonly WebApplication _app;

    private WebhookReceiver(WebApplication app) => _app = app;

    public ConcurrentQueue<int> Failures { get; } = new();

    public ConcurrentDictionary<string, int> Accepted { get; } = new(StringComparer.Ordinal);

    public int Calls => _calls;

    public int BadSignatures => _badSignatures;

    public Uri Url => new(_app.Urls.Single() + "/hook");

    private int _calls;
    private int _badSignatures;

    public static async Task<WebhookReceiver> StartAsync(byte[] secret, TimeProvider time, CancellationToken ct)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var receiver = new WebhookReceiver(app);
        app.MapPost("/hook", async (HttpContext http) =>
        {
            Interlocked.Increment(ref receiver._calls);
            using var reader = new StreamReader(http.Request.Body);
            var body = await reader.ReadToEndAsync(http.RequestAborted);
            if (!WebhookSignature.Verify(secret, body, http.Request.Headers[WebhookSignature.Header].FirstOrDefault(), time.GetUtcNow(), TimeSpan.FromMinutes(5)))
            {
                Interlocked.Increment(ref receiver._badSignatures);
                return Results.StatusCode(401);
            }

            if (receiver.Failures.TryDequeue(out var status))
            {
                return Results.StatusCode(status);
            }

            receiver.Accepted.AddOrUpdate(http.Request.Headers[WebhookChannel.MessageIdHeader].ToString(), 1, (_, n) => n + 1);
            return Results.Ok();
        });
        await app.StartAsync(ct);
        return receiver;
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}

/// <summary>A channel that only counts deliveries (load test).</summary>
internal sealed class CountingChannelFactory(ChannelKind kind) : IChannelFactory
{
    public ConcurrentDictionary<Guid, int> Delivered { get; } = new();

    public ChannelKind Kind => kind;

    public INotificationChannel Create(StoredChannel channel) => new Channel(this, channel.Document.InstanceId);

    private sealed class Channel(CountingChannelFactory owner, string instance) : INotificationChannel
    {
        public ChannelKind Kind => owner.Kind;

        public string InstanceId => instance;

        public ValueTask<DeliveryResult> SendAsync(ChannelMessage message, CancellationToken ct)
        {
            owner.Delivered.AddOrUpdate(message.MessageId, 1, (_, n) => n + 1);
            return ValueTask.FromResult(DeliveryResult.Sent());
        }

        public ValueTask<ChannelTestResult> TestAsync(string address, CancellationToken ct) => ValueTask.FromResult(new ChannelTestResult(true, null));
    }
}

/// <summary>A provider that takes a message and never answers.</summary>
internal sealed class HangingChannelFactory(ChannelKind kind) : IChannelFactory
{
    private readonly TaskCompletionSource _begun = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Begun => _begun.Task;

    public ChannelKind Kind => kind;

    public INotificationChannel Create(StoredChannel channel) => new Channel(this, channel.Document.InstanceId);

    private sealed class Channel(HangingChannelFactory owner, string instance) : INotificationChannel
    {
        public ChannelKind Kind => owner.Kind;

        public string InstanceId => instance;

        public async ValueTask<DeliveryResult> SendAsync(ChannelMessage message, CancellationToken ct)
        {
            owner._begun.TrySetResult();
            await new TaskCompletionSource().Task.WaitAsync(ct);
            return DeliveryResult.Sent();
        }

        public ValueTask<ChannelTestResult> TestAsync(string address, CancellationToken ct) => ValueTask.FromResult(new ChannelTestResult(true, null));
    }
}
