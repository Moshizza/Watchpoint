using System.Text.Json;
using Watchpoint.Model.Documents.Library;

namespace Watchpoint.Integrations.Contracts;

/// <summary>JSON form of the package problems in the column <c>packages.problems</c>.</summary>
public static class PackageJson
{
    /// <summary>Writes a list of problems.</summary>
    /// <param name="writer">The writer.</param>
    /// <param name="problems">The problems.</param>
    public static void Write(Utf8JsonWriter writer, IReadOnlyList<DocumentProblem> problems)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(problems);
        writer.WriteStartArray();
        foreach (var problem in problems)
        {
            writer.WriteStartObject();
            writer.WriteString("severity", problem.Severity == ProblemSeverity.Error ? "error" : "warning");
            writer.WriteString("source", problem.SourcePath);
            writer.WriteString("path", problem.JsonPath);
            writer.WriteString("code", problem.Code.Value);
            writer.WriteStartObject("args");
            foreach (var (key, value) in problem.Args)
            {
                writer.WritePropertyName(key);
                WriteValue(writer, value);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    /// <summary>The camelCase name of a state.</summary>
    /// <param name="state">The state.</param>
    /// <returns>The name, e.g. <c>active</c>.</returns>
    public static string StateName(PackageState state) => state switch
    {
        PackageState.Found => "found",
        PackageState.Invalid => "invalid",
        PackageState.Verified => "verified",
        PackageState.Active => "active",
        PackageState.Disabled => "disabled",
        _ => "removed",
    };

    private static void WriteValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case string text:
                writer.WriteStringValue(text);
                break;
            case bool flag:
                writer.WriteBooleanValue(flag);
                break;
            case int or long or short or byte:
                writer.WriteNumberValue(Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture));
                break;
            case double or float or decimal:
                writer.WriteNumberValue(Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture));
                break;
            case IEnumerable<string> list:
                writer.WriteStartArray();
                foreach (var item in list)
                {
                    writer.WriteStringValue(item);
                }

                writer.WriteEndArray();
                break;
            default:
                writer.WriteStringValue(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture));
                break;
        }
    }
}
