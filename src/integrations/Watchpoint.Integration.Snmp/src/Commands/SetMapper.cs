using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Snmp.Profiles;
using Watchpoint.Integration.Snmp.Transport;

namespace Watchpoint.Integration.Snmp.Commands;

/// <summary>Builds SET requests from profile command templates and maps the agent's answer (C-SNMP §6.4).</summary>
internal static class SetMapper
{
    /// <summary>Renders the varbinds of a command for a table row; null when a template cannot be rendered.</summary>
    public static IReadOnlyList<SnmpVarbind>? Build(IReadOnlyList<SetTemplate> sets, string index)
    {
        var varbinds = new List<SnmpVarbind>(sets.Count);
        foreach (var set in sets)
        {
            var oid = set.Oid.Render(reference => reference == ProfileTemplate.IndexReference ? index : null);
            if (string.IsNullOrEmpty(oid) || SnmpCodec.Parse(set.Type, set.Value) is not { } value)
            {
                return null;
            }

            varbinds.Add(new SnmpVarbind(oid, value));
        }

        return varbinds;
    }

    /// <summary>
    /// Maps a SET response: <c>noAccess</c>, <c>notWritable</c>, <c>readOnly</c>, <c>authorizationError</c> and <c>noCreation</c> are
    /// refusals (permission); <c>wrongValue</c>, <c>badValue</c>, <c>wrongType</c>, <c>wrongLength</c>, <c>wrongEncoding</c> and
    /// <c>inconsistentValue</c> are invalid arguments; anything else is a refusal with the status as vendor code.
    /// </summary>
    public static ConnectorCommandResult Map(SnmpResponse response)
    {
        var status = response.ErrorStatus;
        if (status == SnmpErrorStatus.NoError)
        {
            return ConnectorCommandResult.Succeeded();
        }

        var code = SnmpErrorStatus.Name(status);
        var key = status switch
        {
            SnmpErrorStatus.NoAccess or SnmpErrorStatus.NotWritable or SnmpErrorStatus.ReadOnly or SnmpErrorStatus.AuthorizationError
                or SnmpErrorStatus.NoCreation => SnmpMessages.NotWritable,
            SnmpErrorStatus.WrongValue or SnmpErrorStatus.BadValue or SnmpErrorStatus.WrongType or SnmpErrorStatus.WrongLength
                or SnmpErrorStatus.WrongEncoding or SnmpErrorStatus.InconsistentValue => SnmpMessages.WrongValue,
            _ => SnmpMessages.SetFailed,
        };
        var category = key == SnmpMessages.WrongValue ? FailureCategory.InvalidState : FailureCategory.RefusedBySystem;
        return ConnectorCommandResult.Failed(category, ConnectorMessage.Of(key, ("status", code), ("index", response.ErrorIndex)), code);
    }
}
