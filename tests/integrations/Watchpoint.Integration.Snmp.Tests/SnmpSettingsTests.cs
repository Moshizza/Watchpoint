using System.Net;
using System.Text.Json;
using Shouldly;
using Watchpoint.Kernel.Results;
using Xunit;

namespace Watchpoint.Integration.Snmp.Tests;

public sealed class SnmpSettingsTests
{
    private static Result<SnmpSettings> Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return SnmpSettingsParser.Parse(document.RootElement.Clone());
    }

    [Fact]
    public void SNMP_U_021_Valid_settings_parse_with_defaults()
    {
        var result = Parse("""
            {
              "agents": [
                { "id": "sw-1", "address": "10.0.0.2", "profiles": ["generic-mib2", "if-mib-ports"] },
                { "id": "ups-1", "name": "UPS hall", "address": "ups.local", "version": "v3", "credentials": "secure",
                  "trapSources": ["10.0.1.0/24", "10.0.2.9"], "interval": "PT30S", "timeout": "PT1S", "retries": 2 }
              ],
              "credentialSets": [
                { "id": "default", "version": "v2c" },
                { "id": "secure", "user": "monitor", "authProtocol": "sha256", "privProtocol": "aes128", "contextName": "ctx" }
              ],
              "traps": { "port": 10162, "bindAddress": "0.0.0.0", "acceptUnknownSources": true }
            }
            """);

        result.IsSuccess.ShouldBeTrue(result.IsSuccess ? string.Empty : string.Join("; ", result.Error.FieldErrors.Select(f => f.Path + " " + f.Code.Value)));
        var settings = result.Value;
        var sw = settings.Agents[0];
        sw.Name.ShouldBe("sw-1");
        sw.Port.ShouldBe(161);
        sw.Version.ShouldBe(SnmpVersionCode.V2c);
        sw.Credentials.ShouldBe("default");
        sw.Interval.ShouldBe(TimeSpan.FromSeconds(60));
        sw.Timeout.ShouldBe(TimeSpan.FromSeconds(2));
        sw.Retries.ShouldBe(1);
        sw.MaxRepetitions.ShouldBe(20);
        sw.MaxVarbinds.ShouldBe(30);
        sw.TrapSources.ShouldHaveSingleItem().ShouldBe(IPNetwork.Parse("10.0.0.2/32"));
        var ups = settings.Agents[1];
        ups.Profiles.ShouldBe(["generic-mib2"]);
        ups.TrapSources.Select(s => s.ToString()).ShouldBe(["10.0.1.0/24", "10.0.2.9/32"]);
        var secure = settings.Credentials("secure").ShouldNotBeNull();
        secure.Auth.ShouldBe(AuthProtocol.Sha256);
        secure.Priv.ShouldBe(PrivProtocol.Aes128);
        secure.AuthSecret.ShouldBe("authKey:secure");
        secure.PrivSecret.ShouldBe("privKey:secure");
        settings.Credentials("default")!.CommunitySecret.ShouldBe("community:default");
        settings.Traps.ShouldBe(new TrapSettings(true, 10162, "0.0.0.0", true));

        var empty = Parse("{}");
        empty.IsSuccess.ShouldBeTrue();
        empty.Value.CredentialSets.ShouldHaveSingleItem().Id.ShouldBe("default");
        empty.Value.Traps.ShouldBe(TrapSettings.Default);
    }

    [Fact]
    public void SNMP_U_021_Settings_validation_errors_carry_paths()
    {
        var result = Parse("""
            {
              "agents": [
                { "id": "a", "address": "10.0.0.1" },
                { "id": "a", "address": "10.0.0.2" },
                { "id": "b", "address": "10.0.0.3", "credentials": "nope" },
                { "id": "c", "address": "10.0.0.4", "version": "v3" },
                { "id": "d", "address": "10.0.0.5", "credentials": "v3set" },
                { "id": "e", "address": "10.0.0.6", "trapSources": ["10.0.0.0/99", "host"] },
                { "id": "f", "address": "10.0.0.7", "interval": "PT10S", "timeout": "PT5S", "retries": 1 },
                { "id": "bad id", "port": 70000, "version": "v4" }
              ],
              "credentialSets": [
                { "id": "default" },
                { "id": "v3set", "user": "u", "authProtocol": "sha256" },
                { "id": "privonly", "user": "u", "privProtocol": "aes128" },
                { "id": "nouser", "version": "v3" },
                { "id": "default" }
              ],
              "traps": { "bindAddress": "anywhere", "port": 0 },
              "mibs": [ { "name": "X" } ]
            }
            """);

        result.IsSuccess.ShouldBeFalse();
        var byPath = result.Error.FieldErrors.Select(e => (e.Path, e.Code.Value)).ToList();
        byPath.ShouldContain(("/agents/1/id", CommonErrorCodes.ValueDuplicate.Value));
        byPath.ShouldContain(("/agents/2/credentials", SnmpSettingsParser.CredentialsUnknownCode));
        byPath.ShouldContain(("/agents/3/credentials", SnmpSettingsParser.VersionMismatchCode));
        byPath.ShouldContain(("/agents/4/credentials", SnmpSettingsParser.VersionMismatchCode));
        byPath.ShouldContain(("/agents/5/trapSources/0", SnmpSettingsParser.InvalidSourceCode));
        byPath.ShouldContain(("/agents/5/trapSources/1", SnmpSettingsParser.InvalidSourceCode));
        byPath.ShouldContain(("/agents/6/timeout", SnmpSettingsParser.TimeoutNotBelowIntervalCode));
        byPath.ShouldContain(("/agents/7/id", CommonErrorCodes.ValueInvalidFormat.Value));
        byPath.ShouldContain(("/agents/7/address", CommonErrorCodes.ValueRequired.Value));
        byPath.ShouldContain(("/agents/7/port", CommonErrorCodes.ValueOutOfRange.Value));
        byPath.ShouldContain(e => e.Path == "/agents/7/version");
        byPath.ShouldContain(("/credentialSets/2/privProtocol", SnmpSettingsParser.PrivWithoutAuthCode));
        byPath.ShouldContain(("/credentialSets/3/user", SnmpSettingsParser.UserRequiredCode));
        byPath.ShouldContain(("/credentialSets/4/id", CommonErrorCodes.ValueDuplicate.Value));
        byPath.ShouldContain(("/traps/bindAddress", CommonErrorCodes.ValueInvalidFormat.Value));
        byPath.ShouldContain(("/traps/port", CommonErrorCodes.ValueOutOfRange.Value));
        byPath.ShouldContain(("/mibs/0/text", CommonErrorCodes.ValueRequired.Value));
    }
}
