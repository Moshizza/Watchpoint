using System.Text.Json;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.Versions;
using Watchpoint.Kernel.Testing;
using Xunit;
using static Watchpoint.Configuration.Tests.ConfigHarness;

namespace Watchpoint.Configuration.Tests;

/// <summary>Names of objects where only ids are kept (spec CFG §7.5).</summary>
[Trait("layer", "U")]
[Trait("spec", "CFG")]
public sealed class ObjectNamesTests : IDisposable
{
    private const string LocationType = "registry.location";
    private const string Calendar = "scheduling.calendar";
    private const string User = "identity.user";
    private readonly PublishHarness _h = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ConfigObjectNames Names => new(_h.Config.Types, _h.Config.Authorizer, _h.Store);

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task CFG_U_138_Names_are_given_in_the_language_of_the_reader_the_last_one_of_what_is_deleted_and_none_of_a_deleted_person()
    {
        var (lobby, hours, person) = (Ref(LocationType, 1), Ref(Calendar, 2), Ref(User, 3));
        await PublishAsync(
            (LocationType, 1, EntryOperation.Create, """{"name":{"default":"Lobby","translations":{"fr":"Hall"}}}""", null),
            (Calendar, 2, EntryOperation.Create, """{"key":"office-hours","name":{"default":"Office hours"}}""", null),
            (User, 3, EntryOperation.Create, """{"login":"jdoe","displayName":"J. Doe"}""", null));
        ConfigObjectRef[] all = [lobby, hours, person, lobby, Ref(Calendar, 99), new("cluster.node", Id(4))];

        (await Names.ResolveAsync(Alice, "fr-CA", all, Ct)).ShouldBe(new Dictionary<ConfigObjectRef, ConfigObjectName>
        {
            [lobby] = new("Hall", false),
            [hours] = new("Office hours", false),
            [person] = new("J. Doe", false),
        }, ignoreOrder: true);

        await PublishAsync((LocationType, 1, EntryOperation.Update, """{"name":{"default":"Entrance"}}""", Version(lobby)));
        await PublishAsync(
            (LocationType, 1, EntryOperation.Delete, null, Version(lobby)), (Calendar, 2, EntryOperation.Delete, null, Version(hours)),
            (User, 3, EntryOperation.Delete, null, Version(person)));

        (await Names.ResolveAsync(Alice, "en", all, Ct)).ShouldBe(new Dictionary<ConfigObjectRef, ConfigObjectName>
        {
            [lobby] = new("Entrance", true),
            [hours] = new("Office hours", true),
        }, ignoreOrder: true);
    }

    [Fact]
    public async Task CFG_U_139_A_name_is_only_for_who_may_view_the_object()
    {
        var (lobby, vault, hours) = (Ref(LocationType, 1), Ref(LocationType, 2), Ref(Calendar, 3));
        await PublishAsync(
            (LocationType, 1, EntryOperation.Create, """{"name":{"default":"Lobby"}}""", null),
            (LocationType, 2, EntryOperation.Create, """{"name":{"default":"Vault"}}""", null),
            (Calendar, 3, EntryOperation.Create, """{"key":"office-hours","name":{"default":"Office hours"}}""", null));
        _h.Config.Authorizer.DeniedObjects.Add(("config.registry.view", vault));
        _h.Config.Authorizer.Denied.Add((Bob, "config.calendars.view"));

        (await Names.ResolveAsync(Alice, "en", [lobby, vault, hours], Ct)).Keys.ShouldBe([lobby, hours], ignoreOrder: true);
        (await Names.ResolveAsync(Bob, "en", [lobby, vault, hours], Ct)).Keys.ShouldBe([lobby]);

        // Deleting it opens nothing.
        await PublishAsync((LocationType, 2, EntryOperation.Delete, null, Version(vault)), (Calendar, 3, EntryOperation.Delete, null, Version(hours)));
        (await Names.ResolveAsync(Bob, "en", [lobby, vault, hours], Ct)).Keys.ShouldBe([lobby]);
    }

    [Theory]
    [InlineData("""{"name":{"default":"Lobby","translations":{"fr":"Hall","ar":7}},"key":"lobby"}""", "Hall")]
    [InlineData("""{"name":{"en":"Ground floor","fr":"Rez-de-chaussée"}}""", "Rez-de-chaussée")]
    [InlineData("""{"name":{"ar":"الطابق"}}""", "الطابق")]
    [InlineData("""{"name":{"text":"Lobby"}}""", null)]
    [InlineData("""{"name":"Directory"}""", "Directory")]
    [InlineData("""{"login":"jdoe","displayName":"J. Doe"}""", "J. Doe")]
    [InlineData("""{"name":" ","key":"lobby"}""", "lobby")]
    [InlineData("""{"name":{"default":null}}""", null)]
    [InlineData("""{"from":"a","to":"b"}""", null)]
    [InlineData("""[1]""", null)]
    public void CFG_U_140_The_name_of_a_document_is_its_name_its_display_name_or_its_key(string json, string? expected) =>
        (DocumentName.Of(JsonDocument.Parse(json).RootElement)?.Resolve("fr")).ShouldBe(expected);

    private long? Version(ConfigObjectRef reference) => _h.Source.Documents[reference].Version;

    private async Task PublishAsync(params (string Type, long Id, EntryOperation Operation, string? Json, long? Base)[] entries) =>
        (await _h.PublishAsync(await _h.DraftAsync(entries))).ShouldBeSuccess();
}
