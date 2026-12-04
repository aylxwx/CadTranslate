#if LEGACY_AUTOCAD
namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit
    {
    }
}

namespace CadTranslate
{
    internal static class LegacyCompatibility
    {
        public static string ToHexPrefix(byte[] bytes, int length)
        {
            return BitConverter.ToString(bytes).Replace("-", string.Empty).Substring(0, length);
        }

        // .NET Framework 4.6.2 / 4.7 尚未内置 Enumerable.ToHashSet（4.7.2 引入），在 Legacy 构建中提供兼容扩展方法。
        public static HashSet<TSource> ToHashSet<TSource>(this IEnumerable<TSource> source) =>
            new(source);

        public static HashSet<TSource> ToHashSet<TSource>(this IEnumerable<TSource> source, IEqualityComparer<TSource>? comparer) =>
            new(source, comparer);
    }
}
#endif
