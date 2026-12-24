using System.Globalization;
using System.Text;
using System.Text.Json;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Protocol;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Mqtt.Mapping;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Time;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integration.Mqtt;

/// <summary>
/// Diagnostics of the MQTT connector (spec C-MQTT §8): sniff, testMapping, publish, stats. Who may run them and the audit of every
/// run are the runtime's (IRT §10).
/// </summary>
public sealed partial class MqttConnector
{
    /// <summary>The <c>sniff</c> action.</summary>
    public const string SniffAction = "sniff";

    /// <summary>The <c>testMapping</c> action.</summary>
    public const string TestMappingAction = "testMapping";

    /// <summary>The <c>publish</c> action (writes to a device).</summary>
    public const string PublishAction = "publish";

    /// <summary>The <c>stats</c> action.</summary>
    public const string StatsAction = "stats";

    internal const int MaxSniffMessages = 1000;
    internal const int DefaultSniffMessages = 200;
    internal const int MaxSamplePayloadBytes = 1024;
    internal const int MaxSampleTopicLength = 256;
    internal const int MaxSamplesLength = 256 * 1024;
    internal const int MaxStatsRules = 200;
    private const int MaxShownErrorLength = 512;

    internal static readonly TimeSpan DefaultSniffDuration = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan MaxSniffDuration = TimeSpan.FromSeconds(60);

    private static readonly JsonSerializerOptions _durations = new() { Converters = { new Iso8601DurationConverter() } };

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<DiagnosticItem>> GetDiagnosticsAsync(CancellationToken ct)
    {
        var mask = await SecretMaskAsync(ct).ConfigureAwait(false);
        var connected = _session?.Client.IsConnected ?? false;
        var error = Shown(_counters.LastError, mask);
        return
        [
            new("connected", ConnectorMessage.Of(MqttMessages.ItemConnected), WpValue.Bool(connected),
                connected ? DiagnosticLevel.Info : DiagnosticLevel.Error),
            new("received", ConnectorMessage.Of(MqttMessages.ItemReceived), WpValue.Int(_counters.Received)),
            new("decodeErrors", ConnectorMessage.Of(MqttMessages.ItemDecodeErrors), WpValue.Int(_counters.DecodeErrors), Warning(_counters.DecodeErrors)),
            new("coalesced", ConnectorMessage.Of(MqttMessages.ItemCoalesced), WpValue.Int(_counters.Coalesced), Warning(_counters.Coalesced)),
            new("dropped", ConnectorMessage.Of(MqttMessages.ItemDropped), WpValue.Int(_counters.Dropped), Warning(_counters.Dropped)),
            new("queueDropped", ConnectorMessage.Of(MqttMessages.ItemQueueDropped), WpValue.Int(_counters.QueueDropped), Warning(_counters.QueueDropped)),
            new("oversized", ConnectorMessage.Of(MqttMessages.ItemOversized), WpValue.Int(_counters.Oversized), Warning(_counters.Oversized)),
            new("devicesCreated", ConnectorMessage.Of(MqttMessages.ItemDevicesCreated), WpValue.Int(_counters.DevicesCreated)),
            new("waitingAcknowledgements", ConnectorMessage.Of(MqttMessages.ItemWaitingAcknowledgements), WpValue.Int(WaitingAcknowledgements)),
            new("lastError", ConnectorMessage.Of(MqttMessages.ItemLastError), WpValue.String(error),
                error.Length > 0 ? DiagnosticLevel.Warning : DiagnosticLevel.Info),
        ];
    }

    /// <inheritdoc />
    public async ValueTask<Result<ConnectorMessage>> RunActionAsync(string actionId, JsonElement args, CancellationToken ct)
    {
        switch (actionId)
        {
            case SniffAction:
                return await SniffAsync(args, ct).ConfigureAwait(false);
            case TestMappingAction:
                return TestMapping(args, await SecretMaskAsync(ct).ConfigureAwait(false));
            case PublishAction:
                return await PublishDiagnosticAsync(args, ct).ConfigureAwait(false);
            case StatsAction:
                return Stats(await SecretMaskAsync(ct).ConfigureAwait(false));
            default:
                return CommonErrors.ValidationFailed([FieldError.Create("/actionId", ErrorCode.FromTrusted("mqtt.diagnostics.unknown_action"), ("actionId", actionId))]);
        }
    }

    /// <summary>
    /// Listens on a client of its own, with a client id of its own, a clean session and QoS 0: the connection's session, its
    /// subscriptions and its acknowledgements are not touched, and the broker keeps nothing for the sniffer afterwards.
    /// </summary>
    private async ValueTask<Result<ConnectorMessage>> SniffAsync(JsonElement args, CancellationToken ct)
    {
        var filter = StringArg(args, "filter") ?? "#";
        if (!IsTopicFilter(filter))
        {
            return Invalid("/filter", "mqtt.diagnostics.invalid_filter");
        }

        var max = DefaultSniffMessages;
        if (args.TryGetProperty("max", out var maxArg) && (!maxArg.TryGetInt32(out max) || max < 1 || max > MaxSniffMessages))
        {
            return Invalid("/max", CommonErrorCodes.ValueOutOfRange.Value, ("min", 1), ("max", MaxSniffMessages));
        }

        var duration = DefaultSniffDuration;
        if (args.TryGetProperty("duration", out var durationArg))
        {
            try
            {
                duration = durationArg.Deserialize<TimeSpan>(_durations);
            }
            catch (JsonException)
            {
                return CommonErrors.ValidationFailed([CommonErrors.InvalidFormatAt("/duration", "ISO 8601 duration")]);
            }
        }

        if (duration <= TimeSpan.Zero || duration > MaxSniffDuration)
        {
            return Invalid("/duration", CommonErrorCodes.ValueOutOfRange.Value, ("min", "PT0S"), ("max", "PT60S"));
        }

        var mask = await SecretMaskAsync(ct).ConfigureAwait(false);
        var capture = new SniffCapture(max, mask);
        var clientId = (_settings.ClientId ?? $"watchpoint-{Context.Connection.Id:N}") + "-sniff-" + Guid.NewGuid().ToString("N")[..8];
        using var client = new MqttFactory().CreateMqttClient();
        client.ApplicationMessageReceivedAsync += e =>
        {
            _trace.Message("RECEIVED", e.ApplicationMessage);
            capture.Add(e.ApplicationMessage);
            return Task.CompletedTask;
        };
        client.DisconnectedAsync += _ =>
        {
            capture.Lost();
            return Task.CompletedTask;
        };

        // Nothing may escape: an exception out of an action faults the running connection.
        try
        {
            var (password, clientCert, clientKey) = await ResolveSecretsAsync(ct).ConfigureAwait(false);
            var options = MqttSession.BuildClientOptions(_settings with { CleanSession = true }, clientId, password, clientCert, clientKey);
            var connected = await _trace.ConnectAsync(client, options, _settings, ct).ConfigureAwait(false);
            if (connected.ResultCode != MqttClientConnectResultCode.Success)
            {
                return SniffFailed(connected.ResultCode.ToString(), mask);
            }

            // The timer starts before the subscription: retained messages arrive with its acknowledgement.
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var elapsed = Task.Delay(duration, Context.Time, stop.Token);
            var subscribed = await _trace.SubscribeAsync(client, new MqttClientSubscribeOptions
            {
                TopicFilters = [new() { Topic = filter, QualityOfServiceLevel = MqttQualityOfServiceLevel.AtMostOnce }],
            }, ct).ConfigureAwait(false);
            if (subscribed.Items.FirstOrDefault(i => (int)i.ResultCode >= 0x80) is { } refused)
            {
                await stop.CancelAsync().ConfigureAwait(false);
                return SniffFailed(refused.ResultCode.ToString(), mask);
            }

            await Task.WhenAny(elapsed, capture.Ended).ConfigureAwait(false);
            await stop.CancelAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            var (samples, count, omitted, lost) = capture.Close();
            if (client.IsConnected)
            {
                try
                {
                    await client.DisconnectAsync(new MqttClientDisconnectOptions(), ct).ConfigureAwait(false);
                }
                catch (MQTTnet.Exceptions.MqttCommunicationException)
                {
                    // The broker closed the link first: the samples are taken.
                }
            }

            return ConnectorMessage.Of(lost ? MqttMessages.SniffLost : MqttMessages.SniffResult,
                ("filter", mask.Apply(filter)), ("count", count), ("omitted", omitted), ("samples", samples));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return SniffFailed(ex.GetBaseException().Message, mask);
        }
    }

    private static Error SniffFailed(string reason, SecretMask mask) =>
        Error.Unavailable("mqtt.diagnostics.sniff_failed", ("reason", mask.Apply(reason)));

    private static Result<ConnectorMessage> TestMapping(JsonElement args, SecretMask mask)
    {
        if (StringArg(args, "rule") is not { } ruleText)
        {
            return CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/rule")]);
        }

        if (StringArg(args, "topic") is not { } topic)
        {
            return CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/topic")]);
        }

        MappingRule rule;
        try
        {
            using var document = JsonDocument.Parse(ruleText);
            var parsed = RuleValidator.ParseRule(document.RootElement);
            if (!parsed.IsSuccess)
            {
                return CommonErrors.ValidationFailed([.. parsed.Error.FieldErrors.Select(f => f with { Path = "/rule" + f.Path })]);
            }

            rule = parsed.Value;
        }
        // The validator reads members by their type: another type, or a missing one, throws.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return CommonErrors.ValidationFailed([CommonErrors.InvalidFormatAt("/rule", "mapping rule (C-MQTT §5)")]);
        }

        if (rule.PropertyPath is null && rule.EventPath is null)
        {
            return Invalid("/rule", "mqtt.diagnostics.command_rule");
        }

        if (!rule.Pattern.TryMatch(topic, out var captures))
        {
            return ConnectorMessage.Of(MqttMessages.TestNoMatch, ("topic", mask.Apply(topic)), ("filter", mask.Apply(rule.Pattern.SubscriptionFilter)));
        }

        var payload = Encoding.UTF8.GetBytes(StringArg(args, "payload") ?? string.Empty);
        bool decoded;
        WpValue value;
        DateTimeOffset? time;
        Dictionary<string, WpValue>? fields;
        string? error;
        try
        {
            decoded = PayloadDecoder.TryDecode(payload, rule, out value, out time, out fields, out error);
        }
        catch (Exception ex) when (ex is OverflowException or InvalidOperationException or FormatException)
        {
            (decoded, value, time, fields, error) = (false, WpValue.Null, null, null, ex.Message);
        }

        if (!decoded)
        {
            return ConnectorMessage.Of(MqttMessages.TestDecodeError, ("error", Shown(error, mask)));
        }

        var nativeId = NativeIdOf(rule, captures!);
        var type = string.IsNullOrEmpty(rule.DeviceTypeTemplate) ? "mqtt.device" : ValueMapper.Substitute(rule.DeviceTypeTemplate, captures!);
        var name = string.IsNullOrEmpty(rule.DeviceNameTemplate) ? nativeId : ValueMapper.Substitute(rule.DeviceNameTemplate, captures!);
        var shown = rule.EventPath is null
            ? Text(value)
            : string.Join(", ", (fields ?? []).Select(f => f.Key + "=" + Text(f.Value)));
        return ConnectorMessage.Of(MqttMessages.TestMappingResult,
            ("deviceId", mask.Apply(nativeId)), ("type", mask.Apply(type)), ("name", mask.Apply(name)),
            ("target", mask.Apply(rule.PropertyPath ?? rule.EventPath!)), ("value", mask.Apply(shown)),
            ("time", time?.ToString("O", CultureInfo.InvariantCulture) ?? "-"));
    }

    private async ValueTask<Result<ConnectorMessage>> PublishDiagnosticAsync(JsonElement args, CancellationToken ct)
    {
        if (StringArg(args, "topic") is not { } topic)
        {
            return CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/topic")]);
        }

        if (!IsTopicName(topic))
        {
            return Invalid("/topic", "mqtt.diagnostics.invalid_topic");
        }

        var qos = 1;
        if (args.TryGetProperty("qos", out var qosArg) && (!qosArg.TryGetInt32(out qos) || qos is < 0 or > 2))
        {
            return Invalid("/qos", CommonErrorCodes.ValueOutOfRange.Value, ("min", 0), ("max", 2));
        }

        var retain = args.TryGetProperty("retain", out var retainArg) && retainArg.ValueKind == JsonValueKind.True;
        var payload = Encoding.UTF8.GetBytes(StringArg(args, "payload") ?? string.Empty);
        if (_session?.Client is not { IsConnected: true } client)
        {
            return Error.Unavailable("mqtt.diagnostics.not_connected");
        }

        var mask = await SecretMaskAsync(ct).ConfigureAwait(false);
        var message = new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(payload)
            .WithQualityOfServiceLevel((MqttQualityOfServiceLevel)qos).WithRetainFlag(retain).Build();
        try
        {
            var published = await _trace.PublishAsync(client, message, ct).ConfigureAwait(false);
            if (!published.IsSuccess)
            {
                return Error.Unprocessable("mqtt.diagnostics.publish_refused", ("reason", published.ReasonCode.ToString()));
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return Error.Unavailable("mqtt.diagnostics.publish_failed", ("reason", mask.Apply(ex.GetBaseException().Message)));
        }

        return ConnectorMessage.Of(MqttMessages.PublishResult, ("topic", mask.Apply(topic)), ("bytes", payload.Length), ("qos", qos), ("retain", retain));
    }

    private ConnectorMessage Stats(SecretMask mask)
    {
        var rules = _counters.Rules.OrderByDescending(r => r.Value.Messages).ThenBy(r => r.Key, StringComparer.Ordinal).Take(MaxStatsRules)
            .Select(r => string.Create(CultureInfo.InvariantCulture, $"{r.Key}: {r.Value.Messages} messages, {r.Value.DecodeErrors} decode errors"));
        return ConnectorMessage.Of(MqttMessages.StatsResult, ("rules", mask.Apply(string.Join('\n', rules))), ("received", _counters.Received),
            ("decodeErrors", _counters.DecodeErrors), ("coalesced", _counters.Coalesced), ("dropped", _counters.Dropped),
            ("devicesCreated", _counters.DevicesCreated), ("lastError", Shown(_counters.LastError, mask)));
    }

    private async Task<SecretMask> SecretMaskAsync(CancellationToken ct)
    {
        using var password = await Context.Secrets.GetAsync("password", ct).ConfigureAwait(false);
        using var certificate = await Context.Secrets.GetAsync("clientCertificate", ct).ConfigureAwait(false);
        using var key = await Context.Secrets.GetAsync("clientKey", ct).ConfigureAwait(false);
        return new SecretMask(password?.UseAsString(s => s), certificate?.UseAsString(s => s), key?.UseAsString(s => s));
    }

    private static string Shown(string? error, SecretMask mask)
    {
        var text = mask.Apply(error ?? string.Empty);
        return text.Length > MaxShownErrorLength ? text[..MaxShownErrorLength] : text;
    }

    private static DiagnosticLevel Warning(long count) => count > 0 ? DiagnosticLevel.Warning : DiagnosticLevel.Info;

    private static string Text(WpValue value) => value.Kind switch
    {
        WpValueKind.Null => "null",
        WpValueKind.Bool => value.AsBool() ? "true" : "false",
        WpValueKind.Decimal => value.AsDecimal().ToString(CultureInfo.InvariantCulture),
        WpValueKind.String => value.AsString(),
        _ => value.ToString() ?? string.Empty,
    };

    private static string? StringArg(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static Result<ConnectorMessage> Invalid(string path, string code, params (string Key, object? Value)[] args) =>
        CommonErrors.ValidationFailed([FieldError.Create(path, ErrorCode.FromTrusted(code), args)]);

    /// <summary>
    /// Whether <paramref name="filter"/> is a topic filter a sniff may subscribe to: <c>+</c> and <c>#</c> fill their level, <c>#</c>
    /// ends it, and no shared subscription (the sniffer would take messages away from the group's members).
    /// </summary>
    private static bool IsTopicFilter(string filter)
    {
        if (filter.Length == 0 || filter.Contains('\0') || filter.StartsWith("$share/", StringComparison.Ordinal) || Encoding.UTF8.GetByteCount(filter) > ushort.MaxValue)
        {
            return false;
        }

        var levels = filter.Split('/');
        return levels.Select((level, i) => level == "+" || (level == "#" && i == levels.Length - 1) || (!level.Contains('+') && !level.Contains('#'))).All(ok => ok);
    }

    private static bool IsTopicName(string topic) =>
        topic.Length > 0 && topic.AsSpan().IndexOfAny('+', '#', '\0') < 0 && Encoding.UTF8.GetByteCount(topic) <= ushort.MaxValue;

    /// <summary>The messages one sniff keeps: bounded in number, per sample and in all.</summary>
    private sealed class SniffCapture(int max, SecretMask mask)
    {
        private readonly object _lock = new();
        private readonly StringBuilder _samples = new();
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _count;
        private int _omitted;
        private bool _lost;
        private bool _closed;

        /// <summary>Completes when the message limit is reached or the link drops.</summary>
        public Task Ended => _ended.Task;

        public void Add(MqttApplicationMessage message)
        {
            lock (_lock)
            {
                if (_closed || _count >= max)
                {
                    return;
                }

                _count++;
                var line = Line(message);
                // Once one sample does not fit, the later ones are only counted.
                if (_omitted == 0 && _samples.Length + line.Length + 1 <= MaxSamplesLength)
                {
                    if (_samples.Length > 0)
                    {
                        _samples.Append('\n');
                    }

                    _samples.Append(line);
                }
                else
                {
                    _omitted++;
                }

                if (_count >= max)
                {
                    _ended.TrySetResult();
                }
            }
        }

        public void Lost()
        {
            lock (_lock)
            {
                if (!_closed && _count < max)
                {
                    _lost = true;
                    _ended.TrySetResult();
                }
            }
        }

        public (string Samples, int Count, int Omitted, bool Lost) Close()
        {
            lock (_lock)
            {
                _closed = true;
                return (_samples.ToString(), _count, _omitted, _lost);
            }
        }

        private string Line(MqttApplicationMessage message)
        {
            var payload = message.PayloadSegment;
            // Masked with a secret's length beyond what is shown, so that a cut cannot leave part of one.
            var head = payload.AsSpan(0, Math.Min(payload.Count, MaxSamplePayloadBytes + mask.MaxBytes));
            var topic = Cut(mask.Apply(message.Topic), MaxSampleTopicLength);
            var sample = Cut(mask.Apply(Encoding.UTF8.GetString(head)), MaxSamplePayloadBytes);
            return string.Create(CultureInfo.InvariantCulture,
                $"{Escape(topic)} ({payload.Count} bytes{(message.Retain ? ", retained" : string.Empty)}): {Escape(sample)}");
        }

        private static string Cut(string text, int length) => text.Length > length ? text[..length] : text;

        private static string Escape(string text)
        {
            var escaped = new StringBuilder(text.Length);
            foreach (var c in text)
            {
                _ = c switch
                {
                    '\n' => escaped.Append("\\n"),
                    '\r' => escaped.Append("\\r"),
                    '\t' => escaped.Append("\\t"),
                    _ when char.IsControl(c) => escaped.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}"),
                    _ => escaped.Append(c),
                };
            }

            return escaped.ToString();
        }
    }
}
