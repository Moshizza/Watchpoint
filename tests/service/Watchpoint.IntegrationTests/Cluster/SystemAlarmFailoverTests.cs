using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Alarms;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Engine;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Events.Contracts;
using Watchpoint.Events.Internal;
using Watchpoint.Expressions;
using Watchpoint.Expressions.Contracts;
using Watchpoint.History.Internal;
using Watchpoint.Identity.Contracts;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Time;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Kernel.Testing;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>
/// System alarms on two nodes of a real cluster (spec ALM §9, CLU §7): their rules live in partitions, which nodes gain and
/// lose while they run, and their events and records in the replicated <c>WP_SYS</c> stream.
/// </summary>
[Trait("layer", "I")]
[Trait("spec", "ALM")]
[Collection(SerialTiming.Name)]
public sealed class SystemAlarmFailoverTests
{
    private const long Mb = 1024 * 1024;
    private const string Kind = "test.lockedOut";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ALM_I_023_System_rules_in_partitions_of_different_nodes_all_raise_their_alarm_and_every_node_shows_it()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct);
        var (settings, pipeline) = Setup();
        await using var clusterA = await ClusterTestNode.StartAsync(nats.ClientUrl(0), settings, pipeline, Ct, provisionStreams: true);
        await using var clusterB = await ClusterTestNode.StartAsync(nats.ClientUrl(1), settings, pipeline, Ct);
        await Eventually.UntilAsync(() => clusterA.OwnedPartitions.Count + clusterB.OwnedPartitions.Count == Partitioning.PartitionCount,
            timeout: TimeSpan.FromSeconds(30), because: "every partition gets an owner", ct: Ct);
        AlarmRule[] rules = [RuleIn(clusterA.OwnedPartitions, "onA"), RuleIn(clusterB.OwnedPartitions, "onB")];
        await using var a = await Node.StartAsync(clusterA, rules, Ct);
        await using var b = await Node.StartAsync(clusterB, rules, Ct);

        Node[] both = [a, b];
        await Eventually.UntilAsync(() => both.All(n => n.Follows), timeout: TimeSpan.FromSeconds(30), because: "both nodes read the old part of the stream", ct: Ct);

        await a.RaiseEventAsync(Ct);

        await Eventually.UntilAsync(() => both.All(n => n.Count("onA") == 1 && n.Count("onB") == 1), timeout: TimeSpan.FromSeconds(30),
            because: "each node raises the alarm of the rule in its partition, and shows the other one", ct: Ct);

        // An alarm is in the state of a node just before the lists hear of it, so that a list that is read meanwhile misses nothing.
        await Eventually.UntilAsync(() => both.All(n => n.Announced.Count >= 2), timeout: TimeSpan.FromSeconds(30), because: "each node announces both alarms", ct: Ct);
        both.ShouldAllBe(n => string.Join(" ", n.Announced.Order()) == "onA:alarm.raised onB:alarm.raised", "each alarm is announced once on every node");
    }

    [Fact]
    public async Task ALM_I_024_A_partition_gained_again_has_the_system_alarms_of_the_time_it_was_elsewhere()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct, partitionable: true);
        var (settings, pipeline) = Setup();
        await using var clusterA = await ClusterTestNode.StartAsync(nats.ClientUrl(0), settings, pipeline, Ct, provisionStreams: true);
        await Eventually.UntilAsync(() => clusterA.OwnedPartitions.Count == Partitioning.PartitionCount, timeout: TimeSpan.FromSeconds(30), because: "A owns all", ct: Ct);
        AlarmRule[] rules = [RuleIn(clusterA.OwnedPartitions, "locked")];
        await using var a = await Node.StartAsync(clusterA, rules, Ct);
        await a.RaiseEventAsync(Ct);
        await Eventually.UntilAsync(() => a.Count("locked") == 1, timeout: TimeSpan.FromSeconds(30), because: "A raises the alarm", ct: Ct);

        var clusterB = await ClusterTestNode.StartAsync(nats.ClientUrl(1), settings, pipeline, Ct);
        await using (var b = await Node.StartAsync(clusterB, rules, Ct))
        {
            // A is cut off: B takes the partition over, with the alarm, and counts the next event.
            nats.Isolate(0);
            await Eventually.UntilAsync(() => clusterB.OwnedPartitions.Count == Partitioning.PartitionCount, timeout: TimeSpan.FromSeconds(60), because: "B owns all", ct: Ct);
            await Eventually.UntilAsync(() => b.Count("locked") == 1, timeout: TimeSpan.FromSeconds(30), because: "B knows the alarm A raised", ct: Ct);
            await b.RaiseEventAsync(Ct);
            await Eventually.UntilAsync(() => b.Count("locked") == 2, timeout: TimeSpan.FromSeconds(30), because: "B counts the second event", ct: Ct);

            nats.Isolate(0, cut: false);
            await Eventually.UntilAsync(() => clusterA.Membership.HasQuorum, timeout: TimeSpan.FromSeconds(60), because: "A is back", ct: Ct);
            clusterA.OwnedPartitions.ShouldBeEmpty();
        }

        // B stops: A gains the partition again.
        await clusterB.DisposeAsync();
        await Eventually.UntilAsync(() => clusterA.OwnedPartitions.Count == Partitioning.PartitionCount, timeout: TimeSpan.FromSeconds(60), because: "A owns all again", ct: Ct);
        await Eventually.UntilAsync(() => a.Count("locked") == 2, timeout: TimeSpan.FromSeconds(30), because: "A knows what B did", ct: Ct);
        await a.RaiseEventAsync(Ct);
        await Eventually.UntilAsync(() => a.Count("locked") == 3, timeout: TimeSpan.FromSeconds(30), because: "A counts the third event", ct: Ct);
    }

    [Fact]
    public async Task ALM_I_034_An_alarm_raised_while_a_node_was_cut_off_gives_one_popup_there_when_it_takes_the_partition_over()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct, partitionable: true);
        var (settings, pipeline) = Setup();
        var clusterA = await ClusterTestNode.StartAsync(nats.ClientUrl(0), settings, pipeline, Ct, provisionStreams: true);
        await Eventually.UntilAsync(() => clusterA.OwnedPartitions.Count == Partitioning.PartitionCount, timeout: TimeSpan.FromSeconds(30), because: "A owns all", ct: Ct);
        AlarmRule[] rules = [RuleIn(clusterA.OwnedPartitions, "locked")];
        await using var clusterB = await ClusterTestNode.StartAsync(nats.ClientUrl(1), settings, pipeline, Ct);
        await using var b = await Node.StartAsync(clusterB, rules, Ct);
        await using (var a = await Node.StartAsync(clusterA, rules, Ct))
        {
            await Eventually.UntilAsync(() => a.Follows && b.Follows, timeout: TimeSpan.FromSeconds(30), because: "both nodes follow the stream", ct: Ct);

            // B hears nothing of the alarm, and A is gone when it comes back.
            nats.Isolate(1);
            await Eventually.UntilAsync(() => clusterA.OwnedPartitions.Count == Partitioning.PartitionCount, timeout: TimeSpan.FromSeconds(60), because: "A owns all", ct: Ct);
            await a.RaiseEventAsync(Ct);
            await Eventually.UntilAsync(() => a.Popups.Count == 1, timeout: TimeSpan.FromSeconds(30), because: "A raises the alarm", ct: Ct);
        }

        await clusterA.DisposeAsync();
        b.Count("locked").ShouldBe(0);
        nats.Isolate(1, cut: false);
        await Eventually.UntilAsync(() => clusterB.OwnedPartitions.Count == Partitioning.PartitionCount, timeout: TimeSpan.FromSeconds(60), because: "B owns all", ct: Ct);
        await b.RaiseEventAsync(Ct);
        await Eventually.UntilAsync(() => b.Count("locked") == 2, timeout: TimeSpan.FromSeconds(30), because: "B counts the second event", ct: Ct);
        b.Popups.ShouldBe([b.Find("locked").Id]);
    }

    [Fact]
    public async Task ALM_I_028_What_a_person_does_on_one_node_is_done_once_by_the_owner_also_when_the_owner_changes()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct, partitionable: true);
        var (settings, pipeline) = Setup();
        var (actionsA, actionsB) = (new Actions(), new Actions());
        await using var clusterA = await ClusterTestNode.StartAsync(nats.ClientUrl(0), settings, pipeline, Ct, provisionStreams: true, configure: actionsA.Register);
        await Eventually.UntilAsync(() => clusterA.OwnedPartitions.Count == Partitioning.PartitionCount, timeout: TimeSpan.FromSeconds(30), because: "A owns all", ct: Ct);
        AlarmRule[] rules = [RuleIn(clusterA.OwnedPartitions, "locked")];
        await using var a = await Node.StartAsync(clusterA, rules, Ct, actionsA);
        await using var clusterB = await ClusterTestNode.StartAsync(nats.ClientUrl(1), settings, pipeline, Ct, configure: actionsB.Register, broker: ForgetfulBroker.Over);
        await using var b = await Node.StartAsync(clusterB, rules, Ct, actionsB);
        await a.RaiseEventAsync(Ct);
        await Eventually.UntilAsync(() => a.Count("locked") == 1 && b.Count("locked") == 1, timeout: TimeSpan.FromSeconds(30), because: "both show the alarm", ct: Ct);
        var alarm = b.Find("locked").Id;
        var person = new AlarmActor(UserId.New(), SessionId.New(), ClientKind.Web);

        // The person is signed in on B; A runs the partition. The answer comes when B shows it.
        var seen = person with { Request = Guid.NewGuid() };
        (await b.Service.AcknowledgeAsync(alarm, seen, Ct)).IsSuccess.ShouldBeTrue();
        (b.Find("locked").State, a.Find("locked").State, a.Find("locked").AcknowledgedBy).ShouldBe((AlarmState.Acknowledged, AlarmState.Acknowledged, person.User));
        var said = person with { Request = Guid.NewGuid() };
        (await b.Service.CommentAsync(alarm, said, "on my way", null, Ct)).IsSuccess.ShouldBeTrue();
        (await b.Service.CommentAsync(alarm, said, "on my way", null, Ct)).IsSuccess.ShouldBeTrue();

        // A is cut off. Nobody can do it, and B says so; the next owner does it when it is asked again.
        nats.Isolate(0);
        var late = person with { Request = Guid.NewGuid() };
        (await b.Service.CommentAsync(alarm, late, "door is shut", null, Ct)).Error.Code.Value
            .ShouldBeOneOf(PipelineErrors.OperationNotConfirmedCode, PipelineErrors.OperationNotTakenCode);
        await Eventually.UntilAsync(() => clusterB.OwnedPartitions.Count == Partitioning.PartitionCount, timeout: TimeSpan.FromSeconds(60), because: "B owns all", ct: Ct);
        await Eventually.UntilAsync(async () => (await b.Service.CommentAsync(alarm, late, "door is shut", null, Ct)).IsSuccess,
            timeout: TimeSpan.FromSeconds(30), because: "B does it", ct: Ct);

        // What A did is in the log: B does not do it again, although its first look into the log finds nothing.
        (await b.Service.AcknowledgeAsync(alarm, seen, Ct)).ShouldBeSuccess();
        (await b.Service.CommentAsync(alarm, said, "on my way", null, Ct)).IsSuccess.ShouldBeTrue();
        (await b.CommentsAsync(Ct)).ShouldBe(["on my way", "door is shut"]);
    }

    [Fact]
    public async Task ALM_I_031_The_node_that_runs_the_partition_refuses_what_it_knows_to_be_taken_away()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct);
        var (settings, pipeline) = Setup();
        var (actionsA, actionsB) = (new Actions(), new Actions());
        var (rightsA, rightsB) = (new Allowed(), new Allowed());
        await using var clusterA = await ClusterTestNode.StartAsync(nats.ClientUrl(0), settings, pipeline, Ct, provisionStreams: true, configure: actionsA.Register);
        await Eventually.UntilAsync(() => clusterA.OwnedPartitions.Count == Partitioning.PartitionCount, timeout: TimeSpan.FromSeconds(30), because: "A owns all", ct: Ct);
        AlarmRule[] rules = [RuleIn(clusterA.OwnedPartitions, "locked")];
        await using var a = await Node.StartAsync(clusterA, rules, Ct, actionsA, rightsA);
        await using var clusterB = await ClusterTestNode.StartAsync(nats.ClientUrl(1), settings, pipeline, Ct, configure: actionsB.Register);
        await using var b = await Node.StartAsync(clusterB, rules, Ct, actionsB, rightsB);
        await a.RaiseEventAsync(Ct);
        await Eventually.UntilAsync(() => a.Count("locked") == 1 && b.Count("locked") == 1, timeout: TimeSpan.FromSeconds(30), because: "both show the alarm", ct: Ct);
        var alarm = b.Find("locked").Id;
        clusterA.OwnedPartitions.ShouldContain(b.Find("locked").Partition, "the person is on B, the partition on A");
        var person = new AlarmActor(UserId.New(), SessionId.New(), ClientKind.Web);

        // Taken away on A; B, where the person is signed in, has not read it yet.
        rightsA.Refused = AlarmPermissions.Comment;
        var refused = (await b.Service.CommentAsync(alarm, person, "too late", null, Ct)).Error;
        (refused.Kind, refused.Code.Value, refused.Args["permission"]).ShouldBe((ErrorKind.Forbidden, AlarmErrors.Forbidden, AlarmPermissions.Comment));

        rightsA.Refused = null;
        (await b.Service.CommentAsync(alarm, person, "in time", null, Ct)).ShouldBeSuccess();
        (await b.CommentsAsync(Ct)).ShouldBe(["in time"]);
    }

    [Fact]
    public async Task ALM_I_037_An_alarm_of_an_automation_is_raised_once_by_the_node_that_takes_over()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct, partitionable: true);
        var (settings, pipeline) = Setup();
        var (actionsA, actionsB) = (new Actions(), new Actions());
        await using var clusterA = await ClusterTestNode.StartAsync(nats.ClientUrl(0), settings, pipeline, Ct, provisionStreams: true, configure: actionsA.Register);
        await Eventually.UntilAsync(() => clusterA.OwnedPartitions.Count == Partitioning.PartitionCount, timeout: TimeSpan.FromSeconds(30), because: "A owns all", ct: Ct);
        await using var a = await Node.StartAsync(clusterA, [], Ct, actionsA);
        await using var clusterB = await ClusterTestNode.StartAsync(nats.ClientUrl(1), settings, pipeline, Ct, configure: actionsB.Register);
        await using var b = await Node.StartAsync(clusterB, [], Ct, actionsB);
        static AutomationAlarm Failed() => new(AlarmId.New(), AutomationId.New(), AutomationRunId.New(), "Night check", 300, Error: "test.failed");
        var (closed, late) = (Failed(), Failed());

        // Raised by A, and somebody closes it.
        await Eventually.UntilAsync(async () => (await b.Automations.RaiseAsync(closed, Ct)).IsSuccess, timeout: TimeSpan.FromSeconds(30), because: "A has read the stream", ct: Ct);
        (await b.Service.AcknowledgeAsync(closed.Id, new AlarmActor(UserId.New(), SessionId.New(), ClientKind.Web), Ct)).ShouldBeSuccess();

        // The answer comes when B shows the acknowledgement. The end is the record after it, and after the cut B reads nothing until the log has a new leader.
        await Eventually.UntilAsync(() => a.Open.Count == 0 && b.Open.Count == 0, timeout: TimeSpan.FromSeconds(30), because: "both show it as closed", ct: Ct);

        // A is cut off. What it is asked for now never comes into the log; the automation asks again on B.
        nats.Isolate(0);
        (await a.Automations.RaiseAsync(late, Ct)).IsSuccess.ShouldBeFalse("its record is not in the log");
        await Eventually.UntilAsync(async () => (await b.Automations.RaiseAsync(late, Ct)).IsSuccess, timeout: TimeSpan.FromSeconds(60), because: "B raises it", ct: Ct);
        (await b.Automations.RaiseAsync(closed, Ct)).ShouldBe(Result.Success(closed.Id));
        b.Open.ShouldBe([late.Id], "the closed one is not raised a second time");

        nats.Isolate(0, cut: false);
        await Eventually.UntilAsync(() => a.Open is [var only] && only == late.Id && a.Announced.Contains("automation.failed:alarm.raised"), timeout: TimeSpan.FromSeconds(60),
            because: "A shows what the log has", ct: Ct);
        (await b.RaisedAsync(Ct)).ShouldBe([closed.Id, late.Id], "one record for each");
    }

    [Fact]
    public async Task ALM_I_038_An_alarm_on_a_device_the_last_owner_raised_without_the_log_is_raised_by_the_next_one()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct, partitionable: true);
        var (settings, pipeline) = Setup();
        var (actionsA, actionsB) = (new Actions(), new Actions());
        await using var clusterA = await ClusterTestNode.StartAsync(nats.ClientUrl(0), settings, pipeline, Ct, provisionStreams: true, configure: actionsA.Register);
        await Eventually.UntilAsync(() => clusterA.OwnedPartitions.Count == Partitioning.PartitionCount, timeout: TimeSpan.FromSeconds(30), because: "A owns all", ct: Ct);
        await using var a = await Node.StartAsync(clusterA, [], Ct, actionsA);
        await using var clusterB = await ClusterTestNode.StartAsync(nats.ClientUrl(1), settings, pipeline, Ct, configure: actionsB.Register);
        await using var b = await Node.StartAsync(clusterB, [], Ct, actionsB);

        // Of two partitions: A was never asked about the second one, and has not read its log for earlier operations, as right after a takeover.
        var (first, second) = (DeviceId.New(), DeviceId.New());
        while (Partitioning.Of(second) == Partitioning.Of(first))
        {
            second = DeviceId.New();
        }

        static AutomationAlarm Failed(DeviceId device) => new(AlarmId.New(), AutomationId.New(), AutomationRunId.New(), "Night check", 300, device, Error: "test.failed");
        var (closed, late) = (Failed(first), Failed(second));

        // Raised by A, and somebody closes it.
        (await b.Automations.RaiseAsync(closed, Ct)).ShouldBe(Result.Success(closed.Id));
        (await b.Service.AcknowledgeAsync(closed.Id, new AlarmActor(UserId.New(), SessionId.New(), ClientKind.Web), Ct)).ShouldBeSuccess();

        // The answer comes when B shows the acknowledgement. The end is the record after it, and after the cut B reads nothing until the log has a new leader.
        await Eventually.UntilAsync(() => a.Open.Count == 0 && b.Open.Count == 0, timeout: TimeSpan.FromSeconds(30), because: "both show it as closed", ct: Ct);

        // A is cut off. It raises the next one at once, as it still has the partition, but the log never gets it.
        nats.Isolate(0);
        (await a.Automations.RaiseAsync(late, Ct)).IsSuccess.ShouldBeFalse("its record is not in the log");
        a.Announced.Count(k => k == "automation.failed:alarm.raised").ShouldBe(2, "A raised it");
        b.Open.ShouldBeEmpty();
        await Eventually.UntilAsync(async () => (await b.Automations.RaiseAsync(late, Ct)).IsSuccess, timeout: TimeSpan.FromSeconds(60), because: "B raises it", ct: Ct);
        (await b.Automations.RaiseAsync(closed, Ct)).ShouldBe(Result.Success(closed.Id));
        b.Open.ShouldBe([late.Id], "the closed one is not raised a second time");

        nats.Isolate(0, cut: false);
        await Eventually.UntilAsync(() => clusterA.Membership.HasQuorum && a.Open is [var only] && only == late.Id, timeout: TimeSpan.FromSeconds(60),
            because: "A shows what the log has", ct: Ct);
        (await b.RaisedAsync(Ct, first)).ShouldBe([closed.Id], "one record");
        (await b.RaisedAsync(Ct, second)).ShouldBe([late.Id], "one record");
    }

    private static (Dictionary<string, string?> Settings, PipelineOptions Pipeline) Setup()
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        return (ClusterTestNode.Settings("t" + id + "_"), new PipelineOptions
        {
            SubjectPrefix = "t" + id,
            StreamPrefix = "T" + id + "_",
            Replicas = 3,
            MaxBytes = 64 * Mb,
            GlobalMaxBytes = 16 * Mb,
            MinStreamBytes = 8 * Mb,
            AllowInsecureRemote = true,
        });
    }

    /// <summary>A system rule whose partition is one of <paramref name="partitions"/>.</summary>
    private static AlarmRule RuleIn(IReadOnlySet<int> partitions, string key)
    {
        var id = AlarmRuleId.From(Guid.CreateVersion7(TimeProvider.System.GetUtcNow().AddDays(-1)));
        while (!partitions.Contains(AlarmFunctions.SystemPartition(id)))
        {
            id = AlarmRuleId.From(Guid.CreateVersion7(TimeProvider.System.GetUtcNow().AddDays(-1)));
        }

        return new AlarmRule
        {
            Id = id,
            Key = key,
            Name = LocalizedName.Of(key),
            Scope = new RuleScope(System: true),
            Trigger = new RuleTrigger.OnEvent(["sysevent:" + Kind], null, new EndMode.Manual()),
            Priority = 600,
            Lifecycle = new LifecyclePolicy(),
        };
    }

    /// <summary>The handler of the alarm actions of a node, which is made after its services.</summary>
    private sealed class Actions : IPartitionOperationHandler
    {
        public AlarmActionHandler? Handler { get; set; }

        public string Name => AlarmActionHandler.OperationName;

        /// <summary>Raises the alarms of automations.</summary>
        public Raises Raising { get; } = new();

        /// <summary>The alarms of devices.</summary>
        public Follower Devices { get; } = new();

        public void Register(IServiceCollection services) =>
            services.AddSingleton<IPartitionOperationHandler>(this).AddSingleton<IPartitionOperationHandler>(Raising).AddSingleton<IPartitionSubscriber>(Devices);

        public PartitionOperationAnswer Run(PartitionContext context, PartitionOperation operation) => Handler!.Run(context, operation);
    }

    private sealed class Raises : IPartitionOperationHandler
    {
        public AutomationAlarmHandler? Handler { get; set; }

        public string Name => AutomationAlarmHandler.OperationName;

        public bool AtOnce => Handler!.AtOnce;

        public bool Knows(int partition) => Handler!.Knows(partition);

        public PartitionOperationAnswer? Run(PartitionContext context, PartitionOperation operation) => Handler!.Run(context, operation);
    }

    /// <summary>The alarm subscriber of a node, which is made after its services.</summary>
    private sealed class Follower : IPartitionFollower
    {
        public AlarmSubscriber? Inner { get; set; }

        public int Order => 300;

        public string Name => "alarms";

        public void OnRecords(PartitionContext context, IReadOnlyList<LogRecord> records) => Inner!.OnRecords(context, records);

        public void OnFollowed(PartitionContext context, IReadOnlyList<LogRecord> records) => Inner!.OnFollowed(context, records);

        public void OnFollowing(IReadOnlyCollection<int> partitions) => Inner!.OnFollowing(partitions);

        public void OnFollowedTick(PartitionContext context) => Inner!.OnFollowedTick(context);

        public void OnTick(PartitionContext context) => Inner!.OnTick(context);

        public void OnLogReplaced(int partition, long position) => Inner!.OnLogReplaced(partition, position);

        public void OnPartitionsRecovered(IReadOnlyCollection<int> partitions) => Inner!.OnPartitionsRecovered(partitions);

        public long? GetRecoveryCheckpoint(int partition) => Inner!.GetRecoveryCheckpoint(partition);

        public long? GetFollowedPosition(int partition) => Inner!.GetFollowedPosition(partition);
    }

    /// <summary>What a node knows of the rights: everything is allowed but one permission.</summary>
    private sealed class Allowed : IAlarmAuthorizer
    {
        public volatile string? Refused;

        public Error? Unconfirmed => null;

        public AlarmRight Decide(UserId identity, string permission, Alarm alarm, ClientKind? client = null) => new(permission != Refused);

        public IReadOnlyList<AlarmSight> SightOf(UserId identity) => [new AlarmSight(null, true)];

        public string? GroupName(UserGroupId group, string language) => null;

        public IReadOnlyCollection<UserId> MembersOf(UserGroupId group) => [];
    }

    /// <summary>The pipeline and the system alarms of a node.</summary>
    private sealed class Node : IAsyncDisposable
    {
        private readonly ClusterTestNode _cluster;
        private readonly AlarmRuntime _runtime;
        private readonly GlobalSystemAlarmLog _log;
        private readonly SystemAlarmWorker _worker;
        private readonly FollowSeen _consumers;
        private readonly SystemEventPublisher _events;

        private Node(ClusterTestNode cluster, IReadOnlyList<AlarmRule> stored, Actions? actions, IAlarmAuthorizer? authorizer)
        {
            _cluster = cluster;
            var services = cluster.Services;
            var registry = services.GetRequiredService<ILogRecordTypeRegistry>();
            HistoryJson.RegisterKinds(registry);
            var catalogue = new SystemEventCatalogue();
            catalogue.Register(SystemEventDefinition.Create(Kind, Severity.Warning, []));
            _events = new SystemEventPublisher(catalogue, services.GetRequiredService<IEventLogWriter>(), registry, TimeProvider.System);

            var none = new NoDevices();
            var compiler = new RuleCompiler(new ServiceCollection().AddWatchpointExpressions().BuildServiceProvider().GetRequiredService<IExpressionCompiler>(), none);
            var rules = new RuleSet();
            rules.Replace(RuleIndex.Build([.. stored.Select(r => compiler.Compile(r).Compiled!)]));
            var evaluators = new AlarmEvaluators(() => new RuleEvaluator(() => rules.Index, new ScopeResolver(none), new OverrideResolver(none), none, none, none, () => SiteTimeZone.FromIana("UTC").Value));
            var codec = new AlarmRecordCodec(registry);
            codec.Register();
            _log = new GlobalSystemAlarmLog(services.GetRequiredService<IEventLogWriter>(), cluster.Ownership);
            _runtime = new AlarmRuntime(rules, codec, registry, _log);
            _runtime.Raised += alarm => Popups.Enqueue(alarm.Id);
            _runtime.Transitioned += t => Announced.Enqueue($"{t.Alarm.RuleKey}:{t.Kind}");
            var processor = new SystemAlarmProcessor(rules, evaluators, _runtime, new PipelineAlarmPartitions(services.GetRequiredService<IPartitionDispatcher>()), cluster.Ownership);
            var rights = new AlarmActionRights(authorizer ?? new Allowed());
            Service = new AlarmService(_runtime, services.GetRequiredService<IPartitionOperations>(), rights, TimeProvider.System);
            if (actions is not null)
            {
                // No events of devices in these tests: what is asked about the devices is never read.
                actions.Devices.Inner = new AlarmSubscriber(evaluators, registry, new RuntimeSink(_runtime), null!, null!);
                actions.Handler = new AlarmActionHandler(_runtime, rights, TimeProvider.System, _log);
                actions.Raising.Handler = new AutomationAlarmHandler(_runtime, authorizer ?? new Allowed(), TimeProvider.System, _log, cluster.Ownership, processor);
            }

            Automations = new AutomationAlarms(_runtime, services.GetRequiredService<IPartitionOperations>(), TimeProvider.System);

            _consumers = new FollowSeen(services.GetRequiredService<ILogConsumerFactory>());
            _worker = new SystemAlarmWorker(_consumers, services.GetRequiredService<IEventLogReader>(), registry, processor, _log,
                services.GetRequiredService<ILoggerFactory>().CreateLogger<SystemAlarmWorker>(), cluster.Ownership);
        }

        public static async Task<Node> StartAsync(ClusterTestNode cluster, IReadOnlyList<AlarmRule> rules, CancellationToken ct, Actions? actions = null,
            IAlarmAuthorizer? rights = null)
        {
            var node = new Node(cluster, rules, actions, rights);
            await cluster.Services.GetRequiredService<IPipelineLifecycle>().StartAsync(ct);
            await node._log.StartAsync(ct);
            await node._worker.StartAsync(ct);
            return node;
        }

        /// <summary>What a person signed in on this node can do.</summary>
        public AlarmService Service { get; }

        /// <summary>What an automation that runs on this node can do.</summary>
        public AutomationAlarms Automations { get; }

        /// <summary>The alarms that are open on this node.</summary>
        public IReadOnlyList<AlarmId> Open => [.. _runtime.Partitions.SelectMany(p => p.All).Where(a => a.IsOpen).Select(a => a.Id)];

        /// <summary>The alarms whose raising is in the log, one for each record.</summary>
        public async Task<IReadOnlyList<AlarmId>> RaisedAsync(CancellationToken ct, DeviceId? device = null)
        {
            var raised = new List<AlarmId>();
            var log = _cluster.Services.GetRequiredService<IEventLogReader>();
            await foreach (var record in device is { } of ? log.ReadPartitionsAsync(new HashSet<int> { Partitioning.Of(of) }, 1, ct) : log.ReadGlobalAsync(LogStream.Sys, 1, ct))
            {
                if (record.Envelope.Kind == "alarm.raised")
                {
                    raised.Add(record.Envelope.Corr.Alarm!.Value);
                }
            }

            return raised;
        }

        /// <summary>The alarm of a rule as this node shows it.</summary>
        public Alarm Find(string rule) => _runtime.Partitions.SelectMany(p => p.All).Single(a => a.RuleKey == rule);

        /// <summary>The comments in the log.</summary>
        public async Task<IReadOnlyList<string>> CommentsAsync(CancellationToken ct)
        {
            var comments = new List<string>();
            await foreach (var record in _cluster.Services.GetRequiredService<IEventLogReader>().ReadGlobalAsync(LogStream.Sys, 1, ct))
            {
                if (record.Envelope.Kind == "alarm.commented")
                {
                    comments.Add(record.BodyAs<Watchpoint.History.Contracts.AlarmTransitionBody>(_runtime.Registry).Detail!.Value.GetProperty("text").GetString()!);
                }
            }

            return comments;
        }

        /// <summary>
        /// Whether the node has read what was in the stream when its start began. <see cref="StartAsync"/> comes back before the node has asked for that end: an alarm raised
        /// at once could still count as older than the node, and is then not announced (spec ALM §9.1).
        /// </summary>
        public bool Follows => _consumers.Followed;

        /// <summary>What the live lists of this node got.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<string> Announced { get; } = [];

        /// <summary>The alarms for which this node may show a popup.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<AlarmId> Popups { get; } = [];

        /// <summary>The occurrences of the alarm of a rule on this node; 0 without one.</summary>
        public int Count(string rule) => _runtime.Partitions.SelectMany(p => p.All).SingleOrDefault(a => a.RuleKey == rule)?.Count ?? 0;

        public ValueTask RaiseEventAsync(CancellationToken ct) => _events.PublishAsync(Kind, new Dictionary<string, WpValue>(), null, RecordOrigin.System, ct);

        public async ValueTask DisposeAsync()
        {
            await _worker.StopAsync(CancellationToken.None);
            await _log.StopAsync(CancellationToken.None);
            _worker.Dispose();
            _log.Dispose();
        }
    }

    /// <summary>The consumers of a node, and whether one of them follows a stream already.</summary>
    private sealed class FollowSeen(ILogConsumerFactory inner) : ILogConsumerFactory
    {
        private volatile bool _followed;

        public bool Followed => _followed;

        public ILogConsumer CreateDurable(string name, LogStream stream, IReadOnlyList<string> kindFilter, LogConsumerOptions options) =>
            inner.CreateDurable(name, stream, kindFilter, options);

        public IAsyncEnumerable<LogFollowerBatch> FollowAsync(LogStream stream, IReadOnlyList<string> kindFilter, long? fromSequence, int maxBatch, TimeSpan pollInterval, CancellationToken ct)
        {
            _followed = true;
            return inner.FollowAsync(stream, kindFilter, fromSequence, maxBatch, pollInterval, ct);
        }
    }

    private sealed class NoDevices : IRuleEnvironment, IDeviceFactsSource, IAlarmDeviceSource, ICalendarProbe
    {
        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public IReadOnlySet<string> Calendars => new HashSet<string>();

        public long Revision => 0;

        public IReadOnlyList<DeviceTypeDefinition> TypesInScope(RuleScope scope) => [];

        public bool TryGetEvent(string kind, IReadOnlyList<DeviceTypeDefinition> types, out EventDefinition? definition)
        {
            definition = null;
            return kind == "sysevent:" + Kind;
        }

        public bool ProcedureExists(ProcedureId id) => false;

        public DeviceFacts? Find(DeviceId id) => null;

        public IEnumerable<DeviceFacts> All() => [];

        IAlarmDeviceSource IAlarmDeviceSource.SeenBy(Watchpoint.Api.Contracts.IVisibleScope visible, Watchpoint.Api.Contracts.IVisibleScope personalDataOf) => this;

        IExprObject? IAlarmDeviceSource.Find(DeviceId id, DateTimeOffset at) => null;

        public IReadOnlyList<WpValue> LinkedState(DeviceId device, string linkKind, string propertyPath) => [];

        public bool IsServerUnavailable(DeviceId device) => false;

        public bool IsActive(string calendar, DateTimeOffset at) => false;

        public bool Exists(string calendar) => false;
    }
}
