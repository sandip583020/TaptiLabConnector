using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Tapti.LabConnector.Core.Storage;

/// <summary>
/// Permissions of the data folder (<c>%ProgramData%\Tapti\LabConnector</c>: key, outbox, logs):
/// nothing inherited from ProgramData (where every user can read), SYSTEM and Administrators
/// full control, the service account <c>NT SERVICE\TaptiLabConnector</c> modify. No other access.
/// </summary>
public static class ConnectorFolderAcl
{
    public const string ServiceName = "TaptiLabConnector";

    private const InheritanceFlags Inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier AdministratorsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    /// <summary>
    /// The virtual-account SID Windows gives a service (<c>NT SERVICE\name</c>): S-1-5-80 followed by
    /// the SHA-1 of the upper-case service name (UTF-16LE) as five little-endian 32-bit values.
    /// Computed, so it works before the service is installed.
    /// </summary>
    public static SecurityIdentifier ServiceSid(string serviceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
#pragma warning disable CA5350 // SHA-1 is what Windows uses to derive service SIDs; not a security use.
        var hash = SHA1.HashData(Encoding.Unicode.GetBytes(serviceName.ToUpperInvariant()));
#pragma warning restore CA5350
        var parts = Enumerable.Range(0, 5).Select(i => BitConverter.ToUInt32(hash, i * 4));
        return new SecurityIdentifier("S-1-5-80-" + string.Join('-', parts));
    }

    public static DirectorySecurity Build()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(SystemSid, FileSystemRights.FullControl, Inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(AdministratorsSid, FileSystemRights.FullControl, Inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(ServiceSid(ServiceName), FileSystemRights.Modify, Inherit, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    /// <summary>Null when <paramref name="security"/> grants exactly the intended access; otherwise what is wrong.</summary>
    public static string? FindProblem(DirectorySecurity security)
    {
        ArgumentNullException.ThrowIfNull(security);
        if (!security.AreAccessRulesProtected)
        {
            return "the folder inherits permissions from its parent (other users may read it)";
        }

        var serviceSid = ServiceSid(ServiceName);
        var hasService = false;
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow)
            {
                continue;
            }
            var sid = (SecurityIdentifier)rule.IdentityReference;
            if (sid == serviceSid)
            {
                hasService = true;
                continue;
            }
            if (sid != SystemSid && sid != AdministratorsSid)
            {
                return $"{Name(sid)} has access to the folder";
            }
        }
        return hasService ? null : $"the service account NT SERVICE\\{ServiceName} has no access to the folder";
    }

    /// <summary>
    /// Applies the permissions to <paramref name="root"/> when this process may (elevated, SYSTEM or
    /// the service account), then verifies them. Returns null when the folder is protected, else
    /// an actionable problem naming the folder.
    /// </summary>
    public static string? Apply(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        var directory = new DirectoryInfo(root);
        string? applyError = null;
        if (MayManageFolder())
        {
            try
            {
                directory.SetAccessControl(Build());
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or PrivilegeNotHeldException or IOException)
            {
                applyError = ex.Message;
            }
        }

        string? problem;
        try
        {
            problem = FindProblem(directory.GetAccessControl());
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            problem = $"its permissions cannot be read ({ex.Message})";
        }

        if (problem is null)
        {
            return null;
        }
        return applyError is null
            ? $"The data folder {root} is not protected: {problem}. Reinstall the connector or run Tapti Lab Connector Settings as an administrator."
            : $"The data folder {root} is not protected: {problem}; setting its permissions failed ({applyError}). Reinstall the connector or run Tapti Lab Connector Settings as an administrator.";
    }

    /// <summary>True when running elevated, as SYSTEM, or as the connector's service account.</summary>
    public static bool MayManageFolder()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User;
        if (user == SystemSid || user == ServiceSid(ServiceName))
        {
            return true;
        }
        return identity.Groups?.Any(g => g == ServiceSid(ServiceName)) == true
            || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static string Name(SecurityIdentifier sid)
    {
        try
        {
            return sid.Translate(typeof(NTAccount)).Value;
        }
        catch (IdentityNotMappedException)
        {
            return sid.Value;
        }
    }
}
