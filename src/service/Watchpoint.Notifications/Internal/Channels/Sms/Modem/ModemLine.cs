using System.IO.Ports;
using System.Net.Sockets;

namespace Watchpoint.Notifications.Internal.Channels.Sms.Modem;

/// <summary>The open line to a modem: a serial port of this node or a TCP connection to a serial gateway.</summary>
/// <param name="stream">What is read and written.</param>
/// <param name="owner">What to close.</param>
internal sealed class ModemLine(Stream stream, IDisposable owner) : IDisposable
{
    public Stream Stream => stream;

    /// <summary>Opens the line that the settings name.</summary>
    /// <param name="settings">The settings.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The line.</returns>
    /// <exception cref="IOException">The port or the gateway cannot be opened.</exception>
    public static async Task<ModemLine> OpenAsync(ModemSettings settings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Host is { Length: > 0 } host)
        {
            var client = new TcpClient { NoDelay = true };
            try
            {
                client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                await client.ConnectAsync(host, settings.TcpPort, ct).ConfigureAwait(false);
                return new ModemLine(client.GetStream(), client);
            }
            catch (SocketException ex)
            {
                client.Dispose();
                throw new IOException(ex.SocketErrorCode.ToString(), ex);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        var port = new SerialPort(settings.Port, settings.Baud, Enum.Parse<Parity>(settings.Parity, ignoreCase: true), 8, StopBits.One)
        {
            Handshake = settings.FlowControl switch { "hardware" => Handshake.RequestToSend, "software" => Handshake.XOnXOff, _ => Handshake.None },
        };
        try
        {
            await Task.Run(port.Open, ct).ConfigureAwait(false);
            Ready(port);
            return new ModemLine(port.BaseStream, port);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            port.Dispose();
            throw new IOException(ex.GetType().Name, ex);
        }
        catch
        {
            port.Dispose();
            throw;
        }
    }

    /// <summary>Says that we are here: many modems wait for it. A virtual port may not have these wires and works without.</summary>
    private static void Ready(SerialPort port)
    {
        try
        {
            port.DtrEnable = true;
            if (port.Handshake != Handshake.RequestToSend)
            {
                port.RtsEnable = true;
            }
        }
        catch (IOException)
        {
            // No such wires.
        }
    }

    public void Dispose() => owner.Dispose();
}
