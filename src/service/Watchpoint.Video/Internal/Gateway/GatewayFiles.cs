using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Watchpoint.Video.Contracts;

namespace Watchpoint.Video.Internal.Gateway;

/// <summary>The folders of the node.</summary>
/// <param name="Data">What it keeps.</param>
/// <param name="Binaries">The programs beside it.</param>
internal sealed record VideoFolders(string Data, string Binaries);

/// <summary>The program of the gateway on this machine; a stand-in in tests.</summary>
internal interface IGatewayFiles
{
    bool Installed { get; }

    /// <summary>Gets a value indicating whether FFmpeg is beside it, which it needs for a single picture.</summary>
    bool HasDecoder { get; }

    string Program { get; }

    /// <summary>Writes the configuration and says how to start the program.</summary>
    GatewayProgram Prepare();
}

/// <summary>
/// The programs and the configuration of go2rtc (spec VID §4, ADR-004). Its interface is a Unix socket in a folder of the service's user and asks for a password
/// that is new at every start of the node: no TCP port, and nobody else on the machine can put something in its place.
/// </summary>
internal sealed partial class GatewayFiles(VideoFolders folders, VideoSettings settings) : IGatewayFiles
{
    public const string User = "watchpoint";

    /// <summary>The paths of the interface the node uses; go2rtc answers no other.</summary>
    private static readonly string[] _allowedPaths = ["/api", "/api/streams", "/api/ws", "/api/frame.jpeg"];

    /// <summary>The parts of go2rtc the node uses. Those that start programs (<c>exec</c>, <c>echo</c>, <c>expr</c>) are not among them.</summary>
    private static readonly string[] _modules = ["api", "ws", "http", "rtsp", "webrtc", "mp4", "mjpeg", "mpeg", "ffmpeg"];

    private readonly string _folder = SocketFolder(Path.Combine(folders.Data, "video"));

    public string Password { get; } = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    public string Program { get; } = Path.GetFullPath(Path.Combine(folders.Binaries, OperatingSystem.IsWindows() ? "go2rtc.exe" : "go2rtc"));

    public string Socket => Path.Combine(_folder, "gateway.sock");

    public bool Installed => File.Exists(Program);

    public bool HasDecoder => File.Exists(Decoder);

    private string Decoder { get; } = Path.GetFullPath(Path.Combine(folders.Binaries, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg"));

    private string Configuration => Path.Combine(_folder, "go2rtc.json");

    /// <summary>Writes the configuration and says how to start the program.</summary>
    /// <returns>The process.</returns>
    public GatewayProgram Prepare()
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(_folder);
        }
        else
        {
            const UnixFileMode Owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(_folder, Owner);
            File.SetUnixFileMode(_folder, Owner);
        }

        // Written anew: a file that somebody else can read would keep that.
        File.Delete(Configuration);
        File.Delete(Socket);
        File.WriteAllText(Configuration, Render());
        return new GatewayProgram(Program, ["-config", Configuration], _folder, HideAddresses);
    }

    internal string Render()
    {
        var port = settings.WebRtcPort.ToString(CultureInfo.InvariantCulture);
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            Section("app", () => List("modules", _modules));
            Section("api", () =>
            {
                json.WriteString("listen", string.Empty);
                json.WriteString("unix_listen", Socket);
                json.WriteString("username", User);
                json.WriteString("password", Password);
                json.WriteBoolean("local_auth", true);
                List("allow_paths", _allowedPaths);
            });
            Section("rtsp", () => json.WriteString("listen", string.Empty));
            Section("webrtc", () =>
            {
                json.WriteString("listen", ":" + port);

                // Empty, not absent: go2rtc would ask servers on the internet for its address.
                List("ice_servers", []);
                List("candidates", settings.WebRtcCandidates.Select(c => new Uri("tcp://" + c).Port > 0 ? c : c + ":" + port));
            });
            Section("ffmpeg", () => json.WriteString("bin", Decoder));
            Section("log", () =>
            {
                json.WriteString("level", "warn");
                json.WriteString("format", "text");
            });
            json.WriteEndObject();

            void Section(string name, Action write)
            {
                json.WriteStartObject(name);
                write();
                json.WriteEndObject();
            }

            void List(string name, IEnumerable<string> values)
            {
                json.WriteStartArray(name);
                foreach (var value in values)
                {
                    json.WriteStringValue(value);
                }

                json.WriteEndArray();
            }
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>
    /// Leaves of every address its kind only. go2rtc hides a password by itself, but a path or a query can hold a token, and a long line is cut anywhere.
    /// </summary>
    /// <param name="line">What go2rtc wrote.</param>
    /// <returns>The line for the log.</returns>
    internal static string HideAddresses(string line) => Address().Replace(line, "$1…");

    /// <summary>A Unix socket has at most about 100 bytes for its path: a node with a long data folder uses the folder for temporary files.</summary>
    private static string SocketFolder(string wanted) =>
        Encoding.UTF8.GetByteCount(wanted) <= 85 ? wanted
            : Path.Combine(Path.GetTempPath(), "wp-video-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(wanted)))[..16]);

    [GeneratedRegex(@"([a-z][a-z0-9+.\-]*://)[^\s""]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Address();
}
