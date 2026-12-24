namespace Watchpoint.Files.Contracts;

/// <summary>A kind of file a module stores; a file can only be stored in a registered category (spec FIL §4).</summary>
/// <param name="Code">The dotted code, e.g. <c>synoptic.plan</c>.</param>
/// <param name="OwnerModule">The owning module.</param>
/// <param name="MaxFileBytes">The largest file.</param>
/// <param name="AllowedContentTypes">The media types, lower case.</param>
/// <param name="DefaultRetention">How long a file is kept; <see langword="null"/> while referenced.</param>
/// <param name="Sensitive">Downloads are audited and signed URLs are short.</param>
/// <param name="Replicated">Copied to the other nodes (M9).</param>
/// <param name="QuotaBytes">The most all files of the category may take; <see langword="null"/> for no limit.</param>
public sealed record FileCategory(string Code, string OwnerModule, long MaxFileBytes, IReadOnlySet<string> AllowedContentTypes,
    TimeSpan? DefaultRetention = null, bool Sensitive = false, bool Replicated = true, long? QuotaBytes = null);
