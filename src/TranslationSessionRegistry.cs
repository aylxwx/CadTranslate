using System.Collections.Concurrent;
using Autodesk.AutoCAD.ApplicationServices;

namespace CadTranslate;

internal interface ICancellableTranslationSession
{
    string SessionId { get; }
    Document? Document { get; }
    void Cancel(string reason);
}

/// <summary>
/// 统一管理所有后台翻译会话生命周期：
/// 监听文档关闭事件，自动取消挂起的 HTTP 请求并解绑 Idle，杜绝关图/切图崩溃。
/// </summary>
internal static class TranslationSessionRegistry
{
    private static readonly ConcurrentDictionary<string, ICancellableTranslationSession> Sessions = new(StringComparer.Ordinal);
    private static readonly object HookLock = new();
    private static bool _hooked;

    public static void EnsureInitialized()
    {
        lock (HookLock)
        {
            if (_hooked) return;
            try
            {
                Application.DocumentManager.DocumentToBeDestroyed += OnDocumentToBeDestroyed;
                _hooked = true;
            }
            catch
            {
                // Ignore if DocumentManager is unavailable.
            }
        }
    }

    public static void Register(ICancellableTranslationSession session)
    {
        EnsureInitialized();
        Sessions[session.SessionId] = session;
    }

    public static void Unregister(string sessionId)
    {
        Sessions.TryRemove(sessionId, out _);
    }

    public static int ActiveCount => Sessions.Count;

    public static int CancelForDocument(Document? document, string reason)
    {
        var cancelled = 0;
        foreach (var pair in Sessions)
        {
            if (document is null || ReferenceEquals(pair.Value.Document, document))
            {
                pair.Value.Cancel(reason);
                cancelled++;
            }
        }
        return cancelled;
    }

    public static void Terminate()
    {
        CancelForDocument(null, "插件卸载，翻译任务已中止。");
        lock (HookLock)
        {
            if (!_hooked) return;
            try
            {
                Application.DocumentManager.DocumentToBeDestroyed -= OnDocumentToBeDestroyed;
            }
            catch
            {
                // Ignore during shutdown.
            }
            _hooked = false;
        }
    }

    public static bool IsDocumentAlive(Document? document)
    {
        if (document is null)
        {
            return false;
        }

        try
        {
            if (document.IsDisposed)
            {
                return false;
            }

            foreach (Document openDoc in Application.DocumentManager)
            {
                if (ReferenceEquals(openDoc, document))
                {
                    return true;
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 判断目标图纸当前是否允许后台写库：没有正在执行的命令（包括 MOVE/STRETCH/夹点编辑等），
    /// 且活动图纸的命令行处于空闲状态。定时器在命令进行中触发时必须跳过，等待下一次空闲再写回。
    /// </summary>
    public static bool IsDocumentReadyForWrite(Document? document)
    {
        if (!IsDocumentAlive(document))
        {
            return false;
        }

        try
        {
            if (!string.IsNullOrEmpty(document!.CommandInProgress))
            {
                return false;
            }

            if (ReferenceEquals(Application.DocumentManager.MdiActiveDocument, document) &&
                !document.Editor.IsQuiescent)
            {
                return false;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 将写回异常转换为可读提示（重点识别锁定图层、只读对象等常见原因）。
    /// </summary>
    public static string DescribeWriteError(System.Exception exception)
    {
        if (exception is Autodesk.AutoCAD.Runtime.Exception acEx)
        {
            switch (acEx.ErrorStatus)
            {
                case Autodesk.AutoCAD.Runtime.ErrorStatus.OnLockedLayer:
                    return "所在图层已锁定，已跳过（解锁图层后可重新翻译）";
                case Autodesk.AutoCAD.Runtime.ErrorStatus.NotOpenForWrite:
                case Autodesk.AutoCAD.Runtime.ErrorStatus.WasOpenForRead:
                    return "对象当前不可写，已跳过";
                case Autodesk.AutoCAD.Runtime.ErrorStatus.WasErased:
                    return "对象已被删除，已跳过";
            }
        }

        return exception.Message;
    }

    private static void OnDocumentToBeDestroyed(object sender, DocumentCollectionEventArgs e)
    {
        CancelForDocument(e.Document, "图纸即将关闭，后台翻译任务已安全中止。");
    }
}
