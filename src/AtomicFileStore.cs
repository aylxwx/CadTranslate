using System.Security.Cryptography;
using System.Text;

namespace CadTranslate;

/// <summary>
/// 跨进程/多线程原子 JSON 文件读写工具（零外部依赖，兼容 .NET Framework 4.6.2 与 .NET 8）：
/// - 写盘采用“进程间命名 Mutex + GUID 唯一临时文件 + NTFS 原子 File.Replace”，杜绝多开 AutoCAD 并发写导致的文件损坏或记忆库清空；
/// - 读盘支持短退避重试，遇到瞬态文件锁时明确向上抛异常而不是静默返回空列表覆盖旧数据。
/// </summary>
public static class AtomicFileStore
{
    private const int DefaultMaxAttempts = 6;

    public static string ReadAllTextWithRetry(string path, int maxAttempts = DefaultMaxAttempts)
    {
        var fullPath = Path.GetFullPath(path);
        return ExecuteUnderFileMutex(fullPath, () =>
        {
            Exception? lastError = null;
            for (var attempt = 0; attempt < Math.Max(1, maxAttempts); attempt++)
            {
                try
                {
                    using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    return reader.ReadToEnd();
                }
                catch (FileNotFoundException)
                {
                    throw;
                }
                catch (DirectoryNotFoundException)
                {
                    throw;
                }
                catch (IOException ex)
                {
                    lastError = ex;
                    Thread.Sleep(25 * (attempt + 1));
                }
                catch (UnauthorizedAccessException ex)
                {
                    lastError = ex;
                    Thread.Sleep(25 * (attempt + 1));
                }
            }

            throw lastError ?? new IOException($"无法读取文件：{fullPath}");
        });
    }

    public static void WriteAllTextAtomic(string path, string content, Encoding? encoding = null, int maxAttempts = DefaultMaxAttempts)
    {
        var fullPath = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir!);
        }

        var enc = encoding ?? new UTF8Encoding(false);
        ExecuteUnderFileMutex(fullPath, () =>
        {
            var tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tempPath, content, enc);

                Exception? lastError = null;
                for (var attempt = 0; attempt < Math.Max(1, maxAttempts); attempt++)
                {
                    try
                    {
                        if (File.Exists(fullPath))
                        {
                            File.Replace(tempPath, fullPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                        }
                        else
                        {
                            File.Move(tempPath, fullPath);
                        }
                        return;
                    }
                    catch (IOException ex)
                    {
                        lastError = ex;
                        Thread.Sleep(30 * (attempt + 1));
                    }
                    catch (UnauthorizedAccessException ex)
                    {
                        lastError = ex;
                        Thread.Sleep(30 * (attempt + 1));
                    }
                }

                throw lastError ?? new IOException($"原子写入文件失败：{fullPath}");
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch { }
            }
        });
    }

    public static T ExecuteUnderFileMutex<T>(string path, Func<T> action)
    {
        var mutexName = BuildMutexName(path);
        using var mutex = new Mutex(initiallyOwned: false, name: mutexName);
        var acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(TimeSpan.FromSeconds(8));
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            return action();
        }
        finally
        {
            if (acquired)
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
        }
    }

    public static void ExecuteUnderFileMutex(string path, Action action)
    {
        ExecuteUnderFileMutex(path, () =>
        {
            action();
            return true;
        });
    }

    private static string BuildMutexName(string path)
    {
        var normalized = Path.GetFullPath(path).ToLowerInvariant();
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(normalized));
        var sb = new StringBuilder("Local\\CadTranslate_File_", 48);
        for (var i = 0; i < 12; i++)
        {
            sb.Append(hash[i].ToString("X2"));
        }
        return sb.ToString();
    }
}
