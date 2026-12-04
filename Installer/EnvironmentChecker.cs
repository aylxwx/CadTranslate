using Microsoft.Win32;
using System.IO;

namespace CadTranslate.Installer;

internal enum RequirementStatus
{
    Passed,
    Missing,
    Warning,
    NotRequired
}

internal sealed class AutoCadInstallation
{
    public AutoCadInstallation(int year, string series, string productName, string installDir)
    {
        Year = year;
        Series = series;
        ProductName = productName;
        InstallDir = installDir;
    }

    public int Year { get; }
    public string Series { get; }
    public string ProductName { get; }
    public string InstallDir { get; }

    /// <summary>AutoCAD 2018–2024（R22.0–R24.3）使用 .NET Framework 宿主。</summary>
    public bool IsLegacyFramework => Year >= 2018 && Year <= 2024;

    /// <summary>AutoCAD 2025–2026（R25.0–R25.1）使用 .NET 8/10 宿主。</summary>
    public bool IsModernDotNet => Year >= 2025 && Year <= 2026;
}

internal sealed class EnvironmentCheckItem
{
    public EnvironmentCheckItem(
        string id,
        string name,
        RequirementStatus status,
        string statusBadge,
        string detail,
        string? downloadTitle = null,
        string? downloadUrl = null,
        string? downloadGuide = null)
    {
        Id = id;
        Name = name;
        Status = status;
        StatusBadge = statusBadge;
        Detail = detail;
        DownloadTitle = downloadTitle;
        DownloadUrl = downloadUrl;
        DownloadGuide = downloadGuide;
    }

    public string Id { get; }
    public string Name { get; }
    public RequirementStatus Status { get; }
    public string StatusBadge { get; }
    public string Detail { get; }
    public string? DownloadTitle { get; }
    public string? DownloadUrl { get; }
    public string? DownloadGuide { get; }
}

internal sealed class EnvironmentSnapshot
{
    public EnvironmentSnapshot(
        bool is64BitOperatingSystem,
        IReadOnlyList<AutoCadInstallation> autoCadInstallations,
        int runningAutoCadCount,
        int? netFrameworkRelease,
        IReadOnlyList<string> dotNetDesktopVersions)
    {
        Is64BitOperatingSystem = is64BitOperatingSystem;
        AutoCadInstallations = autoCadInstallations;
        RunningAutoCadCount = runningAutoCadCount;
        NetFrameworkRelease = netFrameworkRelease;
        DotNetDesktopVersions = dotNetDesktopVersions;
    }

    public bool Is64BitOperatingSystem { get; }
    public IReadOnlyList<AutoCadInstallation> AutoCadInstallations { get; }
    public int RunningAutoCadCount { get; }
    public int? NetFrameworkRelease { get; }
    public IReadOnlyList<string> DotNetDesktopVersions { get; }
}

internal sealed class EnvironmentReport
{
    public EnvironmentReport(
        EnvironmentSnapshot snapshot,
        IReadOnlyList<EnvironmentCheckItem> items,
        IReadOnlyList<EnvironmentCheckItem> missingDownloadItems,
        bool hasHardBlocker,
        bool hasMissingRequiredRuntime)
    {
        Snapshot = snapshot;
        Items = items;
        MissingDownloadItems = missingDownloadItems;
        HasHardBlocker = hasHardBlocker;
        HasMissingRequiredRuntime = hasMissingRequiredRuntime;
    }

    public EnvironmentSnapshot Snapshot { get; }
    public IReadOnlyList<EnvironmentCheckItem> Items { get; }
    public IReadOnlyList<EnvironmentCheckItem> MissingDownloadItems { get; }

    /// <summary>不可绕过的硬阻断（如 32 位操作系统、AutoCAD 进程仍在运行）。</summary>
    public bool HasHardBlocker { get; }

    /// <summary>已检测到对应版本的 AutoCAD，但缺少其必需的 .NET 运行时。</summary>
    public bool HasMissingRequiredRuntime { get; }
}

internal static class EnvironmentChecker
{
    /// <summary>.NET Framework 4.6.2 官方注册表 Release 值（Legacy 插件最低要求）。</summary>
    public const int MinNetFrameworkRelease = 394802;

    /// <summary>微软官方 .NET Framework 4.8 运行时下载页。</summary>
    public const string NetFramework48DownloadUrl = "https://dotnet.microsoft.com/zh-cn/download/dotnet-framework/net48";

    /// <summary>微软官方 .NET 8.0 Desktop Runtime (x64) 下载页。</summary>
    public const string DotNet8DesktopDownloadUrl = "https://dotnet.microsoft.com/zh-cn/download/dotnet/8.0";

    private sealed class ReleaseMapping
    {
        public ReleaseMapping(string series, int year)
        {
            Series = series;
            Year = year;
        }

        public string Series { get; }
        public int Year { get; }
    }

    private static readonly ReleaseMapping[] SupportedReleases =
    {
        new("R22.0", 2018),
        new("R23.0", 2019),
        new("R23.1", 2020),
        new("R24.0", 2021),
        new("R24.1", 2022),
        new("R24.2", 2023),
        new("R24.3", 2024),
        new("R25.0", 2025),
        new("R25.1", 2026)
    };

    public static EnvironmentReport InspectCurrentMachine(int runningAutoCadCount)
    {
        var snapshot = new EnvironmentSnapshot(
            is64BitOperatingSystem: Environment.Is64BitOperatingSystem,
            autoCadInstallations: DetectAutoCadInstallations(),
            runningAutoCadCount: runningAutoCadCount,
            netFrameworkRelease: DetectNetFrameworkRelease(),
            dotNetDesktopVersions: DetectDotNetDesktopRuntimeX64Versions());

        return Evaluate(snapshot);
    }

    /// <summary>
    /// 纯函数环境评估：根据已安装的 AutoCAD（2018–2026）精确判断每个 .NET 运行时是“已就绪 / 缺少组件 / 建议安装 / 暂不需要”。
    /// </summary>
    public static EnvironmentReport Evaluate(EnvironmentSnapshot snapshot)
    {
        var items = new List<EnvironmentCheckItem>();
        var downloads = new List<EnvironmentCheckItem>();
        var hasHardBlocker = false;
        var hasMissingRequiredRuntime = false;

        // 1. 操作系统架构检测
        if (snapshot.Is64BitOperatingSystem)
        {
            items.Add(new EnvironmentCheckItem(
                "os",
                "操作系统架构",
                RequirementStatus.Passed,
                "已就绪",
                "64 位 Windows（支持 AutoCAD 2018–2026 全系 64 位版本）"));
        }
        else
        {
            hasHardBlocker = true;
            items.Add(new EnvironmentCheckItem(
                "os",
                "操作系统架构",
                RequirementStatus.Missing,
                "不支持",
                "检测到 32 位 Windows，本插件仅支持 64 位 Windows 与 64 位 AutoCAD。"));
        }

        // 2. AutoCAD 2018–2026 安装检测
        var distinctYears = snapshot.AutoCadInstallations
            .Select(a => a.Year)
            .Distinct()
            .OrderBy(y => y)
            .ToList();
        var hasLegacyCad = snapshot.AutoCadInstallations.Any(a => a.IsLegacyFramework);
        var hasModernCad = snapshot.AutoCadInstallations.Any(a => a.IsModernDotNet);
        var hasCad2025 = snapshot.AutoCadInstallations.Any(a => a.Year == 2025);
        var hasCad2026 = snapshot.AutoCadInstallations.Any(a => a.Year == 2026);
        var noCadDetected = distinctYears.Count == 0;

        if (distinctYears.Count > 0)
        {
            var labels = string.Join("、", distinctYears.Select(y => $"AutoCAD {y}"));
            items.Add(new EnvironmentCheckItem(
                "autocad",
                "AutoCAD（2018–2026）",
                RequirementStatus.Passed,
                $"已检测 {distinctYears.Count} 个",
                $"已检测到：{labels}"));
        }
        else
        {
            items.Add(new EnvironmentCheckItem(
                "autocad",
                "AutoCAD（2018–2026）",
                RequirementStatus.Warning,
                "未检测到",
                "未在注册表或默认目录检测到 AutoCAD 2018–2026（仍可写入标准 ApplicationPlugins 目录，支持绿色版或后续安装）。"));
        }

        if (snapshot.RunningAutoCadCount > 0)
        {
            hasHardBlocker = true;
        }

        // 3. .NET Framework 4.6.2+（推荐 4.8）检测 —— 面向 AutoCAD 2018–2024
        var netFxName = FormatNetFrameworkRelease(snapshot.NetFrameworkRelease);
        var netFxOk = snapshot.NetFrameworkRelease.HasValue && snapshot.NetFrameworkRelease.Value >= MinNetFrameworkRelease;

        if (netFxOk)
        {
            var scopeNote = hasLegacyCad
                ? "满足 AutoCAD 2018–2024 插件运行要求"
                : noCadDetected
                    ? "已就绪（可用于 AutoCAD 2018–2024）"
                    : "已就绪（当前仅装有 AutoCAD 2025–2026，亦兼容旧版）";
            items.Add(new EnvironmentCheckItem(
                "netfx",
                ".NET Framework 4.6.2+",
                RequirementStatus.Passed,
                "已就绪",
                $"已安装 {netFxName}，{scopeNote}。"));
        }
        else if (hasLegacyCad)
        {
            hasMissingRequiredRuntime = true;
            var legacyYears = string.Join(" / ", distinctYears.Where(y => y <= 2024).Select(y => y.ToString()));
            var item = new EnvironmentCheckItem(
                "netfx",
                ".NET Framework 4.8 运行时",
                RequirementStatus.Missing,
                "缺少组件",
                $"当前环境：{netFxName}。本机 AutoCAD {legacyYears} 插件需要 .NET Framework 4.6.2 及以上（推荐安装官方 4.8）。",
                downloadTitle: "Microsoft .NET Framework 4.8 运行时（AutoCAD 2018–2024 必需）",
                downloadUrl: NetFramework48DownloadUrl,
                downloadGuide: "打开页面后点击“下载 .NET Framework 4.8 Runtime（运行应用）”下载安装，完成后重启安装程序或点“重新检测”。");
            items.Add(item);
            downloads.Add(item);
        }
        else if (noCadDetected)
        {
            var item = new EnvironmentCheckItem(
                "netfx",
                ".NET Framework 4.8 运行时",
                RequirementStatus.Warning,
                "按需安装",
                $"当前环境：{netFxName}。如计划在 AutoCAD 2018–2024 中使用，请先安装 .NET Framework 4.6.2 及以上（推荐 4.8）。",
                downloadTitle: "Microsoft .NET Framework 4.8 运行时（用于 AutoCAD 2018–2024）",
                downloadUrl: NetFramework48DownloadUrl,
                downloadGuide: "打开页面后点击“下载 .NET Framework 4.8 Runtime（运行应用）”下载安装。");
            items.Add(item);
            downloads.Add(item);
        }
        else
        {
            items.Add(new EnvironmentCheckItem(
                "netfx",
                ".NET Framework 4.6.2+",
                RequirementStatus.NotRequired,
                "暂不需要",
                $"当前环境：{netFxName}。本机仅检测到 AutoCAD 2025–2026，无需此组件。"));
        }

        // 4. .NET 8.0 Desktop Runtime (x64) 检测 —— 面向 AutoCAD 2025–2026
        var highestNet8 = FindHighestMajorVersion(snapshot.DotNetDesktopVersions, 8);
        var highestNet10 = FindHighestMajorVersion(snapshot.DotNetDesktopVersions, 10);
        // AutoCAD 2025 严格需要 .NET 8；AutoCAD 2026 初版使用 .NET 8，2026.1.2+ 升级为 .NET 10
        var modernRuntimeOk = hasCad2025
            ? highestNet8 is not null
            : (highestNet8 is not null || (hasCad2026 && highestNet10 is not null));

        if (modernRuntimeOk)
        {
            var verText = highestNet8 is not null
                ? $".NET Desktop Runtime {highestNet8} (x64)"
                : $".NET Desktop Runtime {highestNet10} (x64)";
            var extraNote = highestNet8 is not null && highestNet10 is not null
                ? $"（另检测到 {highestNet10}）"
                : string.Empty;
            var scopeNote = hasModernCad
                ? "满足 AutoCAD 2025–2026 插件运行要求"
                : "已就绪（可用于 AutoCAD 2025–2026）";
            items.Add(new EnvironmentCheckItem(
                "dotnet8",
                ".NET 8 桌面运行时 (x64)",
                RequirementStatus.Passed,
                "已就绪",
                $"已安装 {verText}{extraNote}，{scopeNote}。"));
        }
        else if (hasModernCad)
        {
            hasMissingRequiredRuntime = true;
            var modernYears = string.Join(" / ", distinctYears.Where(y => y >= 2025).Select(y => y.ToString()));
            var item = new EnvironmentCheckItem(
                "dotnet8",
                ".NET 8.0 Desktop Runtime (x64)",
                RequirementStatus.Missing,
                "缺少组件",
                $"未检测到 64 位 .NET 8.0 Desktop Runtime。本机 AutoCAD {modernYears} 插件需要此组件才能加载界面与网络模块。",
                downloadTitle: "Microsoft .NET 8.0 Desktop Runtime x64（AutoCAD 2025–2026 必需）",
                downloadUrl: DotNet8DesktopDownloadUrl,
                downloadGuide: "打开页面后在“.NET 桌面运行时 8.0（.NET Desktop Runtime 8.0）”一栏选择 Windows → x64 下载安装，完成后点“重新检测”。");
            items.Add(item);
            downloads.Add(item);
        }
        else if (noCadDetected)
        {
            var item = new EnvironmentCheckItem(
                "dotnet8",
                ".NET 8.0 Desktop Runtime (x64)",
                RequirementStatus.Warning,
                "按需安装",
                "未检测到 64 位 .NET 8.0 Desktop Runtime。如计划在 AutoCAD 2025–2026 中使用，请自行安装此组件。",
                downloadTitle: "Microsoft .NET 8.0 Desktop Runtime x64（用于 AutoCAD 2025–2026）",
                downloadUrl: DotNet8DesktopDownloadUrl,
                downloadGuide: "打开页面后在“.NET 桌面运行时 8.0（.NET Desktop Runtime 8.0）”一栏选择 Windows → x64 下载安装。");
            items.Add(item);
            downloads.Add(item);
        }
        else
        {
            items.Add(new EnvironmentCheckItem(
                "dotnet8",
                ".NET 8 桌面运行时 (x64)",
                RequirementStatus.NotRequired,
                "暂不需要",
                "未检测到 .NET 8.0 Desktop Runtime (x64)。本机仅装有 AutoCAD 2018–2024，无需安装此组件。"));
        }

        return new EnvironmentReport(
            snapshot,
            items,
            downloads,
            hasHardBlocker,
            hasMissingRequiredRuntime);
    }

    public static List<AutoCadInstallation> DetectAutoCadInstallations()
    {
        var results = new List<AutoCadInstallation>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. 优先读取 64 位注册表（支持自定义安装盘符及 Architecture / Civil 3D / MEP / 天正底层等）
        try
        {
            using var hklm64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var acadRoot = hklm64.OpenSubKey(@"SOFTWARE\Autodesk\AutoCAD");
            if (acadRoot is not null)
            {
                foreach (var entry in SupportedReleases)
                {
                    using var relKey = acadRoot.OpenSubKey(entry.Series);
                    if (relKey is null) continue;
                    foreach (var subName in relKey.GetSubKeyNames())
                    {
                        using var prodKey = relKey.OpenSubKey(subName);
                        var location = (prodKey?.GetValue("AcadLocation") as string)?.Trim().TrimEnd('\\');
                        if (string.IsNullOrWhiteSpace(location) || !File.Exists(Path.Combine(location!, "acad.exe")))
                        {
                            continue;
                        }

                        if (seenDirs.Add(location!))
                        {
                            var productName = prodKey?.GetValue("ProductName") as string;
                            if (string.IsNullOrWhiteSpace(productName))
                            {
                                productName = $"AutoCAD {entry.Year}";
                            }
                            results.Add(new AutoCadInstallation(entry.Year, entry.Series, productName!, location!));
                        }
                    }
                }
            }
        }
        catch
        {
            // Ignore registry errors and continue with default-path fallback.
        }

        // 2. 兜底扫描默认 64 位 Program Files\Autodesk 目录
        var programFiles = Environment.GetEnvironmentVariable("ProgramW6432");
        if (string.IsNullOrWhiteSpace(programFiles))
        {
            programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        }

        var autodeskRoot = Path.Combine(programFiles, "Autodesk");
        if (Directory.Exists(autodeskRoot))
        {
            foreach (var entry in SupportedReleases)
            {
                var dir = Path.Combine(autodeskRoot, $"AutoCAD {entry.Year}");
                if (File.Exists(Path.Combine(dir, "acad.exe")) && seenDirs.Add(dir))
                {
                    results.Add(new AutoCadInstallation(entry.Year, entry.Series, $"AutoCAD {entry.Year}", dir));
                }
            }
        }

        return results.OrderBy(a => a.Year).ThenBy(a => a.ProductName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static int? DetectNetFrameworkRelease()
    {
        try
        {
            using var hklm64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm64.OpenSubKey(@"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full");
            var value = key?.GetValue("Release");
            if (value is int release)
            {
                return release;
            }
        }
        catch
        {
            // Ignore registry read error.
        }
        return null;
    }

    public static List<string> DetectDotNetDesktopRuntimeX64Versions()
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidateRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. 从 32 位视图（WOW6432Node，微软官方写入位置）与 64 位视图读取 sharedfx 注册表
        foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var x64Key = baseKey.OpenSubKey(@"SOFTWARE\dotnet\Setup\InstalledVersions\x64");
                var installLocation = x64Key?.GetValue("InstallLocation") as string;
                if (!string.IsNullOrWhiteSpace(installLocation))
                {
                    candidateRoots.Add(installLocation!.Trim());
                }

                using var desktopKey = baseKey.OpenSubKey(@"SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App");
                if (desktopKey is not null)
                {
                    foreach (var name in desktopKey.GetValueNames())
                    {
                        if (TryParseSimpleVersion(name, out _))
                        {
                            found.Add(name.Trim());
                        }
                    }
                }
            }
            catch
            {
                // Ignore registry view errors.
            }
        }

        // 2. 扫描物理目录（覆盖免安装/自定义 DOTNET_ROOT 或注册表缺失场景）
        var dotnetRootEnv = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrWhiteSpace(dotnetRootEnv))
        {
            candidateRoots.Add(dotnetRootEnv!.Trim());
        }

        var programFiles64 = Environment.GetEnvironmentVariable("ProgramW6432");
        if (string.IsNullOrWhiteSpace(programFiles64))
        {
            programFiles64 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        }
        candidateRoots.Add(Path.Combine(programFiles64, "dotnet"));

        foreach (var root in candidateRoots)
        {
            try
            {
                var sharedDir = Path.Combine(root, "shared", "Microsoft.WindowsDesktop.App");
                if (!Directory.Exists(sharedDir)) continue;
                foreach (var dir in Directory.GetDirectories(sharedDir))
                {
                    var folderName = Path.GetFileName(dir);
                    if (TryParseSimpleVersion(folderName, out _))
                    {
                        found.Add(folderName);
                    }
                }
            }
            catch
            {
                // Ignore directory access errors.
            }
        }

        return found
            .OrderByDescending(v => TryParseSimpleVersion(v, out var parsed) ? parsed : new Version(0, 0))
            .ToList();
    }

    public static string FormatNetFrameworkRelease(int? release)
    {
        if (!release.HasValue) return "未检测到 .NET Framework 4.5+";
        var r = release.Value;
        if (r >= 533320) return ".NET Framework 4.8.1";
        if (r >= 528040) return ".NET Framework 4.8";
        if (r >= 461808) return ".NET Framework 4.7.2";
        if (r >= 461308) return ".NET Framework 4.7.1";
        if (r >= 460798) return ".NET Framework 4.7";
        if (r >= 394802) return ".NET Framework 4.6.2";
        if (r >= 394254) return ".NET Framework 4.6.1";
        if (r >= 393295) return ".NET Framework 4.6";
        if (r >= 379893) return ".NET Framework 4.5.2";
        if (r >= 378675) return ".NET Framework 4.5.1";
        if (r >= 378389) return ".NET Framework 4.5";
        return ".NET Framework 4.0 或更低版本";
    }

    public static string? FindHighestMajorVersion(IEnumerable<string> versions, int major)
    {
        Version? bestVer = null;
        string? bestRaw = null;
        foreach (var raw in versions)
        {
            if (TryParseSimpleVersion(raw, out var ver) && ver.Major == major)
            {
                if (bestVer is null || ver > bestVer)
                {
                    bestVer = ver;
                    bestRaw = raw.Trim();
                }
            }
        }
        return bestRaw;
    }

    public static bool TryParseSimpleVersion(string? raw, out Version version)
    {
        version = new Version(0, 0);
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var clean = raw!.Trim();
        var dash = clean.IndexOf('-');
        if (dash >= 0) clean = clean.Substring(0, dash);
        if (Version.TryParse(clean, out var parsed) && parsed is not null)
        {
            version = parsed;
            return true;
        }
        return false;
    }
}
