using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PuppeteerSharp.Transport;
using Shouldly;
using UglyToad.PdfPig;
using Watchpoint.Kernel.Testing;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Execution;
using Watchpoint.Reports.Internal.Pdf;
using Watchpoint.Reports.Internal.Rendering;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Time;
using Xunit;
using PdfOptions = Watchpoint.Reports.Internal.Pdf.PdfOptions;

namespace Watchpoint.Reports.Tests;

/// <summary>
/// PDF (spec RPT §6.3) with the pinned browser (<c>tools/ci/fetch-chromium.sh</c>), named by <c>WATCHPOINT_PDF_BROWSER</c>. Without it these tests
/// are skipped, never in CI. The browser needs its sandbox: on Linux it does not run as root.
/// </summary>
[Collection("browser")]
public sealed class PdfTests
{
    internal static string Browser()
    {
        var path = Environment.GetEnvironmentVariable("WATCHPOINT_PDF_BROWSER");
        if (path is null)
        {
            Environment.GetEnvironmentVariable("CI").ShouldBeNull("CI runs the PDF tests: set WATCHPOINT_PDF_BROWSER.");
            Assert.Skip("WATCHPOINT_PDF_BROWSER does not name a browser.");
        }

        return path!;
    }

    internal static PdfBrowser New(string path, Action<PdfOptions>? change = null)
    {
        var options = new PdfOptions { Browser = path };
        change?.Invoke(options);
        return new PdfBrowser(Options.Create(options), TimeProvider.System, new Said());
    }

    private static async Task<PdfDocument> PrintAsync(string html)
    {
        var stream = new MemoryStream();
        (await New(Browser()).RenderAsync(html, stream, R.Ct)).ShouldBeSuccess();
        return PdfDocument.Open(stream.ToArray());
    }

    private static async Task<string> DocumentAsync(string culture, PageSetup page)
    {
        var source = new FakeSource("test", R.Columns) { Rows = [.. Enumerable.Range(0, 120).Select(i => new object?[] { R.Now, "Porte n° " + i + " بوابة", "alarms.bands.low", 1L, 1L, 60.0 })] };
        var template = R.Template(new ChartBlock("c", R.Data(), ChartKind.Bar, "source", ["raised"]), new TableBlock("t", R.Data())) with { Page = page };
        var data = (await R.Executor([source]).RunAsync(new ReportRequest(template, new Dictionary<string, JsonElement>(), culture, "Europe/Paris", 200), new Reader(), R.Ct)).ShouldBeSuccess();
        return new HtmlRenderer(new ReportTexts()).RenderForPaper(data, R.Ct);
    }

    [Fact]
    public async Task RPT_U_019_Nothing_is_loaded_and_nothing_runs()
    {
        var browser = Browser();
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var called = server.AcceptTcpClientAsync(R.Ct).AsTask();
        var url = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/x";

        // The document without its content policy: the browser refuses by itself.
        using var pdf = await PrintAsync($"""
            <!DOCTYPE html><html><head><meta http-equiv="refresh" content="0;url={url}"><link rel="stylesheet" href="{url}"><style>@import url({url}); body{"{"}background:url({url}){"}"}</style></head>
            <body><p id="p">Before</p><script>document.getElementById('p').textContent='After'</script><img src="{url}" alt="picture"><iframe src="{url}"></iframe><iframe src="file:///etc/passwd"></iframe>
            <iframe srcdoc="<script>parent.document.body.textContent='After'</script>"></iframe><object data="{url}"></object><p onclick="x">End</p></body></html>
            """);
        var text = string.Concat(pdf.GetPages().Select(p => p.Text));
        text.ShouldContain("Before");
        text.ShouldContain("End");
        text.ShouldNotContain("After");
        text.ShouldNotContain("root:");
        called.IsCompleted.ShouldBeFalse();
        PdfBrowser.Arguments("x").ShouldAllBe(a => !a.Contains("sandbox") && !a.Contains("debugging-port"));
        browser.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task RPT_U_020_Each_document_has_a_browser_that_leaves_nothing()
    {
        var path = Browser();
        var browser = New(path);
        await browser.CheckAsync(R.Ct);
        browser.Unavailable.ShouldBeNull();
        using (var first = new MemoryStream())
        {
            (await browser.RenderAsync("<p>One</p>", first, R.Ct)).ShouldBeSuccess();
        }

        await EndedAsync(path);
        Directory.GetDirectories(Path.GetTempPath(), "wp-pdf-*").ShouldBeEmpty();
    }

    [Fact]
    public async Task RPT_U_020_The_largest_document_stays_within_the_memory()
    {
        var source = new FakeSource("test", R.Columns) { Rows = [.. Enumerable.Range(0, 5000).Select(i => new object?[] { R.Now, "Porte n° " + i + " بوابة", "alarms.bands.low", 1L, 1L, 60.0 })] };
        var data = (await R.Executor([source]).RunAsync(new ReportRequest(R.Template(new TableBlock("t", R.Data()), new TableBlock("u", R.Data())), new Dictionary<string, JsonElement>(), "fr", "Europe/Paris", 5000), new Reader(), R.Ct))
            .ShouldBeSuccess();
        var html = new HtmlRenderer(new ReportTexts()).RenderForPaper(data, R.Ct);
        (html.Split("<tr>").Length * R.Columns.Count).ShouldBeInRange(HtmlRenderer.MaxPaperCells, HtmlRenderer.MaxPaperCells + 30);
        using var pdf = await PrintAsync(html);
        pdf.NumberOfPages.ShouldBeGreaterThan(30);
    }

    [Fact]
    public async Task RPT_U_020_A_browser_that_takes_too_long_or_too_much_is_ended()
    {
        var path = Browser();
        using var output = new MemoryStream();
        (await New(path, o => o.MemoryLimitMb = 20).RenderAsync(string.Concat(Enumerable.Range(0, 60_000).Select(i => $"<p>{i}</p>")), output, R.Ct)).ShouldFailWith("reports.render.failed").Args["reason"].ShouldBe("memory");
        (await New(path, o => o.Timeout = TimeSpan.FromMilliseconds(1)).RenderAsync("<p>x</p>", output, R.Ct)).ShouldFailWith("reports.render.failed").Args["reason"].ShouldBe("time");
        output.Length.ShouldBe(0);
        await EndedAsync(path);
    }

    [Theory]
    [InlineData("Page.enable")]
    [InlineData("Page.getFrameTree")]
    [InlineData("Page.setDocumentContent")]
    [InlineData("document.fonts.ready")]
    [InlineData("Page.printToPDF")]
    [InlineData("IO.read")]
    public async Task RPT_U_073_A_browser_that_hangs_is_ended_and_the_document_is_made_by_a_second_one(string command)
    {
        var path = Browser();
        var hangs = new Hangs(command, times: 1);
        using var output = new MemoryStream();
        (await Hanging(path, hangs).RenderAsync("<p>Once</p>", output, R.Ct)).ShouldBeSuccess();
        hangs.Starts.ShouldBe(2);
        using var pdf = PdfDocument.Open(output.ToArray());
        Letters(pdf.GetPages().ShouldHaveSingleItem()).ShouldBe("Once");
        await NothingLeftAsync(path);
    }

    [Fact]
    public async Task RPT_U_073_A_browser_that_stands_still_is_ended_too()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows has no signal that stops a process.");
            return;
        }

        var path = Browser();
        var hangs = new Hangs("document.fonts.ready", times: 1) { Stop = true };
        using var output = new MemoryStream();
        (await Hanging(path, hangs).RenderAsync("<p>Once</p>", output, R.Ct)).ShouldBeSuccess();
        hangs.Starts.ShouldBe(2);
        await NothingLeftAsync(path);
    }

    [Fact]
    public async Task RPT_U_073_A_browser_that_says_nothing_at_its_start_is_ended_too()
    {
        using var script = new Script(Browser(), "[ $(wc -l < \"$0.starts\") = 1 ] && exec sleep 600");
        var clock = new TestClock(R.Now);
        var browser = new PdfBrowser(Options.Create(new PdfOptions { Browser = script.Path }), clock, new Said());
        using var output = new MemoryStream();
        var made = browser.RenderAsync("<p>Once</p>", output, R.Ct);

        // The limit of the document and the one of the start.
        await clock.WaitForTimersAsync(2, R.Ct);
        await Eventually.UntilAsync(() => script.Starts == 1, TimeSpan.FromSeconds(10), "the first browser has noted its start", ct: R.Ct);
        clock.Advance(TimeSpan.FromSeconds(30));
        (await made).ShouldBeSuccess();
        browser.Unavailable.ShouldBeNull();
        script.Starts.ShouldBe(2);
        await NothingLeftAsync(script.Real);
    }

    [Fact]
    public async Task RPT_U_073_A_browser_that_is_only_slow_goes_on()
    {
        var path = Browser();
        var slow = new Hangs("nothing", times: 0);
        using var output = new MemoryStream();
        var cells = string.Concat(Enumerable.Range(0, 6).Select(i => $"<td>Porte n° {i} بوابة</td>"));
        (await Hanging(path, slow, o => o.MemoryLimitMb = 4096, quiet: 3).RenderAsync("<table>" + string.Concat(Enumerable.Repeat($"<tr>{cells}</tr>", 6_000)) + "</table>", output, R.Ct)).ShouldBeSuccess();
        slow.Starts.ShouldBe(1);
        await NothingLeftAsync(path);
    }

    [Fact]
    public async Task RPT_U_084_The_document_is_made_in_the_page_that_the_browser_starts_with()
    {
        var path = Browser();

        // A browser that is asked for a new page never answers: nothing waits for one.
        var hangs = new Hangs("Target.createTarget", times: int.MaxValue);
        using var output = new MemoryStream();
        (await Hanging(path, hangs).RenderAsync("<p>Once</p>", output, R.Ct)).ShouldBeSuccess();
        hangs.Starts.ShouldBe(1);
        using var pdf = PdfDocument.Open(output.ToArray());
        Letters(pdf.GetPages().ShouldHaveSingleItem()).ShouldBe("Once");
        await NothingLeftAsync(path);
    }

    [Fact]
    public async Task RPT_U_084_A_browser_without_a_page_opens_one()
    {
        var path = Browser();
        var opened = 0;
        var browser = new PdfBrowser(Options.Create(new PdfOptions { Browser = path }), TimeProvider.System, new Said())
        {
            Wire = (pipe, _) => new WithoutPage(pipe, () => opened++),
        };
        using var output = new MemoryStream();
        (await browser.RenderAsync("<p>Once</p>", output, R.Ct)).ShouldBeSuccess();
        opened.ShouldBe(1);
        using var pdf = PdfDocument.Open(output.ToArray());
        Letters(pdf.GetPages().ShouldHaveSingleItem()).ShouldBe("Once");
        await NothingLeftAsync(path);
    }

    [Fact]
    public async Task RPT_U_074_When_the_second_browser_hangs_too_only_our_limit_ends_it_and_the_reason_is_known()
    {
        var path = Browser();
        var hangs = new Hangs("document.fonts.ready", times: int.MaxValue);
        using var output = new MemoryStream();
        var clock = Stopwatch.StartNew();
        (await Hanging(path, hangs, o => o.Timeout = TimeSpan.FromSeconds(8)).RenderAsync("<p>x</p>", output, R.Ct)).ShouldFailWith("reports.render.failed").Args["reason"].ShouldBe("browser");
        clock.Elapsed.ShouldBeGreaterThan(TimeSpan.FromSeconds(7.5));
        hangs.Starts.ShouldBe(2);
        output.Length.ShouldBe(0);
        await NothingLeftAsync(path);
    }

    [Fact]
    public async Task RPT_U_074_The_second_browser_is_not_ended_for_being_quiet()
    {
        var path = Browser();
        var hangs = new Hangs("document.fonts.ready", times: 1) { Late = true };
        using var output = new MemoryStream();
        (await Hanging(path, hangs).RenderAsync("<p>Once</p>", output, R.Ct)).ShouldBeSuccess();
        (hangs.Starts, hangs.Noted).ShouldBe((2, 2));
        await NothingLeftAsync(path);
    }

    [Fact]
    public async Task RPT_U_074_Two_silent_starts_make_PDF_unavailable_and_one_does_not()
    {
        using var script = new Script(Browser(), "exec sleep 600");
        var clock = new TestClock(R.Now);
        var browser = new PdfBrowser(Options.Create(new PdfOptions { Browser = script.Path }), clock, new Said());
        using var output = new MemoryStream();
        var made = browser.RenderAsync("<p>x</p>", output, R.Ct);
        await clock.WaitForTimersAsync(2, R.Ct);
        await Eventually.UntilAsync(() => script.Starts == 1, TimeSpan.FromSeconds(10), "the first browser has noted its start", ct: R.Ct);
        clock.Advance(TimeSpan.FromSeconds(30));
        await Eventually.UntilAsync(() => script.Starts == 2, TimeSpan.FromSeconds(10), "the second browser has started", ct: R.Ct);
        browser.Unavailable.ShouldBeNull();
        await clock.WaitForTimersAsync(3, R.Ct);
        clock.Advance(TimeSpan.FromSeconds(30));
        (await made).ShouldFailWith("reports.pdf.unavailable").Args["reason"].ShouldBe("not_started");
        browser.Unavailable.ShouldBe("not_started");
    }

    [Fact]
    public async Task RPT_U_074_Who_cancels_does_not_wait_for_a_second_browser()
    {
        var path = Browser();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(R.Ct);
        var hangs = new Hangs("document.fonts.ready", times: int.MaxValue) { Lost = cancel.Cancel };
        using var output = new MemoryStream();
        await Should.ThrowAsync<OperationCanceledException>(() => Hanging(path, hangs).RenderAsync("<p>x</p>", output, cancel.Token));
        hangs.Starts.ShouldBe(1);
        output.Length.ShouldBe(0);
        await NothingLeftAsync(path);
    }

    [Theory]
    [InlineData("fr", PaperSize.A4, PageOrientation.Portrait, 595, 842)]
    [InlineData("ar", PaperSize.Letter, PageOrientation.Landscape, 792, 612)]
    public async Task RPT_U_021_Pages_have_their_size_head_foot_and_fonts(string culture, PaperSize size, PageOrientation orientation, double width, double height)
    {
        using var pdf = await PrintAsync(await DocumentAsync(culture, new PageSetup(size, orientation, R.Text("Interne \"} </style><b> \\ é", ar: "داخلي"))));
        pdf.NumberOfPages.ShouldBeGreaterThan(2);
        var pages = pdf.GetPages().ToList();
        pages.ShouldAllBe(p => Math.Abs(p.Width - width) < 2 && Math.Abs(p.Height - height) < 2);
        for (var i = 0; i < pages.Count; i++)
        {
            var text = Letters(pages[i]);
            text.ShouldContain("Harbour<Site>");
            text.ShouldContain($"{i + 1}/{pages.Count}");
            if (culture == "fr")
            {
                text.ShouldContain("Interne\"}</style><b>\\é");
            }
            else
            {
                pages[i].Letters.ShouldContain(l => l.FontName!.Contains("NotoSansArabic"));
            }
        }

        // Every letter has its own font in the document: nothing depends on the machine that shows it, or on the one that made it.
        pages.SelectMany(p => p.Letters).Select(l => l.FontName).Distinct().ShouldAllBe(f => f != null && f.Contains("NotoSans"));
        var all = string.Concat(pages.Select(Letters));
        all.ShouldContain("Porten°119");
        pages.SelectMany(p => p.Letters).Where(l => l.FontName!.Contains("NotoSansArabic")).Select(l => l.Value.Normalize(System.Text.NormalizationForm.FormKC)).ShouldContain("ا");

        // No chart is higher than a page: no page has only its head and foot.
        pages.ShouldAllBe(p => Letters(p).Length > 100);
    }

    [Theory]
    [InlineData("fr", "Rapport de test", "Période", "Créé le", "Fuseau horaire", "Alarmes", "Porte n° 119")]
    [InlineData("ar", "تقرير تجريبي", "الموقع", "الفترة", "المنطقة الزمنية", "الإنذارات", "بوابة")]
    public async Task RPT_I_002_The_text_of_a_report_can_be_taken_out_of_the_pdf(string culture, params string[] words)
    {
        using var pdf = await PrintAsync(await DocumentAsync(culture, new PageSetup()));
        var text = string.Join('\n', pdf.GetPages().Select(p => Text(p, culture == "ar")));
        words.ShouldAllBe(w => text.Contains(w));
    }

    [Fact]
    public async Task RPT_U_047_Without_a_browser_or_its_sandbox_there_is_no_pdf_and_the_reason_is_known()
    {
        using var output = new MemoryStream();
        var none = New(Path.Combine(AppContext.BaseDirectory, "nothing"));
        await none.CheckAsync(R.Ct);
        none.Unavailable.ShouldBe("not_installed");
        (await none.RenderAsync("<p>x</p>", output, R.Ct)).ShouldFailWith("reports.pdf.unavailable").Args["reason"].ShouldBe("not_installed");

        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // What Chromium says without user namespaces, as root, and for another reason; it is started once, not again without the sandbox.
        foreach (var (words, reason) in new[]
        {
            ("[FATAL:zygote_host_impl_linux.cc(128)] No usable sandbox! If you are running on Ubuntu 23.10+", "sandbox"),
            ("[ERROR:zygote_host_impl_linux.cc(118)] Running as root without --no-sandbox is not supported.", "sandbox"), ("error while loading shared libraries: libnss3.so", "not_started"),
        })
        {
            var folder = Directory.CreateTempSubdirectory("wp-fake-");
            var path = Path.Combine(folder.FullName, "browser");
            await File.WriteAllTextAsync(path, $"#!/bin/sh\necho \"$@\" >> '{folder.FullName}/starts'\necho '{words}' >&2\nexit 1\n", R.Ct);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var browser = New(path);
            (await browser.RenderAsync("<p>x</p>", output, R.Ct)).ShouldFailWith("reports.pdf.unavailable").Args["reason"].ShouldBe(reason);
            browser.Unavailable.ShouldBe(reason);
            (await File.ReadAllLinesAsync(Path.Combine(folder.FullName, "starts"), R.Ct)).ShouldHaveSingleItem().ShouldNotContain("sandbox");
            File.SetUnixFileMode(path, UnixFileMode.UserRead);
            (await browser.RenderAsync("<p>x</p>", output, R.Ct)).ShouldFailWith("reports.pdf.unavailable").Args["reason"].ShouldBe("not_started");
            folder.Delete(true);
        }
    }

    [Fact]
    public async Task RPT_U_047_A_browser_that_does_not_work_is_tried_again()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("The browser of this test is a script.");
            return;
        }

        var folder = Directory.CreateTempSubdirectory("wp-fake-");
        var (path, starts) = (Path.Combine(folder.FullName, "browser"), Path.Combine(folder.FullName, "starts"));
        await File.WriteAllTextAsync(path, $"#!/bin/sh\necho x >> '{starts}'\nexit 1\n", R.Ct);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var clock = new TestClock(R.Now);
        using var check = new PdfCheck(New(path), clock);
        await check.StartAsync(R.Ct);
        await clock.WaitForTimersAsync(1, R.Ct);
        (await File.ReadAllLinesAsync(starts, R.Ct)).Length.ShouldBe(1);
        clock.Advance(PdfCheck.Again);
        await clock.WaitForTimersAsync(2, R.Ct);
        (await File.ReadAllLinesAsync(starts, R.Ct)).Length.ShouldBe(2);
        await check.StopAsync(R.Ct);
        folder.Delete(true);
    }

    [Fact]
    public async Task RPT_U_075_A_browser_that_worked_and_then_does_not_start_is_tried_again()
    {
        using var script = new Script(Browser(), "[ -e \"$0.broken\" ] && exit 1");
        var browser = New(script.Path);
        var clock = new TestClock(R.Now);
        using var check = new PdfCheck(browser, clock);
        await check.StartAsync(R.Ct);
        await clock.WaitForTimersAsync(1, R.Ct);
        browser.Unavailable.ShouldBeNull();

        // While it works nothing is tried.
        clock.Advance(PdfCheck.Again);
        await clock.WaitForTimersAsync(2, R.Ct);
        script.Starts.ShouldBe(1);

        await File.WriteAllTextAsync(script.Path + ".broken", "", R.Ct);
        using var output = new MemoryStream();
        (await browser.RenderAsync("<p>x</p>", output, R.Ct)).ShouldFailWith("reports.pdf.unavailable").Args["reason"].ShouldBe("not_started");
        script.Starts.ShouldBe(2);
        File.Delete(script.Path + ".broken");
        clock.Advance(PdfCheck.Again);
        await clock.WaitForTimersAsync(3, R.Ct);
        browser.Unavailable.ShouldBeNull();
        await check.StopAsync(R.Ct);
    }

    [Theory]
    [InlineData("a\"b", "\"a\\000022b\"")]
    [InlineData("</style>", "\"\\00003c\\00002fstyle\\00003e\"")]
    [InlineData("é\\\n9", "\"\\0000e9\\00005c 9\"")]
    public void RPT_U_021_A_text_cannot_leave_its_place_in_the_style(string text, string css) => Paper.Text(text).ShouldBe(css);

    private static PdfBrowser Hanging(string path, Hangs hangs, Action<PdfOptions>? change = null, double quiet = 1.5)
    {
        var options = new PdfOptions { Browser = path };
        change?.Invoke(options);
        return new PdfBrowser(Options.Create(options), TimeProvider.System, new Said(hangs.Note)) { Wire = hangs.Between, Quiet = TimeSpan.FromSeconds(quiet) };
    }

    private static async Task NothingLeftAsync(string path)
    {
        await EndedAsync(path);
        Directory.GetDirectories(Path.GetTempPath(), "wp-pdf-*").ShouldBeEmpty();
    }

    /// <summary>The letters of a page without spaces.</summary>
    private static string Letters(UglyToad.PdfPig.Content.Page page) => string.Concat(page.Letters.Select(l => l.Value).Where(v => v.Trim().Length > 0));

    /// <summary>
    /// The text of a page as a reader takes it out: a glyph can be a part of a letter, and the file says beside it which text it stands for. The glyphs
    /// of a line stand from left to right, so a line of Arabic is read from its end.
    /// </summary>
    private static string Text(UglyToad.PdfPig.Content.Page page, bool reversed)
    {
        static IEnumerable<UglyToad.PdfPig.Content.MarkedContentElement> All(UglyToad.PdfPig.Content.MarkedContentElement e) => e.Children.SelectMany(All).Prepend(e);
        var said = page.GetMarkedContents().SelectMany(All).Where(e => e.ActualText is not null).SelectMany(e => e.Letters.Select(l => (l, e)))
            .DistinctBy(x => x.l).ToDictionary(x => x.l, x => x.e, (IEqualityComparer<UglyToad.PdfPig.Content.Letter>)ReferenceEqualityComparer.Instance);
        List<string> parts = [];
        object? last = null;
        foreach (var letter in page.Letters)
        {
            var element = said.GetValueOrDefault(letter);
            if (element is null || element != last)
            {
                // A space beside a mark of direction is that mark.
                parts.Add(string.Concat((element?.ActualText ?? letter.Value).Where(c => char.GetUnicodeCategory(c) != UnicodeCategory.Format)));
            }

            last = element;
        }

        return string.Concat(reversed ? parts.AsEnumerable().Reverse() : parts).Normalize(System.Text.NormalizationForm.FormKC);
    }

    /// <summary>The processes were killed; the system needs a moment to end them.</summary>
    private static Task EndedAsync(string path)
    {
        // Linux keeps 15 characters of a name.
        var name = OperatingSystem.IsWindows() ? Path.GetFileNameWithoutExtension(path) : Path.GetFileName(path)[..Math.Min(15, Path.GetFileName(path).Length)];
        return Eventually.UntilAsync(() => Process.GetProcessesByName(name).Length == 0, TimeSpan.FromSeconds(10), "the browser has ended");
    }

    /// <summary>What the browser logs stands beside a test that fails.</summary>
    private sealed class Said(Action<EventId>? note = null) : ILogger<PdfBrowser>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            TestContext.Current.TestOutputHelper?.WriteLine($"{formatter(state, exception)} {exception}");
            note?.Invoke(eventId);
        }
    }

    /// <summary>A script in the place of the browser: it notes its start, does something first and then becomes the browser. Not on Windows.</summary>
    private sealed class Script : IDisposable
    {
        private readonly DirectoryInfo _folder;

        public Script(string real, string first)
        {
            Assert.SkipWhen(OperatingSystem.IsWindows(), "The browser of this test is a script.");
            _folder = Directory.CreateTempSubdirectory("wp-fake-");
            (Real, Path) = (real, System.IO.Path.Combine(_folder.FullName, "browser"));
            File.WriteAllText(Path, $"#!/bin/sh\necho x >> \"$0.starts\"\n{first}\nexec '{real}' \"$@\"\n");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        public string Real { get; }

        public string Path { get; }

        public int Starts => File.Exists(Path + ".starts") ? File.ReadAllLines(Path + ".starts").Length : 0;

        public void Dispose() => _folder.Delete(true);
    }

    /// <summary>Loses one command on its way to the first browsers, so that they never answer it.</summary>
    private sealed class Hangs(string command, int times)
    {
        private readonly TaskCompletionSource _second = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _starts;
        private int _noted;

        public int Starts => _starts;

        /// <summary>Gets a value indicating whether the whole browser stands still from then on.</summary>
        public bool Stop { get; init; }

        /// <summary>Gets a value indicating whether the command reaches the next browser only when it has been called hung.</summary>
        public bool Late { get; init; }

        /// <summary>Gets how often a browser was called hung.</summary>
        public int Noted => _noted;

        /// <summary>Gets what to do when the command is lost.</summary>
        public Action? Lost { get; init; }

        public void Note(EventId id)
        {
            if (id.Id == 3276 && Interlocked.Increment(ref _noted) == 2)
            {
                _second.TrySetResult();
            }
        }

        public IConnectionTransport Between(IConnectionTransport pipe, Process process) =>
            Interlocked.Increment(ref _starts) > times ? Late ? new Losing(pipe, command, () => { }, _second.Task) : pipe : new Losing(pipe, command, () =>
            {
                if (Stop)
                {
                    using var kill = Process.Start("/bin/kill", ["-STOP", process.Id.ToString(CultureInfo.InvariantCulture)]);
                    kill.WaitForExit();
                }

                Lost?.Invoke();
            });
    }

    /// <summary>Closes the page that the browser starts with before the library asks for it.</summary>
    private sealed class WithoutPage(IConnectionTransport pipe, Action opened) : IConnectionTransport
    {
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? _page;

        public event EventHandler<TransportClosedEventArgs>? Closed
        {
            add => pipe.Closed += value;
            remove => pipe.Closed -= value;
        }

        public event EventHandler<MessageReceivedEventArgs>? MessageReceived
        {
            add
            {
                pipe.MessageReceived += Read;
                pipe.MessageReceived += value;
            }

            remove
            {
                pipe.MessageReceived -= value;
                pipe.MessageReceived -= Read;
            }
        }

        public bool IsClosed => pipe.IsClosed;

        public async Task SendAsync(byte[] message)
        {
            var text = Encoding.UTF8.GetString(message);
            if (text.Contains("Target.setAutoAttach", StringComparison.Ordinal) && Interlocked.Exchange(ref _page, null) is { } page)
            {
                await pipe.SendAsync(Encoding.UTF8.GetBytes("{\"id\":1000000,\"method\":\"Target.closeTarget\",\"params\":{\"targetId\":\"" + page + "\"}}"));
                await _closed.Task.WaitAsync(R.Ct);
            }

            if (text.Contains("Target.createTarget", StringComparison.Ordinal))
            {
                opened();
            }

            await pipe.SendAsync(message);
        }

        public void StopReading() => pipe.StopReading();

        public void Dispose() => pipe.Dispose();

        private void Read(object? sender, MessageReceivedEventArgs e)
        {
            using var json = JsonDocument.Parse(e.Message);
            var method = json.RootElement.TryGetProperty("method", out var m) ? m.GetString() : null;
            if (method == "Target.targetCreated" && json.RootElement.GetProperty("params").GetProperty("targetInfo") is var info && info.GetProperty("type").GetString() == "page" && !_closed.Task.IsCompleted)
            {
                _page = info.GetProperty("targetId").GetString();
            }
            else if (method == "Target.targetDestroyed")
            {
                _closed.TrySetResult();
            }
        }
    }

    private sealed class Losing(IConnectionTransport pipe, string command, Action lost, Task? late = null) : IConnectionTransport
    {
        public event EventHandler<TransportClosedEventArgs>? Closed
        {
            add => pipe.Closed += value;
            remove => pipe.Closed -= value;
        }

        public event EventHandler<MessageReceivedEventArgs>? MessageReceived
        {
            add => pipe.MessageReceived += value;
            remove => pipe.MessageReceived -= value;
        }

        public bool IsClosed => pipe.IsClosed;

        public Task SendAsync(byte[] message)
        {
            if (!Encoding.UTF8.GetString(message).Contains(command, StringComparison.Ordinal))
            {
                return pipe.SendAsync(message);
            }

            lost();
            return late is null ? Task.CompletedTask : LaterAsync(message, late);
        }

        private async Task LaterAsync(byte[] message, Task when)
        {
            await when;
            await pipe.SendAsync(message);
        }

        public void StopReading() => pipe.StopReading();

        public void Dispose() => pipe.Dispose();
    }
}
