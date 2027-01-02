namespace Watchpoint.Scripting.Contracts;

/// <summary>The licence gate of scripting (LIC, feature <c>opt.scripting</c>, SCR §6). Without one, deployment is refused; on a restricted site what was published goes on (LIC §10).</summary>
public interface IScriptingLicence
{
    /// <summary>Gets whether the site's licence has <c>opt.scripting</c>.</summary>
    bool IsScriptingLicensed { get; }
}
