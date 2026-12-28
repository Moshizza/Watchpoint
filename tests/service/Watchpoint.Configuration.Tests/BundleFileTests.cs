using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.ImportExport;
using Watchpoint.Files.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Xunit;
using static Watchpoint.Configuration.Tests.ConfigHarness;

namespace Watchpoint.Configuration.Tests;

/// <summary>Bundles that carry the files their documents use (spec CFG §10.1).</summary>
[Trait("layer", "U")]
[Trait("spec", "CFG")]
public sealed class BundleFileTests
{
    private const string Plan = "test.plan";
    private static readonly byte[] _floor = "a floor"u8.ToArray();
    private static readonly byte[] _photo = "a photo"u8.ToArray();
    private static readonly User _alice = new(Alice);

    private readonly PlanType _plans = new();
    private readonly PlanType _targetPlans = new();
    private readonly ConfigHarness _source;
    private readonly ConfigHarness _target;

    public BundleFileTests()
    {
        _source = new ConfigHarness(extra: _plans);
        _target = new ConfigHarness(extra: _targetPlans);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CFG_U_145_An_export_holds_each_file_once_and_stays_as_it_was_without_files()
    {
        var floor = _source.Files.Add(_floor);
        var photo = _source.Files.Add(_photo, name: "photo.svg", type: "image/svg+xml");
        var gone = Guid.CreateVersion7();
        _plans.Put(1, "Ground", floor, photo);
        _plans.Put(2, "First", floor, gone);
        _plans.Put(3, "Empty");

        var bundle = await ExportAsync();

        bundle.Files.Select(f => (f.Id, f.Name, f.Missing)).ShouldBe([(floor, "floor.png", false), (photo, "photo.svg", false), (gone, "", true)], ignoreOrder: true);
        var zip = await ZipAsync(bundle);
        using (var archive = new ZipArchive(new MemoryStream(zip)))
        {
            archive.Entries.Select(e => e.FullName).ShouldBe(["bundle.json", $"files/{floor}", $"files/{photo}"], ignoreOrder: true);
        }

        await using (var package = (await BundlePackage.OpenAsync(new MemoryStream(zip), Ct)).ShouldBeSuccess())
        {
            package.Bundle.Files.ShouldBe(bundle.Files);
            package.Bundle.Objects.Select(o => o.Id).ShouldBe(bundle.Objects.Select(o => o.Id));
        }

        // Without a file, or with nothing but files that are gone, the JSON of version 1 that every node reads.
        foreach (var plan in (long[])[3, 2])
        {
            _source.Files.Stored.Clear();
            var plain = (await _source.ImportExport.ExportAsync(new ExportRequest(Objects: [Ref(Plan, plan)]), Alice, Ct)).ShouldBeSuccess();
            plain.Files.ShouldBeEmpty();
            var json = JsonDocument.Parse(ConfigBundleJson.Write(plain)).RootElement;
            json.GetProperty("version").GetInt32().ShouldBe(1);
            json.TryGetProperty("files", out _).ShouldBeFalse();
            (await _target.ImportExport.ImportAsync(ConfigBundleJson.Parse(json).ShouldBeSuccess(), new ImportRequest(ImportMode.OtherSite), Alice, Ct)).ShouldBeSuccess().Draft.ShouldNotBeNull();
        }
    }

    [Fact]
    public async Task CFG_U_146_Files_are_stored_once_and_every_document_gets_their_new_ids()
    {
        var floor = _source.Files.Add(_floor);
        var copy = _source.Files.Add(_floor, name: "copy.png");
        var photo = _source.Files.Add(_photo);
        var gone = Guid.CreateVersion7();
        _plans.Put(1, "Ground", floor, photo);
        _plans.Put(2, "First", copy, gone);
        var zip = await ZipAsync(await ExportAsync());

        var report = (await ImportAsync(zip)).ShouldBeSuccess();

        report.Files.ShouldBe(2);
        report.Creates.ShouldBe(2);
        var stored = Imported();
        stored.Select(f => f.Content).ShouldBe([_floor, _photo], ignoreOrder: true);
        stored.ShouldAllBe(f => f.Info.CreatedBy == Alice);
        var here = stored.ToDictionary(f => Encoding.UTF8.GetString(f.Content), f => f.Info.Id.Value);
        var uses = await FilesOfAsync(report);
        uses["Ground"].ShouldBe([here["a floor"], here["a photo"]]);
        uses["First"].ShouldBe([here["a floor"], gone]);
        here.Values.ShouldNotContain(floor);

        // The same bundle again: the files are there, for this user.
        var again = (await ImportAsync(zip)).ShouldBeSuccess();
        again.Files.ShouldBe(0);
        Imported().Count.ShouldBe(2);
        (await FilesOfAsync(again))["Ground"].ShouldBe([here["a floor"], here["a photo"]]);
        _target.Files.Held.Distinct().ShouldBe(here.Values, ignoreOrder: true);
        _target.Files.References[again.Draft!.Value.Value].Select(r => r.File.Value).ShouldBe(here.Values, ignoreOrder: true);
        _target.Audit.ImportedFiles.ShouldBe([new ImportedFiles(2, 0), new ImportedFiles(0, 2)]);
    }

    [Fact]
    public async Task CFG_U_146_A_drawing_that_is_cleaned_is_found_again_by_what_it_became()
    {
        var drawing = _source.Files.Add("<svg><script/></svg>"u8.ToArray(), name: "a.svg", type: "image/svg+xml");
        var alike = _source.Files.Add("<svg></svg>"u8.ToArray(), name: "b.svg", type: "image/svg+xml");
        _plans.Put(1, "Ground", drawing, alike);
        var zip = await ZipAsync(await ExportAsync());

        (await ImportAsync(zip, dryRun: true)).ShouldBeSuccess().Files.ShouldBe(1);
        var report = (await ImportAsync(zip)).ShouldBeSuccess();
        report.Files.ShouldBe(1);
        var stored = Imported().ShouldHaveSingleItem();
        stored.Content.ShouldBe("<svg></svg>"u8.ToArray());
        (await FilesOfAsync(report))["Ground"].ShouldBe([stored.Info.Id.Value, stored.Info.Id.Value]);

        (await ImportAsync(zip)).ShouldBeSuccess().Files.ShouldBe(0);
        Imported().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task CFG_U_155_A_file_that_goes_before_the_draft_is_written_stops_the_import()
    {
        _plans.Put(1, "Ground", _source.Files.Add(_floor));
        var zip = await ZipAsync(await ExportAsync());
        var here = _target.Files.Add(_floor, by: Alice);
        _target.Files.CollectHeld = true;

        (await ImportAsync(zip)).ShouldFailWith(ConfigurationErrors.ImportFileGone).Args["file"].ShouldBe(here.ToString());
        (await _target.Drafts.ListAsync(Alice, true, Ct)).ShouldBeEmpty();
        _target.Audit.Others.ShouldBeEmpty();

        // Again, it is stored: there is none any more.
        (await ImportAsync(zip)).ShouldBeSuccess().Files.ShouldBe(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CFG_U_149_What_is_unpacked_is_counted_and_not_what_the_zip_says_of_it(bool document)
    {
        // Much more comes out than the directory, the entry and the list say.
        var floor = _source.Files.Add(_floor);
        _plans.Put(1, "Ground", floor);
        var bundle = await ExportAsync();
        var json = ConfigBundleJson.Write(bundle);
        var zip = document
            ? Lying([("bundle.json", [.. json, .. new byte[100_000]]), ("files/" + floor, _floor)], "bundle.json", json.Length)
            : Lying([("bundle.json", json), ("files/" + floor, [.. _floor, .. new byte[100_000]])], "files/" + floor, _floor.Length);

        // The reader stops at the size of the directory, which must be that of the list: only bytes with the listed hash are used.
        (await ImportAsync(zip)).ShouldBeSuccess();
        Imported().ShouldHaveSingleItem().Content.ShouldBe(_floor);

        // And whatever a reader gives, nothing past the listed size is taken.

        await using var counted = new CountedStream(new MemoryStream(new byte[10]), 9);
        await Should.ThrowAsync<InvalidDataException>(() => counted.CopyToAsync(Stream.Null, Ct));
    }

    [Fact]
    public async Task CFG_U_147_A_preview_checks_the_files_and_stores_nothing()
    {
        _plans.Put(1, "Ground", _source.Files.Add(_floor), _source.Files.Add(_photo));
        var zip = await ZipAsync(await ExportAsync());

        var report = (await ImportAsync(zip, dryRun: true)).ShouldBeSuccess();

        (report.Files, report.Creates, report.Draft).ShouldBe((2, 1, null));
        Imported().ShouldBeEmpty();
        _target.Files.Checked.ShouldBe(2);
        _target.Files.Held.ShouldBeEmpty();

        _plans.Put(1, "Ground", _source.Files.Add(Encoding.UTF8.GetBytes("bad:" + FileErrors.Infected)));
        (await ImportAsync(await ZipAsync(await ExportAsync()), dryRun: true)).ShouldFailWith(ConfigurationErrors.ImportFileRefused);
    }

    [Theory]
    [InlineData("changed", ConfigurationErrors.ImportFileChanged, null)]
    [InlineData("longer", ConfigurationErrors.ImportFileChanged, null)]
    [InlineData("damaged", ConfigurationErrors.ImportFileChanged, null)]
    [InlineData("left out", ConfigurationErrors.ImportFileMissing, null)]
    [InlineData("not listed", ConfigurationErrors.ImportFileMissing, null)]
    [InlineData("other category", ConfigurationErrors.ImportFileRefused, "category")]
    [InlineData(FileErrors.TypeMismatch, ConfigurationErrors.ImportFileRefused, "type")]
    [InlineData(FileErrors.ContentInvalid, ConfigurationErrors.ImportFileRefused, "content")]
    [InlineData(FileErrors.SizeTooLarge, ConfigurationErrors.ImportFileRefused, "size")]
    [InlineData("common.value.invalid_format", ConfigurationErrors.ImportFileRefused, "name")]
    public async Task CFG_U_148_A_changed_missing_or_refused_file_is_named_with_its_document(string what, string code, string? reason)
    {
        var content = what.Contains('.', StringComparison.Ordinal) ? Encoding.UTF8.GetBytes("bad:" + what) : _floor;
        var floor = _source.Files.Add(content);
        _plans.Put(1, "Ground", floor);
        var bundle = await ExportAsync();
        var file = bundle.Files.Single();
        var zip = what switch
        {
            "changed" => Zip(bundle, ("files/" + floor, "b floor"u8.ToArray())),
            "longer" => Zip(bundle, ("files/" + floor, "a floor more"u8.ToArray())),
            "damaged" => Damaged(bundle, floor),
            "left out" => Zip(bundle),
            "not listed" => Zip(bundle with { Files = [file with { Id = Guid.CreateVersion7(), Missing = true }] }),
            "other category" => Zip(bundle with { Files = [file with { Category = "synoptic.symbol" }] }, ("files/" + floor, content)),
            _ => Zip(bundle, ("files/" + floor, content)),
        };

        foreach (var dryRun in (bool[])[true, false])
        {
            var error = (await ImportAsync(zip, dryRun)).ShouldFailWith(code);
            error.Args["document"].ShouldBe("Ground");
            error.Args["file"].ShouldBe(what == "not listed" || reason == "name" ? floor.ToString() : "floor.png");
            error.Args.GetValueOrDefault("reason").ShouldBe(reason);
        }

        // A file this site has already is not taken for the damaged one of the bundle.
        _target.Files.Add(_floor, by: Alice);
        (await ImportAsync(zip)).ShouldFailWith(code);
        (await _target.Drafts.ListAsync(Alice, true, Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task CFG_U_148_What_the_document_cannot_help_is_told_as_it_is()
    {
        _plans.Put(1, "Ground", _source.Files.Add(Encoding.UTF8.GetBytes("bad:" + FileErrors.DiskFull)));

        (await ImportAsync(await ZipAsync(await ExportAsync()))).ShouldFailWith(FileErrors.DiskFull).Kind.ShouldBe(ErrorKind.Unavailable);
    }

    [Theory]
    [InlineData("no zip", "zip")]
    [InlineData("empty", "zip")]
    [InlineData("something after the end", "zip")]
    [InlineData("a directory that is longer than it says", "zip")]
    [InlineData("no document", "zip")]
    [InlineData("an entry that is not listed", "entries")]
    [InlineData("a path", "entries")]
    [InlineData("an entry twice", "entries")]
    [InlineData("a list without a hash", "files")]
    [InlineData("a file with the id of a document", "files")]
    [InlineData("a file listed twice", "files")]
    [InlineData("version 3", "version")]
    public async Task CFG_U_149_A_package_that_is_not_what_an_export_writes_is_refused(string what, string reason)
    {
        var floor = _source.Files.Add(_floor);
        _plans.Put(1, "Ground", floor);
        var bundle = await ExportAsync();
        var file = bundle.Files.Single();
        var entry = ("files/" + floor, _floor);
        var good = Zip(bundle, entry);
        var zip = what switch
        {
            "no zip" => ConfigBundleJson.Write(bundle),
            "empty" => [],
            "something after the end" => [.. good, 0],
            "a directory that is longer than it says" => Edited(good, good.Length - 10, b => (byte)(b - 1)),
            "no document" => Zip(null, entry),
            "an entry that is not listed" => Zip(bundle, entry, ("files/" + Guid.CreateVersion7(), _photo)),
            "a path" => Zip(bundle, entry, ("../../etc/passwd", _photo)),
            "an entry twice" => Zip(bundle, entry, entry),
            "a list without a hash" => Zip(bundle with { Files = [file with { Sha256 = "none" }] }, entry),
            "a file with the id of a document" => Zip(bundle with { Files = [file with { Id = Id(1) }] }, entry),
            "a file listed twice" => Zip(bundle with { Files = [file, file] }, entry),
            _ => Zip(JsonNode.Parse(ConfigBundleJson.Write(bundle))!.AsObject(), entry, json => json["version"] = 3),
        };

        (await ImportAsync(zip)).ShouldFailWith(ConfigurationErrors.ImportInvalidBundle).Args["reason"].ShouldBe(reason);
        Imported().ShouldBeEmpty();
    }

    [Fact]
    public async Task CFG_U_149_The_limits_hold_before_anything_is_read()
    {
        var one = new BundleFile(Guid.CreateVersion7(), "f", "image/png", "synoptic.plan", 1, new string('0', 64));
        var bundle = new ConfigBundle(default, new BundleSite(Guid.Empty, ""), []);

        // More entries than a bundle may have, sizes that no disk has, and a document larger than its limit (which packs small).
        var many = Enumerable.Range(0, BundlePackage.MaxFiles + 1).Select(_ => ("files/" + Guid.CreateVersion7(), Array.Empty<byte>())).ToArray();
        foreach (var zip in (byte[][])[Zip(bundle, many), Zip(bundle with { Files = [one with { Size = long.MaxValue }, one with { Id = Guid.CreateVersion7(), Size = long.MaxValue }] }),
            Zip(null, ("bundle.json", new byte[BundlePackage.MaxJsonBytes + 1]))])
        {
            var error = (await ImportAsync(zip)).ShouldFailWith(ConfigurationErrors.BundleTooLarge);
            error.Args["maxFiles"].ShouldBe(1000);
            error.Args["maxMegabytes"].ShouldBe(2048L);
        }

        (await BundlePackage.OpenAsync(new Huge(), Ct)).ShouldFailWith(ConfigurationErrors.BundleTooLarge);

        // The list in a JSON body has no files beside it.
        (await _target.ImportExport.ImportAsync(bundle with { Files = [one] }, new ImportRequest(ImportMode.SameSite), Alice, Ct))
            .ShouldFailWith(ConfigurationErrors.ImportInvalidBundle).Args["reason"].ShouldBe("files");
    }

    [Fact]
    public async Task CFG_U_150_Files_go_with_the_right_to_see_their_document_and_come_with_the_right_to_store_them()
    {
        var floor = _source.Files.Add(_floor);
        _plans.Put(1, "Ground", floor);
        _plans.Put(2, "Vault", _source.Files.Add(_photo));
        _source.Authorizer.DeniedObjects.Add(("config.test.view", Ref(Plan, 2)));

        var bundle = await ExportAsync();
        bundle.Files.ShouldHaveSingleItem().Id.ShouldBe(floor);
        var zip = await ZipAsync(bundle);

        _target.Files.Denied.Add("synoptic.plan");
        (await ImportAsync(zip, dryRun: true)).ShouldFailWith("common.forbidden").Args["permission"].ShouldBe("config.test.edit");
        (await ImportAsync(zip)).ShouldFailWith("common.forbidden");
        _target.Files.Denied.Clear();
        _target.Authorizer.Denied.Add((Alice, "config.test.edit"));
        (await ImportAsync(zip)).ShouldFailWith("common.forbidden");
        Imported().ShouldBeEmpty();

        // Somebody else's upload, and a file that is no bundle, look like no file.
        var theirs = _target.Files.Add(zip, BundlePackage.Category, Bob);
        var picture = _target.Files.Add(zip, "synoptic.plan", Alice);
        foreach (var id in (Guid[])[theirs, picture, Guid.CreateVersion7()])
        {
            (await _target.ImportExport.ImportPackageAsync(FileId.From(id), new ImportRequest(ImportMode.OtherSite), _alice, Ct)).ShouldFailWith(FileErrors.FileNotFound);
        }
    }

    [Fact]
    public async Task CFG_U_158_A_file_goes_with_the_category_it_has_when_the_use_takes_it()
    {
        var symbol = _source.Files.Add(_photo, "synoptic.symbol", name: "pump.png");
        var picture = _source.Files.Add(_floor);
        _plans.PutImages(1, "Ground", [symbol, picture]);

        var bundle = await ExportAsync();
        bundle.Files.ToDictionary(f => f.Id, f => (f.Category, f.Missing)).ShouldBe(
            new Dictionary<Guid, (string, bool)> { [symbol] = ("synoptic.symbol", false), [picture] = ("synoptic.plan", false) }, ignoreOrder: true);
        var zip = await ZipAsync(bundle);
        var report = (await ImportAsync(zip)).ShouldBeSuccess();

        report.Files.ShouldBe(2);
        var here = Imported().ToDictionary(f => f.Info.Category.Code, f => f.Info.Id.Value);
        here.Keys.ShouldBe(["synoptic.symbol", "synoptic.plan"], ignoreOrder: true);
        (await _target.Drafts.GetAsync(report.Draft!.Value, Alice, Ct)).ShouldBeSuccess().Entries.ShouldHaveSingleItem().Content!.Value
            .GetProperty("images").EnumerateArray().Select(f => f.GetGuid()).ShouldBe([here["synoptic.symbol"], here["synoptic.plan"]]);
        (await ImportAsync(zip)).ShouldBeSuccess().Files.ShouldBe(0);

        // Whoever may not bring symbols does not bring one as the picture of a plan.
        _target.Files.Denied.Add("synoptic.symbol");
        (await ImportAsync(zip)).ShouldFailWith(Kernel.Results.CommonErrorCodes.Forbidden.Value);
    }

    [Theory]
    [InlineData("video.export", true)]
    [InlineData("synoptic.symbol", false)]
    public async Task CFG_U_158_A_file_of_another_category_neither_leaves_nor_comes(string category, bool image)
    {
        void Use(Guid file) => _plans.PutImages(1, "Ground", image ? [file] : [], image ? [] : [file]);
        var kept = _source.Files.Add(_floor);
        Use(kept);
        var bundle = await ExportAsync();
        var lying = Zip(bundle with { Files = [bundle.Files.Single() with { Category = category }] }, ("files/" + kept, _floor));

        (await ImportAsync(lying)).ShouldFailWith(ConfigurationErrors.ImportFileRefused).Args["reason"].ShouldBe("category");

        // Asked for twice, the first time as what it is not.
        var other = _source.Files.Add(_photo, category);
        Use(other);
        (await ExportAsync()).Files.ShouldBeEmpty();
        if (!image)
        {
            _plans.PutImages(1, "Ground", [other], other);
            (await ExportAsync()).Files.ShouldHaveSingleItem().Missing.ShouldBeFalse();
        }
    }

    [Fact]
    public async Task CFG_U_151_On_the_same_site_the_files_that_are_there_stay_and_a_lost_one_comes_back()
    {
        var floor = _source.Files.Add(_floor, by: Alice);
        _plans.Put(1, "Ground", floor);
        var zip = await ZipAsync(await ExportAsync());

        var same = (await ImportAsync(zip, target: _source, mode: ImportMode.SameSite)).ShouldBeSuccess();
        (same.Unchanged, same.Files).ShouldBe((1, 0));
        _source.Files.Stored.Values.Count(f => f.Info.Category.Code == "synoptic.plan").ShouldBe(1);

        _source.Files.Stored.Remove(floor);
        var restored = (await ImportAsync(zip, target: _source, mode: ImportMode.SameSite)).ShouldBeSuccess();
        (restored.Updates, restored.Files).ShouldBe((1, 1));
        var stored = _source.Files.Stored.Values.Single(f => f.Info.Category.Code == "synoptic.plan").Info.Id.Value;
        (await FilesOfAsync(restored, _source))["Ground"].ShouldBe([stored]);
    }

    [Fact]
    public async Task CFG_U_152_An_export_that_cannot_be_whole_says_so_before_it_begins()
    {
        var floor = _source.Files.Add(_floor);
        _plans.Put(1, "Ground", floor);
        _source.Files.Elsewhere.Add(floor);

        var error = (await _source.ImportExport.ExportAsync(new ExportRequest([Plan]), Alice, Ct)).ShouldFailWith(ConfigurationErrors.ExportFileUnavailable);
        (error.Args["document"], error.Args["file"]).ShouldBe(("Ground", "floor.png"));

        _source.Files.Elsewhere.Clear();
        _plans.Put(1, "Ground", [.. Enumerable.Range(0, BundlePackage.MaxFiles + 1).Select(_ => _source.Files.Add([]))]);
        (await _source.ImportExport.ExportAsync(new ExportRequest([Plan]), Alice, Ct)).ShouldFailWith(ConfigurationErrors.BundleTooLarge);
        _source.Audit.Others.ShouldBeEmpty();
    }

    [Fact]
    public async Task CFG_U_153_Over_http_a_bundle_with_files_is_a_zip_and_an_uploaded_one_is_imported()
    {
        await using var h = await ApiHarness.StartAsync(null, _plans);
        var floor = h.Config.Files.Add(_floor);
        _plans.Put(1, "Ground", floor);
        var client = h.Client();

        var exported = await ApiHarness.SendAsync(client, HttpMethod.Post, "/api/v1/config/export", null, new { types = new[] { Plan } });

        exported.EnsureSuccessStatusCode();
        exported.Content.Headers.ContentType!.MediaType.ShouldBe("application/zip");
        exported.Content.Headers.ContentDisposition!.FileName.ShouldBe("watchpoint-config.zip");
        var upload = h.Config.Files.Add(await exported.Content.ReadAsByteArrayAsync(Ct), BundlePackage.Category, Alice);
        var report = await ApiHarness.ReadAsync(await ApiHarness.SendAsync(client, HttpMethod.Post, "/api/v1/config/import", null, new { file = upload, mode = "otherSite" }));
        report.GetProperty("files").GetInt32().ShouldBe(1);
        report.GetProperty("draft").ValueKind.ShouldBe(JsonValueKind.String);

        var none = await ApiHarness.SendAsync(client, HttpMethod.Post, "/api/v1/config/import", null, new { mode = "otherSite" });
        (await ApiHarness.CodeAsync(none)).ShouldBe(ConfigurationErrors.ImportInvalidBundle);
    }

    [Fact]
    public async Task CFG_U_154_Who_edits_some_configuration_sends_bundles_and_only_the_sender_sees_them()
    {
        var policy = new BundleUploadPolicy(_target.Types);
        var editor = new User(Bob, "config.registry.edit");
        var file = _target.Files.Stored[_target.Files.Add(_floor, BundlePackage.Category, Bob)].Info;

        (await policy.CanUploadAsync(null, editor, Ct)).ShouldBeTrue();
        (await policy.CanUploadAsync(null, _alice, Ct)).ShouldBeFalse();
        (await policy.CanReadAsync(file, [], editor, Ct)).ShouldBeTrue();
        (await policy.CanReadAsync(file, [], _alice, Ct)).ShouldBeFalse();
        (await policy.CanDeleteAsync(file, [], _alice, Ct)).ShouldBeFalse();
    }

    private async Task<ConfigBundle> ExportAsync() => (await _source.ImportExport.ExportAsync(new ExportRequest([Plan]), Alice, Ct)).ShouldBeSuccess();

    private async Task<byte[]> ZipAsync(ConfigBundle bundle)
    {
        using var target = new MemoryStream();
        await _source.ImportExport.WritePackageAsync(bundle, target, Ct);
        return target.ToArray();
    }

    /// <summary>A ZIP as somebody else would make it.</summary>
    private static byte[] Zip(ConfigBundle? bundle, params (string Name, byte[] Content)[] entries) =>
        ZipOf([.. bundle is null ? [] : new[] { ("bundle.json", ConfigBundleJson.Write(bundle)) }, .. entries]);

    private static byte[] Zip(JsonObject bundle, (string Name, byte[] Content) entry, Action<JsonObject> change)
    {
        change(bundle);
        return ZipOf([("bundle.json", Encoding.UTF8.GetBytes(bundle.ToJsonString())), entry]);
    }

    private static byte[] ZipOf((string Name, byte[] Content)[] entries)
    {
        using var target = new MemoryStream();
        using (var archive = new ZipArchive(target, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                using var stream = archive.CreateEntry(name).Open();
                stream.Write(content);
            }
        }

        return target.ToArray();
    }

    /// <summary>A ZIP whose directory gives an entry another unpacked size than it has.</summary>
    private static byte[] Lying((string Name, byte[] Content)[] entries, string name, int size)
    {
        var zip = ZipOf(entries);

        // The last place with the name is the directory; the unpacked size is 22 bytes before it (24 of 46).
        var at = zip.AsSpan().LastIndexOf(Encoding.UTF8.GetBytes(name)) - 22;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(zip.AsSpan(at), size);
        return zip;
    }

    /// <summary>The compressed data of the file is broken; its size stays.</summary>
    private static byte[] Damaged(ConfigBundle bundle, Guid file)
    {
        var zip = Zip(bundle, ("files/" + file, _floor));
        var name = Encoding.UTF8.GetBytes("files/" + file);
        return Edited(zip, zip.AsSpan().IndexOf(name) + name.Length, _ => 0xFF);
    }

    private static byte[] Edited(byte[] zip, int at, Func<byte, byte> change)
    {
        zip[at] = change(zip[at]);
        return zip;
    }

    private Task<Result<ImportReport>> ImportAsync(byte[] zip, bool dryRun = false, ConfigHarness? target = null, ImportMode mode = ImportMode.OtherSite)
    {
        var h = target ?? _target;
        return h.ImportExport.ImportPackageAsync(FileId.From(h.Files.Add(zip, BundlePackage.Category, Alice, "bundle.zip")), new ImportRequest(mode, dryRun), _alice, Ct);
    }

    private List<(Files.Contracts.FileInfo Info, byte[] Content)> Imported() => [.. _target.Files.Stored.Values.Where(f => f.Info.Category.Code != BundlePackage.Category)];

    private async Task<Dictionary<string, Guid[]>> FilesOfAsync(ImportReport report, ConfigHarness? target = null) =>
        (await (target ?? _target).Drafts.GetAsync(report.Draft!.Value, Alice, Ct)).ShouldBeSuccess().Entries
            .ToDictionary(e => e.Content!.Value.GetProperty("name").GetString()!, e => e.Content!.Value.GetProperty("files").EnumerateArray().Select(f => f.GetGuid()).ToArray());

    /// <summary>A stream that is over the limit and has nothing in it.</summary>
    private sealed class Huge : MemoryStream
    {
        public override long Length => BundlePackage.MaxBytes + 1;
    }

    /// <summary>A plan that uses the files of <c>files</c>.</summary>
    private sealed class PlanType : IConfigurableObjectType
    {
        private readonly Dictionary<Guid, ConfigDocument> _live = [];

        public string Type => Plan;

        public string Module => "Test";

        public bool SupportsSoftLock => false;

        public bool Tabular => false;

        public JsonElement? Schema => null;

        public void Put(long n, string name, params Guid[] files) =>
            _live[Id(n)] = new ConfigDocument(Ref(Plan, n), 1, JsonSerializer.SerializeToElement(new { name, files }));

        /// <summary>A plan whose <c>images</c> may be pictures of a plan or symbols.</summary>
        public void PutImages(long n, string name, Guid[] images, params Guid[] files) =>
            _live[Id(n)] = new ConfigDocument(Ref(Plan, n), 1, JsonSerializer.SerializeToElement(new { name, files, images }));

        public PermissionCode PermissionFor(ConfigAccess access) => PermissionCode.FromTrusted(access == ConfigAccess.View ? "config.test.view" : "config.test.edit");

        public Task<ConfigDocument?> LoadAsync(Guid id, CancellationToken ct) => Task.FromResult(_live.GetValueOrDefault(id));

        public IAsyncEnumerable<ConfigDocument> ListAsync(ConfigListQuery query, CancellationToken ct) => _live.Values.ToAsyncEnumerable();

        public ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct) => ValueTask.FromResult<IReadOnlyList<Problem>>([]);

        public IReadOnlyList<ConfigObjectRef> GetReferences(JsonElement content) => [];

        public IReadOnlyList<ConfigFileUse> GetFiles(JsonElement content) =>
        [
            .. content.GetProperty("files").EnumerateArray().Select(f => new ConfigFileUse(f.GetGuid(), "synoptic.plan")),
            .. content.TryGetProperty("images", out var images) ? images.EnumerateArray().Select(f => new ConfigFileUse(f.GetGuid(), ["synoptic.plan", "synoptic.symbol"], "image")) : [],
        ];
    }

    private sealed class User(UserId id, params string[] permissions) : ICurrentUser
    {
        public bool IsAuthenticated => true;

        public UserId UserId => id;

        public SessionId SessionId { get; } = SessionId.New();

        public ClientKind ClientKind => ClientKind.Desktop;

        public bool IsAdministrator => false;

        public string Language => "en";

        public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) => ValueTask.FromResult(permissions.Contains(permission.Value));

        public ValueTask<IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) => throw new NotSupportedException();
    }
}
