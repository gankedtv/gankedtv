using System.Reflection;
using GankedTV.Api.Auth.ApiKeys;
using Sentry;
using Sentry.Extensibility;

namespace GankedTV.Api.Observability;

/// <summary>
/// Strips credential-bearing fields from outgoing Sentry events and transactions. SendDefaultPii is
/// already false; this is belt-and-braces so auth never leaks even if another integration attaches it.
/// </summary>
public sealed class SentryPiiScrubber : ISentryEventProcessor, ISentryTransactionProcessor
{
    // Header names are case-insensitive on the wire (HTTP/2 sends them lowercase).
    private static readonly HashSet<string> SensitiveHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization",
        "Proxy-Authorization",
        "Cookie",
        "Set-Cookie",
        ApiKeyDefaults.HeaderName,
    };

    // Peek the backing field instead of the property getter — `@event.Request` lazy-instantiates,
    // so touching it on a background/hosted-service crash would attach an empty Request{} block
    // to the event we send to GlitchTip. Falls back to property access if the SDK renames the field.
    private static readonly FieldInfo? RequestField = typeof(SentryEvent)
        .GetField("_request", BindingFlags.Instance | BindingFlags.NonPublic);

    public SentryEvent Process(SentryEvent @event)
    {
        var request = RequestField is null
            ? @event.Request
            : RequestField.GetValue(@event) as SentryRequest;
        if (request is not null)
        {
            Scrub(request);
        }

        return @event;
    }

    // Transactions skip event processors but carry the same request, query string included.
    public SentryTransaction Process(SentryTransaction transaction)
    {
        Scrub(transaction.Request);
        return transaction;
    }

    // Sentry's logger provider ignores the appsettings log levels, so framework Information logs become
    // breadcrumbs, and several carry full URLs with secrets ("Request starting", the OAuth redirect).
    public static bool IsFrameworkInfoLog(string category, LogLevel level, EventId eventId, Exception? exception) =>
        level < LogLevel.Warning
        && (category.StartsWith("Microsoft.", StringComparison.Ordinal)
            || category.StartsWith("System.", StringComparison.Ordinal));

    private static void Scrub(SentryRequest request)
    {
        foreach (var name in request.Headers.Keys.Where(SensitiveHeaders.Contains).ToList())
        {
            request.Headers.Remove(name);
        }

        request.Cookies = null;
        // The SDK captures the query string regardless of SendDefaultPii; redact OAuth code/state.
        request.QueryString = SensitiveQuery.Redact(request.QueryString);
    }
}
