using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Commands.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.ContractTests.Commands;

/// <summary>Commands requested through the API by a signed-in user (real IDN, RGT and CMD), and waits on their lifecycle.</summary>
internal static class CommandSteps
{
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Requests <paramref name="command"/> on <paramref name="device"/> with <c>POST /api/v1/commands</c>; returns the command id.</summary>
    public static async Task<CommandId> RequestAsync(HttpClient user, DeviceId device, string command, TimeSpan? timeout = null, object? arguments = null)
    {
        var body = new JsonObject
        {
            ["target"] = new JsonObject { ["deviceId"] = device.Value },
            ["command"] = command,
            ["arguments"] = JsonSerializer.SerializeToNode(arguments ?? new { }),
            ["reason"] = "contract test",
        };
        if (timeout is { } t)
        {
            body["timeout"] = System.Xml.XmlConvert.ToString(t);
        }

        using var response = await user.PostAsJsonAsync("api/v1/commands", body, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.IsSuccessStatusCode.ShouldBeTrue($"{(int)response.StatusCode} {text}");
        return CommandId.From(Guid.Parse(JsonNode.Parse(text)!["id"]!.GetValue<string>()));
    }

    /// <summary>Waits until the command satisfies <paramref name="done"/>; the failure message names its state at the timeout.</summary>
    public static async Task<Command> UntilAsync(ContractNode node, CommandId id, Func<Command, bool> done, string because)
    {
        var service = node.Get<ICommandService>();
        try
        {
            return await Eventually.UntilAsync(() => service.Get(id) is { IsSuccess: true } found && done(found.Value) ? found.Value : null, Wait, because, ct: Ct);
        }
        catch (Watchpoint.Testing.TestAssertionException ex)
        {
            var now = service.Get(id);
            throw new Watchpoint.Testing.TestAssertionException(
                $"{ex.Message} Now: {(now.IsSuccess ? $"{now.Value.State} {now.Value.Failure}" : now.Error.Code.Value)}{Environment.NewLine}{node.Problems()}", ex);
        }
    }

    /// <summary>Whether the command reached a state it does not leave.</summary>
    public static bool IsFinal(Command c) => c.State is CommandState.Rejected or CommandState.Failed or CommandState.TimedOut or CommandState.Expired
        or CommandState.Cancelled or CommandState.Verified or CommandState.Unverified || (c.State == CommandState.Succeeded && c.Verification is null);

    /// <summary>An embedded simulator with three doors, nothing else; <paramref name="failure"/> applies to every <c>lockable.unlock</c>.</summary>
    public static string Embedded(string? failure) => $$"""
        { "mode": "embedded", "profile": "custom", "doors": 3, "readersPerDoor": 0, "areas": 0, "zonesPerArea": 0, "inputs": 0, "outputs": 0, "analogs": 0,
          "seed": 7, "activity": "calm", "commandLatency": "PT0S"{{(failure is null ? string.Empty : $$""", "failures": [ { "command": "lockable.unlock", "mode": "{{failure}}", "probability": 1.0 } ]""")}} }
        """;
}
