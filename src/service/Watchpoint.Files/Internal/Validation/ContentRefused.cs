using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Files.Internal.Validation;

internal static class ContentRefused
{
    /// <summary>A refusal that names the check, so the user learns what to change.</summary>
    public static Error By(string check) => Error.Unprocessable(FileErrors.ContentInvalid, ("check", check));
}
