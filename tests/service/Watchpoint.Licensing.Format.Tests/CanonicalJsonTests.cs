using Shouldly;
using Xunit;

namespace Watchpoint.Licensing.Format.Tests;

public class CanonicalJsonTests
{
    [Fact]
    public void LIC_U_001_Object_members_sorted_by_UTF16_code_unit()
    {
        CanonicalJson.Canonicalize("""{"b":1,"a":2,"\u00e9":3}""").ShouldBe("""{"a":2,"b":1,"é":3}""");
    }

    [Fact]
    public void LIC_U_001_Whitespace_removed()
    {
        CanonicalJson.Canonicalize("  {  \"a\" : [ 1 , 2 , 3 ]  }  ").ShouldBe("""{"a":[1,2,3]}""");
    }

    [Fact]
    public void LIC_U_001_Integral_double_formatted_without_decimal_point()
    {
        CanonicalJson.Canonicalize("""{"a":1.0,"b":-0.0,"c":100}""").ShouldBe("""{"a":1,"b":0,"c":100}""");
    }

    [Fact]
    public void LIC_U_001_Fractional_number_uses_shortest_round_trip_form()
    {
        CanonicalJson.Canonicalize("""{"a":0.1,"b":1.5e10}""").ShouldBe("""{"a":0.1,"b":15000000000}""");
    }

    [Fact]
    public void LIC_U_001_Small_number_uses_exponential_form()
    {
        CanonicalJson.Canonicalize("""{"a":1e-7}""").ShouldBe("""{"a":1e-7}""");
    }

    [Fact]
    public void LIC_U_001_String_control_characters_escaped_minimally()
    {
        const string json = """{"a":"line1\nline2\t\u0001"}""";
        CanonicalJson.Canonicalize(json).ShouldBe(json);
    }

    [Fact]
    public void LIC_U_001_Non_ascii_strings_kept_literal_not_escaped()
    {
        CanonicalJson.Canonicalize("""{"a":"Caf\u00e9"}""").ShouldBe("""{"a":"Café"}""");
    }

    [Fact]
    public void LIC_U_001_Nested_arrays_and_objects_canonicalised_recursively()
    {
        CanonicalJson.Canonicalize("""{"z":[{"y":2,"x":1},{"b":null,"a":true}]}""").ShouldBe("""{"z":[{"x":1,"y":2},{"a":true,"b":null}]}""");
    }

    [Fact]
    public void LIC_U_001_Same_canonical_form_regardless_of_input_key_order()
    {
        var a = CanonicalJson.Canonicalize("""{"licenceId":"X","version":3,"issuedAt":"2026-01-01T00:00:00Z"}""");
        var b = CanonicalJson.Canonicalize("""{"version":3,"issuedAt":"2026-01-01T00:00:00Z","licenceId":"X"}""");
        a.ShouldBe(b);
    }
}
