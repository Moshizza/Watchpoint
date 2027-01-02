using System.Globalization;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Modbus.Mapping;
using Watchpoint.Integration.Modbus.Protocol;
using Watchpoint.Integration.Modbus.Transport;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integration.Modbus.Engine;

/// <summary>Translates platform commands to Modbus writes and verifies them.</summary>
public static class CommandMapper
{
    /// <summary>The shortest and the longest pulse (capability <c>pulse</c>).</summary>
    private static readonly TimeSpan _shortestPulse = TimeSpan.FromSeconds(0.1);
    private static readonly TimeSpan _longestPulse = TimeSpan.FromSeconds(60);

    /// <summary>Executes the writes of a command against the transport and verifies them; the end of a pulse is <see cref="EndPulseAsync"/>.</summary>
    public static async Task ExecuteCommandAsync(
        ITransport transport,
        byte unitId,
        CommandDefinition commandDef,
        ConnectorCommand command,
        Func<ModbusTable, ushort, ushort, Task<ReadOnlyMemory<byte>>> readBack,
        TimeProvider? timeProvider = null,
        Action? firstWritten = null,
        CancellationToken cancellationToken = default)
    {
        var time = timeProvider ?? TimeProvider.System;

        foreach (var write in commandDef.Write)
        {
            await ExecuteWriteActionAsync(transport, unitId, commandDef, write, command.Arguments, cancellationToken).ConfigureAwait(false);
            firstWritten?.Invoke();
            firstWritten = null;
        }

        if (commandDef.Verify is not null)
        {
            var verify = commandDef.Verify;
            var (vTable, vAddr) = Resolve(commandDef, verify.Table, verify.Address);

            // A template's "expected" comes from JSON deserialized into an `object` field, so a JSON boolean
            // literal arrives as a JsonElement, not a native bool (same as the write actions handle above).
            var expectedVal = verify.Expected is System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False } expectedJson
                ? expectedJson.GetBoolean()
                : verify.Expected;

            var deadline = time.GetUtcNow().AddMilliseconds(verify.TimeoutMs);
            var verified = false;

            while (time.GetUtcNow() < deadline)
            {
                var resp = await readBack(vTable, vAddr, 1).ConfigureAwait(false);
                bool actualBool;
                if (vTable == ModbusTable.Coil || vTable == ModbusTable.DiscreteInput)
                {
                    actualBool = resp.Length > 0 && (resp.Span[0] & 1) != 0;
                }
                else
                {
                    actualBool = resp.Length >= 2 && resp.Span[1] != 0;
                }

                if (expectedVal is bool b && b == actualBool)
                {
                    verified = true;
                    break;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(50), time, cancellationToken).ConfigureAwait(false);
            }

            if (!verified)
            {
                throw new InvalidOperationException($"Command verification failed at address {vAddr}. Expected {expectedVal}.");
            }
        }
    }

    /// <summary>Writes the end of a pulse.</summary>
    public static async Task EndPulseAsync(ITransport transport, byte unitId, CommandDefinition commandDef, ConnectorCommand command, CancellationToken cancellationToken)
    {
        foreach (var write in commandDef.Pulse?.ThenWrite ?? [])
        {
            await ExecuteWriteActionAsync(transport, unitId, commandDef, write, command.Arguments, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>How long a pulse lasts.</summary>
    /// <param name="pulse">The definition.</param>
    /// <param name="args">The arguments of the command.</param>
    /// <param name="length">The length.</param>
    /// <returns>False when the argument is no duration, or not one that the capability allows.</returns>
    public static bool TryPulseLength(PulseDefinition pulse, IReadOnlyDictionary<string, WpValue> args, out TimeSpan length)
    {
        length = TimeSpan.FromMilliseconds(pulse.ThenAfterMs);
        if (pulse.ThenAfter?.Trim('{', '}', ' ') is { } name && args.TryGetValue(name, out var given) && given.Kind != WpValueKind.Null
            && !given.TryAsDuration(out length))
        {
            return false;
        }

        return length >= _shortestPulse && length <= _longestPulse;
    }

    private static (ModbusTable Table, ushort Address) Resolve(CommandDefinition command, string tableName, object written) =>
        TemplateLoader.ResolveAddress(tableName, written, command.Index, command.AddressOffset);

    private static async Task ExecuteWriteActionAsync(
        ITransport transport,
        byte unitId,
        CommandDefinition commandDef,
        WriteActionDefinition write,
        IReadOnlyDictionary<string, WpValue> args,
        CancellationToken cancellationToken)
    {
        var (table, addr) = Resolve(commandDef, write.Table, write.Address);
        var rawVal = write.Value;

        if (rawVal is string strVal && args is not null)
        {
            foreach (var (argKey, argWpVal) in args)
            {
                if (strVal.Equals($"{{{argKey}}}", StringComparison.OrdinalIgnoreCase))
                {
                    rawVal = argWpVal.Kind switch
                    {
                        WpValueKind.Bool => argWpVal.AsBool(),
                        WpValueKind.Int => argWpVal.AsInt(),
                        WpValueKind.Decimal => argWpVal.AsDecimal(),
                        WpValueKind.String => argWpVal.AsString(),
                        _ => argWpVal.ToString()
                    };
                    break;
                }
            }
        }

        if (rawVal is System.Text.Json.JsonElement je)
        {
            if (table == ModbusTable.Coil)
            {
                var bVal = je.ValueKind == System.Text.Json.JsonValueKind.True;
                var pdu = ModbusPdu.BuildWriteSingleCoil(addr, bVal);
                await transport.SendAsync(unitId, pdu, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var regVal = (ushort)je.GetInt32();
                var pdu = ModbusPdu.BuildWriteSingleRegister(addr, regVal);
                await transport.SendAsync(unitId, pdu, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (table == ModbusTable.Coil)
        {
            var bVal = Convert.ToBoolean(rawVal, CultureInfo.InvariantCulture);
            var pdu = ModbusPdu.BuildWriteSingleCoil(addr, bVal);
            await transport.SendAsync(unitId, pdu, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var regVal = Convert.ToUInt16(rawVal, CultureInfo.InvariantCulture);
            var pdu = ModbusPdu.BuildWriteSingleRegister(addr, regVal);
            await transport.SendAsync(unitId, pdu, cancellationToken).ConfigureAwait(false);
        }
    }
}
