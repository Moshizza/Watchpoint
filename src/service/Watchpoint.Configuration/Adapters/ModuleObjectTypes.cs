using System.Collections.Frozen;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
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

    private static readonly ObjectTypePermissions _registry = new(PermissionCode.FromTrusted("config.registry.view"), PermissionCode.FromTrusted("config.registry.edit"));
    private static readonly ObjectTypePermissions _integrations = new(PermissionCode.FromTrusted("config.integrations.view"), PermissionCode.FromTrusted("config.integrations.edit"));
    private static readonly ObjectTypePermissions _calendars = new(PermissionCode.FromTrusted("config.calendars.view"), PermissionCode.FromTrusted("config.calendars.edit"));
    private static readonly ObjectTypePermissions _users = new(PermissionCode.FromTrusted("config.users.view"), PermissionCode.FromTrusted("config.users.edit"));
    private static readonly ObjectTypePermissions _history = new(PermissionCode.FromTrusted("config.history.view"), PermissionCode.FromTrusted("config.history.edit"));

    private static readonly ObjectTypePermissions _automations = new(PermissionCode.FromTrusted("config.automations.view"), PermissionCode.FromTrusted("config.automations.edit"));

    private static readonly ObjectTypePermissions _scripts = new(PermissionCode.FromTrusted("config.scripts.view"), PermissionCode.FromTrusted("config.scripts.edit"));

    private static readonly TabularColumn _nameColumn = Column("/name/default", "Name", "Nom", "الاسم");

    private static LocalizedName Header(string en, string fr, string ar) =>
        new(en, new Dictionary<string, string> { ["en"] = en, ["fr"] = fr, ["ar"] = ar }.ToFrozenDictionary(StringComparer.Ordinal));

    private static IEnumerable<ReferenceRule> Selector(string at) =>
    [
        new(at + "/devices", "registry.device"), new(at + "/locationsSubtree", "registry.location"), new(at + "/servers", "registry.server"),
        new(at + "/tagsAll", "registry.tag"), new(at + "/tagsAny", "registry.tag"),
    ];

    /// <summary>Where the steps of a flow stand: its own, and those the steps hold themselves, five deep (AUT §4).</summary>
    private static IEnumerable<string> Steps(string flow = "", int depth = 0) => depth > 5 ? []
        : [flow + "/nodes/*", .. Steps(flow + "/nodes/*/body", depth + 1), .. Steps(flow + "/nodes/*/branches/*", depth + 1)];

    private static TabularColumn Column(string field, string en, string fr, string ar, TabularValueKind kind = TabularValueKind.Text) => new(field, Header(en, fr, ar), kind);

    private static string S(string schema) => schema.Replace("@NAME", Name, StringComparison.Ordinal).Replace("@UUID", Uuid, StringComparison.Ordinal)
        .Replace("@DAYS", """{"type":"integer"}""", StringComparison.Ordinal).Replace("@DATE", Date, StringComparison.Ordinal).Replace("@DAYMODE", DayMode, StringComparison.Ordinal).Replace("@RANGES", Ranges, StringComparison.Ordinal);

    /// <summary>The registry types (REG): site, custom field, location, tag family, tag, server, device, link.</summary>
    public static IReadOnlyList<ObjectTypeDefinition> Registry { get; } =
    [
        new("registry.site", "Registry", _registry, S("""{"type":"object","required":["name"],"additionalProperties":false,"properties":{"name":@NAME,"timeZone":{"type":"string","minLength":1,"maxLength":64},"address":{"type":"string","maxLength":500},"coordinates":{"type":"object","additionalProperties":false,"properties":{"latitude":{"type":"number"},"longitude":{"type":"number"}}},"appearance":{"type":"object","additionalProperties":false,"properties":{"skin":{"type":"string","minLength":1,"maxLength":32},"colours":{"type":"object","additionalProperties":false,"properties":{"dark":{"type":"object","additionalProperties":{"type":"string","pattern":"^#[0-9a-fA-F]{6}$"}},"light":{"type":"object","additionalProperties":{"type":"string","pattern":"^#[0-9a-fA-F]{6}$"}}}}}}}}"""), []),
        // Before the locations and devices: a publish can define a field and give it values.
        new("registry.customField", "Registry", _registry, S("""{"type":"object","required":["key","name","target","valueType"],"additionalProperties":false,"properties":{"key":{"type":"string","pattern":"^[a-z][a-zA-Z0-9]*$","maxLength":64},"name":@NAME,"target":{"type":"string","enum":["device","server","location"]},"valueType":{"type":"string","enum":["string","integer","decimal","boolean","date","enum"]},"options":{"type":"array","items":{"type":"string"}},"required":{"type":"boolean","default":false}}}"""), []) { MatchKey = "/key" },
        new("registry.location", "Registry", _registry, S("""{"type":"object","required":["name"],"additionalProperties":false,"properties":{"name":@NAME,"parentId":@UUID,"kind":{"type":"string","enum":["site","building","floor","zone","room"]},"timeZone":{"type":"string","maxLength":64},"address":{"type":"string","maxLength":500},"coordinates":{"type":"object","additionalProperties":false,"properties":{"latitude":{"type":"number"},"longitude":{"type":"number"}}},"customFields":{"type":"object"}}}"""), [new("/parentId", "registry.location")])
        {
            SupportsSoftLock = true,
            Tabular = true,
            Mapping = new([_nameColumn, Column("/parentId", "Parent location", "Emplacement parent", "الموقع الأصل"), Column("/kind", "Kind", "Type", "النوع"),
                Column("/timeZone", "Time zone", "Fuseau horaire", "المنطقة الزمنية"),
                Column("/coordinates/latitude", "Latitude", "Latitude", "خط العرض", TabularValueKind.Number),
                Column("/coordinates/longitude", "Longitude", "Longitude", "خط الطول", TabularValueKind.Number)]),
        },
        new("registry.tagFamily", "Registry", _registry, S("""{"type":"object","required":["key","name"],"additionalProperties":false,"properties":{"key":{"type":"string","pattern":"^[a-z][a-zA-Z0-9]*$","maxLength":64},"name":@NAME,"exclusive":{"type":"boolean","default":false}}}"""), []) { MatchKey = "/key" },
        new("registry.tag", "Registry", _registry, S("""{"type":"object","required":["key","name","familyId"],"additionalProperties":false,"properties":{"key":{"type":"string","pattern":"^[a-z][a-zA-Z0-9]*$","maxLength":64},"name":@NAME,"familyId":@UUID,"color":{"type":"string","pattern":"^#[0-9a-fA-F]{6}$"}}}"""), [new("/familyId", "registry.tagFamily")])
        {
            Tabular = true,
            MatchKey = "/key",
            Mapping = new([Column("/key", "Key", "Clé", "المفتاح"), _nameColumn, Column("/familyId", "Family", "Famille", "العائلة"), Column("/color", "Color", "Couleur", "اللون")]),
        },
        new("registry.server", "Registry", _registry, S("""{"type":"object","required":["type","connectionId","locationId"],"additionalProperties":false,"properties":{"type":{"type":"string","minLength":1},"connectionId":@UUID,"locationId":@UUID,"name":@NAME,"tags":{"type":"array","items":@UUID},"enabled":{"type":"boolean","default":true}}}"""),
            [new("/connectionId", "integrations.connection"), new("/locationId", "registry.location"), new("/tags", "registry.tag")]),
        new("registry.device", "Registry", _registry, S("""{"type":"object","required":["type","serverId","locationId"],"additionalProperties":false,"properties":{"type":{"type":"string","minLength":1},"serverId":@UUID,"connectionId":@UUID,"nativeId":{"type":"string","minLength":1},"parentId":@UUID,"locationId":@UUID,"name":@NAME,"tags":{"type":"array","items":@UUID},"enabled":{"type":"boolean","default":true},"maintenance":{"type":"boolean","default":false},"attributes":{"type":"object"},"customFields":{"type":"object"},"geometry":{"type":"object","additionalProperties":false,"properties":{"latitude":{"type":"number"},"longitude":{"type":"number"},"azimuth":{"type":"number"},"fieldOfView":{"type":"number"},"range":{"type":"number"}}}}}"""),
            [new("/serverId", "registry.server"), new("/parentId", "registry.device"), new("/locationId", "registry.location"), new("/tags", "registry.tag")])
        {
            SupportsSoftLock = true,
            LockFreeMembers = ["maintenance", "enabled"],
            Tabular = true,
            Mapping = new([
                _nameColumn, Column("/type", "Device type", "Type d'équipement", "نوع الجهاز"), Column("/serverId", "Server", "Serveur", "الخادم"),
                Column("/locationId", "Location", "Emplacement", "الموقع"), Column("/parentId", "Parent device", "Équipement parent", "الجهاز الأصل"),
                Column("/tags", "Tags", "Étiquettes", "الوسوم", TabularValueKind.List), Column("/enabled", "Enabled", "Activé", "مفعّل", TabularValueKind.Boolean),
                Column("/maintenance", "Maintenance", "Maintenance", "الصيانة", TabularValueKind.Boolean),
            ]),
        },
        new("registry.link", "Registry", _registry, S("""{"type":"object","required":["from","to","kind"],"additionalProperties":false,"properties":{"from":@UUID,"to":@UUID,"kind":{"type":"string","enum":["cameraViews","memberOf","controls","powers","partOf"]}}}"""), [new("/from", "registry.device"), new("/to", "registry.device")]),
    ];

    /// <summary>The integration runtime types (IRT).</summary>
    public static IReadOnlyList<ObjectTypeDefinition> Integrations { get; } =
    [
        new("integrations.connection", "Integrations", _integrations, S("""{"type":"object","required":["name","package"],"additionalProperties":false,"properties":{"name":@NAME,"package":{"type":"string","minLength":1},"serverType":{"type":"string","minLength":1},"locationId":@UUID,"settings":{"type":"object"},"hostMode":{"type":"string","enum":["inProcess","isolated","remote"]},"enabled":{"type":"boolean","default":true},"autoImport":{"type":"boolean"},"describeInterval":{"type":"string"}}}"""), [new("/locationId", "registry.location")]) { SupportsSoftLock = true },
    ];

    /// <summary>The scheduling types (SCH).</summary>
    public static IReadOnlyList<ObjectTypeDefinition> Scheduling { get; } =
    [
        new("scheduling.holidaySet", "Scheduling", _calendars, S("""{"type":"object","required":["name"],"additionalProperties":false,"properties":{"name":@NAME,"country":{"type":"string","pattern":"^[A-Z]{2}$"},"days":{"type":"array","items":{"type":"object","required":["date"],"additionalProperties":false,"properties":{"date":@DATE,"name":@NAME,"yearly":{"type":"boolean","default":false}}}}}}"""), []),
        new("scheduling.calendar", "Scheduling", _calendars, S("""{"type":"object","required":["key","name"],"additionalProperties":false,"properties":{"key":{"type":"string","pattern":"^[a-z][a-z0-9-]{1,63}$"},"name":@NAME,"timeZone":{"type":"string","maxLength":64},"weekly":{"type":"object","additionalProperties":false,"properties":{"monday":@RANGES,"tuesday":@RANGES,"wednesday":@RANGES,"thursday":@RANGES,"friday":@RANGES,"saturday":@RANGES,"sunday":@RANGES}},"exceptions":{"type":"array","items":{"type":"object","required":["date","mode"],"additionalProperties":false,"properties":{"date":@DATE,"mode":@DAYMODE,"ranges":@RANGES,"note":{"type":"string","maxLength":500}}}},"holidaySets":{"type":"array","items":{"type":"object","required":["set","mode"],"additionalProperties":false,"properties":{"set":@UUID,"mode":@DAYMODE,"ranges":@RANGES}}},"validFrom":@DATE,"validUntil":@DATE}}"""),
            [new("/holidaySets/*/set", "scheduling.holidaySet")])
        { MatchKey = "/key" },
    ];

    /// <summary>The identity types (IDN).</summary>
    public static IReadOnlyList<ObjectTypeDefinition> Identity { get; } =
    [
        new("identity.user", "Identity", _users, S("""{"type":"object","required":["login","displayName"],"additionalProperties":false,"properties":{"login":{"type":"string","minLength":2,"maxLength":64},"displayName":{"type":"string","minLength":1,"maxLength":128},"email":{"type":"string","maxLength":256},"phone":{"type":"string","maxLength":64},"language":{"type":"string","minLength":2,"maxLength":35},"timeZone":{"type":"string","maxLength":64},"kind":{"type":"string","enum":["person","template","script","federation","breakGlass"]},"enabled":{"type":"boolean","default":true},"administrator":{"type":"boolean","default":false},"authSource":{"type":"string","enum":["local","directory","oidc","none"]},"externalId":{"type":"string","maxLength":1024},"externalProvider":@UUID,"validFrom":{"type":"string"},"validUntil":{"type":"string"},"allowedClients":{"type":"array","items":{"type":"string","enum":["desktop","web","mobile","api"]}},"allowedWorkstations":{"type":"array","items":{"type":"string","minLength":1,"maxLength":128}},"sessionPolicy":{"type":"object","required":["maxConcurrentSessions","idleLockMinutes","maxSessionLengthMinutes"],"additionalProperties":false,"properties":{"maxConcurrentSessions":{"type":"integer","minimum":0,"maximum":10000},"idleLockMinutes":{"type":"number","minimum":0,"maximum":5256000},"maxSessionLengthMinutes":{"type":"number","minimum":1,"maximum":5256000}}},"mfa":{"type":"string","enum":["inherit","required","notRequired"]},"notes":{"type":"string","maxLength":4000}}}"""), [])
        {
            Tabular = true,
            IsPerson = true,
            MatchKey = "/login",
            Mapping = new([Column("/login", "Login", "Identifiant", "اسم الدخول"), Column("/displayName", "Display name", "Nom affiché", "الاسم المعروض"),
                Column("/email", "Email", "E-mail", "البريد الإلكتروني"), Column("/phone", "Phone", "Téléphone", "الهاتف"), Column("/language", "Language", "Langue", "اللغة"),
                Column("/enabled", "Enabled", "Activé", "مفعّل", TabularValueKind.Boolean)]),
        },
        new("identity.provider", "Identity", _users, S("""{"type":"object","required":["name","kind"],"additionalProperties":false,"properties":{"name":{"type":"string","minLength":1,"maxLength":128},"kind":{"type":"string","enum":["ldap","oidc"]},"enabled":{"type":"boolean","default":true},"order":{"type":"integer","minimum":0,"maximum":1000},"provisioning":{"type":"string","enum":["jit","existingOnly"]},"mappings":{"type":"array","items":{"type":"object","required":["group"],"additionalProperties":false,"properties":{"group":{"type":"string","minLength":1,"maxLength":1024},"templateUserId":@UUID,"userGroupIds":{"type":"array","items":@UUID}}}},"ldap":{"type":"object","required":["servers","tls","bindDn","userSearchBase","userFilter"],"additionalProperties":false,"properties":{"servers":{"type":"array","items":{"type":"string"}},"tls":{"type":"string","enum":["ldaps","startTls","none"]},"allowInsecure":{"type":"boolean","default":false},"caCertificatePem":{"type":"string"},"certificatePin":{"type":"string"},"bindDn":{"type":"string"},"userSearchBase":{"type":"string"},"userFilter":{"type":"string"},"attributes":{"type":"object","additionalProperties":false,"properties":{"displayName":{"type":"string"},"email":{"type":"string"},"phone":{"type":"string"},"language":{"type":"string"},"uniqueId":{"type":"string"}}},"groupMembership":{"type":"string","enum":["memberOf","nestedMemberOf","groupSearch"]},"groupSearchBase":{"type":"string"},"groupFilter":{"type":"string"}}},"oidc":{"type":"object","required":["issuer","clientId"],"additionalProperties":false,"properties":{"issuer":{"type":"string"},"clientId":{"type":"string"},"scopes":{"type":"array","items":{"type":"string"}},"claims":{"type":"object","required":["login"],"additionalProperties":false,"properties":{"login":{"type":"array","items":{"type":"string"}},"displayName":{"type":"string"},"email":{"type":"string"},"groups":{"type":"string"}}},"confidentialClient":{"type":"boolean","default":false},"allowInsecureHttp":{"type":"boolean","default":false},"callbackUrl":{"type":"string"}}},"hasSecret":{"type":"boolean"},"secret":{"type":"object"}}}"""),
            [new("/mappings/*/templateUserId", "identity.user"), new("/mappings/*/userGroupIds", "rights.userGroup")]),
    ];

    /// <summary>The history types (HIS): the retention (one document of the site) and the property history policies per device or type.</summary>
    public static IReadOnlyList<ObjectTypeDefinition> History { get; } =
    [
        new("history.settings", "History", _history, S("""{"type":"object","required":["retentionDays"],"additionalProperties":false,"properties":{"retentionDays":{"type":"object","required":["events","alarms","commands","propertyChanges","aggregates","personalFields"],"additionalProperties":false,"properties":{"events":@DAYS,"alarms":@DAYS,"commands":@DAYS,"propertyChanges":@DAYS,"aggregates":@DAYS,"personalFields":@DAYS}}}}"""), []),
        new("history.policyOverride", "History", _history, S("""{"type":"object","required":["scope","path","mode"],"additionalProperties":false,"properties":{"scope":{"type":"string","enum":["device","type"]},"deviceId":@UUID,"typeId":{"type":"string","minLength":1},"path":{"type":"string","pattern":"^[a-z][a-zA-Z0-9]*\\.[a-z][a-zA-Z0-9]*$"},"mode":{"type":"string","enum":["everyChange","deadband","periodic","none"]},"kind":{"type":"string","enum":["absolute","percent"]},"threshold":{"type":"number","minimum":0},"interval":{"type":"string"}}}"""), [new("/deviceId", "registry.device")]),
    ];

    /// <summary>AUT: the automations. The module reads the document itself (AUT §4): a flow has more forms than the schema subset can say.</summary>
    public static IReadOnlyList<ObjectTypeDefinition> Automations { get; } =
    [
        new("automations.automation", "Automations", _automations, """{"type":"object"}""",
            [
                new("/identity", "identity.user"), new("/location", "registry.location"), new("/trigger/rules", "alarms.rule"),
                .. Selector("/trigger/scope"),
                .. Steps().SelectMany(s => (ReferenceRule[])[new(s + "/target/deviceId", "registry.device"), .. Selector(s + "/target/selector"),
                    new(s + "/deviceId", "registry.device"), new(s + "/automationId", "automations.automation"), new(s + "/recipients/users", "identity.user"), new(s + "/recipients/groups", "rights.userGroup"),
                    new(s + "/recipients/contacts", "notifications.contact"), new(s + "/recipients/rosters", "notifications.roster"),
                    new(s + "/audience/users", "identity.user"), new(s + "/audience/groups", "rights.userGroup"),
                    new(s + "/cameras", "registry.device"), new(s + "/camerasOf", "registry.device"), new(s + "/to/users", "identity.user"), new(s + "/to/groups", "rights.userGroup")]),
            ])
        { SupportsSoftLock = true, MatchKey = "/key" },
    ];

    /// <summary>SCR: the scripts. The module says what the schema cannot: names of files, the entry and the identity (SCR §6).</summary>
    public static IReadOnlyList<ObjectTypeDefinition> Scripting { get; } =
    [
        // Before the scripts, which name them.
        new("scripts.httpEndpoint", "Scripts", _scripts, S("""{"type":"object","required":["key","name","baseUrl","methods"],"additionalProperties":false,"properties":{"key":{"type":"string","pattern":"^[a-z][a-z0-9-]{1,63}$"},"name":@NAME,"description":{"type":"string","maxLength":2000},"baseUrl":{"type":"string","minLength":1,"maxLength":1000},"methods":{"type":"array","minItems":1,"uniqueItems":true,"items":{"type":"string","enum":["GET","HEAD","POST","PUT","PATCH","DELETE"]}},"headers":{"type":"object","maxProperties":20,"additionalProperties":{"type":"string","maxLength":2000}},"secretHeaders":{"type":"object","maxProperties":5,"additionalProperties":{"type":"object","minProperties":1,"maxProperties":1,"additionalProperties":false,"properties":{"$secretRef":{"type":"string"},"$secretRequired":{"type":"boolean"}}}},"tls":{"type":"object","required":["mode"],"additionalProperties":false,"properties":{"mode":{"type":"string","enum":["system","ca","pin"]},"caPem":{"type":"string","maxLength":65536},"pinSha256":{"type":"string","maxLength":200}}}}}"""),
            [])
        { SupportsSoftLock = true, MatchKey = "/key" },
        new("scripts.script", "Scripts", _scripts, S("""{"type":"object","required":["key","name","identity","entry","files"],"additionalProperties":false,"properties":{"key":{"type":"string","pattern":"^[a-z][a-z0-9-]{1,63}$"},"name":@NAME,"description":{"type":"string","maxLength":2000},"enabled":{"type":"boolean","default":true},"identity":@UUID,"entry":{"type":"string","minLength":1,"maxLength":200},"files":{"type":"object","additionalProperties":{"type":"string"}},"skipStaleAfter":{"type":"integer","minimum":1,"maximum":86400},"httpEndpoints":{"type":"array","maxItems":20,"uniqueItems":true,"items":@UUID},"eventTypes":{"type":"object","additionalProperties":{"type":"object","required":["title","severity"],"additionalProperties":false,"properties":{"title":@NAME,"severity":{"type":"string","enum":["normal","warning","fault","alarm"]},"fields":{"type":"object","additionalProperties":{"type":"object","required":["type"],"additionalProperties":false,"properties":{"type":{"type":"string","enum":["string","integer","number","boolean"]},"required":{"type":"boolean","default":false},"personal":{"type":"boolean","default":false}}}}}}},"limits":{"type":"object","additionalProperties":false,"properties":{"heapMb":{"type":"integer","minimum":8,"maximum":512},"cpuMs":{"type":"integer","minimum":50,"maximum":10000},"cpuSharePercent":{"type":"integer","minimum":1,"maximum":100},"concurrent":{"type":"integer","minimum":1,"maximum":32},"timers":{"type":"integer","minimum":0,"maximum":1000}}}}}"""),
            [new("/identity", "identity.user"), new("/httpEndpoints", "scripts.httpEndpoint")])
        { SupportsSoftLock = true, MatchKey = "/key" },
    ];

    /// <summary>All the types, in the order publishing applies them (catalogue order: registry first).</summary>
    public static IReadOnlyList<ObjectTypeDefinition> All { get; } = [.. Registry, .. Integrations, .. Scheduling, .. Identity, .. History, .. Automations, .. Scripting];

    /// <summary>Describes the object types of the existing modules over a document source.</summary>
    /// <param name="source">The live documents.</param>
    /// <returns>The types.</returns>
    public static IReadOnlyList<IConfigurableObjectType> Create(IConfigDocumentSource source) => [.. All.Select(d => new DocumentObjectType(d, source))];
}
