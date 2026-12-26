using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Watchpoint.Ctl;

/// <summary>The rights of a folder with secrets on Windows (spec HST §4): SYSTEM, the administrators and the service; nothing from the folder above.</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsRights
{
    /// <summary>The virtual account of the service (DEP §3).</summary>
    internal const string Service = @"NT SERVICE\Watchpoint";

    /// <exception cref="CtlException">The rights cannot be set.</exception>
    public static void Restrict(string folder)
    {
        var rights = new DirectorySecurity();
        rights.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var account in Accounts())
        {
            rights.AddAccessRule(new FileSystemAccessRule(account, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
        }

        try
        {
            new DirectoryInfo(folder).SetAccessControl(rights);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PrivilegeNotHeldException or InvalidOperationException)
        {
            throw new CtlException($"The rights of {folder} cannot be set, so no secret is written to it: {ex.Message}");
        }
    }

    internal static IReadOnlyList<SecurityIdentifier> Accounts()
    {
        var accounts = new List<SecurityIdentifier>
        {
            new(WellKnownSidType.LocalSystemSid, null),
            new(WellKnownSidType.BuiltinAdministratorsSid, null),
        };
        try
        {
            accounts.Add((SecurityIdentifier)new NTAccount(Service).Translate(typeof(SecurityIdentifier)));
        }
        catch (IdentityNotMappedException)
        {
            // Not installed as a service: whoever runs it.
        }

        if (!Environment.IsPrivilegedProcess)
        {
            using var self = WindowsIdentity.GetCurrent();
            accounts.Add(self.User!);
        }

        return accounts;
    }
}
