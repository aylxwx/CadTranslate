#if LEGACY_AUTOCAD
using System.Collections.Concurrent;
using System.Reflection;

namespace CadTranslate;

internal static class LegacyDependencyResolver
{
    private static readonly object SyncRoot = new();
    private static readonly ConcurrentDictionary<string, Assembly> LoadedFromPlugin = new(StringComparer.OrdinalIgnoreCase);
    private static bool _installed;

    [ThreadStatic]
    private static bool _resolving;

    public static void Install()
    {
        lock (SyncRoot)
        {
            if (_installed)
            {
                return;
            }

            AppDomain.CurrentDomain.AssemblyResolve += ResolveFromPluginDirectory;
            _installed = true;
        }
    }

    private static Assembly? ResolveFromPluginDirectory(object? sender, ResolveEventArgs args)
    {
        if (_resolving)
        {
            return null;
        }

        string? simpleName;
        try
        {
            simpleName = new AssemblyName(args.Name).Name;
        }
        catch
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(simpleName) ||
            simpleName.EndsWith(".resources", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (LoadedFromPlugin.TryGetValue(simpleName, out var cached))
        {
            return cached;
        }

        var pluginDirectory = Path.GetDirectoryName(typeof(LegacyDependencyResolver).Assembly.Location);
        if (string.IsNullOrWhiteSpace(pluginDirectory))
        {
            return null;
        }

        var candidatePath = Path.Combine(pluginDirectory, simpleName + ".dll");
        if (!File.Exists(candidatePath))
        {
            return null;
        }

        _resolving = true;
        try
        {
            var loaded = Assembly.LoadFrom(candidatePath);
            LoadedFromPlugin[simpleName] = loaded;
            return loaded;
        }
        catch
        {
            return null;
        }
        finally
        {
            _resolving = false;
        }
    }
}
#endif
