using System.Security.AccessControl;
using System.Security.Principal;

namespace ServerStartupOrchestrator.Worker.Security;

/// <summary>Applies and verifies protected NTFS ACLs for secrets and durable controller state.</summary>
public static class DirectoryAclGuard
{
    public static void ApplyAndVerify(IEnumerable<string> directories)
    {
        ArgumentNullException.ThrowIfNull(directories);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Directory ACL enforcement requires Windows.");

        var currentSid = WindowsIdentity.GetCurrent().User
            ?? throw new UnauthorizedAccessException("The service identity has no Windows SID.");
        var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administratorsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            currentSid.Value, systemSid.Value, administratorsSid.Value
        };

        foreach (var rawPath in directories.Where(path => !string.IsNullOrWhiteSpace(path))
                     .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(rawPath);
            var info = new DirectoryInfo(rawPath);
            var security = info.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                security.RemoveAccessRuleSpecific(rule);
            }

            security.SetAccessRule(new FileSystemAccessRule(systemSid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            security.SetAccessRule(new FileSystemAccessRule(administratorsSid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            security.SetAccessRule(new FileSystemAccessRule(currentSid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));

            info.SetAccessControl(security);
            Verify(info, allowed);
        }
    }

    public static void ApplyAndVerifyFile(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("File ACL enforcement requires Windows.");

        var fullPath = Path.GetFullPath(filePath);
        var info = new FileInfo(fullPath);
        if (!info.Exists)
            throw new FileNotFoundException("The secret-bearing configuration file does not exist.", fullPath);

        var currentSid = WindowsIdentity.GetCurrent().User
            ?? throw new UnauthorizedAccessException("The service identity has no Windows SID.");
        var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administratorsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            currentSid.Value, systemSid.Value, administratorsSid.Value
        };

        var security = info.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            security.RemoveAccessRuleSpecific(rule);

        security.SetAccessRule(new FileSystemAccessRule(systemSid, FileSystemRights.FullControl, AccessControlType.Allow));
        security.SetAccessRule(new FileSystemAccessRule(administratorsSid, FileSystemRights.FullControl, AccessControlType.Allow));
        security.SetAccessRule(new FileSystemAccessRule(currentSid, FileSystemRights.FullControl, AccessControlType.Allow));
        info.SetAccessControl(security);

        var verified = info.GetAccessControl(AccessControlSections.Access);
        if (!verified.AreAccessRulesProtected)
            throw new UnauthorizedAccessException($"ACL inheritance remains enabled for '{fullPath}'.");
        var fileRules = verified.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToArray();
        foreach (var rule in fileRules)
        {
            if (rule.IdentityReference is not SecurityIdentifier sid ||
                !allowed.Contains(sid.Value) ||
                rule.AccessControlType != AccessControlType.Allow ||
                (rule.FileSystemRights & FileSystemRights.FullControl) != FileSystemRights.FullControl)
                throw new UnauthorizedAccessException($"Unexpected ACL entry remains on '{fullPath}'.");
        }
        foreach (var sidValue in allowed)
        {
            var sid = new SecurityIdentifier(sidValue);
            if (!fileRules.Any(rule => rule.IdentityReference == sid))
                throw new UnauthorizedAccessException($"Required FullControl ACE is missing for '{sid.Value}' on '{fullPath}'.");
        }
    }

    private static void Verify(DirectoryInfo directory, HashSet<string> allowed)
    {
        var security = directory.GetAccessControl(AccessControlSections.Access);
        if (!security.AreAccessRulesProtected)
            throw new UnauthorizedAccessException($"ACL inheritance remains enabled for '{directory.FullName}'.");

        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.IdentityReference is not SecurityIdentifier sid)
                throw new UnauthorizedAccessException($"ACL contains an unrecognized identity for '{directory.FullName}'.");
            if (!allowed.Contains(sid.Value) && rule.AccessControlType == AccessControlType.Allow)
                throw new UnauthorizedAccessException($"ACL grants access to an unapproved identity for '{directory.FullName}'.");
            if (rule.AccessControlType == AccessControlType.Deny)
                throw new UnauthorizedAccessException($"ACL contains a deny rule that may block service access for '{directory.FullName}'.");
        }

        foreach (var sidValue in allowed)
        {
            var sid = new SecurityIdentifier(sidValue);
            var hasFullControl = security.GetAccessRules(true, true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .Any(rule => rule.IdentityReference == sid &&
                             rule.AccessControlType == AccessControlType.Allow &&
                             (rule.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl);
            if (!hasFullControl)
                throw new UnauthorizedAccessException($"Required FullControl ACE is missing for '{sid.Value}' on '{directory.FullName}'.");
        }
    }
}
