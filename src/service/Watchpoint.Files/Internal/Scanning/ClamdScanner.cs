using System.Buffers;
using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using Watchpoint.Files.Contracts;

namespace Watchpoint.Files.Internal.Scanning;

/// <summary>ClamAV daemon over TCP with <c>INSTREAM</c>: length-prefixed chunks, a zero length, one answer (spec FIL §6.3).</summary>
internal sealed class ClamdScanner(string host, int port, TimeSpan idleTimeout) : IFileScanner
{
    private const int ChunkSize = 65536;

    public async ValueTask<ScanResult> ScanAsync(Stream content, CancellationToken ct)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var buffer = ArrayPool<byte>.Shared.Rent(ChunkSize + 4);
        try
        {
            idle.CancelAfter(idleTimeout);
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, idle.Token).ConfigureAwait(false);
            var stream = client.GetStream();
            try
            {
                await stream.WriteAsync("zINSTREAM\0"u8.ToArray(), idle.Token).ConfigureAwait(false);
                int read;
                while ((read = await content.ReadAsync(buffer.AsMemory(4, ChunkSize), ct).ConfigureAwait(false)) > 0)
                {
                    idle.CancelAfter(idleTimeout);
                    BinaryPrimitives.WriteInt32BigEndian(buffer, read);
                    await stream.WriteAsync(buffer.AsMemory(0, read + 4), idle.Token).ConfigureAwait(false);
                }

                await stream.WriteAsync(new byte[4], idle.Token).ConfigureAwait(false);
            }
            catch (IOException)
            {
                // clamd stops reading over its size limit and says why: take that answer.
            }

            idle.CancelAfter(idleTimeout);
            var length = 0;
            int got;
            while (length < 1024 && (got = await stream.ReadAsync(buffer.AsMemory(length, 1024 - length), idle.Token).ConfigureAwait(false)) > 0)
            {
                length += got;
                if (buffer[length - 1] == 0)
                {
                    break;
                }
            }

            return Parse(Encoding.UTF8.GetString(buffer, 0, length).TrimEnd('\0', '\n'));
        }
        catch (Exception ex) when (ex is IOException or SocketException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return new ScanResult(ScanVerdict.Error, ex.GetType().Name);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static ScanResult Parse(string answer)
    {
        const string Prefix = "stream: ";
        const string Found = " FOUND";
        if (answer == Prefix + "OK")
        {
            return new ScanResult(ScanVerdict.Clean);
        }

        if (answer.StartsWith(Prefix, StringComparison.Ordinal) && answer.EndsWith(Found, StringComparison.Ordinal))
        {
            return new ScanResult(ScanVerdict.Infected, answer[Prefix.Length..^Found.Length]);
        }

        return new ScanResult(ScanVerdict.Error, answer.Length == 0 ? "no answer" : answer);
    }
}
