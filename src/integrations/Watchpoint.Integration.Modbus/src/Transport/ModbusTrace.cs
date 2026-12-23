using System.Buffers.Binary;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Watchpoint.Integration.Modbus.Protocol;
using Watchpoint.Integration.Sdk.Logging;

namespace Watchpoint.Integration.Modbus.Transport;

/// <summary>
/// The protocol trace of the Modbus transport (spec C-MODBUS §10): one line per request and per response. Nothing is
/// formatted while the trace is off.
/// </summary>
internal static class ModbusTrace
{
    /// <summary>The PDU bytes shown at most; the line always says how many there are.</summary>
    public const int MaxExcerpt = 64;

    public static void Sent(ILogger logger, byte unitId, ModbusPdu request)
    {
        if (logger.IsEnabled(LogLevel.Trace))
        {
            logger.LogProtocolTrace(true, "SENT", Describe(unitId, request) + ", " + Bytes(request));
        }
    }

    public static void Received(ILogger logger, byte unitId, ModbusPdu request, ModbusPdu response)
    {
        if (logger.IsEnabled(LogLevel.Trace))
        {
            logger.LogProtocolTrace(true, "RECEIVED", Describe(unitId, request) + ", " + Bytes(response));
        }
    }

    public static void Failed(ILogger logger, byte unitId, ModbusPdu request, Exception error)
    {
        if (logger.IsEnabled(LogLevel.Trace))
        {
            var what = error is ModbusException modbus
                ? "exception code " + ((int)modbus.ExceptionCode).ToString(CultureInfo.InvariantCulture)
                : "no response (" + error.GetType().Name + ")";
            logger.LogProtocolTrace(true, "RECEIVED", Describe(unitId, request) + ", " + what);
        }
    }

    /// <summary>Every request the connector sends starts with its address; a response is told by its request.</summary>
    private static string Describe(byte unitId, ModbusPdu request)
    {
        var text = string.Create(CultureInfo.InvariantCulture, $"unit {unitId} function {request.FunctionCode}");
        return request.Data.Length >= 2
            ? text + string.Create(CultureInfo.InvariantCulture, $" address {BinaryPrimitives.ReadUInt16BigEndian(request.Data.Span)}")
            : text;
    }

    private static string Bytes(ModbusPdu pdu)
    {
        var size = pdu.Data.Length + 1;
        var data = pdu.Data.Span[..Math.Min(pdu.Data.Length, MaxExcerpt - 1)];
        var hex = Convert.ToHexString([pdu.FunctionCode, .. data]);
        return string.Create(CultureInfo.InvariantCulture, $"{size} bytes: {hex}{(size > MaxExcerpt ? "…" : string.Empty)}");
    }
}
