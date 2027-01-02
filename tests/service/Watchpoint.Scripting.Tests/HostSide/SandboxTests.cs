extern alias scripthost;

using Microsoft.ClearScript;
using scripthost::Watchpoint.ScriptHost.Compiler;
using scripthost::Watchpoint.ScriptHost.Isolates;
using Shouldly;
using Xunit;

namespace Watchpoint.Scripting.Tests.HostSide;

/// <summary>SCR-U-006…SCR-U-010: isolate creation flags, lockdown and module loader restrictions (SCR §5).</summary>
public sealed class SandboxTests : IDisposable
{
    private readonly PoolHarness _host = new();

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task SCR_U_006_Eval_and_the_Function_constructors_are_disabled()
    {
        var deployed = await _host.DeployAsync("s1", 1, """
            import { on } from "watchpoint";
            const attempts = {
              eval: () => eval("1 + 1"),
              indirectEval: () => (0, globalThis.eval)("1 + 1"),
              Function: () => new Function("return 1")(),
              functionCtor: () => (function () {}).constructor("return 1")(),
              asyncCtor: () => (async function () {}).constructor("return 1"),
              generatorCtor: () => (function* () {}).constructor("yield 1"),
              asyncGeneratorCtor: () => (async function* () {}).constructor("yield 1"),
            };
            on.check((name) => {
              try { attempts[name](); return "allowed"; } catch (e) { return e instanceof EvalError ? "denied" : "other:" + e; }
            });
            export function functionStillWorks() { return [typeof Function, (() => 1) instanceof Function, [1, 2].map((x) => x * 2)]; }
            """);
        deployed.Ok.ShouldBeTrue();
        var check = System.Text.Json.JsonDocument.Parse(deployed.Handlers[0]).RootElement.GetProperty("id").GetString()!;

        foreach (var name in new[] { "eval", "indirectEval", "Function", "functionCtor", "asyncCtor", "generatorCtor", "asyncGeneratorCtor" })
        {
            var result = await _host.InvokeAsync("s1", check, $"\"{name}\"");
            result.Result.ShouldBe("\"denied\"", name);
        }

        (await _host.InvokeAsync("s1", "export:functionStillWorks")).Result.ShouldBe("[\"function\",true,[2,4]]");
    }

    [Fact]
    public async Task SCR_U_007_The_bindings_object_exposes_only_its_script_members_and_no_reflection()
    {
        (await _host.DeployAsync("s1", 1, """
            import { on } from "watchpoint";
            // The bindings are captured by the runtime's closure: not reachable from the global object or the API objects.
            export function probe() {
              const found = [];
              for (const name of Object.getOwnPropertyNames(globalThis)) {
                const v = globalThis[name];
                if (v && typeof v === "object" && typeof v.Call === "function") found.push(name);
              }
              return found;
            }
            """)).Ok.ShouldBeTrue();
        (await _host.InvokeAsync("s1", "export:probe")).Result.ShouldBe("[]");

        // The bindings type shows script code only its marked members; nothing else of .NET (GetType, ToString…) is visible.
        var type = typeof(ApiBindings);
        var usage = (DefaultScriptUsageAttribute)Attribute.GetCustomAttribute(type, typeof(DefaultScriptUsageAttribute))!;
        usage.Access.ShouldBe(ScriptAccess.None);
        type.GetMethods()
            .Where(m => m.GetCustomAttributes(typeof(ScriptMemberAttribute), false).Length > 0)
            .Select(m => m.Name).Order()
            .ShouldBe(["Call", "ClearTimer", "Crypto", "Done", "Log", "SetTimer", "TimerFailed"]);
        type.GetProperties().ShouldBeEmpty();

        // @wp/crypto goes through the bindings and works.
        (await _host.DeployAsync("s2", 1, "import { sha256 } from \"@wp/crypto\"; export function digest() { return sha256(\"abc\"); }")).Ok.ShouldBeTrue();
        (await _host.InvokeAsync("s2", "export:digest")).Result.ShouldBe("\"ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad\"");
    }

    [Fact]
    public async Task SCR_U_008_No_host_objects_or_engine_extras_on_the_global_object()
    {
        (await _host.DeployAsync("s1", 1, """
            export function globals() {
              return Object.getOwnPropertyNames(globalThis).sort();
            }
            export function engineInternal() {
              // ClearScript's own JavaScript helpers (non-configurable): plain JS functions, not a host object.
              return [typeof EngineInternal, EngineInternal.isHostObject(EngineInternal)];
            }
            """)).Ok.ShouldBeTrue();
        var globals = System.Text.Json.JsonSerializer.Deserialize<string[]>((await _host.InvokeAsync("s1", "export:globals")).Result)!;
        string[] standard =
        [
            "Object", "Function", "Array", "Number", "parseFloat", "parseInt", "Infinity", "NaN", "undefined", "Boolean", "String", "Symbol",
            "Date", "Promise", "RegExp", "Error", "AggregateError", "EvalError", "RangeError", "ReferenceError", "SyntaxError", "TypeError",
            "URIError", "globalThis", "JSON", "Math", "Intl", "ArrayBuffer", "Uint8Array", "Int8Array", "Uint16Array", "Int16Array",
            "Uint32Array", "Int32Array", "BigUint64Array", "BigInt64Array", "Uint8ClampedArray", "Float32Array", "Float64Array", "Float16Array",
            "DataView", "Map", "BigInt", "Set", "Iterator", "WeakMap", "WeakSet", "Proxy", "Reflect", "FinalizationRegistry", "WeakRef",
            "decodeURI", "decodeURIComponent", "encodeURI", "encodeURIComponent", "escape", "unescape", "eval", "isFinite", "isNaN",
            "SuppressedError", "DisposableStack", "AsyncDisposableStack",
            // The runtime's own (JavaScript) timers and console.
            "setTimeout", "setInterval", "clearTimeout", "clearInterval", "console",
            "EngineInternal",
        ];
        globals.Except(standard).ShouldBeEmpty();
        globals.ShouldNotContain("WebAssembly");
        globals.ShouldNotContain("SharedArrayBuffer");
        globals.ShouldNotContain("require");
        (await _host.InvokeAsync("s1", "export:engineInternal")).Result.ShouldBe("[\"object\",false]");
    }

    [Fact]
    public async Task SCR_U_009_Scripts_import_their_files_site_libraries_and_bundled_utilities()
    {
        var files = PoolHarness.Files(
            """
            import { double } from "./lib/math.js";
            import { triple } from "./lib/more";
            import { greet } from "@site/greetings";
            import { parse, stringify } from "@wp/csv";
            import { addMinutes, formatISO } from "@wp/date";
            import { hmacSha256 } from "@wp/crypto";
            import { log } from "watchpoint";
            export function run() {
              log.info("running");
              return {
                math: double(2) + triple(1),
                site: greet("bob"),
                csv: parse("a,b\n1,\"x,y\"", { header: true }),
                csvOut: stringify([["a", "b,c"]]),
                date: formatISO(addMinutes(new Date(Date.UTC(2026, 0, 1)), 90)),
                hmac: hmacSha256("key", "data").substring(0, 8),
              };
            }
            """,
            ("lib/math.js", "export const double = (x) => x * 2;"),
            ("lib/more.js", "import { double } from \"./math.js\"; export const triple = (x) => double(x) + x;"),
            ("@site/greetings", "export const greet = (n) => `hello ${n}`;"));
        var deployed = await _host.DeployAsync("s1", 1, files);
        deployed.Ok.ShouldBeTrue(deployed.Error?.Message);

        var result = await _host.InvokeAsync("s1", "export:run");
        result.Ok.ShouldBeTrue(result.Error?.Message);
        result.Result.ShouldBe("""{"math":7,"site":"hello bob","csv":[{"a":"1","b":"x,y"}],"csvOut":"a,\"b,c\"","date":"2026-01-01T01:30:00.000Z","hmac":"5031fe3d"}""");
        _host.Logs.ShouldContain(l => l.Message == "running" && l.ScriptId == "s1");
    }

    [Theory]
    [InlineData("import fs from \"fs\";")]
    [InlineData("import x from \"node:fs\";")]
    [InlineData("import x from \"https://example.com/x.js\";")]
    [InlineData("import x from \"/etc/passwd\";")]
    [InlineData("import x from \"../outside.js\";")]
    [InlineData("import x from \"./missing.js\";")]
    [InlineData("import x from \"@site/unknown\";")]
    [InlineData("import x from \"lodash\";")]
    public async Task SCR_U_010_Module_loader_refuses_anything_else(string import)
    {
        var result = await _host.DeployAsync("s1", 1, import + "\nexport const y = 1;");
        result.Ok.ShouldBeFalse();
        result.Error.Message.ShouldContain(ModuleLoader.NotAllowed);
    }

    [Fact]
    public void SCR_U_010_Site_libraries_cannot_import_script_files_and_paths_cannot_escape()
    {
        var loader = new ModuleLoader(new Dictionary<string, string> { ["main.js"] = "", ["a/b.js"] = "", ["@site/lib"] = "" }, _ => new object());
        loader.Resolve("a/b.js", "../main.js").ShouldBe("main.js");
        loader.Resolve("a/b.js", "../../main.js").ShouldBeNull();
        loader.Resolve("@site/lib", "./main.js").ShouldBeNull();
        loader.Resolve("main.js", "./a/b").ShouldBe("a/b.js");
        loader.Resolve("main.js", "@site/lib").ShouldBe("@site/lib");
        loader.Resolve("main.js", "main.js").ShouldBeNull();
    }
}
