namespace Watchpoint.Scripting.Contracts;

/// <summary>One compiled module of a script (SCR §4 <c>Deploy</c>).</summary>
/// <param name="Specifier">A file of the script (<c>main.js</c>, <c>lib/util.js</c>) or a site library (<c>@site/&lt;lib&gt;</c>).</param>
/// <param name="Code">The compiled JavaScript (ES module).</param>
/// <param name="SourceMap">Its source map (stack traces are mapped back to TypeScript), or empty.</param>
public sealed record ScriptModuleSource(string Specifier, string Code, string SourceMap = "");
