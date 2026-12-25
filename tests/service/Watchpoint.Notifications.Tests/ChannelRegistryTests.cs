using Shouldly;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Internal;
using Watchpoint.Notifications.Internal.Channels;
using Watchpoint.Notifications.Internal.Storage;
using Xunit;

namespace Watchpoint.Notifications.Tests;

/// <summary>The live channels while they are used and changed (spec NOT §7, NOT-U-072…074).</summary>
[Trait("layer", "U")]
[Trait("spec", "NOT")]
public sealed class ChannelRegistryTests : IDisposable
{
    private readonly NotificationsHarness _h = new();
    private readonly Factory _factory = new();
    private readonly ChannelRegistry _registry;
    private readonly Guid _id = Guid.CreateVersion7();

    public ChannelRegistryTests() => _registry = new ChannelRegistry([_factory], _h.Config);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    private Task<Watchpoint.Kernel.Results.Result> SaveAsync(string host, Guid? id = null) => _h.Config.SaveChannelAsync(id ?? _id, new ChannelDocument("hook", ChannelKind.Webhook, Webhook: new WebhookSettings("https://" + host)), Ct);

    private async Task<ChannelLease> LeaseAsync() => (await _registry.LeaseAsync("hook", Ct)).ShouldNotBeNull();

    [Fact]
    public async Task NOT_U_072_Concurrent_uses_share_one_channel_and_none_is_closed()
    {
        await SaveAsync("a.test");
        await _h.Config.GetAsync(Ct);
        for (var round = 0; round < 200; round++)
        {
            var factory = new Factory();
            var registry = new ChannelRegistry([factory], _h.Config);
            using var start = new Barrier(4);
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(
                async () =>
                {
                    start.SignalAndWait(Ct);
                    using var lease = (await registry.LeaseAsync("hook", Ct)).ShouldNotBeNull();
                    ((Channel)lease.Channel).Closed.ShouldBeFalse();
                }, Ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap()));
            factory.Created.ShouldHaveSingleItem().Closed.ShouldBeFalse();
        }
    }

    [Fact]
    public async Task NOT_U_073_A_send_in_progress_ends_on_the_old_channel_which_is_then_closed()
    {
        await SaveAsync("a.test");
        var sending = await LeaseAsync();
        var testing = await LeaseAsync();
        var old = (Channel)sending.Channel;

        await SaveAsync("b.test");
        using var next = await LeaseAsync();

        ((Channel)next.Channel).Host.ShouldBe("b.test");
        old.Closed.ShouldBeFalse();
        testing.Dispose();
        testing.Dispose();
        old.Closed.ShouldBeFalse("it still sends");
        sending.Dispose();
        old.Closed.ShouldBeTrue();
        ((Channel)next.Channel).Closed.ShouldBeFalse();

        // Without a user, the old channel is closed at once.
        next.Dispose();
        await SaveAsync("c.test");
        (await LeaseAsync()).Dispose();
        _factory.Created.Select(c => (c.Host, c.Closed)).ShouldBe([("a.test", true), ("b.test", true), ("c.test", false)]);
    }

    [Fact]
    public async Task NOT_U_074_An_instance_created_again_under_the_same_name_uses_its_own_settings()
    {
        await SaveAsync("a.test");
        await SaveAsync("b.test");
        (await LeaseAsync()).Dispose();

        await _h.Config.DeleteChannelAsync(_id, Ct);
        (await _registry.LeaseAsync("hook", Ct)).ShouldBeNull();
        await SaveAsync("new.test", Guid.CreateVersion7());

        using var lease = await LeaseAsync();
        ((Channel)lease.Channel).Host.ShouldBe("new.test");
    }

    private sealed class Factory : IChannelFactory
    {
        private readonly Lock _gate = new();

        public List<Channel> Created { get; } = [];

        public ChannelKind Kind => ChannelKind.Webhook;

        public INotificationChannel Create(StoredChannel channel)
        {
            var created = new Channel(channel.Document.InstanceId, new Uri(channel.Document.Webhook!.Url).Host);
            lock (_gate)
            {
                Created.Add(created);
            }

            return created;
        }
    }

    private sealed class Channel(string instance, string host) : INotificationChannel, IDisposable
    {
        private volatile bool _closed;

        public string Host => host;

        public bool Closed => _closed;

        public ChannelKind Kind => ChannelKind.Webhook;

        public string InstanceId => instance;

        public ValueTask<DeliveryResult> SendAsync(ChannelMessage message, CancellationToken ct) => ValueTask.FromResult(DeliveryResult.Sent());

        public ValueTask<ChannelTestResult> TestAsync(string address, CancellationToken ct) => ValueTask.FromResult(new ChannelTestResult(true, null));

        public void Dispose() => _closed = true;
    }
}
