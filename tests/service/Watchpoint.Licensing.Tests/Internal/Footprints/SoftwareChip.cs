using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using Shouldly;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.Footprints;

/// <summary>A TPM 2.0 chip in software (swtpm): its folder is the chip, its process the power of the machine.</summary>
internal sealed class SoftwareChip : IDisposable
{
    private const uint Owner = 0x40000001;
    private const uint Platform = 0x4000000C;
    private readonly string _folder = Directory.CreateTempSubdirectory("wp-chip-").FullName;
    private int _starts;
    private string _socket = "";

    private SoftwareChip()
    {
    }

    public static async Task<SoftwareChip> StartAsync()
    {
        if (!File.Exists("/usr/bin/swtpm"))
        {
            Assert.SkipUnless(Environment.GetEnvironmentVariable("WATCHPOINT_REQUIRE_CONTAINERS") == "1", "swtpm not available");
        }

        var chip = new SoftwareChip();
        await chip.StartAgainAsync();
        return chip;
    }

    /// <summary>The machine is switched off and on.</summary>
    public async Task StartAgainAsync()
    {
        Stop();

        // The program listens when the command has ended; its process goes on.
        _socket = Path.Combine(_folder, $"chip{++_starts}");
        using var start = Process.Start("/usr/bin/swtpm", ["socket", "--tpm2", "--tpmstate", $"dir={_folder}", "--server", $"type=unixio,path={_socket}",
            "--ctrl", $"type=unixio,path={_socket}.ctrl", "--flags", "not-need-init,startup-clear", "--daemon", "--pid", $"file={_socket}.pid"]);
        await start.WaitForExitAsync(TestContext.Current.CancellationToken);
        start.ExitCode.ShouldBe(0);
    }

    public Stream Open()
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Connect(new UnixDomainSocketEndPoint(_socket));
        return new NetworkStream(socket, ownsSocket: true);
    }

    /// <summary>What "clear the TPM" in the firmware settings does.</summary>
    public void Clear() => Command(0x126, Platform, []);

    /// <summary>Somebody gave the chip an owner password.</summary>
    public void SetOwnerPassword() => Command(0x129, Owner, [0, 1, (byte)'x']);

    public void Dispose()
    {
        Stop();
        Directory.Delete(_folder, recursive: true);
    }

    private void Stop()
    {
        if (_starts > 0)
        {
            using var process = Process.GetProcessById(int.Parse(File.ReadAllText(_socket + ".pid"), CultureInfo.InvariantCulture));
            process.Kill();
            process.WaitForExit();
        }
    }

    // A command for one hierarchy with an empty password.
    private void Command(uint code, uint hierarchy, byte[] parameters)
    {
        var bytes = new byte[27 + parameters.Length];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, 0x8002);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(2), bytes.Length);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(6), code);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(10), hierarchy);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(14), 9);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(18), 0x40000009);
        parameters.CopyTo(bytes, 27);
        using var chip = Open();
        chip.Write(bytes);
        var answer = new byte[10];
        chip.ReadExactly(answer);
        BinaryPrimitives.ReadUInt32BigEndian(answer.AsSpan(6)).ShouldBe(0u);
    }
}
