using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CadTranslate;

public sealed class AuditLogger
{
    private static readonly object WriteLock = new();

    private readonly string _logDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CadTranslate", "logs");

    public void Write(object entry)
    {
        try
        {
            var payload = new
            {
                timestamp = DateTimeOffset.Now.ToString("O"),
                version = AppVersionInfo.Version,
                data = entry
            };
            var line = JsonSerializer.Serialize(payload) + Environment.NewLine;
            lock (WriteLock)
            {
                Directory.CreateDirectory(_logDirectory);
                var path = Path.Combine(_logDirectory, $"cadtranslate-{DateTime.Now:yyyyMMdd}.jsonl");
                File.AppendAllText(path, line, Encoding.UTF8);
            }
        }
        catch
        {
            // 日志写入失败不应中断或崩溃 AutoCAD 主线程。
        }
    }

    public static string Hash(string value)
    {
#if LEGACY_AUTOCAD
        using var sha = SHA256.Create();
        var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(value));
        return LegacyCompatibility.ToHexPrefix(bytes, 16);
#else
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes)[..16];
#endif
    }
}
