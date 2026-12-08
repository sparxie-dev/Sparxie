using Sparxie.Infrastructure.Diagnostics;
using Xunit;

namespace Config.Tests;

public class DiagnosticExporterTests
{
    [Fact]
    public void 完整用户路径被脱敏()
    {
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var text = $"game at {user}\\AppData\\LocalLow\\miHoYo\\GENERAL_DATA.bin and {user}\\Documents";
        var result = DiagnosticExporter.Redact(text);

        Assert.DoesNotContain(user, result);
        Assert.Contains("<USER>", result);
    }

    [Fact]
    public void 凭据样式被脱敏()
    {
        var text = "Authorization: Bearer abc123def456 token=xyz secret=hunter2";
        var result = DiagnosticExporter.Redact(text);

        Assert.DoesNotContain("abc123def456", result);
        Assert.DoesNotContain("hunter2", result);
        Assert.Contains("<REDACTED>", result);
    }

    [Fact]
    public void 盘符路径被脱敏()
    {
        var text = @"log path: D:\Games\Genshin Impact Game\YuanShen.exe done";
        var result = DiagnosticExporter.Redact(text);

        Assert.DoesNotContain(@"D:\Games", result);
        Assert.Contains("<PATH>", result);
    }

    [Fact]
    public void 敏感路径被排除()
    {
        Assert.True(DiagnosticExporter.IsExcluded(@"C:\app\config.json"));
        Assert.True(DiagnosticExporter.IsExcluded(@"C:\app\config.invalid-20260815-abc123.json"));
        Assert.True(DiagnosticExporter.IsExcluded(@"C:\app\config.repaired-20260815-def456.json"));
        Assert.True(DiagnosticExporter.IsExcluded(@"C:\app\plugin-trust.json"));
        Assert.True(DiagnosticExporter.IsExcluded(@"C:\app\recovery\zzz\session\manifest.json"));
        Assert.True(DiagnosticExporter.IsExcluded(@"C:\app\diagnostics\diag-1\environment.txt"));
        Assert.False(DiagnosticExporter.IsExcluded(@"C:\app\logs\broker.log"));
    }

    [Fact]
    public void 完整诊断包敏感项审计_排除配置恢复信任与非日志文件并彻底脱敏路径凭据()
    {
        var appRoot = Path.Combine(Path.GetTempPath(), "sparxie-diag", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(appRoot, "logs"));
            Directory.CreateDirectory(Path.Combine(appRoot, "recovery", "zzz", "s1"));
            Directory.CreateDirectory(Path.Combine(appRoot, "plugin-data", "ext.demo"));
            Directory.CreateDirectory(Path.Combine(appRoot, "diagnostics", "old"));

            var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            File.WriteAllText(Path.Combine(appRoot, "config.json"), """{"profiles":[{"executablePath":"D:\\SecretUser\\YuanShen.exe"}]}""");
            File.WriteAllText(Path.Combine(appRoot, "config.invalid-20260815-abc.json"), "{broken secret}");
            File.WriteAllText(Path.Combine(appRoot, "config.repaired-20260815-def.json"), "{repaired secret}");
            File.WriteAllText(Path.Combine(appRoot, "plugin-trust.json"), """{"records":[{"id":"ext.demo"}]}""");
            File.WriteAllText(Path.Combine(appRoot, "recovery", "zzz", "s1", "manifest.json"), """{"uid":"10001"}""");
            File.WriteAllText(Path.Combine(appRoot, "recovery", "registry-backup-genshin.json"), """{"key":"HKCU\\Software\\miHoYo"}""");
            File.WriteAllText(Path.Combine(appRoot, "plugin-data", "ext.demo", "settings.json"), """{"token":"plug-secret"}""");
            File.WriteAllText(Path.Combine(appRoot, "diagnostics", "old", "environment.txt"), "old");
            File.WriteAllText(Path.Combine(appRoot, "logs", "stray.json"), """{"mustNotExport":true}""");
            File.WriteAllText(Path.Combine(appRoot, "logs", "broker.log"),
                $"user={user}\\AppData\\Local\\secret.bin\n" +
                @"exe=D:\Users\AlicePrivate\Games\StarRail.exe" + "\n" +
                "auth=Bearer eyJhbGciOi.payload.sig authorization=hdr_val token=tok_999 secret:my_sec password=pw_123\n");
            File.WriteAllText(Path.Combine(appRoot, "logs", "host.log"),
                @"launch E:\PrivateVault\ZenlessZoneZero.exe ok");

            var target = Path.Combine(appRoot, "exported-diag");
            var exported = DiagnosticExporter.Export(appRoot, target);

            // 仅导出 environment.txt 与 logs/*.log
            var relative = exported
                .Select(path => Path.GetRelativePath(target, path).Replace('\\', '/'))
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(["environment.txt", "logs/broker.log", "logs/host.log"], relative);

            var allFiles = Directory.GetFiles(target, "*", SearchOption.AllDirectories);
            Assert.Equal(3, allFiles.Length);
            Assert.All(allFiles, f => Assert.False(DiagnosticExporter.IsExcluded(Path.GetRelativePath(target, f))));

            var envText = File.ReadAllText(Path.Combine(target, "environment.txt"));
            Assert.Contains("AppDir: <APP_DIR>", envText);
            Assert.DoesNotContain(appRoot, envText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(user, envText, StringComparison.OrdinalIgnoreCase);

            var brokerLog = File.ReadAllText(Path.Combine(target, "logs", "broker.log"));
            Assert.DoesNotContain(user, brokerLog, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("AlicePrivate", brokerLog);
            Assert.DoesNotContain("StarRail.exe", brokerLog);
            Assert.DoesNotContain("eyJhbGciOi", brokerLog);
            Assert.DoesNotContain("hdr_val", brokerLog);
            Assert.DoesNotContain("tok_999", brokerLog);
            Assert.DoesNotContain("my_sec", brokerLog);
            Assert.DoesNotContain("pw_123", brokerLog);
            Assert.Contains("<USER>", brokerLog);
            Assert.Contains("<PATH>", brokerLog);
            Assert.Contains("Bearer <REDACTED>", brokerLog);
            Assert.Contains("authorization=<REDACTED>", brokerLog);
            Assert.Contains("token=<REDACTED>", brokerLog);
            Assert.Contains("secret=<REDACTED>", brokerLog);
            Assert.Contains("password=<REDACTED>", brokerLog);

            var hostLog = File.ReadAllText(Path.Combine(target, "logs", "host.log"));
            Assert.DoesNotContain("PrivateVault", hostLog);
            Assert.Contains("<PATH>", hostLog);
        }
        finally
        {
            try { Directory.Delete(appRoot, recursive: true); } catch { }
        }
    }
}
