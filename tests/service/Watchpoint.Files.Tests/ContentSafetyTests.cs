using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Shouldly;
using Watchpoint.Files.Contracts;
using Watchpoint.Files.Internal.Scanning;
using Xunit;
using static Watchpoint.Files.Tests.FilesHarness;

namespace Watchpoint.Files.Tests;

[Trait("layer", "U")]
[Trait("spec", "FIL")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class ContentSafetyTests : IDisposable
{
    private readonly FilesHarness _h = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task FIL_U_005_An_image_carries_its_dimensions()
    {
        var png = await _h.PutAsync(RealPng(640, 480));
        var jpeg = await _h.PutAsync(Jpeg(800, 600), NewPng("a.jpg") with { ContentType = "image/jpeg" });

        (png.Metadata["width"], png.Metadata["height"]).ShouldBe(("640", "480"));
        (jpeg.Metadata["width"], jpeg.Metadata["height"]).ShouldBe(("800", "600"));
    }

    [Theory]
    [InlineData(30001, 1, "dimensions")]
    [InlineData(1, 30001, "dimensions")]
    [InlineData(0, 10, "dimensions")]
    [InlineData(25000, 25000, "pixels")]
    public async Task FIL_U_005_A_decompression_bomb_is_refused_from_its_header(int width, int height, string check)
    {
        (await RefusedAsync(RealPng(width, height), "image/png")).ShouldBe(check);
        if (width is > 0 and < 65536 && height < 65536)
        {
            (await RefusedAsync(Jpeg(width, height), "image/jpeg")).ShouldBe(check);
        }
    }

    [Fact]
    public async Task FIL_U_005_An_image_with_no_header_is_refused()
    {
        (await RefusedAsync(Png(8), "image/png")).ShouldBe("structure");
        (await RefusedAsync([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x02, 0xFF, 0xD9], "image/jpeg")).ShouldBe("structure");
    }

    [Fact]
    public async Task FIL_U_006_The_sanitiser_keeps_geometry_and_removes_what_can_run_or_load()
    {
        var clean = await SanitiseAsync("""
            <?xml version="1.0"?><?xml-stylesheet href="http://evil/x.css"?>
            <svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink" viewBox="0 0 10 10" onload="alert(1)">
              <!-- note -->
              <script>alert(1)</script>
              <foreignObject><body xmlns="http://www.w3.org/1999/xhtml">x</body></foreignObject>
              <a xlink:href="javascript:alert(1)"><rect width="1" height="1"/></a>
              <set attributeName="href" to="javascript:alert(1)"/>
              <animate attributeName="x" values="1;2"/>
              <rect id="r" x="1" y="1" width="5" height="5" fill="url(#g)" onclick="alert(2)" ONMOUSEOVER="alert(3)"/>
              <path d="M0 0L5 5" style="stroke:red;fill:url(http://evil/a)"/>
              <circle r="2" fill="url('//evil/b')"/>
              <ellipse rx="1" ry="1" style="background:u\72l(http://evil/c)"/>
              <line x1="0" y1="0" x2="1" y2="1" stroke="u/**/rl(http://evil/d)"/>
              <use href="#r"/><use xlink:href="http://evil/s.svg#x"/>
              <image href="http://evil/i.png" width="1" height="1"/>
              <image href="data:image/svg+xml;base64,PHN2Zz4=" width="1" height="1"/>
              <style>@import url(http://evil/e.css);</style>
              <style>.a { fill: expression(alert(1)) }</style>
              <style>.b { fill: blue }</style>
              <evil:x xmlns:evil="urn:e"/>
            </svg>
            """);

        foreach (var bad in (string[])["script", "foreignObject", "onload", "onclick", "ONMOUSEOVER", "javascript", "evil", "@import", "expression",
            "animate", "<set", "<a ", "stylesheet", "note", "svg+xml"])
        {
            clean.ShouldNotContain(bad, Case.Insensitive);
        }

        clean.ShouldStartWith("<svg");
        clean.ShouldContain("http://www.w3.org/2000/svg");
        clean.ShouldContain("fill=\"url(#g)\"");
        clean.ShouldContain("d=\"M0 0L5 5\"");
        clean.ShouldContain("href=\"#r\"");
        clean.ShouldContain(".b { fill: blue }");
    }

    [Fact]
    public async Task FIL_U_006_An_embedded_raster_is_kept_unless_it_is_a_bomb()
    {
        static string Image(byte[] png) => $"<svg xmlns=\"http://www.w3.org/2000/svg\"><image href=\"data:image/png;base64,{Convert.ToBase64String(png)}\"/></svg>";

        (await SanitiseAsync(Image(RealPng(2, 2)))).ShouldContain("data:image/png;base64,");
        (await SanitiseAsync(Image(RealPng(30000, 30000)))).ShouldNotContain("data:");
    }

    [Theory]
    [InlineData("<?xml version=\"1.0\"?><!DOCTYPE svg [<!ENTITY x SYSTEM \"file:///etc/passwd\">]><svg xmlns=\"http://www.w3.org/2000/svg\"><text>&x;</text></svg>", "xml")]
    [InlineData("<!DOCTYPE svg [<!ENTITY a \"aaaaaaaaaa\"><!ENTITY b \"&a;&a;&a;&a;&a;\">]><svg>&b;</svg>", "xml")]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\"><rect></svg>", "xml")]
    [InlineData("<html><svg/></html>", "root")]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\"><g id=\"a\"><use href=\"#a\"/></g></svg>", "expansion")]
    public async Task FIL_U_006_Dtds_bad_xml_and_runaway_references_are_refused(string svg, string check)
    {
        (await RefusedAsync(Encoding.UTF8.GetBytes(svg), "image/svg+xml")).ShouldBe(check);
    }

    [Fact]
    public async Task FIL_U_006_Nested_uses_and_deep_nesting_are_refused()
    {
        var bomb = new StringBuilder("<svg xmlns=\"http://www.w3.org/2000/svg\"><g id=\"g0\"><rect/></g>");
        for (var i = 1; i <= 30; i++)
        {
            bomb.Append(System.Globalization.CultureInfo.InvariantCulture, $"<g id=\"g{i}\"><use href=\"#g{i - 1}\"/><use href=\"#g{i - 1}\"/></g>");
        }

        (await RefusedAsync(Encoding.UTF8.GetBytes(bomb + "</svg>"), "image/svg+xml")).ShouldBe("expansion");

        var h = new FilesHarness();
        var deep = "<svg xmlns=\"http://www.w3.org/2000/svg\">" + string.Concat(Enumerable.Repeat("<g>", 300)) + string.Concat(Enumerable.Repeat("</g>", 300)) + "</svg>";
        h.Dispose();
        (await RefusedAsync(Encoding.UTF8.GetBytes(deep), "image/svg+xml")).ShouldBe("limits");
    }

    [Fact]
    public async Task FIL_U_006_Both_hrefs_of_an_editor_become_one()
    {
        const string Ns = "xmlns=\"http://www.w3.org/2000/svg\" xmlns:xlink=\"http://www.w3.org/1999/xlink\"";

        var both = await SanitiseAsync($"<svg {Ns}><g id=\"a\"/><g id=\"b\"/><use xlink:href=\"#b\" href=\"#a\"/></svg>");
        var bad = await SanitiseAsync($"<svg {Ns}><g id=\"b\"/><use href=\"http://evil/x#a\" xlink:href=\"#b\"/></svg>");

        both.ShouldContain("href=\"#a\"");
        both.ShouldNotContain("#b\" href", Case.Sensitive);
        System.Text.RegularExpressions.Regex.Count(both, "href=").ShouldBe(1);
        bad.ShouldContain("href=\"#b\"");
        bad.ShouldNotContain("evil");
    }

    [Theory]
    [InlineData("<svg xml:space=\"keep\"><g xml:space=\"\"/></svg>")]
    [InlineData("<?xml version=\"1.0\" encoding=\"no-such-encoding\"?><svg/>")]
    [InlineData("<?xml version=\"1.0\" encoding=\"utf-16\"?><svg/>")]
    [InlineData("<?xml version=\"1.1\"?><svg/>")]
    [InlineData("<svg><text>&#x1;</text></svg>")]
    [InlineData("<svg><text>&#xD800;</text></svg>")]
    [InlineData("<svg><text><![CDATA[a]]>]]&gt;</text><style><![CDATA[.a{}]]></style></svg>")]
    [InlineData("<svg xmlns:a=\"urn:a\" xmlns:b=\"urn:a\" a:x=\"1\"><a:g/></svg>")]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\" xmlns:s=\"http://www.w3.org/2000/svg\" s:id=\"x\" id=\"y\"/>")]
    [InlineData("<s:svg xmlns:s=\"http://www.w3.org/2000/svg\"><s:rect s:width=\"1\" width=\"2\"/></s:svg>")]
    [InlineData("<svg xml:id=\"1\" id=\"1\" xml:base=\"http://evil/\" xml:lang=\"??\"/>")]
    [InlineData("<svg><use href=\"#\"/><use href=\"#missing\"/><image/></svg>")]
    [InlineData("<svg xmlns=\"\" \u00e9=\"1\"><\u00e9l/></svg>")]
    public async Task FIL_U_006_Odd_files_end_as_a_file_or_a_refusal(string svg)
    {
        using var h = new FilesHarness(max: 1_000_000);

        var result = await h.Store.PutAsync(NewPng("a.svg") with { ContentType = "image/svg+xml" }, new MemoryStream(Encoding.UTF8.GetBytes(svg)), Ct);

        if (!result.IsSuccess)
        {
            result.Error.Code.Value.ShouldBe(FileErrors.ContentInvalid);
        }
    }

    [Theory]
    [InlineData("<< /S /Rendition /OP 0 /JS (app.alert(1)) >>")]
    [InlineData("<< /Subtype /U3D /OnInstantiate 3 0 R >>")]
    [InlineData("<< /S /RichMediaExecute >>")]
    public async Task FIL_U_007_Other_ways_to_a_script_are_refused(string dictionary)
    {
        (await RefusedAsync(Pdf(dictionary), "application/pdf")).ShouldBe("javascript");
    }

    [Fact]
    public async Task FIL_U_007_Image_data_that_happens_to_spell_JS_is_accepted()
    {
        var random = new byte[4 * 1024 * 1024];
        new Random(12).NextBytes(random);
        for (var i = 1000; i < random.Length - 4; i += 100_000)
        {
            "/JS "u8.CopyTo(random.AsSpan(i));
        }

        var image = (byte[])[.. Encoding.Latin1.GetBytes($"<< /Subtype /Image /Filter /DCTDecode /Length {random.Length} >>\nstream\n"), .. random, .. "\nendstream"u8];
        var compressed = Stream(Encoding.Latin1.GetString(random), flate: true, type: "/Subtype /Image");
        using var h = new FilesHarness(max: 20_000_000);
        h.Disk.Free = 100_000_000;

        await h.PutAsync(Pdf("<< >>", image), PdfFile());
        await h.PutAsync(Pdf("<< >>", compressed), PdfFile());
    }

    [Fact]
    public async Task FIL_U_007_A_plain_pdf_is_kept()
    {
        var info = await _h.PutAsync(Pdf("<< /Type /Catalog /Pages 2 0 R >>", Stream("BT (hello) Tj ET", flate: true)), PdfFile());

        info.ContentType.ShouldBe("application/pdf");
    }

    [Theory]
    [InlineData("<< /OpenAction << /S /JavaScript /JS (app.alert(1)) >> >>", "javascript")]
    [InlineData("<< /S /J#61vaScript >>", "javascript")]
    [InlineData("<< /AA << /O << /S /Launch /F (cmd.exe) >> >> >>", "launch")]
    [InlineData("<< /AcroForm << /XFA 3 0 R >> >>", "xfa")]
    public async Task FIL_U_007_Scripts_and_launch_actions_are_refused(string dictionary, string check)
    {
        (await RefusedAsync(Pdf(dictionary), "application/pdf")).ShouldBe(check);
    }

    [Fact]
    public async Task FIL_U_007_Scripts_inside_compressed_streams_are_found_even_behind_a_comment()
    {
        var hidden = Stream("<< /S /JavaScript /JS (x) >>", flate: true, type: "/Type /ObjStm");

        (await RefusedAsync(Pdf("<< >>", hidden), "application/pdf")).ShouldBe("javascript");
        (await RefusedAsync(Pdf("<< >>", Replace(hidden, ">>\nstream", ">> % endobj\nstream")), "application/pdf")).ShouldBe("javascript");
    }

    [Theory]
    [InlineData("/Filter /LZWDecode", "filter")]
    [InlineData("/Filter [/ASCII85Decode /FlateDecode]", "filter")]
    [InlineData("/Filter 9 0 R", "filter")]
    [InlineData("/Filter /FlateDecode /Filter /DCTDecode /Subtype /Image", "filter")]
    [InlineData("/Filter [/FlateDecode /FlateDecode]", "filter")]
    [InlineData("/Type /ObjStm /Filter /FlateDecode /DecodeParms << /Predictor 12 >>", "filter")]
    [InlineData("/Type /ObjStm /Filter /FlateDecode /DecodeParms << /Predictor 12 >> >> % obj >>", "filter")]
    public async Task FIL_U_007_A_stream_that_cannot_be_read_is_refused(string entries, string check)
    {
        var pdf = Pdf("<< >>", Encoding.Latin1.GetBytes($"<< {entries} /Length 3 >>\nstream\nabc\nendstream"));

        (await RefusedAsync(pdf, "application/pdf")).ShouldBe(check);
    }

    [Fact]
    public async Task FIL_U_007_Images_and_predictors_of_ordinary_files_are_kept()
    {
        var jpeg = Encoding.Latin1.GetBytes("<< /Subtype /Image /Filter /DCTDecode /Length 3 >>\nstream\nabc\nendstream");

        await _h.PutAsync(Pdf("<< /Title (a \\) b \\( stream) /ID [<00> <ff>] >>", jpeg), PdfFile());
        await _h.PutAsync(Pdf("<< >>", Stream("abc", flate: true, type: "/Type /XRef /DecodeParms << /Predictor 12 >>")), PdfFile());
    }

    [Fact]
    public async Task FIL_U_007_Encryption_a_broken_structure_and_a_bomb_are_refused()
    {
        (await RefusedAsync(Pdf("<< >>", trailer: "/Encrypt 4 0 R"), "application/pdf")).ShouldBe("encrypted");
        (await RefusedAsync(Encoding.Latin1.GetBytes("%PDF-1.7\nnothing"), "application/pdf")).ShouldBe("structure");
        var bomb = Stream(new string(' ', 40 * 1024 * 1024), flate: true);
        (await RefusedAsync(Pdf("<< >>", bomb), "application/pdf", max: 10_000_000)).ShouldBe("inflate_limit");
    }

    [Fact]
    public async Task FIL_U_007_A_pdf_that_Watchpoint_wrote_is_not_checked()
    {
        var file = PdfFile() with { Generated = true, CreatedBy = null, CreatedByModule = "RPT" };

        await _h.PutAsync(Pdf("<< /S /JavaScript >>"), file);
    }

    [Theory]
    [InlineData("a\u202Egnp.exe")]
    [InlineData("a\u2066.png")]
    [InlineData("\u202Aa.png")]
    public async Task FIL_U_006_A_name_with_direction_overrides_is_refused(string name)
    {
        var result = await _h.Store.PutAsync(NewPng(name), new MemoryStream(RealPng(1, 1)), Ct);

        result.Error.Code.Value.ShouldBe("common.value.invalid_format");
        (await _h.PutAsync(RealPng(1, 1), NewPng("مخطط الطابق.png"))).Name.ShouldBe("مخطط الطابق.png");
    }

    [Fact]
    public async Task FIL_U_008_An_infected_upload_is_refused_recorded_as_quarantined_and_audited()
    {
        _h.Scanner.Result = new ScanResult(ScanVerdict.Infected, "Eicar-Test-Signature");
        var bytes = RealPng(1, 1);

        var result = await _h.Store.PutAsync(NewPng(), new MemoryStream(bytes), Ct);

        result.Error.Code.Value.ShouldBe(FileErrors.Infected);
        File.Exists(_h.BlobPath(Hash(bytes))).ShouldBeFalse();
        _h.TempFiles().ShouldBeEmpty();
        var record = _h.Audit.Records.ShouldHaveSingleItem();
        record.Action.Value.ShouldBe("files.quarantined");
        var id = Kernel.Ids.FileId.From(record.Objects.ShouldHaveSingleItem().Id!.Value);
        (await _h.Store.GetInfoAsync(id, Ct)).Value.State.ShouldBe(FileState.Quarantined);
        (await _h.Store.OpenAsync(id, null, Ct)).Error.Code.Value.ShouldBe(FileErrors.FileNotFound);
        (await _h.Store.CopyAsync(id, Plan, null, Ct)).Error.Code.Value.ShouldBe(FileErrors.FileNotFound);
        (await _h.Store.AddAsync(new FileRef(id, "a", "b", Guid.CreateVersion7()), Ct)).Error.Code.Value.ShouldBe(FileErrors.FileNotFound);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public async Task FIL_U_008_A_failing_scanner_refuses_uploads_unless_told_or_generated(bool acceptOnError, bool generated, bool stored)
    {
        _h.Scanner.Result = new ScanResult(ScanVerdict.Error, "down");
        var store = _h.Create(_h.Node, acceptOnScanError: acceptOnError);

        var result = await store.PutAsync(NewPng() with { Generated = generated }, new MemoryStream(RealPng(1, 1)), Ct);

        result.IsSuccess.ShouldBe(stored);
        if (!stored)
        {
            result.Error.Code.Value.ShouldBe(FileErrors.ScannerUnavailable);
        }
    }

    [Theory]
    [InlineData("stream: OK\0", ScanVerdict.Clean, null)]
    [InlineData("stream: Win.Test.EICAR_HDB-1 FOUND\0", ScanVerdict.Infected, "Win.Test.EICAR_HDB-1")]
    [InlineData("INSTREAM size limit exceeded. ERROR\0", ScanVerdict.Error, "INSTREAM size limit exceeded. ERROR")]
    [InlineData("", ScanVerdict.Error, "no answer")]
    public async Task FIL_U_008_Clamd_is_sent_the_bytes_and_its_answer_read(string answer, ScanVerdict verdict, string? detail)
    {
        var content = new byte[200_000];
        Random.Shared.NextBytes(content);
        using var server = new FakeClamd(answer);

        var result = await new ClamdScanner("127.0.0.1", server.Port, TimeSpan.FromSeconds(30)).ScanAsync(new MemoryStream(content), Ct);

        result.ShouldBe(new ScanResult(verdict, detail));
        (await server.Received).ShouldBe(content);
    }

    private static NewFile PdfFile() => NewPng("a.pdf") with { ContentType = "application/pdf" };

    private static async Task<string> RefusedAsync(byte[] bytes, string type, long? max = null)
    {
        using var h = new FilesHarness(max: max ?? 1_000_000_000);
        var result = await h.Store.PutAsync(NewPng() with { ContentType = type }, new MemoryStream(bytes), Ct);
        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.Value.ShouldBe(FileErrors.ContentInvalid);
        h.TempFiles().ShouldBeEmpty();
        return (string)result.Error.Args["check"]!;
    }

    private static async Task<string> SanitiseAsync(string svg)
    {
        using var h = new FilesHarness(max: 1_000_000);
        var info = await h.PutAsync(Encoding.UTF8.GetBytes(svg), NewPng("a.svg") with { ContentType = "image/svg+xml" });
        info.Metadata["sanitised"].ShouldBe("true");
        var text = await File.ReadAllTextAsync(h.BlobPath(info.Sha256), Ct);
        info.Size.ShouldBe(Encoding.UTF8.GetByteCount(text));
        return text;
    }

    private static byte[] Stream(string content, bool flate, string type = "")
    {
        var data = Encoding.Latin1.GetBytes(content);
        if (flate)
        {
            var compressed = new MemoryStream();
            using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
            {
                zlib.Write(data);
            }

            data = compressed.ToArray();
        }

        return [.. Encoding.Latin1.GetBytes($"<< {type} {(flate ? "/Filter /FlateDecode" : "")} /Length {data.Length} >>\nstream\n"), .. data, .. "\nendstream"u8];
    }

    private static byte[] Replace(byte[] bytes, string find, string with) =>
        Encoding.Latin1.GetBytes(Encoding.Latin1.GetString(bytes).Replace(find, with, StringComparison.Ordinal));

    private static byte[] Pdf(string dictionary, byte[]? second = null, string trailer = "")
    {
        var pdf = new MemoryStream();
        pdf.Write(Encoding.Latin1.GetBytes($"%PDF-1.7\n1 0 obj\n{dictionary}\nendobj\n"));
        if (second is not null)
        {
            pdf.Write("2 0 obj\n"u8);
            pdf.Write(second);
            pdf.Write("\nendobj\n"u8);
        }

        var xref = pdf.Length;
        pdf.Write(Encoding.Latin1.GetBytes($"xref\n0 1\n0000000000 65535 f \ntrailer\n<< /Root 1 0 R {trailer} >>\nstartxref\n{xref}\n%%EOF\n"));
        return pdf.ToArray();
    }

    private sealed class FakeClamd : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        public FakeClamd(string answer)
        {
            _listener.Start();
            Received = ServeAsync(answer);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public Task<byte[]> Received { get; }

        public void Dispose() => _listener.Stop();

        private async Task<byte[]> ServeAsync(string answer)
        {
            using var client = await _listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var command = new byte[10];
            await stream.ReadExactlyAsync(command);
            Encoding.ASCII.GetString(command).ShouldBe("zINSTREAM\0");
            var content = new MemoryStream();
            var length = new byte[4];
            while (true)
            {
                await stream.ReadExactlyAsync(length);
                var size = BinaryPrimitives.ReadInt32BigEndian(length);
                if (size == 0)
                {
                    break;
                }

                var chunk = new byte[size];
                await stream.ReadExactlyAsync(chunk);
                content.Write(chunk);
            }

            await stream.WriteAsync(Encoding.ASCII.GetBytes(answer));
            return content.ToArray();
        }
    }
}
