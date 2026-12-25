using System.Security.AccessControl;
using System.Security.Principal;

namespace Rewind.Core.Service;

/// <summary>Rewind runs as administrator, so the folder it takes its instructions from must not be writable by other programs.</summary>
public static class ProtectedFolder
{
    private const FileSystemRights Changing = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteAttributes
        | FileSystemRights.WriteExtendedAttributes | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles
        | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier Windows = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);

    /// <summary>True when only administrators and Windows can change the folder.</summary>
    public static bool IsTrusted(string folder)
    {
        try
        {
            var info = new DirectoryInfo(folder);
            return info.Exists && !info.Attributes.HasFlag(FileAttributes.ReparsePoint)
                && IsSafe(info.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The same for a file. The folder it is in has to be trusted too.</summary>
    public static bool IsTrustedFile(string file)
    {
        try
        {
            var info = new FileInfo(file);
            return info.Exists && !info.Attributes.HasFlag(FileAttributes.ReparsePoint)
                && IsSafe(info.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool IsSafe(FileSystemSecurity security) =>
        IsSafe((SecurityIdentifier)security.GetOwner(typeof(SecurityIdentifier))!)
            && security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
                    .All(rule => rule.AccessControlType == AccessControlType.Deny || (rule.FileSystemRights & Changing) == 0
                        || IsSafe((SecurityIdentifier)rule.IdentityReference));

    /// <summary>Makes the folder, moving aside one that something else made.</summary>
    public static void Ensure(string folder)
    {
        if (IsTrusted(folder)) return;
        if (Directory.Exists(folder)) Directory.Move(folder, $"{folder}.untrusted-{Guid.NewGuid():N}");
        var security = new DirectorySecurity();
        security.SetOwner(Administrators);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new(Administrators, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new(Windows, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new(Users, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        // Created with its permissions already in place, so there is no moment when others could get in.
        security.CreateDirectory(folder);
        if (!IsTrusted(folder)) throw new InvalidOperationException("Rewind couldn't make a safe place for its settings. Start it as administrator.");
    }

    /// <summary>Only administrators and Windows may even look inside. The folder above must already be trusted.</summary>
    public static void MakePrivate(string folder)
    {
        Directory.CreateDirectory(folder);
        var security = new DirectorySecurity();
        security.SetOwner(Administrators);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var who in new[] { Administrators, Windows })
            security.AddAccessRule(new(who, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(folder).SetAccessControl(security);
    }

    private static bool IsSafe(SecurityIdentifier who) => who == Administrators || who == Windows
        || who.Value == "S-1-3-0" // "Creator owner" only affects things made inside, and only administrators can make them.
        || who.Value.StartsWith("S-1-5-80-", StringComparison.Ordinal); // Windows' own services.
}
