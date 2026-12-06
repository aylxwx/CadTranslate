using Microsoft.Win32;

namespace CadTranslate;

/// <summary>
/// 高响应 API Key 存储器：
/// 直接读写当前进程环境与 HKCU\Environment 注册表，避免 .NET Environment.SetEnvironmentVariable(..., User)
/// 同步广播 WM_SETTINGCHANGE（HWND_BROADCAST）在 AutoCAD 模态弹窗期间导致的 1–5 秒界面卡顿。
/// </summary>
public static class ApiKeyStore
{
    // 默认写入当前用户环境变量注册表；单元测试会改为隔离的临时子键，避免污染开发机真实环境变量。
    internal static string UserEnvSubKey { get; set; } = "Environment";

    public static string? Read(string variableName)
    {
        if (string.IsNullOrWhiteSpace(variableName))
        {
            return null;
        }

        var processValue = Environment.GetEnvironmentVariable(variableName, EnvironmentVariableTarget.Process);
        if (!string.IsNullOrWhiteSpace(processValue))
        {
            return processValue.Trim();
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UserEnvSubKey, writable: false);
            var raw = key?.GetValue(variableName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                return raw!.Trim();
            }
        }
        catch
        {
            var fallback = Environment.GetEnvironmentVariable(variableName, EnvironmentVariableTarget.User);
            if (!string.IsNullOrWhiteSpace(fallback))
            {
                return fallback.Trim();
            }
        }

        return null;
    }

    public static void Save(string variableName, string value)
    {
        if (string.IsNullOrWhiteSpace(variableName))
        {
            return;
        }

        var trimmed = value.Trim();
        Environment.SetEnvironmentVariable(variableName, trimmed, EnvironmentVariableTarget.Process);

        // 仅对比注册表已有值（避免进程环境变量同名时跳过持久化至 HKCU\Environment）
        string? existingReg = null;
        try
        {
            using var readKey = Registry.CurrentUser.OpenSubKey(UserEnvSubKey, writable: false);
            existingReg = readKey?.GetValue(variableName) as string;
        }
        catch { }

        if (string.Equals(existingReg?.Trim(), trimmed, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(UserEnvSubKey, writable: true);
            key?.SetValue(variableName, trimmed, RegistryValueKind.String);
        }
        catch
        {
            // 极端权限受限时回退至异步后台写入，仍不阻塞 UI 线程。
            _ = Task.Run(() =>
            {
                try
                {
                    Environment.SetEnvironmentVariable(variableName, trimmed, EnvironmentVariableTarget.User);
                }
                catch
                {
                    // Ignore background persistence error.
                }
            });
        }
    }

    public static void Clear(string variableName)
    {
        if (string.IsNullOrWhiteSpace(variableName))
        {
            return;
        }

        Environment.SetEnvironmentVariable(variableName, null, EnvironmentVariableTarget.Process);
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UserEnvSubKey, writable: true);
            key?.DeleteValue(variableName, throwOnMissingValue: false);
        }
        catch
        {
            _ = Task.Run(() =>
            {
                try
                {
                    Environment.SetEnvironmentVariable(variableName, null, EnvironmentVariableTarget.User);
                }
                catch
                {
                    // Ignore background persistence error.
                }
            });
        }
    }
}
