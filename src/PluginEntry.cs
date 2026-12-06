using System.Runtime.CompilerServices;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Runtime;

[assembly: ExtensionApplication(typeof(CadTranslate.PluginEntry))]
[assembly: CommandClass(typeof(CadTranslate.Commands))]

namespace CadTranslate;

public sealed class PluginEntry : IExtensionApplication
{
#if LEGACY_AUTOCAD
    static PluginEntry()
    {
        // AutoCAD 2018–2024 托管在 .NET Framework 宿主中，不读取插件自带的 .dll.config；
        // 在任何依赖 System.Text.Json 等程序集的方法被 JIT 之前，先挂接插件目录程序集解析器。
        LegacyDependencyResolver.Install();
    }
#endif

    public void Initialize()
    {
#if LEGACY_AUTOCAD
        LegacyDependencyResolver.Install();
#endif
        InitializeCore();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void InitializeCore()
    {
        TranslationSessionRegistry.EnsureInitialized();
        RibbonMenu.Initialize();
        Application.DocumentManager.MdiActiveDocument?.Editor.WriteMessage(
            $"\n{AppVersionInfo.ProductName} V{AppVersionInfo.Version} 已加载（{AppVersionInfo.SupportedAutoCadRange}）。" +
            "功能区页签“同圆CAD翻译助手”已就绪；也可输入 CADTRANSLATE 开始翻译。\n");
    }

    public void Terminate()
    {
        TranslationPreviewWindow.CloseAll();
        DrawingQaWindow.CloseAll();
        TranslationHistoryWindow.CloseAll();
        TextStyleAdjustWindow.CloseAll();
        TranslationSessionRegistry.Terminate();
        RibbonMenu.Terminate();
    }
}
