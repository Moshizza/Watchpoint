using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Ping.Checks;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integration.Ping;

/// <summary>Diagnostics of the ping connector (spec C-PING §8): checkNow, traceroute, resolve, summary.</summary>
public sealed partial class PingConnector
{
    /// <summary>The <c>checkNow</c> action.</summary>
    public const string CheckNowAction = "checkNow";

    /// <summary>The <c>traceroute</c> action.</summary>
    public const string TracerouteAction = "traceroute";

    /// <summary>The <c>resolve</c> action.</summary>
    public const string ResolveAction = "resolve";

    /// <summary>The <c>summary</c> action.</summary>
    public const string SummaryAction = "summary";

    internal const string UnknownTargetCode = "ping.diagnostics.unknown_target";
    internal const string UnknownActionCode = "ping.diagnostics.unknown_action";
    internal const int MaxHops = 64;
    internal static readonly TimeSpan TracerouteBudget = TimeSpan.FromSeconds(60);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<DiagnosticItem>> GetDiagnosticsAsync(CancellationToken ct)
    {
        var summary = Summary();
        IReadOnlyList<DiagnosticItem> items =
        [
            new("up", ConnectorMessage.Of(PingMessages.DiagnosticUp), WpValue.Int(summary.Up)),
            new("degraded", ConnectorMessage.Of(PingMessages.DiagnosticDegraded), WpValue.Int(summary.Degraded),
                summary.Degraded > 0 ? DiagnosticLevel.Warning : DiagnosticLevel.Info),
            new("down", ConnectorMessage.Of(PingMessages.DiagnosticDown), WpValue.Int(summary.Down),
                summary.Down > 0 ? DiagnosticLevel.Error : DiagnosticLevel.Info),
            new("unknown", ConnectorMessage.Of(PingMessages.DiagnosticUnknown), WpValue.Int(summary.Unknown)),
            new("roundsSkipped", ConnectorMessage.Of(PingMessages.DiagnosticSkipped), WpValue.Int(summary.SkippedRounds),
                summary.SkippedRounds > 0 ? DiagnosticLevel.Warning : DiagnosticLevel.Info),
            new("averageCheckMs", ConnectorMessage.Of(PingMessages.DiagnosticAverage), WpValue.Decimal((decimal)summary.AverageCheckMs)),
        ];
        return ValueTask.FromResult(items);
    }

    /// <inheritdoc />
    public async ValueTask<Result<ConnectorMessage>> RunActionAsync(string actionId, JsonElement args, CancellationToken ct)
    {
        switch (actionId)
        {
            case CheckNowAction:
                {
                    if (TargetArg(args) is not { } target)
                    {
                        return UnknownTarget(args);
                    }

                    var result = (await CheckOnceAsync(target.Id, ct).ConfigureAwait(false))!;
                    return ConnectorMessage.Of(PingMessages.CheckNowResult, ("targetId", target.Id), ("success", result.Success),
                        ("timeMs", result.TimeMs), ("packetLoss", result.LossPercent), ("statusCode", result.StatusCode),
                        ("contentMatched", result.ContentMatched), ("certificateExpiresInDays", result.CertificateDays),
                        ("error", result.Error), ("elapsedMs", Math.Round(result.ElapsedMs, 1)));
                }

            case TracerouteAction:
                {
                    if (TargetArg(args) is not { } target)
                    {
                        return UnknownTarget(args);
                    }

                    var maxHops = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("maxHops", out var hops) && hops.TryGetInt32(out var n)
                        ? Math.Clamp(n, 1, MaxHops)
                        : 20;
                    return await TracerouteAsync(target, maxHops, ct).ConfigureAwait(false);
                }

            case ResolveAction:
                {
                    var address = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("address", out var a) && a.ValueKind == JsonValueKind.String
                        ? a.GetString()
                        : null;
                    if (string.IsNullOrWhiteSpace(address))
                    {
                        return CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/address")]);
                    }

                    var resolved = await new IcmpCheck(Checks.Echo, Checks.Resolver, Context.Time, TimeSpan.Zero)
                        .ResolveAllAsync(address, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                    return resolved.Count == 0
                        ? ConnectorMessage.Of(PingMessages.ResolveFailed, ("address", address))
                        : ConnectorMessage.Of(PingMessages.ResolveResult, ("address", address), ("addresses", string.Join(", ", resolved)));
                }

            case SummaryAction:
                {
                    var s = Summary();
                    return ConnectorMessage.Of(PingMessages.SummaryResult, ("up", s.Up), ("degraded", s.Degraded), ("down", s.Down),
                        ("unknown", s.Unknown), ("roundsSkipped", s.SkippedRounds), ("averageCheckMs", s.AverageCheckMs));
                }

            default:
                return CommonErrors.ValidationFailed([FieldError.Create("/actionId", ErrorCode.FromTrusted(UnknownActionCode), ("actionId", actionId))]);
        }
    }

    private PingTarget? TargetArg(JsonElement args) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty("targetId", out var id) && id.ValueKind == JsonValueKind.String
            ? FindTarget(id.GetString()!)
            : null;

    private static Result<ConnectorMessage> UnknownTarget(JsonElement args)
    {
        var id = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("targetId", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        return id is null
            ? CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/targetId")])
            : CommonErrors.ValidationFailed([FieldError.Create("/targetId", ErrorCode.FromTrusted(UnknownTargetCode), ("targetId", id))]);
    }

    /// <summary>TTL-limited echos, hop by hop, until the target answers, <paramref name="maxHops"/> or 60 s.</summary>
    private async ValueTask<Result<ConnectorMessage>> TracerouteAsync(PingTarget target, int maxHops, CancellationToken ct)
    {
        var host = target.Kind == CheckKind.Http ? new Uri(target.Address).IdnHost : target.Address;
        var icmp = new IcmpCheck(Checks.Echo, Checks.Resolver, Context.Time, TimeSpan.Zero);
        if (await icmp.ResolveAsync(host, target.Timeout, ct).ConfigureAwait(false) is not { } address)
        {
            return ConnectorMessage.Of(PingMessages.ResolveFailed, ("address", host));
        }

        var start = Stopwatch.GetTimestamp();
        var text = new StringBuilder();
        var reached = false;
        var hop = 1;
        for (; hop <= maxHops && !reached && Stopwatch.GetElapsedTime(start) < TracerouteBudget; hop++)
        {
            var reply = await Checks.Echo.SendAsync(address, target.Timeout, hop, ct).ConfigureAwait(false);
            if (reply.NotPermitted)
            {
                return ConnectorMessage.Of(PingMessages.IcmpNotPermitted);
            }

            reached = reply.Success;
            text.Append(CultureInfo.InvariantCulture, $"{hop} ");
            text.Append(reply.Success || reply.TtlExpired
                ? string.Create(CultureInfo.InvariantCulture, $"{reply.From ?? address} {reply.RoundTripMs} ms")
                : "*");
            text.Append('\n');
        }

        return ConnectorMessage.Of(PingMessages.TracerouteResult, ("targetId", target.Id), ("address", address.ToString()),
            ("reached", reached), ("hopCount", hop - 1), ("hops", text.ToString().TrimEnd()));
    }
}
