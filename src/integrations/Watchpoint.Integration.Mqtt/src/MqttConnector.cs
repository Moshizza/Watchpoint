using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using Watchpoint.Integration.Abstractions;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Mqtt.Commands;
using Watchpoint.Integration.Mqtt.Mapping;
using Watchpoint.Integration.Sdk;
using Watchpoint.Integration.Sdk.Resilience;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integration.Mqtt;

[Connector("mqtt.broker")]
public sealed partial class MqttConnector : ConnectorBase, ICommandExecutor, IDiagnostics
{
    /// <summary>The connection's single server.</summary>
    private const string BrokerNativeId = "broker";

    /// <summary>After so many pings in a row without an answer, a minute apart, the link counts as lost (C-MQTT §6.3).</summary>
    private const int UnansweredPings = 3;

    /// <summary>How long the broker has to answer a ping.</summary>
    internal TimeSpan AnswerTime { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Whether a message came since the last look.</summary>
    private volatile bool _received;

    private MqttSettings _settings = null!;
    private readonly List<MappingRule> _rules = new();
    private readonly TopicTrie<MappingRule> _trie = new();
    private readonly Dictionary<string, (MappingRule Rule, CommandRuleMapping Command)> _commandRules = new(StringComparer.Ordinal);
    private DynamicInventory _inventory = null!;
    private MqttSession? _session;
    private readonly HeldAcknowledgements _heldAcks = new();
    private MqttCounters _counters = new();
    private DateTimeOffset _heldAckLogged = DateTimeOffset.MinValue;
    private DateTimeOffset _queueFullLogged = DateTimeOffset.MinValue;
    private DateTimeOffset _tooLargeLogged = DateTimeOffset.MinValue;
    private DateTimeOffset _limitedLogged = DateTimeOffset.MinValue;
    private DateTimeOffset _floodingLogged = DateTimeOffset.MinValue;
    private DateTimeOffset _maxDevicesLogged = DateTimeOffset.MinValue;

    /// <summary>By rule: one with bad payloads must not hide another.</summary>
    private readonly Dictionary<string, DateTimeOffset> _decodeLogged = new(StringComparer.Ordinal);
    private IncomingQueue _incoming = null!;
    private volatile bool _leaving;
    private MqttTrace _trace = null!;
    private SecretMask _traceMask = new();

    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastMessageTime = new(StringComparer.Ordinal);
    /// <summary>Guards the order of property reports between the receive loop and the timers, and the two maps below.</summary>
    private readonly Lock _reports = new();
    private readonly Dictionary<(string NativeId, string Path), PropertyValue> _coalescedProperties = [];
    private readonly Dictionary<(string NativeId, string Path), (PropertyValue Last, DateTimeOffset StaleAt)> _staleAfter = [];
    private ITimer? _coalescedTimer;
    private readonly ConcurrentDictionary<string, int> _messageCountPerSec = new(StringComparer.Ordinal);
    private DateTimeOffset _lastSecWindow = DateTimeOffset.MinValue;
    private int _burstCount;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<MqttApplicationMessage>> _pendingResponses = new(StringComparer.Ordinal);

    /// <summary>Gets the settings as read (tests).</summary>
    internal MqttSettings Settings => _settings;

    public override async ValueTask<Result> InitializeAsync(IConnectorContext context, CancellationToken ct)
    {
        await base.InitializeAsync(context, ct).ConfigureAwait(false);

        var settingsRes = MqttSettingsParser.Parse(context.Settings);
        if (!settingsRes.IsSuccess) return Result.Failure(settingsRes.Error);

        _settings = settingsRes.Value;
        _rules.Clear();
        _counters = new();
        _coalescedProperties.Clear();
        _staleAfter.Clear();

        if (context.Settings.TryGetProperty("mappings", out var mappingsEl) && mappingsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in mappingsEl.EnumerateArray())
            {
                var ruleRes = RuleValidator.ParseRule(item);
                if (!ruleRes.IsSuccess) return Result.Failure(ruleRes.Error);

                var rule = ruleRes.Value;
                _rules.Add(rule);
                _trie.Add(rule.Pattern, rule);

                if (rule.Command != null)
                {
                    _commandRules[rule.Command.CommandName] = (rule, rule.Command);
                }
            }
        }

        _inventory = new DynamicInventory(context, _settings.MaxDevices);
        _session = new MqttSession();

        // Once for all links: added at each connect, it would report every message once more after each reconnect.
        _session.Client.ApplicationMessageReceivedAsync += ReceiveAsync;
        _trace = new MqttTrace(Logger, () => _traceMask);
        _incoming = new IncomingQueue(ProcessApplicationMessageAsync, _settings.MaxQueuedMessages, IncomingQueue.DefaultMaxBytes, OnQueueFull,
            ex => MqttLog.MqttMessageFailed(Logger, ex));

        await _inventory.RestoreAsync(_rules, ct).ConfigureAwait(false);
        return Result.Success();
    }

    /// <summary>How long the connection test listens (C-MQTT §7). By the clock of the computer: it waits for what others send.</summary>
    internal TimeSpan TestWindow { get; init; } = TimeSpan.FromSeconds(5);

    public override async ValueTask<ConnectionTestResult> TestAsync(CancellationToken ct)
    {
        try
        {
            using var client = new MqttFactory().CreateMqttClient();
            var testClientId = (_settings.ClientId ?? $"watchpoint-{Context.Connection.Id:N}") + "-test";
            var (password, clientCert, clientKey) = await ResolveSecretsAsync(ct).ConfigureAwait(false);

            var options = MqttSession.BuildClientOptions(
                _settings with { CleanSession = true },
                testClientId,
                password,
                clientCert,
                clientKey);

            var connResult = await _trace.ConnectAsync(client, options, _settings, ct).ConfigureAwait(false);

            if (connResult.ResultCode == MqttClientConnectResultCode.Success)
            {
                // Retained messages come with the subscription, the others as their senders send them.
                var received = 0;
                var topics = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
                client.ApplicationMessageReceivedAsync += e =>
                {
                    Interlocked.Increment(ref received);
                    topics.TryAdd(e.ApplicationMessage.Topic, true);
                    _trace.Message("RECEIVED", e.ApplicationMessage);
                    return Task.CompletedTask;
                };
                var filters = _rules.Select(r => new MqttTopicFilter
                {
                    Topic = r.Pattern.SubscriptionFilter,
                    QualityOfServiceLevel = (MqttQualityOfServiceLevel)r.Qos,
                }).ToList();

                if (filters.Count > 0)
                {
                    var granted = await _trace.SubscribeAsync(client, new MqttClientSubscribeOptions
                    {
                        TopicFilters = filters,
                    }, ct).ConfigureAwait(false);
                    var refused = granted.Items.Where(i => (int)i.ResultCode >= 0x80).Select(i => i.TopicFilter.Topic).Distinct(StringComparer.Ordinal).ToList();
                    if (refused.Count > 0)
                    {
                        await _trace.DisconnectAsync(client, ct).ConfigureAwait(false);
                        return ConnectionTestResult.Failed(FailureCategory.AuthenticationFailed,
                            ConnectorMessage.Of(MqttMessages.SubscriptionRefused, ("topics", string.Join(", ", refused.Take(5))), ("count", refused.Count)));
                    }

                    await Task.Delay(TestWindow, TimeProvider.System, ct).ConfigureAwait(false);
                }

                await _trace.DisconnectAsync(client, ct).ConfigureAwait(false);

                var seconds = (int)Math.Ceiling(TestWindow.TotalSeconds);
                var count = Volatile.Read(ref received);
                return new ConnectionTestResult(true, null,
                    count == 0
                        ? ConnectorMessage.Of(MqttMessages.TestNothing, ("seconds", seconds))
                        : ConnectorMessage.Of(MqttMessages.TestReceived, ("messages", count), ("topics", topics.Count), ("seconds", seconds)),
                    new ServerIdentity(
                        Model: "MQTTnet",
                        Version: _settings.ProtocolVersion,
                        Serial: null,
                        Extra: new Dictionary<string, string>()));
            }

            return ConnectionTestResult.Failed(
                FailureCategory.ConnectionDown,
                ConnectorMessage.Of(MqttMessages.ConnectFailed, ("reason", connResult.ResultCode.ToString())));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var (category, message) = await DescribeFailureAsync(ex, ct).ConfigureAwait(false);
            return ConnectionTestResult.Failed(category, message);
        }
    }

    public override ValueTask<InventorySnapshot> DescribeAsync(CancellationToken ct)
    {
        var devices = _inventory.GetAllDevices();
        return ValueTask.FromResult(new InventorySnapshot(
            Servers: [],
            Devices: devices,
            IsComplete: false));
    }

    protected override (FailureCategory Category, ConnectorMessage Message) MapFailure(Exception exception) =>
        Explain(exception) ?? base.MapFailure(exception);

    private async Task<(FailureCategory Category, ConnectorMessage Message)> DescribeFailureAsync(Exception exception, CancellationToken ct)
    {
        var (category, message) = MapFailure(exception);
        var mask = await SecretMaskAsync(ct).ConfigureAwait(false);
        return (category, new ConnectorMessage(message.Key, message.Args.ToDictionary(a => a.Key, a => a.Value is string text ? mask.Apply(text) : a.Value)));
    }

    /// <summary>The failures of a broker connection an operator can act on; MQTTnet wraps the cause in its own exceptions.</summary>
    private static (FailureCategory Category, ConnectorMessage Message)? Explain(Exception exception)
    {
        for (var cause = exception; cause is not null; cause = cause.InnerException)
        {
            switch (cause)
            {
                case MQTTnet.Adapter.MqttConnectingFailedException
                {
                    ResultCode: MqttClientConnectResultCode.BadUserNameOrPassword or MqttClientConnectResultCode.NotAuthorized
                        or MqttClientConnectResultCode.BadAuthenticationMethod
                } refused:
                    return (FailureCategory.AuthenticationFailed,
                        ConnectorMessage.Of(MqttMessages.AuthenticationFailed, ("reason", refused.ResultCode.ToString())));
                case AuthenticationException tls:
                    return (FailureCategory.TlsError, ConnectorMessage.Of(MqttMessages.TlsFailed, ("reason", tls.Message)));
                case MissingClientCertificateException:
                    return (FailureCategory.InvalidSettings, ConnectorMessage.Of(MqttMessages.ClientCertificateMissing));
                case SocketException socket:
                    return (FailureCategory.Unreachable, ConnectorMessage.Of(MqttMessages.Unreachable, ("reason", socket.Message)));
            }
        }

        return null;
    }

    /// <summary>
    /// None for the base class: the connector reports the broker itself, because the base class would say <c>Online</c> after what the
    /// broker says of its gateway, and so over it.
    /// </summary>
    protected override string RootServerNativeId => string.Empty;

    protected override async ValueTask ConnectOnceAsync(CancellationToken ct)
    {
        var clientId = _settings.ClientId ?? $"watchpoint-{Context.Connection.Id:N}";
        var (password, clientCert, clientKey) = await ResolveSecretsAsync(ct).ConfigureAwait(false);

        var options = MqttSession.BuildClientOptions(
            _settings,
            clientId,
            password,
            clientCert,
            clientKey);

        // What still waits from an earlier link is sent again by the broker (QoS 1/2) or is lost with that link.
        _incoming.Clear();

        OnConnecting();
        var result = await _trace.ConnectAsync(_session!.Client, options, _settings, ct).ConfigureAwait(false);
        OnConnected(result.IsSessionPresent);
        if (result.ResultCode != MqttClientConnectResultCode.Success)
        {
            throw new InvalidOperationException($"MQTT connection failed: {result.ResultCode}");
        }

        MqttLog.MqttConnected(Logger, _settings.Host, _settings.Port, _settings.ProtocolVersion, result.IsSessionPresent);
        if (options.SessionExpiryInterval > 0 && result.SessionExpiryInterval is { } granted && granted < options.SessionExpiryInterval)
        {
            MqttLog.MqttSessionShortened(Logger, granted, options.SessionExpiryInterval);
        }

        // Before the subscriptions: what the broker then says of its gateway (`availability`) comes after it, and stays.
        _inventory.ReportBrokerServer(BrokerNativeId, _settings.Host, _settings.Port);
        Context.Sink.ReportServerHealth(BrokerNativeId, Connectivity.Online);
        try
        {
            await SubscribeAsync(_session.Client, ct).ConfigureAwait(false);
        }
        catch
        {
            ReportBrokerLost();
            throw;
        }
    }

    private void ReportBrokerLost() => Context.Sink.ReportServerHealth(BrokerNativeId, Connectivity.Unknown, reason: "connectionLost");

    private async Task SubscribeAsync(IMqttClient client, CancellationToken ct)
    {
        var filters = _rules.Select(r => new MqttTopicFilter
        {
            Topic = r.Pattern.SubscriptionFilter,
            QualityOfServiceLevel = (MqttQualityOfServiceLevel)r.Qos,
        }).ToList();

        if (_settings.Availability != null)
        {
            filters.Add(new MqttTopicFilter
            {
                Topic = _settings.Availability.Topic,
                QualityOfServiceLevel = MqttQualityOfServiceLevel.AtLeastOnce,
            });
        }

        if (filters.Count > 0)
        {
            var subOptions = new MqttClientSubscribeOptions
            {
                TopicFilters = filters,
            };
            await _trace.SubscribeAsync(client, subOptions, ct).ConfigureAwait(false);
            var topicSummary = filters.Count.ToString(CultureInfo.InvariantCulture);
            MqttLog.MqttSubscribed(Logger, topicSummary);
        }
    }

    protected override async ValueTask RunConnectedAsync(CancellationToken ct)
    {
        var timer = Context.Time.CreateTimer(
            _ => CheckStaleDevices(),
            null,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(5));

        try
        {
            var looked = Context.Time.GetTimestamp();
            var unanswered = 0;
            while (!ct.IsCancellationRequested && _session!.Client.IsConnected)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), Context.Time, ct).ConfigureAwait(false);
                if (Context.Time.GetElapsedTime(looked) >= AliveInterval)
                {
                    looked = Context.Time.GetTimestamp();
                    if (!_incoming.MovesOn())
                    {
                        continue;
                    }

                    _received = false;
                    if (await BrokerIsThereAsync(_session.Client, ct).ConfigureAwait(false))
                    {
                        unanswered = 0;
                        ReportAlive();
                    }
                    else if (!_received && ++unanswered >= UnansweredPings)
                    {
                        await EndLinkAsync(_session.Client).ConfigureAwait(false);
                        throw new TimeoutException($"No answer from the broker to {unanswered} pings");
                    }
                }

                if (_received)
                {
                    // It sends: it is there, though it does not answer pings.
                    unanswered = 0;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            timer.Dispose();
            ReportBrokerLost();
        }
    }

    protected override async ValueTask DisconnectAsync(CancellationToken ct)
    {
        // The handler stays: without one, the library acknowledges what still comes, and nobody reports it.
        _leaving = true;
        if (_session is not null)
        {
            try
            {
                await _incoming.ClearAsync().WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The message being processed takes too long: the link is closed all the same.
            }
        }

        await _heldAcks.FinishAsync().ConfigureAwait(false);

        // After the message being processed, which may have kept a value back.
        FlushCoalescedProperties();
        if (_session?.Client is { IsConnected: true } connected)
        {
            // A stop that has run out of time still says goodbye, within a limit of its own.
            using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await UntilReadAsync(connected, ct).ConfigureAwait(false);
                await _trace.DisconnectAsync(connected, ct.IsCancellationRequested ? bounded.Token : ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (LinkIsGone(ex))
            {
                // The broker dropped the socket between the IsConnected check and the DISCONNECT packet (broken
                // pipe): the session is already gone, which is what stopping wants (INT-C-007).
            }
        }
    }

    /// <summary>
    /// The link broke, or the library closes it: it does so when the answer to a subscription comes that the stop has cancelled.
    /// </summary>
    private static bool LinkIsGone(Exception ex) =>
        ex is MQTTnet.Exceptions.MqttCommunicationException or MQTTnet.Exceptions.MqttProtocolViolationException;

    /// <summary>
    /// Whether the broker still answers, though no message comes. The keep-alive asks it, and ends the link when no answer comes; where
    /// it is switched off, this asks.
    /// </summary>
    private async Task<bool> BrokerIsThereAsync(IMqttClient client, CancellationToken ct)
    {
        if (_settings.KeepAlive > TimeSpan.Zero)
        {
            return client.IsConnected;
        }

        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(AnswerTime);
        try
        {
            await client.PingAsync(patience.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && (ex is OperationCanceledException || LinkIsGone(ex)))
        {
            return false;
        }
    }

    /// <summary>Closes a link on which nobody answers, so that a new one can be made; nobody has to read the goodbye.</summary>
    private async Task EndLinkAsync(IMqttClient client)
    {
        using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await _trace.DisconnectAsync(client, bounded.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException || LinkIsGone(ex))
        {
            // It is closed all the same.
        }
    }

    /// <summary>
    /// Waits a moment until the broker has read the acknowledgements: it reads a link in order, so its answer to a ping comes after
    /// them. Else the next instance can be connected before, and gets the messages again.
    /// </summary>
    private static async Task UntilReadAsync(IMqttClient client, CancellationToken ct)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(UnfinishedReports.Patience);
        try
        {
            await client.PingAsync(patience.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException || LinkIsGone(ex))
        {
            // No answer: the stop goes on, and the broker may send the messages again.
        }
    }

    /// <summary>
    /// Takes a message from the client library and returns at once: the library's own queue has no bound, so the wait is here.
    /// </summary>
    internal async Task ReceiveAsync(MqttApplicationMessageReceivedEventArgs e)
    {
        e.AutoAcknowledge = false;
        if (_leaving)
        {
            // Not acknowledged: the broker keeps it for the next instance (QoS 1/2).
            return;
        }

        _received = true;
        _trace.Message("RECEIVED", e.ApplicationMessage);
        if (e.ApplicationMessage.PayloadSegment.Count <= _settings.MaxPacketBytes)
        {
            _incoming.Add(e);
            return;
        }

        _counters.TooLarge();
        if (OnceAMinute(ref _tooLargeLogged))
        {
            MqttLog.MqttMessageTooLarge(Logger, e.ApplicationMessage.Topic, _settings.MaxPacketBytes);
        }

        // Acknowledged, or the broker would send it again for ever.
        if (e.ApplicationMessage.QualityOfServiceLevel != MqttQualityOfServiceLevel.AtMostOnce)
        {
            await e.AcknowledgeAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>What can come with every message is warned of once a minute.</summary>
    private bool OnceAMinute(ref DateTimeOffset logged)
    {
        var now = Context.Time.GetUtcNow();
        if (now - logged < TimeSpan.FromMinutes(1))
        {
            return false;
        }

        logged = now;
        return true;
    }

    private void OnQueueFull()
    {
        _counters.DroppedFromQueue();
        if (OnceAMinute(ref _queueFullLogged))
        {
            MqttLog.MqttQueueFull(Logger);
        }
    }

    internal async Task ProcessApplicationMessageAsync(MqttApplicationMessageReceivedEventArgs e)
    {
        e.AutoAcknowledge = false;
        if (await _heldAcks.TryResumeAsync(e).ConfigureAwait(false))
        {
            return;
        }

        var topic = e.ApplicationMessage.Topic;
        var payloadBytes = e.ApplicationMessage.PayloadSegment.ToArray();

        if (e.ApplicationMessage.CorrelationData is { Length: > 0 } corrBytes)
        {
            var corrStr = System.Text.Encoding.UTF8.GetString(corrBytes);
            if (_pendingResponses.TryRemove(corrStr, out var tcs))
            {
                tcs.TrySetResult(e.ApplicationMessage);
            }
        }

        if (_settings.Availability != null && string.Equals(topic, _settings.Availability.Topic, StringComparison.Ordinal))
        {
            var text = System.Text.Encoding.UTF8.GetString(payloadBytes).Trim();
            if (string.Equals(text, _settings.Availability.OnlinePayload, StringComparison.OrdinalIgnoreCase))
            {
                Context.Sink.ReportServerHealth(BrokerNativeId, Connectivity.Online);
            }
            else if (string.Equals(text, _settings.Availability.OfflinePayload, StringComparison.OrdinalIgnoreCase))
            {
                Context.Sink.ReportServerHealth(BrokerNativeId, Connectivity.Unknown, reason: "MQTT availability offline payload received");
            }

            await FlushAndAckAsync(e).ConfigureAwait(false);
            return;
        }

        var matchingRules = _trie.Match(topic);
        if (matchingRules.Count > 0)
        {
            _counters.Message();
            foreach (var rule in matchingRules)
            {
                _counters.Matched(rule.Id);
            }
        }

        if (matchingRules.Count == 0)
        {
            await FlushAndAckAsync(e).ConfigureAwait(false);
            return;
        }

        var now = Context.Time.GetUtcNow();

        // The limit coalesces property values; an event is never discarded for it (C-MQTT §6.2).
        var limited = !CheckRateLimit(topic, now);
        if (limited)
        {
            if (OnceAMinute(ref _limitedLogged))
            {
                MqttLog.MqttRateLimitExceeded(Logger, topic);
            }

            var kept = false;

            foreach (var rule in matchingRules)
            {
                if (rule.PropertyPath != null && rule.Pattern.TryMatch(topic, out var caps))
                {
                    var nativeId = NativeIdOf(rule, caps!);

                    if (PayloadDecoder.TryDecode(payloadBytes, rule, out var val, out var srcTime, out _, out _))
                    {
                        _lastMessageTime[nativeId] = now;
                        KeepForLater((nativeId, rule.PropertyPath), new PropertyValue(val, srcTime, rule.Unit), rule, now);
                        kept = true;
                    }
                }
            }

            if (kept)
            {
                _counters.Coalesce();
            }
            else if (matchingRules.All(r => string.IsNullOrEmpty(r.EventPath)))
            {
                _counters.Drop();
            }
        }

        HashSet<DeviceKey> reported = [];
        foreach (var rule in matchingRules)
        {
            if ((limited && !string.IsNullOrEmpty(rule.PropertyPath)) || !rule.Pattern.TryMatch(topic, out var captures)) continue;

            var nativeId = NativeIdOf(rule, captures!);

            var created = _inventory.TryTrackDevice(nativeId, rule, captures!, out var devItem);
            if (created)
            {
                _counters.DeviceCreated();
            }
            else if (devItem == null)
            {
                if (OnceAMinute(ref _maxDevicesLogged))
                {
                    MqttLog.MqttMaxDevicesExceeded(Logger, nativeId);
                }

                continue;
            }

            var devKey = new DeviceKey(BrokerNativeId, nativeId);
            _lastMessageTime[nativeId] = now;

            if (!PayloadDecoder.TryDecode(payloadBytes, rule, out var val, out var sourceTime, out var evtPayload, out var decodeError))
            {
                // The error quotes the payload, where a device may echo a secret.
                var error = _traceMask.Apply(decodeError ?? "Decode failed");
                if (OnceAMinute(ref CollectionsMarshal.GetValueRefOrAddDefault(_decodeLogged, rule.Id, out _)))
                {
                    MqttLog.MqttPayloadDecodeFailed(Logger, topic, error);
                }

                _counters.DecodeFailed(rule.Id, error);
                continue;
            }

            reported.Add(devKey);
            if (!string.IsNullOrEmpty(rule.PropertyPath))
            {
                ReportValue((nativeId, rule.PropertyPath), new PropertyValue(val, sourceTime, rule.Unit), rule, now);
            }
            else if (!string.IsNullOrEmpty(rule.EventPath))
            {
                Context.Sink.ReportEvent(
                    devKey,
                    rule.EventPath,
                    evtPayload,
                    sourceTime);
            }
        }

        await FlushAndAckAsync(e, reported).ConfigureAwait(false);
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync().ConfigureAwait(false);
        if (_coalescedTimer is { } timer)
        {
            await timer.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static string NativeIdOf(MappingRule rule, IReadOnlyDictionary<string, string> captures) =>
        !string.IsNullOrEmpty(rule.DeviceNativeIdTemplate)
            ? ValueMapper.Substitute(rule.DeviceNativeIdTemplate, captures)
            : captures.Values.FirstOrDefault() ?? "unknown";

    /// <summary>
    /// Acknowledges a QoS 1/2 message once its reports are durable. While the sink holds some of them (a device not imported
    /// yet) only this message waits, apart from the receive loop: MQTTnet hands over the next message when this returns.
    /// </summary>
    private async Task FlushAndAckAsync(MqttApplicationMessageReceivedEventArgs e, IReadOnlyCollection<DeviceKey>? reported = null)
    {
        Task? held = null;
        try
        {
            await Context.Sink.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            if (e.ApplicationMessage.QualityOfServiceLevel == MqttQualityOfServiceLevel.AtMostOnce)
            {
                return;
            }

            if (reported is { Count: > 0 })
            {
                var settled = Context.Sink.FlushAsync(reported, CancellationToken.None).AsTask();
                if (settled.IsCompleted)
                {
                    await settled.ConfigureAwait(false);
                }
                else
                {
                    held = settled;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // The connection is stopping and the reports may be lost: unacknowledged, the broker sends the message again.
            return;
        }

        if (held is not null)
        {
            if (_heldAcks.TryAdd(e, held))
            {
                return;
            }

            _ = held.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            if (OnceAMinute(ref _heldAckLogged))
            {
                MqttLog.MqttAcknowledgedWhileHeld(Logger, e.ApplicationMessage.Topic);
            }
        }

        await e.AcknowledgeAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Gets the messages whose acknowledgement waits for the sink (tests).</summary>
    internal int WaitingAcknowledgements => _heldAcks.Waiting;

    /// <summary>Gets the settled messages of an earlier link that the broker has yet to send again (tests).</summary>
    internal int SettledForRedelivery => _heldAcks.SettledForRedelivery;

    /// <summary>A new link is about to open. Before it does: the broker may send again what waits at once.</summary>
    internal void OnConnecting() => _heldAcks.OnConnecting();

    internal void OnConnected(bool sessionPresent)
    {
        if (!sessionPresent)
        {
            _heldAcks.OnSessionLost();
        }
    }

    private bool CheckRateLimit(string topic, DateTimeOffset now)
    {
        if (now - _lastSecWindow >= TimeSpan.FromSeconds(1))
        {
            _lastSecWindow = now;
            _messageCountPerSec.Clear();
            _burstCount = 0;
            FlushCoalescedProperties();
        }

        _burstCount++;
        if (_burstCount > _settings.MaxMessagesPerSecond * 3)
        {
            if (OnceAMinute(ref _floodingLogged))
            {
                MqttLog.MqttFlooding(Logger, topic);
            }

            ReportDegraded(ConnectorMessage.Of("mqtt.flood_detected", ("topic", topic)));
            return false;
        }

        var current = _messageCountPerSec.AddOrUpdate(topic, 1, (_, count) => count + 1);
        return current <= _settings.MaxMessagesPerSecond;
    }

    private void ReportValue((string NativeId, string Path) key, PropertyValue value, MappingRule rule, DateTimeOffset now)
    {
        lock (_reports)
        {
            _coalescedProperties.Remove(key);
            WatchStaleness(key, value, rule, now);
            Report(key, value, Quality.Good);
        }
    }

    /// <summary>Keeps the latest value of a rate-limited topic and reports it when the window ends, message or not.</summary>
    private void KeepForLater((string NativeId, string Path) key, PropertyValue value, MappingRule rule, DateTimeOffset now)
    {
        lock (_reports)
        {
            _coalescedProperties[key] = value;
            WatchStaleness(key, value, rule, now);
            _coalescedTimer ??= Context.Time.CreateTimer(_ => FlushCoalescedProperties(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            var left = _lastSecWindow + TimeSpan.FromSeconds(1) - now;
            _coalescedTimer.Change(left > TimeSpan.Zero ? left : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>The rule's <c>staleAfter</c>, else the connection's (C-MQTT §4). Called with <see cref="_reports"/> held.</summary>
    private void WatchStaleness((string NativeId, string Path) key, PropertyValue value, MappingRule rule, DateTimeOffset now)
    {
        if ((rule.StaleAfter ?? _settings.StaleAfter) is { } after)
        {
            _staleAfter[key] = (value, now + after);
        }
        else
        {
            _staleAfter.Remove(key);
        }
    }

    private void Report((string NativeId, string Path) key, PropertyValue value, Quality quality) =>
        Context.Sink.ReportProperty(new DeviceKey(BrokerNativeId, key.NativeId), key.Path, value.Value, quality, value.Time, value.Unit);

    private void FlushCoalescedProperties()
    {
        lock (_reports)
        {
            foreach (var (key, value) in _coalescedProperties)
            {
                Report(key, value, Quality.Good);
            }

            _coalescedProperties.Clear();
        }
    }

    internal void CheckStaleDevices()
    {
        var now = Context.Time.GetUtcNow();

        lock (_reports)
        {
            foreach (var (key, watched) in _staleAfter.Where(w => now >= w.Value.StaleAt).ToList())
            {
                // Once: the next message watches the property again.
                _staleAfter.Remove(key);
                Report(key, watched.Last, Quality.Uncertain);
            }
        }

        if (_settings.DeviceOfflineAfter.HasValue)
        {
            foreach (var kvp in _lastMessageTime)
            {
                if (now - kvp.Value > _settings.DeviceOfflineAfter.Value)
                {
                    var devKey = new DeviceKey(BrokerNativeId, kvp.Key);
                    Context.Sink.ReportDeviceHealth(devKey, Connectivity.Offline, reason: "Device offline timeout exceeded");
                }
            }
        }
    }

    public async ValueTask<ConnectorCommandResult> ExecuteAsync(
        ConnectorCommand command,
        CancellationToken ct)
    {
        if (!_commandRules.TryGetValue(command.Command, out var entry))
        {
            return ConnectorCommandResult.NotSupported();
        }

        var (rule, cmdMapping) = entry;
        var now = Context.Time.GetUtcNow();
        var captures = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["deviceId"] = command.Target.Key.NativeId,
            ["nativeId"] = command.Target.Key.NativeId
        };

        var parameters = command.Arguments.ToDictionary(k => k.Key, v => (object?)v.Value.ToString());
        var message = PublishMapper.BuildMessage(cmdMapping, captures, parameters, now);

        if (!string.IsNullOrEmpty(cmdMapping.ResponseTopicTemplate) && message.CorrelationData is { Length: > 0 } corrBytes)
        {
            var corrStr = System.Text.Encoding.UTF8.GetString(corrBytes);
            var tcs = new TaskCompletionSource<MqttApplicationMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingResponses[corrStr] = tcs;

            await _trace.PublishAsync(_session!.Client, message, ct).ConfigureAwait(false);

            try
            {
                using var timeoutCts = new CancellationTokenSource(cmdMapping.Timeout);
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
                var resp = await tcs.Task.WaitAsync(linkedCts.Token).ConfigureAwait(false);

                return ConnectorCommandResult.Succeeded();
            }
            catch (OperationCanceledException)
            {
                _pendingResponses.TryRemove(corrStr, out _);
                return ConnectorCommandResult.Failed(FailureCategory.Timeout, ConnectorMessage.Of("mqtt.command_timeout"));
            }
        }
        else
        {
            await _trace.PublishAsync(_session!.Client, message, ct).ConfigureAwait(false);
            return ConnectorCommandResult.Succeeded();
        }
    }

    private async Task<(string? Password, X509Certificate2? ClientCert, string? ClientKey)> ResolveSecretsAsync(CancellationToken ct)
    {
        string? password = null;
        using var pwdSecret = await Context.Secrets.GetAsync("password", ct).ConfigureAwait(false);
        if (pwdSecret != null)
        {
            password = pwdSecret.UseAsString(s => s);
        }

        // Before anything is sent: the trace masks what a peer echoes.
        _traceMask = new(password);

        X509Certificate2? clientCert = null;
        string? clientKey = null;

        if (!_settings.Auth.ClientCertificate)
        {
            return (password, null, null);
        }

        using var certSecret = await Context.Secrets.GetAsync("clientCertificate", ct).ConfigureAwait(false);
        if (certSecret != null)
        {
            var certPem = certSecret.UseAsString(s => s);
            using var keySecret = await Context.Secrets.GetAsync("clientKey", ct).ConfigureAwait(false);
            if (keySecret != null)
            {
                clientKey = keySecret.UseAsString(s => s);
            }

            _traceMask = new(password, certPem, clientKey);

            if (clientKey != null)
            {
                // Read back from PKCS#12: Windows cannot sign with the in-memory key of a PEM import.
                using var fromPem = X509Certificate2.CreateFromPem(certPem, clientKey);
                clientCert = X509CertificateLoader.LoadPkcs12(fromPem.Export(X509ContentType.Pkcs12), password: null);
            }
        }

        if (clientCert == null)
        {
            throw new MissingClientCertificateException();
        }

        return (password, clientCert, clientKey);
    }
}

/// <summary>A property value as last received.</summary>
internal readonly record struct PropertyValue(WpValue Value, DateTimeOffset? Time, string? Unit);

/// <summary>A client certificate is asked for but the certificate or its key is not among the secrets.</summary>
internal sealed class MissingClientCertificateException : Exception
{
    public MissingClientCertificateException()
        : base("The client certificate or its key is missing.")
    {
    }
}
