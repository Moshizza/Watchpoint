using System.Text.Json;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Documents;

namespace Watchpoint.Integrations.Contracts;

/// <summary>An alarm rule template that a package brings (<c>rules/*.json</c>, spec ALM §4.4).</summary>
/// <param name="Package">The package.</param>
/// <param name="Version">Its version.</param>
/// <param name="Document">The document; its format is the alarms module's.</param>
public sealed record PackageRuleTemplate(PackageId Package, SemVersion Version, JsonElement Document);

/// <summary>Reads the alarm rule templates of a package while it is verified (spec IRT §4.3), so that one the alarms cannot read refuses the package. Implemented by the host.</summary>
public interface IPackageRuleCheck
{
    /// <summary>Reads a template.</summary>
    /// <param name="document">The document.</param>
    /// <returns>Why the alarms cannot use it; <see langword="null"/> when they can.</returns>
    string? WhyUnusable(JsonElement document);
}
