using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PuppeteerSharp.Transport;
using Watchpoint.Reports.Internal.Pdf;
using Xunit;
using PdfOptions = Watchpoint.Reports.Internal.Pdf.PdfOptions;

namespace Watchpoint.Reports.Tests;

/// <summary>Not for main (#1003): starts and ends the browser many times and writes down everything about one that hangs.</summary>
public sealed class BrowserProbe
{
    private static readonly string _folder = Environment.GetEnvironmentVariable("PROBE_OUT") ?? Path.GetTempPath();
    private static readonly Lock _file = new();

    [Fact]
    public async Task RPT_U_999_Probe()
    {
        var minutes = Environment.GetEnvironmentVariable("PROBE_MINUTES");
        Assert.SkipWhen(minutes is null, "Only the probe runs it.");
        var until = Stopwatch.GetTimestamp() + (long)(double.Parse(minutes!, CultureInfo.InvariantCulture) * 60 * Stopwatch.Frequency);
        var workers = int.Parse(Environment.GetEnvironmentVariable("PROBE_WORKERS") ?? "1", CultureInfo.InvariantCulture);
        var lose = Environment.GetEnvironmentVariable("PROBE_LOSE") == "1";
        var (documents, starts, hung, failed, wrong) = (0, 0, 0, 0, 0);
        var times = new ConcurrentQueue<double>();
        await Task.WhenAll(Enumerable.Range(0, workers).Select(w => Task.Run(async () =>
        {
            for (var n = 0; Stopwatch.GetTimestamp() < until; n++)
            {
                var wires = new ConcurrentQueue<Recorder>();
                var log = new Listener((id, text) =>
                {
                    if (id.Id is 3276)
                    {
                        // Ours, in a first browser of this mode, is no news.
                        var wire = wires.Last();
                        if (wire.Lost)
                        {
                            return;
                        }

                        Interlocked.Increment(ref hung);
                        Write($"=== HANG worker {w} document {n} browser {wires.Count}: {text}\n{wire.Describe()}\n{Machine(wire.Process, true)}");
                    }
                    else if (id.Id is not 3278 && !(id.Id is 3261 or 3262 && wires.Last().Lost))
                    {
                        Write($"--- worker {w} document {n}: {id.Id} {text}");
                    }
                });
                var browser = new PdfBrowser(Options.Create(new PdfOptions { Browser = PdfTests.Browser(), Timeout = TimeSpan.FromSeconds(45) }), TimeProvider.System, log)
                {
                    Quiet = TimeSpan.FromSeconds(lose ? 1.5 : 100),
                    Wire = (pipe, process) =>
                    {
                        Interlocked.Increment(ref starts);
                        var made = new Recorder(pipe, process, lose && wires.IsEmpty ? "document.fonts.ready" : null);
                        wires.Enqueue(made);
                        return made;
                    },
                };
                using var output = new MemoryStream();
                var clock = Stopwatch.StartNew();
                using var done = new CancellationTokenSource();
                var stood = false;
                var watch = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(4), TimeProvider.System, done.Token);
                        stood = true;
                        Interlocked.Increment(ref hung);
                        var wire = wires.LastOrDefault();
                        Write($"=== STANDS worker {w} document {n} for {clock.Elapsed.TotalSeconds:F1} s\n{wire?.Describe()}\n{(wire is null ? "" : Machine(wire.Process, false))}");
                        await Task.Delay(TimeSpan.FromSeconds(8), TimeProvider.System, done.Token);
                        Write($"=== STILL worker {w} document {n} for {clock.Elapsed.TotalSeconds:F1} s\n{(wire is null ? "" : Machine(wire.Process, true))}");
                    }
                    catch (OperationCanceledException)
                    {
                        // It is made.
                    }
                });
                var result = await browser.RenderAsync("<p>Once</p>", output, CancellationToken.None);
                var took = clock.Elapsed.TotalSeconds;
                await done.CancelAsync();
                await watch;
                if (stood)
                {
                    Write($"=== OVER worker {w} document {n}: {(result.IsSuccess ? "made" : "not made")} after {took:F1} s\n{wires.LastOrDefault()?.Describe()}");
                }

                times.Enqueue(clock.Elapsed.TotalSeconds);
                Interlocked.Increment(ref documents);
                if (result.IsSuccess)
                {
                    // The page of the start must hold our document, not come after it.
                    using var pdf = UglyToad.PdfPig.PdfDocument.Open(output.ToArray());
                    var words = string.Concat(pdf.GetPages().SelectMany(p => p.Letters).Select(l => l.Value)).Trim();
                    if (words != "Once" || wires.Any(r => r.Asked))
                    {
                        Interlocked.Increment(ref wrong);
                        Write($"--- worker {w} document {n}: has '{words}', asked for a new page: {wires.Any(r => r.Asked)}\n{wires.LastOrDefault()?.Describe()}");
                    }
                }
                else
                {
                    Interlocked.Increment(ref failed);
                    Write($"--- worker {w} document {n} failed after {clock.Elapsed.TotalSeconds:F1} s: {result}\n{wires.LastOrDefault()?.Describe()}");
                }
            }
        })));
        var sorted = times.Order().ToList();
        Write($"=== END workers {workers} lose {lose}: {documents} documents, {starts} browsers, {hung} hung by themselves, {failed} failed, {wrong} with a wrong page; seconds: median {sorted[sorted.Count / 2]:F2}, 99 % {sorted[sorted.Count * 99 / 100]:F2}, max {sorted[^1]:F2}");
    }

    private static void Write(string text)
    {
        lock (_file)
        {
            File.AppendAllText(Path.Combine(_folder, "probe.txt"), $"{DateTime.UtcNow:HH:mm:ss.fff} {text}\n");
        }
    }

    /// <summary>The processes of the browser with their threads: twice, so that the work between them is seen.</summary>
    private static string Machine(Process process, bool dump)
    {
        var text = new StringBuilder();
        try
        {
            var name = process.ProcessName;
            var tree = "";
            for (var look = 0; look < 2; look++)
            {
                foreach (var p in Process.GetProcessesByName(name))
                {
                    using (p)
                    {
                        try
                        {
                            text.Append(CultureInfo.InvariantCulture, $"look {look} pid {p.Id} started {p.StartTime.ToUniversalTime():HH:mm:ss.fff} cpu {p.TotalProcessorTime.TotalMilliseconds:F0} ms threads {p.Threads.Count}:");
                            foreach (ProcessThread t in p.Threads)
                            {
                                text.Append(CultureInfo.InvariantCulture, $" {t.Id}={t.ThreadState}{(t.ThreadState == System.Diagnostics.ThreadState.Wait ? "/" + t.WaitReason : "")}");
                            }

                            text.Append('\n');
                        }
                        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                        {
                            text.Append(CultureInfo.InvariantCulture, $"pid {p.Id}: {e.Message}\n");
                        }
                    }
                }

                if (look == 0)
                {
                    text.Append(tree = Run(OperatingSystem.IsWindows() ? "pwsh" : "ps", OperatingSystem.IsWindows()
                        ? ["-NoProfile", "-Command", $"Get-CimInstance Win32_Process -Filter \"Name='{name}.exe'\" | ForEach-Object {{ \"$($_.ProcessId) of $($_.ParentProcessId): $($_.CommandLine -replace '--host-resolver.*?--','--')\" }}"]
                        : ["-eo", "pid,ppid,stat,wchan:30,args"]));
                }
            }

            // Where the threads stand; the symbols come later, from the dumps.
            if (dump && OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("PROBE_CDB") is { Length: > 0 } cdb && Directory.GetFiles(_folder, "*.dmp").Length < 16)
            {
                foreach (var p in Process.GetProcessesByName(name).Where(p => p.Id == process.Id || tree.Contains($"{p.Id} of {process.Id}:", StringComparison.Ordinal)))
                {
                    using (p)
                    {
                        text.Append(Run(cdb, ["-pv", "-p", p.Id.ToString(CultureInfo.InvariantCulture), "-c", $".dump /mt {Path.Combine(_folder, $"{process.Id}-{p.Id}.dmp")}; qd"]).Split('\n')[^3..] is { } end ? string.Join('\n', end) : "");
                    }
                }
            }
        }
        catch (Exception e)
        {
            text.Append(e);
        }

        return text.ToString();
    }

    private static string Run(string file, IEnumerable<string> arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(file, arguments) { RedirectStandardOutput = true })!;
        return process.StandardOutput.ReadToEnd();
    }

    private sealed class Listener(Action<EventId, string> said) : ILogger<PdfBrowser>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => said(eventId, $"{formatter(state, exception)} {exception?.Message}");
    }

    private sealed class Recorder(IConnectionTransport pipe, Process process, string? lose) : IConnectionTransport
    {
        private readonly ConcurrentQueue<string> _said = new();
        private readonly ConcurrentDictionary<(string Session, int Id), string> _open = new();
        private readonly ConcurrentDictionary<EventHandler<MessageReceivedEventArgs>, EventHandler<MessageReceivedEventArgs>> _handlers = new();
        private int _looks;
        private readonly long _start = Stopwatch.GetTimestamp();

        public event EventHandler<TransportClosedEventArgs>? Closed
        {
            add => pipe.Closed += value;
            remove => pipe.Closed -= value;
        }

        public event EventHandler<MessageReceivedEventArgs>? MessageReceived
        {
            add
            {
                EventHandler<MessageReceivedEventArgs> with = (s, e) =>
                {
                    Note("<", e.Message);
                    value!(s, e);
                };
                _handlers[value!] = with;
                pipe.MessageReceived += with;
            }

            remove
            {
                if (_handlers.TryRemove(value!, out var with))
                {
                    pipe.MessageReceived -= with;
                }
            }
        }

        public Process Process => process;

        public bool Lost { get; private set; }

        public bool Asked { get; private set; }

        public bool IsClosed => pipe.IsClosed;

        public async Task SendAsync(byte[] message)
        {
            Note(">", message);
            Asked |= Encoding.UTF8.GetString(message).Contains("Target.createTarget", StringComparison.Ordinal);
            if (lose is not null && Encoding.UTF8.GetString(message).Contains(lose, StringComparison.Ordinal))
            {
                Lost = true;
                return;
            }

            await pipe.SendAsync(message);
            _said.Enqueue($"{Stopwatch.GetElapsedTime(_start).TotalMilliseconds,8:F0} sent");
        }

        public void StopReading() => pipe.StopReading();

        public void Dispose() => pipe.Dispose();

        public string Describe() => $"without an answer: {string.Join(", ", _open.OrderBy(o => o.Key).Select(o => $"{o.Key.Session[..Math.Min(4, o.Key.Session.Length)]}/{o.Key.Id} {o.Value}"))}\n{string.Join('\n', _said)}";

        private void Note(string way, byte[] message)
        {
            using var json = JsonDocument.Parse(message);
            var root = json.RootElement;
            var id = root.TryGetProperty("id", out var i) ? i.GetInt32() : (int?)null;
            var method = root.TryGetProperty("method", out var m) ? m.GetString()! : "";
            var session = root.TryGetProperty("sessionId", out var of) ? of.GetString()! : "";
            if (way == ">")
            {
                _open[(session, id!.Value)] = method;
            }
            else if (id is { } answered)
            {
                _open.TryRemove((session, answered), out method!);
            }

            if (method != "SystemInfo.getProcessInfo" || Interlocked.Increment(ref _looks) <= 6)
            {
                var text = Encoding.UTF8.GetString(message);
                _said.Enqueue($"{Stopwatch.GetElapsedTime(_start).TotalMilliseconds,8:F0} {way} {(way == "<" && id is not null ? "[" + method + "] " : "")}{text[..Math.Min(text.Length, 900)]}");
            }
        }
    }
}
