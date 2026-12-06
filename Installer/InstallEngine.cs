using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;

namespace CadTranslate.Installer;

internal static class InstallEngine
{
    public const string AppVersion = "1.1.0";
    public const string ProductName = "同圆CAD翻译助手";
    public const string DisplayName = "同圆CAD翻译助手 V1.1.0 (AutoCAD 2018-2026)";
    public const string Publisher = "同圆设计";
    public const string UninstallKeyName = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\TongYuanCadTranslate";
    public const string ResourceName = "CadTranslate.bundle.zip";

    public static string BundleRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Autodesk",
        "ApplicationPlugins",
        "CadTranslate.bundle");

    public static string UninstallExePath => Path.Combine(BundleRoot, "Uninstall.exe");

    public static string UserDataRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "CadTranslate");

    public static bool IsAlreadyInstalled() =>
        File.Exists(Path.Combine(BundleRoot, "PackageContents.xml"));

    public static EnvironmentReport InspectEnvironment() =>
        EnvironmentChecker.InspectCurrentMachine(CountRunningAutoCadProcesses());

    public static List<string> DetectAutoCadInstallations() =>
        EnvironmentChecker.DetectAutoCadInstallations()
            .Select(a => $"AutoCAD {a.Year}")
            .Distinct()
            .ToList();

    public static int CountRunningAutoCadProcesses()
    {
        var count = 0;
        foreach (var procName in new[] { "acad", "accoreconsole" })
        {
            try
            {
                count += Process.GetProcessesByName(procName).Length;
            }
            catch { }
        }
        return count;
    }

    public static bool HasEmbeddedPayload()
    {
        var assembly = Assembly.GetExecutingAssembly();
        return assembly.GetManifestResourceStream(ResourceName) is not null;
    }

    public static void Install(Action<int, string> reportProgress, bool ignoreMissingRuntime = false)
    {
        if (!Environment.Is64BitOperatingSystem)
        {
            throw new InvalidOperationException("本插件仅支持 64 位 Windows 操作系统与 64 位 AutoCAD（2018–2026）。");
        }

        if (CountRunningAutoCadProcesses() > 0)
        {
            throw new InvalidOperationException("检测到 AutoCAD 正在运行。请先保存图纸并关闭所有 AutoCAD 窗口，然后重试安装。");
        }

        if (!ignoreMissingRuntime)
        {
            var env = InspectEnvironment();
            if (env.HasMissingRequiredRuntime)
            {
                var missingNames = string.Join("、", env.MissingDownloadItems.Select(x => x.Name));
                var urls = string.Join("；", env.MissingDownloadItems
                    .Where(x => !string.IsNullOrWhiteSpace(x.DownloadUrl))
                    .Select(x => $"{x.Name}: {x.DownloadUrl}"));
                throw new InvalidOperationException(
                    $"检测到本机缺少必需的 .NET 运行组件（{missingNames}）。请先从微软官方下载并安装：{urls}");
            }
        }

        var assembly = Assembly.GetExecutingAssembly();
        using var resourceStream = assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("安装包缺少内置插件载荷（CadTranslate.bundle.zip）。");

        var tempBase = Path.Combine(Path.GetTempPath(), $"CadTranslate-Install-{Guid.NewGuid():N}");
        var stageDir = Path.Combine(tempBase, "stage");
        var backupDir = Path.Combine(tempBase, "backup");
        var hadExisting = Directory.Exists(BundleRoot);
        var movedOldToBackup = false;

        try
        {
            reportProgress(15, "正在解压并校验插件文件...");
            Directory.CreateDirectory(stageDir);
            using (var archive = new ZipArchive(resourceStream, ZipArchiveMode.Read))
            {
                archive.ExtractToDirectory(stageDir);
            }

            var stagedBundle = Directory.Exists(Path.Combine(stageDir, "CadTranslate.bundle"))
                ? Path.Combine(stageDir, "CadTranslate.bundle")
                : stageDir;

            VerifyStagedBundle(stagedBundle);

            reportProgress(40, "正在准备目标插件目录...");
            var pluginsRoot = Path.GetDirectoryName(BundleRoot)!;
            Directory.CreateDirectory(pluginsRoot);

            if (hadExisting)
            {
                reportProgress(55, "正在备份旧版本以便异常回滚...");
                CopyDirectory(BundleRoot, backupDir);
                // 备份完成后即标记可回滚，确保即便在 DeleteDirectorySafe 阶段部分失败也能安全还原旧版
                movedOldToBackup = true;
                DeleteDirectorySafe(BundleRoot);
            }

            reportProgress(75, $"正在部署{ProductName} V{AppVersion}...");
            CopyDirectory(stagedBundle, BundleRoot);

            // 复制自身为卸载器，供“控制面板 / Windows 已安装的应用”调用
            var currentExe = assembly.Location;
            if (!string.IsNullOrWhiteSpace(currentExe) &&
                File.Exists(currentExe) &&
                !string.Equals(currentExe, UninstallExePath, StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(currentExe, UninstallExePath, overwrite: true);
            }

            reportProgress(90, "正在写入 Windows 卸载注册信息...");
            RegisterUninstallEntry();

            reportProgress(100, "安装完成！重新打开 AutoCAD 即可在顶部功能区看到“同圆CAD翻译助手”页签。");
        }
        catch
        {
            if (movedOldToBackup && Directory.Exists(backupDir))
            {
                try
                {
                    if (Directory.Exists(BundleRoot)) DeleteDirectorySafe(BundleRoot);
                    CopyDirectory(backupDir, BundleRoot);
                }
                catch
                {
                    // Best-effort rollback.
                }
            }
            else if (!hadExisting && Directory.Exists(BundleRoot))
            {
                // 全新安装中途失败时清理半成品目录，避免残留损坏包
                try { DeleteDirectorySafe(BundleRoot); } catch { }
            }
            throw;
        }
        finally
        {
            TryDeleteTemp(tempBase);
        }
    }

    public static bool Uninstall(bool removeUserData, Action<int, string> reportProgress, out bool scheduledSelfCleanup)
    {
        scheduledSelfCleanup = false;
        if (CountRunningAutoCadProcesses() > 0)
        {
            throw new InvalidOperationException("检测到 AutoCAD 正在运行。请先关闭所有 AutoCAD 窗口后再卸载。");
        }

        reportProgress(25, "正在清理 Windows 卸载注册信息...");
        try
        {
            Registry.LocalMachine.DeleteSubKeyTree(UninstallKeyName, throwOnMissingSubKey: false);
        }
        catch
        {
            // Ignore missing key.
        }

        reportProgress(55, "正在移除 CadTranslate.bundle 插件文件...");
        var currentExe = Assembly.GetExecutingAssembly().Location;
        var bundlePrefix = BundleRoot.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        var runningFromBundle = !string.IsNullOrWhiteSpace(currentExe) &&
                                currentExe.StartsWith(bundlePrefix, StringComparison.OrdinalIgnoreCase);

        if (Directory.Exists(BundleRoot))
        {
            if (runningFromBundle)
            {
                // 尽量先删除除自身以外的全部文件，退出后再通过 cmd 延迟删除自身与空目录
                DeleteDirectoryContentsExcept(BundleRoot, currentExe);
                scheduledSelfCleanup = true;
            }
            else
            {
                DeleteDirectorySafe(BundleRoot);
            }
        }

        if (removeUserData && Directory.Exists(UserDataRoot))
        {
            reportProgress(85, "正在清理个人配置与自定义词库...");
            DeleteDirectorySafe(UserDataRoot);
        }

        reportProgress(100, "卸载完成！已安全移除同圆CAD翻译助手。");
        return true;
    }

    public static void ScheduleBundleDirectoryCleanup()
    {
        try
        {
            var args = $"/c for /l %i in (1,1,10) do (if exist \"{BundleRoot}\" (rmdir /s /q \"{BundleRoot}\" 2>nul & ping 127.0.0.1 -n 2 > nul))";
            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = args,
                WindowStyle = ProcessWindowStyle.Hidden,
                CreateNoWindow = true,
                UseShellExecute = false
            });
        }
        catch
        {
            // Ignore cleanup scheduling errors.
        }
    }

    private static void VerifyStagedBundle(string stagedBundle)
    {
        var required = new[]
        {
            "PackageContents.xml",
            Path.Combine("Contents", "Windows", "2025", "CadTranslate.dll"),
            Path.Combine("Contents", "Windows", "2025", "glossary.default.json"),
            Path.Combine("Contents", "Windows", "Legacy", "CadTranslate.dll"),
            Path.Combine("Contents", "Windows", "Legacy", "glossary.default.json"),
            Path.Combine("Contents", "Windows", "Legacy", "System.Text.Json.dll")
        };

        foreach (var rel in required)
        {
            if (!File.Exists(Path.Combine(stagedBundle, rel)))
            {
                throw new InvalidOperationException($"安装包完整性校验失败，缺少文件：{rel}");
            }
        }
    }

    private static void RegisterUninstallEntry()
    {
        long totalBytes = 0;
        if (Directory.Exists(BundleRoot))
        {
            foreach (var file in Directory.GetFiles(BundleRoot, "*", SearchOption.AllDirectories))
            {
                totalBytes += new FileInfo(file).Length;
            }
        }

        using var key = Registry.LocalMachine.CreateSubKey(UninstallKeyName);
        if (key is null) return;

        key.SetValue("DisplayName", DisplayName, RegistryValueKind.String);
        key.SetValue("DisplayVersion", AppVersion, RegistryValueKind.String);
        key.SetValue("Publisher", Publisher, RegistryValueKind.String);
        key.SetValue("InstallLocation", BundleRoot, RegistryValueKind.String);
        key.SetValue("UninstallString", $"\"{UninstallExePath}\" /uninstall", RegistryValueKind.String);
        key.SetValue("QuietUninstallString", $"\"{UninstallExePath}\" /uninstall /S", RegistryValueKind.String);
        key.SetValue("DisplayIcon", UninstallExePath, RegistryValueKind.String);
        key.SetValue("EstimatedSize", (int)Math.Max(1, totalBytes / 1024), RegistryValueKind.DWord);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    private static void CopyDirectory(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            var destFile = Path.Combine(destinationDir, Path.GetFileName(file));
            File.Copy(file, destFile, overwrite: true);
        }
        foreach (var dir in Directory.GetDirectories(sourceDir))
        {
            var destSub = Path.Combine(destinationDir, Path.GetFileName(dir));
            CopyDirectory(dir, destSub);
        }
    }

    private static void DeleteDirectorySafe(string path)
    {
        if (!Directory.Exists(path)) return;
        foreach (var file in Directory.GetFiles(path, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }
        Directory.Delete(path, recursive: true);
    }

    private static void DeleteDirectoryContentsExcept(string rootDir, string keepFilePath)
    {
        foreach (var file in Directory.GetFiles(rootDir, "*", SearchOption.AllDirectories))
        {
            if (string.Equals(file, keepFilePath, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                File.SetAttributes(file, FileAttributes.Normal);
                File.Delete(file);
            }
            catch
            {
                // Ignore locked files; scheduled cleanup will remove them.
            }
        }
    }

    private static void TryDeleteTemp(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch
        {
            // Ignore temp cleanup failure.
        }
    }
}
