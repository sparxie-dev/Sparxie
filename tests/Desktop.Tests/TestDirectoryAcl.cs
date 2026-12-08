using System.Security.AccessControl;
using System.Security.Principal;

namespace Desktop.Tests;

/// <summary>
/// 在临时目录上构造只读/禁止写入的规范 DACL。
/// 宿主机 %TEMP% 存在非规范继承 ACE 时，直接 GetAccessControl + AddAccessRule 会抛 InvalidOperationException；
/// 改用受保护的干净 DirectorySecurity，并在清理时恢复完全控制，避免残留不可删临时目录。
/// </summary>
internal static class TestDirectoryAcl
{
    private const InheritanceFlags InheritAll = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

    public static void DenyWrite(string directory)
    {
        var user = WindowsIdentity.GetCurrent().User!;
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            user, FileSystemRights.FullControl, InheritAll, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            user, FileSystemRights.CreateDirectories | FileSystemRights.CreateFiles, InheritAll, PropagationFlags.None, AccessControlType.Deny));
        new DirectoryInfo(directory).SetAccessControl(security);
    }

    public static void RestoreFullControl(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, InheritAll, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(directory).SetAccessControl(security);
    }
}
