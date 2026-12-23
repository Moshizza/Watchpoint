using System.Collections.Frozen;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Configuration.Adapters;

/// <summary>
/// The object types of the modules that exist (spec CFG §4): schemas and references of their documents. Documents read from an
/// <see cref="IConfigDocumentSource"/>; the alarm (ALM) and rights (RGT) types are described with those modules. Registering them
/// keeps the catalogue order of the spec, which is the order publishing applies them in.
/// </summary>
public static class ModuleObjectTypes
{
    private const string Name = """{"type":"object","required":["default"],"properties":{"default":{"type":"string","minLength":1,"maxLength":200}}}""";
    private const string Uuid = """{"type":"string","format":"uuid"}""";

    private const string Date = """{"type":"string","pattern":"^\\d{4}-\\d{2}-\\d{2}$"}""";
    private const string DayMode = """{"type":"string","enum":["closed","open","custom"]}""";
    private const string Ranges = """{"type":"array","items":{"type":"object","required":["start","end"],"additionalProperties":false,"properties":{"start":{"type":"string","pattern":"^([01]\\d|2[0-3]):[0-5]\\d(:[0-5]\\d)?$"},"end":{"type":"string","pattern":"^(([01]\\d|2[0-3]):[0-5]\\d(:[0-5]\\d)?|24:00)$"}}}}""";

    private static readonly TabularColumn _nameColumn = Column("/name/default", "Name", "Nom", "الاسم");

    private static LocalizedName Header(string en, string fr, string ar) =>
        new(en, new Dictionary<string, string> { ["en"] = en, ["fr"] = fr, ["ar"] = ar }.ToFrozenDictionary(StringComparer.Ordinal));

    private static TabularColumn Column(string field, string en, string fr, string ar, TabularValueKind kind = TabularValueKind.Text) => new(field, Header(en, fr, ar), kind);

    private static string S(string schema) => schema.Replace("@NAME", Name, StringComparison.Ordinal).Replace("@UUID", Uuid, StringComparison.Ordinal)
        .Replace("@DAYS", """{"type":"integer"}""", StringComparison.Ordinal).Replace("@DATE", Date, StringComparison.Ordinal).Replace("@DAYMODE", DayMode, StringComparison.Ordinal).Replace("@RANGES", Ranges, StringComparison.Ordinal);

    /// <summary>The registry types (REG): site, location, tag family, tag, server, device, link, custom field.</summary>
    public static IReadOnlyList<ObjectTypeDefinition> Registry { get; } =
    [
        new("registry.site", "Registry", "config.registry", S("""{"type":"object","required":["name"],"additionalProperties":false,"properties":{"name":@NAME,"timeZone":{"type":"string","minLength":1,"maxLength":64},"address":{"type":"string","maxLength":500}}}"""), []),
        new("registry.location", "Registry", "config.registry", S("""{"type":"object","required":["name"],"additionalProperties":false,"properties":{"name":@NAME,"parentId":@UUID,"kind":{"type":"string","enum":["site","building","floor","zone","room"]},"timeZone":{"type":"string","maxLength":64},"address":{"type":"string","maxLength":500}}}"""), [new("/parentId", "registry.location")])
        {
            Tabular = true,
            Mapping = new([_nameColumn, Column("/parentId", "Parent location", "Emplacement parent", "الموقع الأصل"), Column("/kind", "Kind", "Type", "النوع"),
                Column("/timeZone", "Time zone", "Fuseau horaire", "المنطقة الزمنية")]),
        },
        new("registry.tagFamily", "Registry", "config.registry", S("""{"type":"object","required":["key","name"],"additionalProperties":false,"properties":{"key":{"type":"string","pattern":"^[a-z][a-zA-Z0-9]*$","maxLength":64},"name":@NAME,"exclusive":{"type":"boolean","default":false}}}"""), []) { MatchKey = "/key" },
        new("registry.tag", "Registry", "config.registry", S("""{"type":"object","required":["key","name","familyId"],"additionalProperties":false,"properties":{"key":{"type":"string","pattern":"^[a-z][a-zA-Z0-9]*$","maxLength":64},"name":@NAME,"familyId":@UUID,"color":{"type":"string","pattern":"^#[0-9a-fA-F]{6}$"}}}"""), [new("/familyId", "registry.tagFamily")])
        {
            Tabular = true,
            MatchKey = "/key",
            Mapping = new([Column("/key", "Key", "Clé", "المفتاح"), _nameColumn, Column("/familyId", "Family", "Famille", "العائلة"), Column("/color", "Color", "Couleur", "اللون")]),
        },
        new("registry.server", "Registry", "config.registry", S("""{"type":"object","required":["type","connectionId","locationId"],"additionalProperties":false,"properties":{"type":{"type":"string","minLength":1},"connectionId":@UUID,"locationId":@UUID,"name":@NAME,"tags":{"type":"array","items":@UUID},"enabled":{"type":"boolean","default":true}}}"""),
            [new("/connectionId", "integrations.connection"), new("/locationId", "registry.location"), new("/tags", "registry.tag")]),
        new("registry.device", "Registry", "config.registry", S("""{"type":"object","required":["type","serverId","locationId"],"additionalProperties":false,"properties":{"type":{"type":"string","minLength":1},"serverId":@UUID,"parentId":@UUID,"locationId":@UUID,"name":@NAME,"tags":{"type":"array","items":@UUID},"enabled":{"type":"boolean","default":true},"maintenance":{"type":"boolean","default":false},"attributes":{"type":"object"}}}"""),
            [new("/serverId", "registry.server"), new("/parentId", "registry.device"), new("/locationId", "registry.location"), new("/tags", "registry.tag")])
        {
            Tabular = true,
            Mapping = new([
                _nameColumn, Column("/type", "Device type", "Type d'équipement", "نوع الجهاز"), Column("/serverId", "Server", "Serveur", "الخادم"),
                Column("/locationId", "Location", "Emplacement", "الموقع"), Column("/parentId", "Parent device", "Équipement parent", "الجهاز الأصل"),
                Column("/tags", "Tags", "Étiquettes", "الوسوم", TabularValueKind.List), Column("/enabled", "Enabled", "Activé", "مفعّل", TabularValueKind.Boolean),
                Column("/maintenance", "Maintenance", "Maintenance", "الصيانة", TabularValueKind.Boolean),
            ]),
        },
        new("registry.link", "Registry", "config.registry", S("""{"type":"object","required":["from","to","kind"],"additionalProperties":false,"properties":{"from":@UUID,"to":@UUID,"kind":{"type":"string","enum":["cameraViews","memberOf","controls","powers","partOf"]}}}"""), [new("/from", "registry.device"), new("/to", "registry.device")]),
        new("registry.customField", "Registry", "config.registry", S("""{"type":"object","required":["key","name","target","valueType"],"additionalProperties":false,"properties":{"key":{"type":"string","pattern":"^[a-z][a-zA-Z0-9]*$","maxLength":64},"name":@NAME,"target":{"type":"string","enum":["device","server","location"]},"valueType":{"type":"string","enum":["string","integer","decimal","boolean","enum"]}}}"""), []) { MatchKey = "/key" },
    ];

    /// <summary>The integration runtime types (IRT).</summary>
    public static IReadOnlyList<ObjectTypeDefinition> Integrations { get; } =
    [
        new("integrations.connection", "Integrations", "config.integrations", S("""{"type":"object","required":["name","package"],"additionalProperties":false,"properties":{"name":@NAME,"package":{"type":"string","minLength":1},"serverType":{"type":"string","minLength":1},"locationId":@UUID,"settings":{"type":"object"},"hostMode":{"type":"string","enum":["inProcess","isolated","remote"]},"enabled":{"type":"boolean","default":true},"autoImport":{"type":"boolean"},"describeInterval":{"type":"string"}}}"""), [new("/locationId", "registry.location")]),
    ];

    /// <summary>The scheduling types (SCH).</summary>
    public static IReadOnlyList<ObjectTypeDefinition> Scheduling { get; } =
    [
        new("scheduling.holidaySet", "Scheduling", "config.scheduling", S("""{"type":"object","required":["name"],"additionalProperties":false,"properties":{"name":@NAME,"country":{"type":"string","pattern":"^[A-Z]{2}$"},"days":{"type":"array","items":{"type":"object","required":["date"],"additionalProperties":false,"properties":{"date":@DATE,"name":@NAME,"yearly":{"type":"boolean","default":false}}}}}}"""), []),
        new("scheduling.calendar", "Scheduling", "config.scheduling", S("""{"type":"object","required":["key","name"],"additionalProperties":false,"properties":{"key":{"type":"string","pattern":"^[a-z][a-z0-9-]{1,63}$"},"name":@NAME,"timeZone":{"type":"string","maxLength":64},"weekly":{"type":"object","additionalProperties":false,"properties":{"monday":@RANGES,"tuesday":@RANGES,"wednesday":@RANGES,"thursday":@RANGES,"friday":@RANGES,"saturday":@RANGES,"sunday":@RANGES}},"exceptions":{"type":"array","items":{"type":"object","required":["date","mode"],"additionalProperties":false,"properties":{"date":@DATE,"mode":@DAYMODE,"ranges":@RANGES,"note":{"type":"string","maxLength":500}}}},"holidaySets":{"type":"array","items":{"type":"object","required":["set","mode"],"additionalProperties":false,"properties":{"set":@UUID,"mode":@DAYMODE,"ranges":@RANGES}}},"validFrom":@DATE,"validUntil":@DATE}}"""),
            [new("/holidaySets/*/set", "scheduling.holidaySet")])
        { MatchKey = "/key" },
    ];

    /// <summary>The identity types (IDN).</summary>
    public static IReadOnlyList<ObjectTypeDefinition> Identity { get; } =
    [
        new("identity.user", "Identity", "config.identity", """{"type":"object","required":["username","displayName"],"additionalProperties":false,"properties":{"username":{"type":"string","pattern":"^[a-z0-9._-]{3,64}$"},"displayName":{"type":"string","minLength":1,"maxLength":200},"email":{"type":"string","maxLength":320},"enabled":{"type":"boolean","default":true}}}""", [])
        {
            Tabular = true,
            MatchKey = "/username",
            Mapping = new([Column("/username", "User name", "Nom d'utilisateur", "اسم المستخدم"), Column("/displayName", "Display name", "Nom affiché", "الاسم المعروض"),
                Column("/email", "Email", "E-mail", "البريد الإلكتروني"), Column("/enabled", "Enabled", "Activé", "مفعّل", TabularValueKind.Boolean)]),
        },
    ];

    /// <summary>The history types (HIS): the retention (one document of the site) and the property history policies per device or type.</summary>
    public static IReadOnlyList<ObjectTypeDefinition> History { get; } =
    [
        new("history.settings", "History", "config.history", S("""{"type":"object","required":["retentionDays"],"additionalProperties":false,"properties":{"retentionDays":{"type":"object","required":["events","alarms","commands","propertyChanges","aggregates","personalFields"],"additionalProperties":false,"properties":{"events":@DAYS,"alarms":@DAYS,"commands":@DAYS,"propertyChanges":@DAYS,"aggregates":@DAYS,"personalFields":@DAYS}}}}"""), []),
        new("history.policyOverride", "History", "config.history", S("""{"type":"object","required":["scope","path","mode"],"additionalProperties":false,"properties":{"scope":{"type":"string","enum":["device","type"]},"deviceId":@UUID,"typeId":{"type":"string","minLength":1},"path":{"type":"string","pattern":"^[a-z][a-zA-Z0-9]*\\.[a-z][a-zA-Z0-9]*$"},"mode":{"type":"string","enum":["everyChange","deadband","periodic","none"]},"kind":{"type":"string","enum":["absolute","percent"]},"threshold":{"type":"number","minimum":0},"interval":{"type":"string"}}}"""), [new("/deviceId", "registry.device")]),
    ];

    /// <summary>All the types, in the order publishing applies them (catalogue order: registry first).</summary>
    public static IReadOnlyList<ObjectTypeDefinition> All { get; } = [.. Registry, .. Integrations, .. Scheduling, .. Identity, .. History];

    /// <summary>Describes the object types of the existing modules over a document source.</summary>
    /// <param name="source">The live documents.</param>
    /// <returns>The types.</returns>
    public static IReadOnlyList<IConfigurableObjectType> Create(IConfigDocumentSource source) => [.. All.Select(d => new DocumentObjectType(d, source))];
}
