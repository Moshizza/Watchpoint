/**
 * The script API of Watchpoint (spec SCR §7): everything a script can do, and nothing else.
 *
 * What is published here stays: a member may be added, none is renamed, removed or changed in what it does.
 *
 * Common to all members:
 * - A script acts as its identity. Every call is checked in the node for that identity and for the target; a refused call
 *   changes nothing and throws a WatchpointError.
 * - Devices, places, tags and automations are named by id, or by the name or key they have at the site; calendars by key. A name that
 *   fits more than one is refused (`scr.api.ambiguous_name`), never guessed.
 * - Something the identity may not see is answered like something that does not exist (`scr.api.not_found`).
 * - Times are ISO 8601 texts in UTC. Where a time is asked for, a Date does as well.
 * - Lengths of time say their unit in their name.
 * - A list of values in an answer (`category`, `overall`, `outcome`, `state`…) can grow. Treat one you do not know as "other", never as an error.
 *
 * The arguments of every call are checked against JSON Schemas made from this file by `tools/script-api-schemas`. The tags
 * `@integer`, `@minimum`, `@maximum`, `@minLength`, `@maxLength`, `@maxItems` and `@pattern` are part of them. `@i18n` holds the text of
 * the editor in another language.
 */
declare module "watchpoint" {
  // ------------------------------------------------------------------------------------------------------------ the site

  /**
   * What the editor knows about the site. Empty here; the editor fills it in, so that it proposes the names of the site and
   * reports one that does not exist. Without it every name is a text.
   * @i18n fr Ce que l'éditeur sait du site. Vide ici ; l'éditeur le remplit pour proposer les noms du site.
   * @i18n ar ما يعرفه المحرّر عن الموقع. فارغ هنا؛ يملؤه المحرّر ليقترح أسماء الموقع.
   */
  export interface SiteTypes {}

  type SiteNames<K extends string> = SiteTypes extends Record<K, infer T> ? T & string : string;

  /**
   * An id, as it stands in `id` of every object.
   * @i18n fr Un identifiant, tel qu'il figure dans `id` de chaque objet.
   * @i18n ar معرّف كما يرد في `id` لكل كائن.
   */
  export type Id = `${string}-${string}-${string}-${string}-${string}`;

  /** A time as ISO 8601 text in UTC, e.g. `2026-10-04T18:00:00Z`. */
  export type Time = string;

  /** A value that can be written as JSON. */
  export type Json = null | boolean | number | string | Json[] | { [key: string]: Json };

  export type DeviceName = SiteTypes extends { devices: infer D } ? keyof D & string : string;
  /** A name that several places have goes with those around it: `Building A/Floor 1`. */
  export type LocationName = SiteNames<"locations">;
  export type TagKey = SiteNames<"tags">;
  export type CalendarKey = SiteNames<"calendars">;
  export type AutomationKey = SiteNames<"automations">;
  export type AlarmRuleKey = SiteNames<"alarmRules">;
  /** A device type, e.g. `ac.door`. */
  export type TypeName = SiteTypes extends { properties: infer P } ? keyof P & string : string;
  /** An event: capability and name, e.g. `doorPosition.forced`. */
  export type EventPath = SiteNames<"events">;
  /** A command: capability and name, e.g. `openable.open`. */
  export type CommandPath = SiteNames<"commands">;

  type TypeOf<N> = SiteTypes extends { devices: infer D } ? (N extends keyof D ? D[N] & string : string) : string;
  type PropertyPath<T extends string> = SiteTypes extends { properties: infer P } ? (T extends keyof P ? keyof P[T] & string : string) : string;
  type PropertyValue<T extends string, K extends string> = SiteTypes extends { properties: infer P }
    ? T extends keyof P ? (K extends keyof P[T] ? P[T][K] : Json) : Json
    : Json;

  /**
   * A device: its name, its id, or any object of this API that has its id.
   * @i18n fr Un appareil : son nom, son identifiant, ou tout objet de cette API qui porte son identifiant.
   * @i18n ar جهاز: اسمه أو معرّفه أو أي كائن من هذه الواجهة يحمل معرّفه.
   */
  export type DeviceRef = DeviceName | Id | { readonly id: string };

  /**
   * Which devices are meant. Several members all have to fit; of several entries in one member one has to. An empty selector and an empty list are refused.
   * @i18n fr Les appareils visés. Tous les membres doivent correspondre ; dans un membre, une entrée suffit. Un sélecteur vide et une liste vide sont refusés.
   * @i18n ar الأجهزة المقصودة. يجب أن تنطبق كل الأعضاء؛ وداخل العضو الواحد يكفي مدخل واحد. المحدّد الفارغ والقائمة الفارغة مرفوضان.
   */
  export interface DeviceSelector {
    /** @maxItems 100 */
    devices?: DeviceRef[];
    /** Places, with everything in them. @maxItems 100 */
    locations?: (LocationName | Id)[];
    /** @maxItems 100 */
    types?: TypeName[];
    /** @maxItems 11 */
    categories?: Category[];
    /** The device has all of these tags. @maxItems 100 */
    tagsAll?: (TagKey | Id)[];
    /** The device has one of these tags. @maxItems 100 */
    tagsAny?: (TagKey | Id)[];
  }

  export type Category =
    | "accessControl" | "video" | "intrusion" | "fire" | "intercomAudio" | "perimeter" | "buildingManagement"
    | "smartCity" | "itInfrastructure" | "generic" | "system";
  export type Severity = "unknown" | "normal" | "normalActive" | "warning" | "offline" | "fault" | "alarm";
  export type OverallState = Severity | "maintenance" | "disabled";
  export type Quality = "good" | "uncertain" | "bad" | "stale";
  export type Connectivity = "online" | "degraded" | "offline" | "unknown";

  // --------------------------------------------------------------------------------------------------------- triggers

  /**
   * What starts the script. Handlers are registered by the code outside of functions only, when the version is loaded.
   *
   * A handler runs for what happens while the script runs: nothing old is run again after a restart. What the script itself
   * causes does not start it. What another script causes does, until ten runs of scripts have followed from one another. What its script user may not
   * see starts nothing.
   * @i18n fr Ce qui lance le script. Les fonctions sont enregistrées uniquement par le code hors de toute fonction. Rien d'ancien n'est rejoué après un redémarrage.
   * @i18n ar ما يشغّل البرنامج النصي. تُسجَّل الدوال فقط من الشيفرة الواقعة خارج أي دالة. لا يُعاد تشغيل شيء قديم بعد إعادة التشغيل.
   */
  export const on: Triggers;

  export interface Triggers {
    /**
     * An event happened.
     * @example on.event({ path: "doorPosition.forced", scope: { locations: ["Building A"] } }, async (e) => { log.warn(e.source.name); });
     * @i18n fr Un événement s'est produit.
     * @i18n ar وقع حدث.
     */
    event(filter: EventFilter, handler: (event: EventRecord) => void | Promise<void>): void;

    /**
     * A property has another value than before. The first value known and a change of the quality only are no change, so a device
     * that can no longer be reached does not start this. `on.event` with `health.wentOffline` and `health.cameOnline` does.
     * @i18n fr Une propriété a changé de valeur. La première valeur connue et un simple changement de qualité ne comptent pas.
     *   Pour un appareil injoignable : `on.event` avec `health.wentOffline`.
     * @i18n ar تغيّرت قيمة خاصية. القيمة الأولى المعروفة وتغيّر الجودة وحده لا يُعدّان تغييرًا.
     *   للجهاز الذي تعذّر الوصول إليه: `on.event` مع `health.wentOffline`.
     */
    property(filter: PropertyFilter, handler: (change: PropertyChange) => void | Promise<void>): void;

    /**
     * An alarm was raised, acknowledged, resolved, closed or escalated.
     * @i18n fr Une alarme a été déclenchée, acquittée, résolue, clôturée ou escaladée.
     * @i18n ar أُطلق إنذار أو أُقرّ به أو زال سببه أو أُغلق أو صُعّد.
     */
    alarm(filter: AlarmTriggerFilter, handler: (change: AlarmChange) => void | Promise<void>): void;

    /**
     * A command of anybody has ended.
     * @i18n fr Une commande, quel qu'en soit l'auteur, est terminée.
     * @i18n ar انتهى أمر أيًّا كان مصدره.
     */
    commandResult(filter: CommandResultFilter, handler: (result: CommandResult) => void | Promise<void>): void;

    /**
     * A time of the clock or of a calendar. A time that passed while the script did not run is made up for when it is at most 2 minutes old, else not.
     * After a crash in the wrong moment the same `time` can come a second time.
     * @example on.schedule({ cron: "0 20 * * 1-5" }, () => log.info("20:00 on a working day, in the time zone of the site"));
     * @i18n fr Une heure de l'horloge ou d'un calendrier. Une heure passée pendant que le script ne tournait pas n'est rattrapée que si elle date de 2 minutes au plus.
     * @i18n ar وقت من الساعة أو من تقويم. الوقت الذي مضى والبرنامج النصي متوقف لا يُعوَّض إلا إذا لم يمضِ عليه أكثر من دقيقتين.
     */
    schedule(filter: ScheduleFilter, handler: (tick: ScheduleTick) => void | Promise<void>): void;

    /**
     * Another system calls `POST /api/v1/scripts/hooks/{scriptKey}/{name}` with a right signature. An administrator makes the secret for it.
     * What the handler returns is the answer; nothing returned is 204. After 10 seconds the sender is answered 504, and what the handler does goes on. When it throws, the sender
     * hears 500 and the code of the error, not its text. 60 signed requests a minute for each webhook; more are answered 429. A name that is registered twice: the first one counts.
     * @example on.webhook("occupancy-in", { schema: { type: "object", required: ["count"], properties: { count: { type: "integer", minimum: 0 } } } }, async (req) => ({ status: 200 }));
     * @param name Letters, digits and hyphens. @pattern ^[a-z0-9][a-z0-9-]{0,62}$
     * @i18n fr Un autre système appelle le script avec une signature valide. La fonction dispose de 10 secondes ; ce qu'elle renvoie est la réponse.
     * @i18n ar نظام آخر يستدعي البرنامج النصي بتوقيع صحيح. للدالة 10 ثوانٍ؛ وما تعيده هو الجواب.
     */
    webhook<T = Json>(name: string, options: WebhookOptions, handler: (request: WebhookRequest<T>) => WebhookResponse | void | Promise<WebhookResponse | void>): void;

    /**
     * Another script published a message on this channel.
     * @param channel @minLength 1 @maxLength 100
     * @i18n fr Un autre script a publié un message sur ce canal.
     * @i18n ar نشر برنامج نصي آخر رسالة على هذه القناة.
     */
    message<T = Json>(channel: string, handler: (message: ScriptMessage<T>) => void | Promise<void>): void;
  }

  export interface EventFilter {
    /** @maxItems 50 */
    path: EventPath | EventPath[];
    /** Left out: every device the identity may see, and the events of the system it may see. */
    scope?: DeviceSelector;
    /** Members of the payload that have exactly these values. */
    payload?: { [field: string]: boolean | number | string };
  }

  export interface EventRecord<P = { [field: string]: Json }> {
    readonly id: string;
    readonly time: Time;
    readonly path: string;
    readonly severity: Severity;
    /** What it happened to. */
    readonly source: EntityInfo;
    readonly payload: P;
  }

  export interface EntityInfo {
    readonly kind: "device" | "server" | "system";
    /** Empty for the system. */
    readonly id: string;
    readonly name: string;
    /** The type, e.g. `ac.door`; empty for the system. */
    readonly type: string;
    /** The id of its place; null for the system. */
    readonly location: string | null;
  }

  export interface PropertyFilter {
    /** One device; or several with `scope`. Exactly one of the two. */
    device?: DeviceRef;
    scope?: DeviceSelector;
    /** Capability and property, e.g. `measurement.value`. @minLength 1 @maxLength 200 */
    property: string;
  }

  export interface PropertyChange<V = Json> {
    readonly time: Time;
    readonly source: EntityInfo;
    readonly property: string;
    /** Null when it cannot be relied on (`quality` is neither `good` nor `uncertain`), as with `prop`. */
    readonly value: V | null;
    /** The value before, as it was last known. */
    readonly previous: V | null;
    /** The quality of `value`. */
    readonly quality: Quality;
  }

  export type AlarmTransition = "raised" | "acknowledged" | "resolved" | "closed" | "escalated";

  export interface AlarmTriggerFilter {
    /** @maxItems 5 */
    transition: AlarmTransition | AlarmTransition[];
    rule?: AlarmRuleKey;
    /** The lowest number, so the most urgent. @integer @minimum 1 @maximum 1000 */
    minPriority?: number;
    /** The highest number, so the least urgent. @integer @minimum 1 @maximum 1000 */
    maxPriority?: number;
    scope?: DeviceSelector;
  }

  export interface AlarmChange {
    readonly time: Time;
    readonly transition: AlarmTransition;
    readonly alarm: AlarmInfo;
  }

  export interface CommandResultFilter {
    command?: CommandPath;
    /** Left out: every outcome. @maxItems 7 */
    outcome?: CommandOutcome | CommandOutcome[];
    scope?: DeviceSelector;
  }

  export type ScheduleFilter =
    | {
        /** Minute, hour, day of the month, month, day of the week, in the time zone of the site. @minLength 1 @maxLength 100 */
        cron: string;
      }
    | { calendar: CalendarKey; edge: "start" | "end" | "both" };

  export interface ScheduleTick {
    /** The planned time. */
    readonly time: Time;
    /** Whether the calendar starts or ends; null with `cron`. */
    readonly edge: "start" | "end" | null;
  }

  export interface WebhookOptions {
    /**
     * A JSON Schema the body has to fit; another body is answered 400 and does not start the handler. It may have `type`, `properties`, `required`, `additionalProperties` (true or
     * false), `items`, `enum`, `minimum`, `maximum`, `minLength`, `maxLength`, `minItems`, `maxItems`, `title` and `description`, and 16 KB, 64 levels and 200 values of an `enum` (no objects or lists) at most. With anything else the webhook never starts.
     */
    schema?: { [keyword: string]: Json };
  }

  export interface WebhookRequest<T = Json> {
    /** The id of the sender for this call, or one made here. The same id within 5 minutes starts the handler once: it gets the answer that was given before, or 409 while there is none. */
    readonly id: string;
    /** When it was taken. */
    readonly time: Time;
    /** A JSON object, at most 64 KB. */
    readonly body: T;
  }

  export interface WebhookResponse {
    /** 200 to 299, or 400 to 599: a script sends nobody elsewhere. @integer @minimum 200 @maximum 599 */
    status: number;
    /** At most 64 KB as JSON. */
    body?: Json;
  }

  export interface ScriptMessage<T = Json> {
    readonly time: Time;
    readonly channel: string;
    /** The key of the script that sent it. */
    readonly from: string;
    readonly payload: T;
  }

  // ---------------------------------------------------------------------------------------------------------- devices

  /**
   * The devices the identity may see.
   * @i18n fr Les appareils que l'identité peut voir.
   * @i18n ar الأجهزة التي يحق للهوية رؤيتها.
   */
  export const devices: Devices;

  export interface Devices {
    /**
     * A device by name or id. Throws `scr.api.not_found` when there is none.
     * @example const door = await devices.get("Main entrance");
     * @i18n fr Un appareil par son nom ou son identifiant.
     * @i18n ar جهاز باسمه أو معرّفه.
     */
    get<N extends DeviceRef>(device: N): Promise<Device<TypeOf<N>>>;

    /**
     * The devices that fit, by name. At most 1,000: more are refused with `scr.api.too_many_results`, not cut off.
     * @i18n fr Les appareils qui correspondent, par nom. Au plus 1 000 : au-delà, l'appel est refusé et non tronqué.
     * @i18n ar الأجهزة المطابقة مرتّبة بالاسم. 1000 على الأكثر: ما زاد يُرفض ولا يُقتطع.
     */
    find(query: DeviceFind): Promise<Device[]>;
  }

  export interface DeviceFind extends DeviceSelector {
    /** Text in the name. @minLength 1 @maxLength 200 */
    text?: string;
  }

  /** A device as it was when it was asked for. Its methods ask again. */
  export interface Device<T extends string = string> {
    readonly id: string;
    readonly name: string;
    readonly type: T;
    readonly category: Category;
    /** The id of its place. */
    readonly location: string;
    /** The names of its place and of those around it, from the outside in. */
    readonly locationPath: string[];
    /** The keys of its tags. */
    readonly tags: string[];
    readonly enabled: boolean;
    readonly maintenance: boolean;

    /**
     * The whole state, with quality and times.
     * @i18n fr L'état complet, avec la qualité et les heures.
     * @i18n ar الحالة كاملة مع الجودة والأوقات.
     */
    state(): Promise<DeviceState>;

    /**
     * The value of one property when it can be relied on, else null: unknown, `bad` or `stale`, or personal and
     * the identity may not see that. The last value known, with its quality, is in `state()`.
     * @example if ((await door.prop("doorPosition.position")) === "open") { … }
     * @i18n fr La valeur d'une propriété si elle est fiable, sinon null (inconnue, mauvaise ou périmée). La dernière valeur connue figure dans `state()`.
     * @i18n ar قيمة الخاصية إن كان يُعتمد عليها، وإلا null (مجهولة أو سيئة أو قديمة). آخر قيمة معروفة في `state()`.
     */
    prop<K extends PropertyPath<T>>(path: K): Promise<PropertyValue<T, K> | null>;

    /**
     * What a property was, as far as it is recorded. With `bucketSeconds` one point for each span of that length, for numbers only; without
     * it each change. More than 1,000 spans or 5,000 changes are refused with `history.query.too_many_points`. Needs the right to see history.
     * @i18n fr L'historique d'une propriété : un point par intervalle avec `bucketSeconds`, sinon chaque changement. Au plus 1 000 intervalles ou 5 000 changements.
     * @i18n ar تاريخ الخاصية: نقطة لكل فترة مع `bucketSeconds`، وإلا كل تغيير. 1000 فترة أو 5000 تغيير على الأكثر.
     */
    history(path: PropertyPath<T>, range: HistoryRange): Promise<HistoryPoint[]>;

    /**
     * The devices linked with this one that the identity may see, e.g. `cameraViews`: the cameras that view this door.
     * @i18n fr Les appareils liés à celui-ci, par ex. `cameraViews` : les caméras qui voient cette porte.
     * @i18n ar الأجهزة المرتبطة بهذا الجهاز، مثل `cameraViews`: الكاميرات التي ترى هذا الباب.
     */
    linked(kind: LinkKind): Promise<Device[]>;
  }

  /** A link counts from both ends: a door gives the cameras that view it, a camera gives the doors it views. */
  export type LinkKind = "cameraViews" | "memberOf" | "controls" | "powers" | "partOf";

  export interface DeviceState {
    readonly id: string;
    readonly overall: OverallState;
    readonly connectivity: Connectivity;
    readonly faults: string[];
    /** By path, e.g. `doorPosition.position`. */
    readonly properties: { readonly [path: string]: PropertyState };
    readonly updatedAt: Time;
  }

  export interface PropertyState {
    /** The last value known, as plain JSON: a time is ISO text, a duration a number of seconds, a position `{ lat, lon }`. Null when it is not known, or personal and the identity may not see it. */
    readonly value: Json;
    readonly quality: Quality;
    /** When the device said so; null when it never did. */
    readonly time: Time | null;
  }

  export interface HistoryRange {
    from: Time | Date;
    /** Left out: now. */
    to?: Time | Date;
    /** @integer @minimum 1 @maximum 86400 */
    bucketSeconds?: number;
  }

  export interface HistoryPoint {
    readonly time: Time;
    /** The value; null in a span, and when it was unknown. */
    readonly value: Json;
    /** Numbers in a span; null where there is none. */
    readonly min: number | null;
    readonly avg: number | null;
    readonly max: number | null;
    /** How many values the span has; 0 when the one before still held. */
    readonly count: number;
  }

  // --------------------------------------------------------------------------------------------------------- commands

  /**
   * Commands to devices. The identity needs the right to each command on each device.
   * @i18n fr Commandes aux appareils. L'identité a besoin du droit pour chaque commande sur chaque appareil.
   * @i18n ar أوامر إلى الأجهزة. تحتاج الهوية إلى الحق في كل أمر على كل جهاز.
   */
  export const commands: Commands;

  export interface Commands {
    /**
     * Sends a command and waits for the outcome, at most two minutes. A command that is refused throws; one the device does not carry out
     * comes back with `succeeded` false. One that a second person has to approve comes back at once, with `awaitingApproval`.
     * `scr.api.not_confirmed`: the command may still be carried out. Calling again sends another one, so look at the device first.
     * @example const result = await commands.send("Main entrance", "openable.open"); if (!result.succeeded) log.error(result.error?.message ?? result.outcome);
     * @i18n fr Envoie une commande et attend le résultat, deux minutes au plus. Un refus lève une erreur ; une commande non exécutée revient avec `succeeded` à false ; une commande à approuver revient aussitôt avec `awaitingApproval`.
     * @i18n ar يرسل أمرًا وينتظر النتيجة دقيقتين على الأكثر. الرفض يرمي خطأ؛ والأمر الذي لم ينفّذه الجهاز يعود و`succeeded` فيه false؛ والأمر الذي يحتاج إلى موافقة يعود فورًا مع `awaitingApproval`.
     */
    send(device: DeviceRef, command: CommandPath, args?: { [name: string]: Json }, options?: CommandOptions): Promise<CommandResult>;

    /**
     * Sends one command to every device of the selector, at most 500. When one of them is refused, none is sent, and `details.device` says which.
     * A right that is taken away after that ends single commands: `results` has each one. No device fits: `total` is 0.
     * @i18n fr Envoie une commande à tous les appareils du sélecteur, 500 au plus. Si l'un est refusé, rien n'est envoyé.
     * @i18n ar يرسل أمرًا إلى كل أجهزة المحدّد، 500 على الأكثر. إذا رُفض واحد لا يُرسل شيء.
     */
    sendGroup(selector: DeviceSelector, command: CommandPath, args?: { [name: string]: Json }, options?: CommandOptions): Promise<CommandGroupResult>;
  }

  export interface CommandOptions {
    /** What to wait for: taken on, carried out (the default), or confirmed by the state of the device. */
    await?: "accepted" | "completed" | "verified";
    /** For the log. A command that needs one is refused without it (`commands.reason.required`). @minLength 1 @maxLength 500 */
    reason?: string;
    /** Left out: `normal`. */
    priority?: "normal" | "background";
  }

  export type CommandOutcome = "rejected" | "succeeded" | "failed" | "timedOut" | "expired" | "cancelled" | "unverified";

  export interface CommandResult {
    /** Null while it was not taken on yet, which is so only in a group. */
    readonly id: string | null;
    readonly device: EntityInfo;
    readonly command: string;
    /** Whether what was waited for has happened. */
    readonly succeeded: boolean;
    /** How it ended; null while it goes on: with `accepted`, when it waits for an approval, and after two minutes. */
    readonly outcome: CommandOutcome | null;
    /** It is sent only when a second person approves it. */
    readonly awaitingApproval: boolean;
    readonly error: { readonly code: string; readonly message: string } | null;
  }

  export interface CommandGroupResult {
    readonly total: number;
    readonly succeeded: number;
    /** Those that ended in another way. The others go on, or wait for an approval. */
    readonly failed: number;
    readonly results: CommandResult[];
  }

  // ----------------------------------------------------------------------------------------------------------- alarms

  /**
   * The alarms the identity may see.
   * @i18n fr Les alarmes que l'identité peut voir.
   * @i18n ar الإنذارات التي يحق للهوية رؤيتها.
   */
  export const alarms: Alarms;

  export interface Alarms {
    /**
     * Raises an alarm of the rule `script.<key of the script>`. It stays active until somebody, or `close`, closes it. More than 20 in a minute
     * are counted in the last open one that is at least as urgent, and its id comes back; without one, more than 40 are refused with
     * `scr.limit.alarms`. Write no names of persons into the title: it is kept with the history of the alarm.
     * @i18n fr Déclenche une alarme. Elle reste active jusqu'à ce que quelqu'un, ou `close`, la clôture.
     * @i18n ar يطلق إنذارًا يبقى نشطًا حتى يغلقه أحد أو `close`.
     */
    raise(alarm: NewAlarm): Promise<AlarmRef>;

    /**
     * Writes a comment into the alarm.
     * @param text @minLength 1 @maxLength 2000
     * @i18n fr Ajoute un commentaire à l'alarme.
     * @i18n ar يضيف تعليقًا إلى الإنذار.
     */
    comment(alarm: AlarmRef | Id, text: string): Promise<void>;

    /**
     * Acknowledges the alarm, when the identity has the right to.
     * @i18n fr Acquitte l'alarme, si l'identité en a le droit.
     * @i18n ar يُقرّ بالإنذار إذا كان للهوية الحق في ذلك.
     */
    acknowledge(alarm: AlarmRef | Id): Promise<void>;

    /**
     * Closes the alarm, and acknowledges it when nobody has: the identity needs the right to both, always. One that is closed already is fine.
     * @i18n fr Clôture l'alarme, et l'acquitte si personne ne l'a fait : l'identité a toujours besoin des deux droits.
     * @i18n ar يغلق الإنذار ويُقرّ به إن لم يفعل أحد: تحتاج الهوية دائمًا إلى الحقين معًا.
     */
    close(alarm: AlarmRef | Id, options?: CloseOptions): Promise<void>;

    /**
     * The open alarms that fit, the most urgent first. Without `limit` all of them; more than 1,000 are refused with
     * `scr.api.too_many_results`.
     * @i18n fr Les alarmes ouvertes qui correspondent, les plus urgentes d'abord.
     * @i18n ar الإنذارات المفتوحة المطابقة، الأكثر إلحاحًا أولًا.
     */
    query(filter?: AlarmQuery): Promise<AlarmInfo[]>;
  }

  export interface AlarmRef {
    readonly id: string;
  }

  export interface NewAlarm {
    /** @minLength 1 @maxLength 200 */
    title: string;
    /** 1 to 1000, a lower number is more urgent: below 100 is critical, unless the site has other bands. @integer @minimum 1 @maximum 1000 */
    priority: number;
    /** The device it is about. Left out: an alarm of the system. */
    source?: DeviceRef;
  }

  export interface CloseOptions {
    /** @minLength 1 @maxLength 2000 */
    report?: string;
  }

  export interface AlarmQuery {
    /** @maxItems 5 */
    states?: Exclude<AlarmState, "closed">[];
    /** The lowest number, so the most urgent. @integer @minimum 1 @maximum 1000 */
    minPriority?: number;
    /** The highest number, so the least urgent. @integer @minimum 1 @maximum 1000 */
    maxPriority?: number;
    rule?: AlarmRuleKey;
    /** Places, with everything in them. @maxItems 100 */
    locations?: (LocationName | Id)[];
    /** At most this many, the most urgent ones. @integer @minimum 1 @maximum 1000 */
    limit?: number;
  }

  export type AlarmState = "active" | "acknowledged" | "activeResolved" | "resolved" | "shelved" | "closed";

  export interface AlarmInfo extends AlarmRef {
    readonly title: string;
    readonly rule: string;
    readonly priority: number;
    readonly state: AlarmState;
    readonly source: EntityInfo;
    readonly raisedAt: Time;
    /** How often it happened. */
    readonly count: number;
  }

  // ----------------------------------------------------------------------------------------- events, messages, notifications

  /**
   * Events of the script's own. Each is declared in the script, with its title, severity and the fields of its payload.
   * @i18n fr Événements propres au script, déclarés dans celui-ci avec leur titre, leur gravité et les champs de leur contenu.
   * @i18n ar أحداث خاصة بالبرنامج النصي، تُعلَن فيه بعنوانها وخطورتها وحقول محتواها.
   */
  export const events: Events;

  export interface Events {
    /**
     * Emits an event. It appears as `script.<key of the script>.<name>` and can start alarm rules, automations and other scripts.
     * It is done once the event is in the log. 60 a minute, at most 60 at once after a quiet time, otherwise `scr.limit.events`. A field that holds data about a person is declared as such.
     * @param name The name it is declared with. @pattern ^[a-z][a-zA-Z0-9]{0,62}$
     * @param payload The fields it is declared with. At most 16 KB as JSON.
     * @i18n fr Émet un événement, qui peut lancer des règles d'alarme, des automatisations et d'autres scripts.
     * @i18n ar يصدر حدثًا يمكنه تشغيل قواعد الإنذار والأتمتة وبرامج نصية أخرى.
     */
    emit(name: string, payload?: { [field: string]: boolean | number | string }): Promise<void>;
  }

  /**
   * Messages between the scripts of the site. They are not stored: a script that does not run misses them.
   * @i18n fr Messages entre les scripts du site. Ils ne sont pas conservés : un script à l'arrêt les manque.
   * @i18n ar رسائل بين البرامج النصية في الموقع. لا تُحفظ: البرنامج النصي المتوقف يفوته ما أُرسل.
   */
  export const messages: Messages;

  export interface Messages {
    /**
     * Sends to every other script that listens on the channel. 600 a minute, at most 100 at once after a quiet time, otherwise `scr.limit.messages`.
     * @param channel @minLength 1 @maxLength 100
     * @param payload At most 64 KB as JSON.
     * @i18n fr Envoie à tous les autres scripts à l'écoute du canal.
     * @i18n ar يرسل إلى كل برنامج نصي آخر يستمع إلى القناة.
     */
    publish(channel: string, payload: Json): Promise<void>;
  }

  /**
   * Messages to people.
   * @i18n fr Messages aux personnes.
   * @i18n ar رسائل إلى الأشخاص.
   */
  export const notify: Notify;

  export interface Notify {
    /**
     * Hands a message over to be sent. It does not wait until the message has arrived. It goes after those of alarms, whatever its priority.
     * 10 a minute, otherwise `scr.limit.notifications`. When none of those named can be reached, `scr.notify.nobody`.
     * @i18n fr Remet un message à envoyer, sans attendre qu'il soit arrivé.
     * @i18n ar يسلّم رسالة للإرسال دون انتظار وصولها.
     */
    send(message: NewNotification): Promise<void>;
  }

  export interface NewNotification {
    /** Who gets it. No plain addresses: an address belongs to a user or a contact of the site. */
    to: {
      /** Ids or sign-in names. @maxItems 100 */
      users?: string[];
      /** Ids or names. @maxItems 100 */
      groups?: string[];
      /** Ids or names. @maxItems 100 */
      contacts?: string[];
      /** Whoever is on duty. Ids or names. @maxItems 100 */
      rosters?: string[];
    };
    /** Left out: what each of them has chosen. @maxItems 3 */
    channels?: ("email" | "sms" | "push")[];
    /** @minLength 1 @maxLength 200 */
    subject: string;
    /** @minLength 1 @maxLength 4000 */
    body: string;
    /** `normal` when left out. */
    priority?: "low" | "normal" | "high" | "critical";
  }

  // ------------------------------------------------------------------------------------------------------------- HTTP

  /**
   * Requests to other systems, only to the addresses the site has entered for this script.
   * @i18n fr Requêtes vers d'autres systèmes, uniquement vers les adresses que le site a prévues pour ce script.
   * @i18n ar طلبات إلى أنظمة أخرى، فقط إلى العناوين التي أدخلها الموقع لهذا البرنامج النصي.
   */
  export const http: Http;

  export interface Http {
    /**
     * Sends a request. The node adds the secrets of the entry; the script never sees them. An answer with an error status does not throw.
     * @param url Starts with the address of an entry the script declares. @minLength 1 @maxLength 2000
     * @example const answer = await http.fetch("https://weather.example.com/v1/now"); if (answer.ok) { const now = await answer.json(); }
     * @i18n fr Envoie une requête. Le nœud ajoute les secrets de l'entrée ; le script ne les voit jamais.
     * @i18n ar يرسل طلبًا. تضيف العقدة أسرار المدخل ولا يراها البرنامج النصي أبدًا.
     */
    fetch(url: string, init?: HttpInit): Promise<HttpResponse>;
  }

  export interface HttpInit {
    /** `GET` when left out; the entry says which are allowed. */
    method?: "GET" | "HEAD" | "POST" | "PUT" | "PATCH" | "DELETE";
    /** One that the entry sets itself is refused. */
    headers?: { [name: string]: string };
    /** A text is sent as it is, anything else as JSON. At most 1 MB. */
    body?: Json;
    /** 30 when left out. @integer @minimum 1 @maximum 30 */
    timeoutSeconds?: number;
  }

  export interface HttpResponse {
    /** Whether the status is 200 to 299. */
    readonly ok: boolean;
    readonly status: number;
    /** With names in lower case; without cookies. */
    readonly headers: { readonly [name: string]: string };
    text(): Promise<string>;
    json<T = Json>(): Promise<T>;
  }

  // ---------------------------------------------------------------------------------------------------------- storage

  /**
   * What the script keeps, also across versions and restarts: 10 MB, each value at most 256 KB as JSON. Not for secrets.
   * @i18n fr Ce que le script conserve, y compris entre versions et redémarrages : 10 Mo, 256 Ko par valeur. Pas pour les secrets.
   * @i18n ar ما يحتفظ به البرنامج النصي عبر الإصدارات وإعادة التشغيل: 10 ميغابايت، و256 كيلوبايت لكل قيمة. ليس للأسرار.
   */
  export const storage: Storage;

  export interface Storage {
    /**
     * The value, or null when there is none.
     * @param key @minLength 1 @maxLength 200
     * @i18n fr La valeur, ou null s'il n'y en a pas.
     * @i18n ar القيمة، أو null إن لم توجد.
     */
    get<T = Json>(key: string): Promise<T | null>;
    /**
     * Writes the value. It is kept when the call returns.
     * @param key @minLength 1 @maxLength 200
     * @i18n fr Écrit la valeur. Elle est conservée au retour de l'appel.
     * @i18n ar يكتب القيمة، وتكون محفوظة عند عودة الاستدعاء.
     */
    set(key: string, value: Json): Promise<void>;
    /**
     * Removes the value. None there is fine.
     * @param key @minLength 1 @maxLength 200
     * @i18n fr Supprime la valeur, si elle existe.
     * @i18n ar يحذف القيمة إن وُجدت.
     */
    delete(key: string): Promise<void>;
    /**
     * The keys that start with the prefix, in order. At most 1,000 from `after` on.
     * @param prefix @maxLength 200
     * @i18n fr Les clés qui commencent par le préfixe, dans l'ordre. Au plus 1 000 à partir de `after`.
     * @i18n ar المفاتيح التي تبدأ بالبادئة مرتّبةً، 1000 على الأكثر بعد `after`.
     */
    list(prefix?: string, options?: ListOptions): Promise<string[]>;
  }

  export interface ListOptions {
    /** Goes on behind this key. @minLength 1 @maxLength 200 */
    after?: string;
  }

  // ------------------------------------------------------------------------------------------------------ automations

  /**
   * The automations of the site that are made to be called and that the identity may start. They act as their own identity.
   * 60 starts a minute, at most 60 at once after a quiet time, otherwise `scr.limit.automations`.
   * @i18n fr Les automatisations du site que l'identité peut lancer.
   * @i18n ar عمليات الأتمتة التي يحق للهوية تشغيلها.
   */
  export const automations: Automations;

  export interface Automations {
    /**
     * Starts an automation and goes on.
     * @i18n fr Lance une automatisation sans attendre la fin.
     * @i18n ar يشغّل أتمتة ويتابع دون انتظار.
     */
    start(automation: AutomationKey | Id, parameters?: { [name: string]: Json }): Promise<AutomationRun>;
    /**
     * Starts an automation and waits until it has ended.
     * @i18n fr Lance une automatisation et attend sa fin.
     * @i18n ar يشغّل أتمتة وينتظر انتهاءها.
     */
    run(automation: AutomationKey | Id, parameters?: { [name: string]: Json }, options?: RunOptions): Promise<AutomationResult>;
  }

  export interface AutomationRun {
    readonly run: string;
  }

  export interface RunOptions {
    /** How long to wait; 60 when left out. After that `scr.api.timeout`; the run goes on. @integer @minimum 1 @maximum 900 */
    timeoutSeconds?: number;
  }

  export interface AutomationResult extends AutomationRun {
    readonly succeeded: boolean;
    readonly error: { readonly code: string; readonly message: string } | null;
  }

  // -------------------------------------------------------------------------------------------------- virtual devices

  /**
   * Devices that exist only through this script, e.g. a counter. They appear like any device and count for the licence by their type. They take no commands.
   * While the script does not run they cannot be reached, and when it is deleted they go with it. The identity needs the right `devices.virtual.script` for the place of the device.
   * At most 200 devices, otherwise `scr.limit.devices`; 60 changes a minute, otherwise `scr.limit.device_changes`; 600 values and states a minute, otherwise `scr.limit.device_values`.
   * @i18n fr Appareils qui n'existent que par ce script, par ex. un compteur. Ils apparaissent comme tout appareil, comptent pour la licence selon leur type et ne reçoivent pas de commandes.
   * @i18n ar أجهزة لا توجد إلا بهذا البرنامج النصي، مثل عدّاد. تظهر كأي جهاز وتُحتسب في الترخيص حسب نوعها ولا تستقبل أوامر.
   */
  export const virtual: Virtual;

  export interface Virtual {
    /**
     * Adds the device, or gives it this name and place when the script has one with this id. A name that a person gave it stays.
     * Another type is refused (`scr.virtual.other_type`): remove the device first. Its properties are unknown until they are set.
     * @i18n fr Ajoute l'appareil, ou le modifie si le script en a déjà un avec cet identifiant.
     * @i18n ar يضيف الجهاز، أو يعدّله إن كان للبرنامج النصي جهاز بهذا المعرّف.
     */
    define(device: VirtualDevice): Promise<Device>;
    /**
     * Sets a property. The value has to fit the type of the device. It is done once the value is in the log.
     * @param id The id it is defined with. @pattern ^[a-zA-Z0-9][a-zA-Z0-9._-]{0,99}$
     * @param property Capability and property, e.g. `measurement.value`. @minLength 1 @maxLength 200
     * @i18n fr Définit une propriété. La valeur doit convenir au type de l'appareil.
     * @i18n ar يضبط خاصية. يجب أن تناسب القيمة نوع الجهاز.
     */
    set(id: string, property: string, value: Json): Promise<void>;
    /**
     * Says whether the device can be reached. It is `online` once defined.
     * @param id The id it is defined with. @pattern ^[a-zA-Z0-9][a-zA-Z0-9._-]{0,99}$
     * @i18n fr Indique si l'appareil est joignable. Il est `online` dès sa définition.
     * @i18n ar يحدّد إن كان الجهاز متصلًا. يكون `online` بعد تعريفه.
     */
    health(id: string, connectivity: Exclude<Connectivity, "unknown">): Promise<void>;
    /**
     * Removes the device. None there is fine. A device the script no longer defines stays until it is removed.
     * @param id The id it is defined with. @pattern ^[a-zA-Z0-9][a-zA-Z0-9._-]{0,99}$
     * @i18n fr Supprime l'appareil, s'il existe. Un appareil que le script ne définit plus reste jusqu'à sa suppression.
     * @i18n ar يحذف الجهاز إن وُجد. الجهاز الذي لم يعد البرنامج النصي يعرّفه يبقى حتى يُحذف.
     */
    remove(id: string): Promise<void>;
  }

  export interface VirtualDevice {
    /** Chosen by the script, and its own: two scripts can use the same one. @pattern ^[a-zA-Z0-9][a-zA-Z0-9._-]{0,99}$ */
    id: string;
    /** @minLength 1 @maxLength 200 */
    name: string;
    type: TypeName;
    location: LocationName | Id;
  }

  // ------------------------------------------------------------------------------------------------------------- time

  /**
   * Time, calendars and timers.
   * @i18n fr Heure, calendriers et minuteries.
   * @i18n ar الوقت والتقاويم والمؤقّتات.
   */
  export const time: TimeApi;

  export interface TimeApi {
    /**
     * The time now.
     * @i18n fr L'heure actuelle.
     * @i18n ar الوقت الآن.
     */
    now(): Date;
    /**
     * Whether a calendar of the site is active now.
     * @i18n fr Indique si un calendrier du site est actif en ce moment.
     * @i18n ar هل تقويم الموقع نشط الآن.
     */
    inSchedule(calendar: CalendarKey): Promise<boolean>;
    /**
     * A time as the clock on the wall shows it.
     * @param zone e.g. `Europe/Paris`. Left out: the zone of the site. @minLength 1 @maxLength 100
     * @param at Left out: now.
     * @i18n fr Une heure telle que l'affiche l'horloge murale.
     * @i18n ar الوقت كما تظهره ساعة الحائط.
     */
    zoned(zone?: string, at?: Time | Date): Promise<ZonedTime>;
    /** Calls the function once. Timers end with the version of the script. At most 100 at a time. */
    setTimeout(callback: () => void | Promise<void>, milliseconds: number): number;
    /** Calls the function again and again. */
    setInterval(callback: () => void | Promise<void>, milliseconds: number): number;
    clearTimeout(timer: number): void;
    clearInterval(timer: number): void;
  }

  export interface ZonedTime {
    readonly zone: string;
    readonly year: number;
    /** 1 to 12. */
    readonly month: number;
    readonly day: number;
    readonly hour: number;
    readonly minute: number;
    readonly second: number;
    /** 1 is Monday, 7 is Sunday. */
    readonly weekday: number;
    readonly offsetMinutes: number;
  }

  // -------------------------------------------------------------------------------------------------- log and errors

  /**
   * The console of the script and the log of the site. Do not log secrets.
   * @i18n fr La console du script et le journal du site. N'y écrivez pas de secrets.
   * @i18n ar وحدة تحكم البرنامج النصي وسجل الموقع. لا تكتب فيهما أسرارًا.
   */
  export const log: Log;

  export interface Log {
    debug(...values: unknown[]): void;
    info(...values: unknown[]): void;
    warn(...values: unknown[]): void;
    error(...values: unknown[]): void;
  }

  /**
   * What every refused or failed call throws.
   * @example try { await commands.send(door, "openable.open"); } catch (e) { if (e instanceof WatchpointError && e.code === "scr.api.forbidden") { … } }
   * @i18n fr Ce que lève tout appel refusé ou échoué.
   * @i18n ar ما يرميه كل استدعاء مرفوض أو فاشل.
   */
  export class WatchpointError extends Error {
    private constructor();
    /** Stays the same in every language, e.g. `scr.api.forbidden`. */
    readonly code: string;
    /** More about it, e.g. the members of an argument that do not fit; null when there is nothing. */
    readonly details: Json;
  }
}
