namespace EasySsf.Core.Support;

/// <summary>
/// What both sides ask of a URI.
/// </summary>
public static class SsfUris
{
    /// <summary>
    /// Whether the host of the URI is a loopback address: <c>localhost</c> or a name under it,
    /// <c>127.0.0.0/8</c> or <c>::1</c>. A receiver accepts <c>http</c> for a transmitter there,
    /// and a transmitter may have an <c>http</c> issuer there, on the machine of a developer.
    /// </summary>
    public static bool IsLoopback(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri || string.IsNullOrEmpty(uri.Host))
        {
            return false;
        }
        return uri.IsLoopback || uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A URL for a message, a log line or a detail of the health of an application: where it
    /// leads, without what may be a secret in it. A URL a peer chose, the poll endpoint of a
    /// stream for instance, may hold a token in its query or a password before its host; a message
    /// has the scheme, the host, the port and the path, and says when there was more.
    /// </summary>
    /// <param name="url">the URL, may be <see langword="null"/></param>
    /// <returns>the URL without user information, query and fragment; of what is no URL with a host only its scheme</returns>
    public static string ForMessage(Uri? url)
    {
        if (url is null)
        {
            return "(none)";
        }
        if (!url.IsAbsoluteUri)
        {
            return LeftOut;
        }
        if (string.IsNullOrEmpty(url.Host))
        {
            // not a URL with a host: only what says of what kind it is
            return url.Scheme + ":" + LeftOut;
        }
        string shown = url.Scheme + "://" + url.Host + (url.IsDefaultPort ? "" : ":" + url.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        string given = url.OriginalString;
        int rest = given.AsSpan().IndexOfAny('?', '#');
        // a URL without a path is shown without one, as it was given
        if (url.AbsolutePath != "/" || ((rest < 0) ? given : given[..rest]).TrimEnd().EndsWith('/'))
        {
            shown += url.AbsolutePath;
        }
        bool cut = url.UserInfo.Length > 0 || rest >= 0;
        return cut ? shown + Rest : shown;
    }

    /// <summary>
    /// The same for text that is a URL, is meant to be one, or is something else: a value of a
    /// configuration that is refused for not being a URL, or the name of a transmitter under which
    /// the same is kept as under a URL. What cannot be read as a URL with a host is cut before
    /// its query and not shown at all if it has user information.
    /// </summary>
    /// <param name="text">the text, may be <see langword="null"/></param>
    /// <returns>a URL without what may be a secret; text that has nothing of a URL as it is</returns>
    public static string ForMessage(string? text)
    {
        if (text is null)
        {
            return "(none)";
        }
        if (Uri.TryCreate(text, UriKind.Absolute, out Uri? parsed) && !string.IsNullOrEmpty(parsed.Host) && text.Contains("://", StringComparison.Ordinal))
        {
            return ForMessage(parsed);
        }
        // not a URL: what is before its query is shown
        int cut = text.AsSpan().IndexOfAny('?', '#');
        string shown = (cut >= 0) ? text[..cut] : text;
        if (shown.Contains('@'))
        {
            // user information, wherever a URL that cannot be read has it
            return LeftOut;
        }
        return (cut >= 0) ? shown + Rest : shown;
    }

    /// <summary>
    /// What an exception has to say in a message that is stored or shown, the last error of a poll
    /// in the health of an application for instance. An exception of easyssf says it with its
    /// message, which is written here and names a URL without what may be a secret. Any other one
    /// is named by its type and no more: the message of an HTTP client, a parser or a handler of
    /// the application is text of somebody else, which may quote a URL as it is, and what such a
    /// text holds cannot be told for certain.
    /// <para>
    /// An exception is one of easyssf if its type is and easyssf threw it: where it was thrown is
    /// the first frame of its stack trace. An application can make an exception of easyssf as
    /// well, a store or a token provider of its own for instance, and what it says there are its
    /// words; so is what an exception says that was never thrown, or whose stack trace the runtime
    /// does not have. The exceptions of the database stores are named by their type too, as they
    /// quote what the database said.
    /// </para>
    /// <para>
    /// What an integration has to say itself, an HTTP handler or a token provider of its own, it
    /// says with an exception it marks with <see cref="InOwnWords"/>, which is shown whatever its
    /// type and wherever it was thrown.
    /// </para>
    /// <para>
    /// An <see cref="HttpRequestException"/> is named with what kind of failure it was
    /// (<see cref="HttpRequestException.HttpRequestError"/>), which is a value of .NET and no
    /// text.
    /// </para>
    /// </summary>
    /// <param name="exception">the exception, may be <see langword="null"/></param>
    /// <returns>its message if it is one of easyssf, otherwise the name of its type</returns>
    public static string ReasonOf(Exception? exception)
    {
        if (exception is null)
        {
            return "unknown";
        }
        if (OwnWords.TryGetValue(exception, out _))
        {
            return exception.Message;
        }
        string type = exception.GetType().FullName ?? exception.GetType().Name;
        if (exception is HttpRequestException { HttpRequestError: not HttpRequestError.Unknown } http)
        {
            return type + " (" + http.HttpRequestError + ")";
        }
        bool ownWords = type.StartsWith(Easyssf, StringComparison.Ordinal) && !type.StartsWith("EasySsf.Core.Data.", StringComparison.Ordinal)
            && ThrownByEasyssf(exception);
        return ownWords ? exception.Message : type;
    }

    private const string Easyssf = "EasySsf.";

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Exception, object> OwnWords = [];

    /// <summary>
    /// Marks an exception whose message its maker wrote for a message that is stored or shown,
    /// without anything of a URL that may be a secret and without text of somebody else:
    /// <see cref="ReasonOf"/> shows its message then, whatever its type. For what easyssf says
    /// with an exception of .NET, an <see cref="ArgumentException"/> for a URL it refuses, and
    /// for what an integration has to say about a call that failed.
    /// </summary>
    /// <param name="exception">the exception</param>
    /// <returns>the exception, to throw</returns>
    public static T InOwnWords<T>(T exception)
        where T : Exception
    {
        ArgumentNullException.ThrowIfNull(exception);
        OwnWords.AddOrUpdate(exception, exception);
        return exception;
    }

    private static bool ThrownByEasyssf(Exception exception)
    {
        // the text of the stack trace and not its frames, which need what trimming takes away
        string? trace = exception.StackTrace;
        if (string.IsNullOrEmpty(trace))
        {
            return false;
        }
        int end = trace.AsSpan().IndexOfAny('\r', '\n');
        ReadOnlySpan<char> first = ((end < 0) ? trace.AsSpan() : trace.AsSpan(0, end)).Trim();
        // "at EasySsf.Receiver...", with whatever the runtime writes for "at"
        int method = first.IndexOf(' ');
        return method >= 0 && first[(method + 1)..].TrimStart().StartsWith(Easyssf, StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether a URL has user information, a name and perhaps a password before its host. Nothing
    /// of SSF logs in with it: an issuer names a transmitter or an authorization server, a push
    /// is authorized with the <c>authorization_header</c> of the stream (SSF 1.0, section 6.1.1),
    /// a poll and the stream management with an access token. RFC 9110, section 4.2.4 deprecates
    /// it, and a password in a URL ends up wherever the URL does.
    /// </summary>
    public static bool HasUserInformation(Uri? url)
    {
        return url is { IsAbsoluteUri: true, UserInfo.Length: > 0 }
            // not what .NET made of the URL only: an empty name before the @ is user information as well
            || (url is not null && Authority(url.OriginalString).Contains('@'));
    }

    private static string Authority(string url)
    {
        int start = url.IndexOf("://", StringComparison.Ordinal);
        if (start < 0)
        {
            return "";
        }
        int end = url.AsSpan(start + 3).IndexOfAny('/', '?', '#');
        return (end < 0) ? url[(start + 3)..] : url.Substring(start + 3, end);
    }

    private const string LeftOut = "(left out)";

    private const string Rest = " (the rest of the URL is left out)";
}
