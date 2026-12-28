using System.Runtime.CompilerServices;

namespace Watchpoint.Testing.Api.Module;

/// <summary>Compiled into every test project that hosts the API: its hosts answer what their endpoints name, or the test fails (spec API §5.7).</summary>
internal static class AnswerTypesModule
{
    [ModuleInitializer]
    internal static void Check() => AnswerTypes.Check();
}
