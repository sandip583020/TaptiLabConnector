using System.Security.AccessControl;
using System.Security.Principal;

namespace Tapti.LabConnector.Updater;

/// <summary>Makes sure the updates folder can be written only by SYSTEM and Administrators before a package lands there.</summary>
public interface IUpdateFolderGuard
{
    /// <returns>Null when the folder exists and is protected; otherwise why it could not be secured.</returns>
    string? Secure(string folder);
}

/// <summary>
/// The updates folder ACL: inheritance cut (the data folder above lets the connector service account write),
/// SYSTEM and Administrators full control, nobody else. The updater runs as SYSTEM, so it can set it; it then
/// reads the ACL back and refuses to use the folder unless it is exactly that.
/// </summary>
public sealed class UpdatesFolderAcl : IUpdateFolderGuard
{
    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier AdministratorsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private const InheritanceFlags Inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

    /// <summary>The protected ACL: SYSTEM and Administrators full control, inherited by files; nothing else.</summary>
    public static DirectorySecurity Build()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(SystemSid, FileSystemRights.FullControl, Inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(AdministratorsSid, FileSystemRights.FullControl, Inherit, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    /// <summary>True when inheritance is cut and every allow rule belongs to SYSTEM or Administrators.</summary>
    public static bool IsSecured(DirectorySecurity security)
    {
        ArgumentNullException.ThrowIfNull(security);
        if (!security.AreAccessRulesProtected)
        {
            return false;
        }

        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToList();
        return rules.Count > 0
            && rules.All(r => r.AccessControlType == AccessControlType.Deny
                              || r.IdentityReference.Equals(SystemSid) || r.IdentityReference.Equals(AdministratorsSid));
    }

    public string? Secure(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        try
        {
            var directory = Directory.CreateDirectory(folder);
            directory.SetAccessControl(Build());
            return IsSecured(new DirectoryInfo(folder).GetAccessControl())
                ? null
                : $"The updates folder {folder} could not be protected (its permissions still allow other accounts).";
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PrivilegeNotHeldException or InvalidOperationException)
        {
            return $"The updates folder {folder} could not be protected: {ex.Message} The updater must run as SYSTEM.";
        }
    }
}
