using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PuppeteerSharp;
using PuppeteerSharp.Transport;
using Watchpoint.Kernel.Results;
using Watchpoint.Reports.Contracts;

namespace Watchpoint.Reports.Internal.Pdf;

/// <summary>Settings of PDF (section <c>Reports:Pdf</c>).</summary>
internal sealed class PdfOptions
{
    public const string Section = "Reports:Pdf";

    /// <summary>Gets or sets the path of <c>chrome-headless-shell</c>; the folder <c>chromium</c> beside the service when not set.</summary>
    public string? Browser { get; set; }

    /// <summary>Gets or sets the most memory of the browser and its processes together.</summary>
    public int MemoryLimitMb { get; set; } = 1024;

    /// <summary>Gets or sets the longest time for one document.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(120);
}

/// <summary>
/// Turns a document into PDF with a headless Chromium (spec RPT §6.3). Each document has a browser of its own, which ends with it: nothing of one
/// report is left for the next. The browser runs in its sandbox or not at all; scripts are off, every request is refused, and the network leads
/// nowhere. It is ended when it takes too long or too much memory. One that hangs is ended as well, and the document is tried once more with a new
/// one. Only the limit here ends the work: the library's own, many of them 30 s, are off.
/// </summary>
internal sealed partial class PdfBrowser(IOptions<PdfOptions> options, TimeProvider time, ILogger<PdfBrowser> logger)
{
    /// <summary>There is no browser: PDF is optional.</summary>
    public const string NotInstalled = "not_installed";

    /// <summary>The browser cannot use its sandbox here, so it is not used.</summary>
    public const string NoSandbox = "sandbox";

    /// <summary>How often a folder is tried to be deleted, every 100 ms.</summary>
    private const int Deletes = 100;

    /// <summary>The part of one processor that an idle browser stays under, our own questions included.</summary>
    private const double Idle = 0.05;

    /// <summary>The browser does not start for another reason; the log has its words.</summary>
    public const string NotStarted = "not_started";

    private static readonly TimeSpan _startTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _look = TimeSpan.FromMilliseconds(250);

    private static readonly string[] _system = ["SystemRoot", "SystemDrive", "windir", "PATH"];
    private static readonly string[] _folders = ["HOME", "TMPDIR", "TEMP", "TMP", "LOCALAPPDATA", "APPDATA", "USERPROFILE", "XDG_CONFIG_HOME", "XDG_CACHE_HOME"];

    private volatile string? _unavailable;

    /// <summary>Gets the path of the browser.</summary>
    public string Path { get; } = options.Value.Browser is { Length: > 0 } own ? own
        : System.IO.Path.Combine(AppContext.BaseDirectory, "chromium", OperatingSystem.IsWindows() ? "chrome-headless-shell.exe" : "chrome-headless-shell");

    /// <summary>Gets how long a browser may give no sign of life: no answer, or next to no work of its processor.</summary>
    internal TimeSpan Quiet { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets what stands between the library and the browser, for the tests: they lose a message there, so that the browser hangs.</summary>
    internal Func<IConnectionTransport, Process, IConnectionTransport>? Wire { get; init; }

    /// <summary>Gets why there is no PDF, or <see langword="null"/>: the result of the last start.</summary>
    public string? Unavailable => File.Exists(Path) ? _unavailable : NotInstalled;

    /// <summary>Makes a small document, to know whether it works.</summary>
    public async Task CheckAsync(CancellationToken ct)
    {
        if (Unavailable != NotInstalled)
        {
            using var output = new MemoryStream();
            await RenderAsync("<!DOCTYPE html><title>Watchpoint</title><p>PDF</p>", output, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Writes a document as PDF.</summary>
    /// <param name="html">The document, complete: nothing is loaded. Its <c>@page</c> rules give the paper.</param>
    /// <param name="output">Where to.</param>
    /// <param name="ct">Cancellation; the browser ends at once.</param>
    /// <returns>Success, or why there is no document.</returns>
    public async Task<Result> RenderAsync(string html, Stream output, CancellationToken ct)
    {
        if (!File.Exists(Path))
        {
            return ReportErrors.PdfUnavailable(NotInstalled);
        }

        using var clock = new CancellationTokenSource(options.Value.Timeout, time);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, clock.Token);
        return await TryAsync(html, output, last: false, clock.Token, limit.Token, ct).ConfigureAwait(false)
            ?? await TryAsync(html, output, last: true, clock.Token, limit.Token, ct).ConfigureAwait(false)
            ?? ReportErrors.RenderFailed("browser");
    }

    /// <summary>Makes the document with a browser of its own.</summary>
    /// <returns>The result, or <see langword="null"/> when the browser hung, nothing was written and there is time for another; never when this is the last try.</returns>
    private async Task<Result?> TryAsync(string html, Stream output, bool last, CancellationToken clock, CancellationToken limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (last)
        {
            LogAgain();
        }

        var folder = Directory.CreateTempSubdirectory("wp-pdf-");
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(limit);
        Process? process = null;
        var (tooLarge, hangs, writes) = (false, false, false);
        var step = "start";
        try
        {
            var words = new List<string>();
            IBrowser? connected = null;
            var silent = false;
            try
            {
                (process, var pipe) = Start(folder.FullName);
                (connected, silent) = await ConnectAsync(process, pipe, words, limit).ConfigureAwait(false);
                if (silent)
                {
                    LogHung(step, "no answer", _startTimeout.TotalSeconds);
                }
            }
            catch (System.ComponentModel.Win32Exception e)
            {
                // Not a program, or not allowed to run it.
                Say(words, e.Message);
            }

            if (connected is not { } browser || process is null)
            {
                if (silent && !last)
                {
                    return null;
                }

                string[] said;
                lock (words)
                {
                    said = [.. words.Select(w => w.Replace(Path, "browser", StringComparison.Ordinal))];
                }

                _unavailable = said.Any(w => w.Contains("sandbox", StringComparison.OrdinalIgnoreCase)) ? NoSandbox : NotStarted;
                LogNotStarted(_unavailable, string.Join(" | ", said.TakeLast(5)));
                return ReportErrors.PdfUnavailable(_unavailable);
            }

            _unavailable = null;
            await using (browser.ConfigureAwait(false))
            {
                using var done = CancellationTokenSource.CreateLinkedTokenSource(limit);
                var watch = WatchAsync(browser, process, () => tooLarge = true, async (sign, quiet) =>
                {
                    var hung = sign is not null;
                    // The last browser has the time that is left; whether it hung at the end is the reason.
                    if (hung && !hangs)
                    {
                        LogHung(step, sign!, quiet.TotalSeconds);
                    }

                    hangs = hung;
                    if (hung && !last)
                    {
                        await ended.CancelAsync().ConfigureAwait(false);
                    }
                }, done.Token);
                Stream pdf;
                try
                {
                    pdf = await PrintAsync(browser, html, now => step = now).WaitAsync(ended.Token).ConfigureAwait(false);
                }
                finally
                {
                    await done.CancelAsync().ConfigureAwait(false);
                    await watch.ConfigureAwait(false);
                }

                await using (pdf.ConfigureAwait(false))
                {
                    writes = true;
                    await pdf.CopyToAsync(output, limit).ConfigureAwait(false);
                }
            }

            return Result.Success();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (hangs && !last && !writes && !clock.IsCancellationRequested)
            {
                return null;
            }

            // When the first browser hung, the time went there: the document is not too long for a PDF.
            var reason = tooLarge ? "memory" : clock.IsCancellationRequested && !hangs && !last ? "time" : "browser";
            LogEnded(reason);
            return ReportErrors.RenderFailed(reason);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // The library throws many things when the browser goes away in the middle of its work.
            var reason = tooLarge ? "memory" : "browser";
            LogFailed(e, reason);
            return ReportErrors.RenderFailed(reason);
        }
        finally
        {
            await EndAsync(process, folder).ConfigureAwait(false);
        }
    }

    internal static IReadOnlyList<string> Arguments(string profile) =>
    [
        "--headless", "--remote-debugging-pipe", "--user-data-dir=" + profile, "--disk-cache-dir=" + System.IO.Path.Combine(profile, "cache"),
        "--no-first-run", "--no-default-browser-check", "--disable-gpu", "--disable-extensions", "--disable-background-networking", "--disable-component-update", "--disable-default-apps", "--disable-sync",
        "--disable-breakpad", "--metrics-recording-only", "--mute-audio", "--hide-scrollbars", "--force-color-profile=srgb",

        // Every request is refused below; if one were not, names lead nowhere and so does everything else, this machine included.
        "--host-resolver-rules=MAP * ~NOTFOUND", "--proxy-server=http://127.0.0.1:9", "--proxy-bypass-list=<-loopback>",
        "about:blank",
    ];

    private static async Task<Stream> PrintAsync(IBrowser browser, string html, Action<string> step)
    {
        // Zero is no limit: the library has 30 s for a new page, for the fonts and for the print, and a slow document needs more.
        browser.DefaultWaitForTimeout = 0;
        step("page");

        // The browser starts with an empty page, which the library knows when it is connected. To open one is not the normal way: the library can
        // miss the event that the new page is there, and then waits for it without an end.
        var page = (await browser.PagesAsync().ConfigureAwait(false)).FirstOrDefault() ?? await browser.NewPageAsync().ConfigureAwait(false);
        page.DefaultTimeout = 0;
        await page.SetJavaScriptEnabledAsync(false).ConfigureAwait(false);
        await page.SetRequestInterceptionAsync(true).ConfigureAwait(false);

        // Aborted, not blocked: a document that tries to go elsewhere stays what it is, instead of an error page.
        page.Request += (_, e) => _ = e.Request.Url.StartsWith("data:", StringComparison.Ordinal) ? e.Request.ContinueAsync() : e.Request.AbortAsync(RequestAbortErrorCode.Aborted);
        step("document");
        await page.SetContentAsync(html, new SetContentOptions { WaitUntil = [WaitUntilNavigation.Load], Timeout = 0 }).ConfigureAwait(false);

        // The library waits for the fonts first.
        step("print");
        return await page.PdfStreamAsync(new PuppeteerSharp.PdfOptions { PreferCSSPageSize = true, PrintBackground = true, Tagged = true, Timeout = 0 }).ConfigureAwait(false);
    }

    private async Task EndAsync(Process? process, DirectoryInfo folder)
    {
        if (process is not null)
        {
            using (process)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException or AggregateException)
                {
                    // It had ended by itself, or the system ends it later.
                }
            }
        }

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                folder.Delete(recursive: true);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A process that just ended may still hold a file on Windows.
                if (attempt == Deletes)
                {
                    LogLeft(e, folder.FullName);
                    return;
                }

                await Task.Delay(100).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Starts the browser with a pipe that only this process and the browser hold: another program of the machine cannot ask it for the page, as
    /// it could on a port. On Windows the browser is given the two ends; elsewhere they are its files 3 and 4, which a shell sets before it
    /// becomes the browser.
    /// </summary>
    private (Process Process, PipeTransport Pipe) Start(string profile)
    {
        var windows = OperatingSystem.IsWindows();
        var toBrowser = windows ? new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable) : null;
        var fromBrowser = windows ? new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable) : null;
        var start = new ProcessStartInfo(windows ? Path : "/bin/sh") { RedirectStandardError = true, RedirectStandardOutput = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = profile };
        if (!windows)
        {
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("exec \"$0\" \"$@\" 3<&0 4>&1 </dev/null >/dev/null");
            start.ArgumentList.Add(Path);
        }

        foreach (var argument in Arguments(profile))
        {
            start.ArgumentList.Add(argument);
        }

        if (windows)
        {
            start.ArgumentList.Insert(0, $"--remote-debugging-io-pipes={toBrowser!.GetClientHandleAsString()},{fromBrowser!.GetClientHandleAsString()}");
        }

        // Nothing of the service's environment (it may name secrets) goes to the browser.
        var system = _system.Select(name => (Name: name, Value: Environment.GetEnvironmentVariable(name))).Where(v => v.Value is not null).ToList();
        start.Environment.Clear();
        foreach (var (name, value) in system)
        {
            start.Environment[name] = value;
        }

        foreach (var name in _folders)
        {
            start.Environment[name] = profile;
        }

        try
        {
            var process = Process.Start(start) ?? throw new InvalidOperationException("The browser did not start.");
            if (windows)
            {
                _ = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, CancellationToken.None);
            }

            return (process, new PipeTransport((Stream?)toBrowser ?? process.StandardInput.BaseStream, (Stream?)fromBrowser ?? process.StandardOutput.BaseStream));
        }
        catch
        {
            toBrowser?.Dispose();
            fromBrowser?.Dispose();
            throw;
        }
        finally
        {
            // The browser has its own; ours would keep the pipe open when the browser is gone.
            toBrowser?.DisposeLocalCopyOfClientHandle();
            fromBrowser?.DisposeLocalCopyOfClientHandle();
        }
    }

    /// <summary>Waits until the browser answers.</summary>
    /// <returns>The browser, or <see langword="null"/> when it ended or said nothing in time (<c>Silent</c>); <paramref name="words"/> is what it said.</returns>
    private async Task<(IBrowser? Browser, bool Silent)> ConnectAsync(Process process, PipeTransport pipe, List<string> words, CancellationToken ct)
    {
        using var clock = new CancellationTokenSource(_startTimeout, time);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, clock.Token);
        var ended = ReadAsync(process.StandardError, words);
        Task<IBrowser>? connected = null;
        var silent = false;
        try
        {
            // The pipe reads before the first question is written: a browser that is already gone closes it.
            pipe.Start();
            connected = Puppeteer.ConnectAsync(new ConnectOptions { BrowserWSEndpoint = "ws://pipe", DefaultViewport = null, ProtocolTimeout = 0, TransportFactory = (_, _, _) => Task.FromResult(Wire?.Invoke(pipe, process) ?? pipe) });
            if (await Task.WhenAny(connected, ended).WaitAsync(limit.Token).ConfigureAwait(false) == connected)
            {
                return (await connected.ConfigureAwait(false), false);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // It is going; what it says last is why.
            await Task.WhenAny(ended, Task.Delay(TimeSpan.FromSeconds(2), time, ct)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            silent = true;
            Say(words, "no answer in time");
        }

        _ = connected?.ContinueWith(t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        return (null, silent);
    }

    private static async Task ReadAsync(StreamReader from, List<string> words)
    {
        try
        {
            while (await from.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
            {
                Say(words, line);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The browser was ended.
        }
    }

    private static void Say(List<string> words, string line)
    {
        lock (words)
        {
            if (words.Count < 100)
            {
                words.Add(line);
            }
        }
    }

    /// <summary>
    /// Ends the browser when it and its processes take too much memory together, and tells when it hangs: it does not answer, or it has next to
    /// nothing to do although it owes us an answer. A slow browser works.
    /// </summary>
    private async Task WatchAsync(IBrowser browser, Process process, Action tooLarge, Func<string?, TimeSpan, Task> hangs, CancellationToken ct)
    {
        try
        {
            var session = await LifeAsync(browser.Target.CreateCDPSessionAsync(), hangs, ct).ConfigureAwait(false);
            var (since, worked) = (time.GetTimestamp(), 0.0);
            while (true)
            {
                var info = await LifeAsync(session.SendAsync("SystemInfo.getProcessInfo"), hangs, ct).ConfigureAwait(false);
                List<JsonElement> processes = info is { } json ? [.. json.GetProperty("processInfo").EnumerateArray()] : [];
                if (processes.Sum(p => Memory(p.GetProperty("id").GetInt32())) > options.Value.MemoryLimitMb * 1024L * 1024)
                {
                    tooLarge();
                    process.Kill(entireProcessTree: true);
                    return;
                }

                // Less than before: a process ended, which is life too.
                var work = processes.Sum(p => p.GetProperty("cpuTime").GetDouble());
                var alive = work < worked || work - worked > Quiet.TotalSeconds * Idle;
                var quiet = time.GetElapsedTime(since);
                if (alive || quiet > Quiet)
                {
                    var sign = alive ? null : string.Create(CultureInfo.InvariantCulture, $"{work - worked:F2} s of processor time in {processes.Count} processes");
                    (since, worked) = (time.GetTimestamp(), work);
                    await hangs(sign, quiet).ConfigureAwait(false);
                }

                await Task.Delay(_look, time, ct).ConfigureAwait(false);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested || process.HasExited || browser.IsClosed)
        {
            // The document is done, or the browser is gone.
        }
    }

    /// <summary>Waits for an answer, and says that the browser hangs when it is long in coming.</summary>
    private async Task<T> LifeAsync<T>(Task<T> answer, Func<string?, TimeSpan, Task> hangs, CancellationToken ct)
    {
        try
        {
            return await answer.WaitAsync(Quiet, time, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            await hangs("no answer", Quiet).ConfigureAwait(false);
            return await answer.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>The memory of a process alone: what it shares with the others would be counted once for each.</summary>
    private static long Memory(int pid)
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                // Pages: size, resident, shared, …
                var pages = File.ReadAllText($"/proc/{pid}/statm").Split(' ');
                return (long.Parse(pages[1], CultureInfo.InvariantCulture) - long.Parse(pages[2], CultureInfo.InvariantCulture)) * Environment.SystemPageSize;
            }

            using var process = Process.GetProcessById(pid);
            return process.PrivateMemorySize64;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    [LoggerMessage(EventId = 3276, Level = LogLevel.Warning, Message = "The PDF browser hangs in the step {Step}: {Sign} for {Seconds} s")]
    private partial void LogHung(string step, string sign, double seconds);

    [LoggerMessage(EventId = 3278, Level = LogLevel.Warning, Message = "The PDF is tried once more with a new browser")]
    private partial void LogAgain();

    [LoggerMessage(EventId = 3277, Level = LogLevel.Warning, Message = "The folder {Folder} of the PDF browser could not be deleted")]
    private partial void LogLeft(Exception exception, string folder);

    [LoggerMessage(EventId = 3260, Level = LogLevel.Warning, Message = "The PDF browser does not start ({Reason}); there is no PDF. It said: {Words}")]
    private partial void LogNotStarted(string reason, string words);

    [LoggerMessage(EventId = 3261, Level = LogLevel.Warning, Message = "The PDF browser failed ({Reason})")]
    private partial void LogFailed(Exception exception, string reason);

    [LoggerMessage(EventId = 3262, Level = LogLevel.Warning, Message = "The PDF browser was ended ({Reason})")]
    private partial void LogEnded(string reason);
}
