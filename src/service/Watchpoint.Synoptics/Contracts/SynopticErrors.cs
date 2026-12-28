namespace Watchpoint.Synoptics.Contracts;

/// <summary>The error codes of synoptics (spec SYN §13).</summary>
public static class SynopticErrors
{
    /// <summary>There is no such plan, or nothing of it is for this user (args <c>id</c>).</summary>
    public const string NotFound = "synoptics.document.not_found";

    /// <summary>The document does not satisfy the schema or a structural rule (args <c>reason</c>).</summary>
    public const string DocumentInvalid = "synoptics.document.invalid";

    /// <summary>The document is over a limit (args <c>limit</c>, <c>max</c>, <c>actual</c>).</summary>
    public const string DocumentTooLarge = "synoptics.document.too_large";

    /// <summary>The document was written by a newer version (args <c>version</c>, <c>max</c>).</summary>
    public const string VersionUnsupported = "synoptics.document.version_unsupported";

    /// <summary>A device does not exist (args <c>id</c>).</summary>
    public const string DeviceMissing = "synoptics.binding.device_missing";

    /// <summary>A location does not exist (args <c>id</c>).</summary>
    public const string LocationMissing = "synoptics.binding.location_missing";

    /// <summary>A file does not exist, or is not of the kind the document needs (args <c>id</c>).</summary>
    public const string FileMissing = "synoptics.binding.file_missing";

    /// <summary>A linked synoptic does not exist (args <c>id</c>).</summary>
    public const string SynopticMissing = "synoptics.binding.synoptic_missing";

    /// <summary>The smart symbol that was asked for does not exist (args <c>id</c>).</summary>
    public const string SymbolNotFound = "synoptics.symbol.not_found";

    /// <summary>A smart symbol does not exist (args <c>id</c>).</summary>
    public const string SymbolMissing = "synoptics.binding.symbol_missing";

    /// <summary>An automation does not exist (args <c>id</c>).</summary>
    public const string AutomationMissing = "synoptics.binding.automation_missing";

    /// <summary>The device type has no such property (args <c>property</c>).</summary>
    public const string PropertyUnknown = "synoptics.binding.property_unknown";

    /// <summary>A command does not exist on the device type, or its arguments do not fit (args <c>command</c>, <c>reason</c>).</summary>
    public const string CommandInvalid = "synoptics.binding.command_invalid";

    /// <summary>An expression of an appearance rule does not compile (args <c>diagnostic</c>, <c>start</c>, <c>length</c>).</summary>
    public const string ExpressionInvalid = "synoptics.expression.invalid";

    /// <summary>An address is not on the allow-list.</summary>
    public const string UrlNotAllowed = "synoptics.url.not_allowed";

    /// <summary>A file cannot be a background (args <c>reason</c>: <c>type</c> or <c>broken</c>).</summary>
    public const string BackgroundUnsupported = "synoptics.background.unsupported";

    /// <summary>A background is over a limit (args <c>limit</c> and the sizes).</summary>
    public const string BackgroundTooLarge = "synoptics.background.too_large";

    /// <summary>Warning: a device is outside the location of the document.</summary>
    public const string OutsideLocation = "synoptics.warning.outside_location";

    /// <summary>Warning: two device symbols cover each other (args <c>other</c>).</summary>
    public const string SymbolsOverlap = "synoptics.warning.symbols_overlap";

    /// <summary>Warning: a text lacks a language the name of the document has (args <c>language</c>).</summary>
    public const string TranslationMissing = "synoptics.warning.translation_missing";

    /// <summary>Warning: a symbol is smaller than 16 px at the default zoom.</summary>
    public const string SymbolTooSmall = "synoptics.warning.symbol_too_small";

    /// <summary>An instance of a smart symbol does not fill one of its slots (args <c>slot</c>).</summary>
    public const string SlotEmpty = "synoptics.warning.slot_empty";

    /// <summary>A smart symbol has a slot that published plans do not fill (args <c>plans</c>, how many).</summary>
    public const string SlotEmptyInPlans = "synoptics.warning.slot_empty_in_plans";

    /// <summary>A smart symbol that is deleted is used by published plans (args <c>plans</c>, how many).</summary>
    public const string SymbolInUse = "synoptics.warning.symbol_in_use";
}
