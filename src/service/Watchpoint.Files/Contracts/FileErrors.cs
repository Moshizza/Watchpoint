namespace Watchpoint.Files.Contracts;

/// <summary>Error codes of the file store (spec FIL §10).</summary>
public static class FileErrors
{
    /// <summary>No such file.</summary>
    public const string FileNotFound = "files.file.not_found";

    /// <summary>The file cannot be deleted: something references it.</summary>
    public const string FileReferenced = "files.file.referenced";

    /// <summary>The category is not registered.</summary>
    public const string CategoryUnknown = "files.category.unknown";

    /// <summary>The file is larger than its category allows.</summary>
    public const string SizeTooLarge = "files.size.too_large";

    /// <summary>The category does not take this type.</summary>
    public const string TypeNotAllowed = "files.content.type_not_allowed";

    /// <summary>The bytes are not of the declared type.</summary>
    public const string TypeMismatch = "files.content.type_mismatch";

    /// <summary>A validator refused the file; the <c>check</c> argument says which check.</summary>
    public const string ContentInvalid = "files.content.invalid";

    /// <summary>The scanner found a threat.</summary>
    public const string Infected = "files.content.infected";

    /// <summary>The scanner did not answer and uploads are refused then.</summary>
    public const string ScannerUnavailable = "files.scanner.unavailable";

    /// <summary>The requested part is outside the file.</summary>
    public const string RangeInvalid = "files.content.range_invalid";

    /// <summary>The category's quota is used up.</summary>
    public const string QuotaExceeded = "files.quota.exceeded";

    /// <summary>Not enough free disk space.</summary>
    public const string DiskFull = "files.disk.full";

    /// <summary>No such upload session of this user.</summary>
    public const string UploadNotFound = "files.upload.not_found";

    /// <summary>The chunk does not fit the upload.</summary>
    public const string UploadRangeInvalid = "files.upload.range_invalid";

    /// <summary>The upload is being completed: ask again shortly.</summary>
    public const string UploadCompleting = "files.upload.completing";

    /// <summary>Not every byte has arrived.</summary>
    public const string UploadIncomplete = "files.upload.incomplete";

    /// <summary>The bytes are not those the client announced.</summary>
    public const string UploadHashMismatch = "files.upload.hash_mismatch";

    /// <summary>The user has too many unfinished uploads.</summary>
    public const string UploadTooMany = "files.upload.too_many";

    /// <summary>The person has too many downloads running (argument <c>max</c>).</summary>
    public const string DownloadTooMany = "files.download.too_many";

    /// <summary>The address was not signed here for this file.</summary>
    public const string InvalidSignature = "files.url.invalid_signature";

    /// <summary>The address has expired.</summary>
    public const string UrlExpired = "files.url.expired";

    /// <summary>The content is lost on the node that stored it.</summary>
    public const string BlobMissing = "files.blob.missing";

    /// <summary>The content is on another node.</summary>
    public const string BlobElsewhere = "files.blob.elsewhere";
}
