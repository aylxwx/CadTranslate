using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace CadTranslate;

internal static class RuntimeCompatibility
{
#if LEGACY_AUTOCAD
    private static readonly Random Random = new();
    private static readonly object RandomLock = new();

    public static int NextRandom(int minimum, int maximum)
    {
        lock (RandomLock)
        {
            return Random.Next(minimum, maximum);
        }
    }

    public static Task<string> ReadAsStringAsync(HttpContent content, CancellationToken cancellationToken)
    {
        return content.ReadAsStringAsync();
    }

    public static Task<Stream> ReadAsStreamAsync(HttpContent content, CancellationToken cancellationToken)
    {
        return content.ReadAsStreamAsync();
    }

    public static Exception CreateHttpRequestException(string message, Exception? inner, HttpStatusCode statusCode)
    {
        var exception = new HttpRequestException(message, inner);
        exception.Data["CadTranslateStatusCode"] = (int)statusCode;
        return exception;
    }

    public static HttpStatusCode? GetStatusCode(HttpRequestException exception)
    {
        return exception.Data["CadTranslateStatusCode"] is int code
            ? (HttpStatusCode)code
            : null;
    }
#else
    public static int NextRandom(int minimum, int maximum) => Random.Shared.Next(minimum, maximum);

    public static Task<string> ReadAsStringAsync(HttpContent content, CancellationToken cancellationToken) =>
        content.ReadAsStringAsync(cancellationToken);

    public static Task<Stream> ReadAsStreamAsync(HttpContent content, CancellationToken cancellationToken) =>
        content.ReadAsStreamAsync(cancellationToken);

    public static Exception CreateHttpRequestException(string message, Exception? inner, HttpStatusCode statusCode) =>
        new HttpRequestException(message, inner, statusCode);

    public static HttpStatusCode? GetStatusCode(HttpRequestException exception) => exception.StatusCode;
#endif

    public static bool Contains(string value, string search, StringComparison comparison)
    {
#if LEGACY_AUTOCAD
        return comparison == StringComparison.Ordinal
            ? value.IndexOf(search, StringComparison.Ordinal) >= 0
            : value.IndexOf(search, comparison) >= 0;
#else
        return value.Contains(search, comparison);
#endif
    }

    public static string Replace(string value, string oldValue, string newValue, StringComparison comparison)
    {
#if LEGACY_AUTOCAD
        if (comparison == StringComparison.Ordinal)
        {
            return value.Replace(oldValue, newValue);
        }

        return Regex.Replace(value, Regex.Escape(oldValue), _ => newValue,
            comparison == StringComparison.OrdinalIgnoreCase
                ? RegexOptions.IgnoreCase
                : RegexOptions.None);
#else
        return value.Replace(oldValue, newValue, comparison);
#endif
    }
}
