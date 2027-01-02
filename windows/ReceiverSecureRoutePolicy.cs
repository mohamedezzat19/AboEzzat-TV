using System;
using System.Linq;

namespace AboEzzatReceiver.Windows;

public enum ReceiverSecureRouteKind
{
    Pairing,
    AuthenticatedCommand,
    Diagnostics
}

/// <summary>
/// Applies the same route allow-list and body limits as the Android Cast TLS endpoint.
/// This is a pure policy primitive; MainWindow routing integration is a separate step.
/// </summary>
public static class ReceiverSecureRoutePolicy
{
    public static bool TryClassify(string method, string rawTarget, string? contentType,
        int contentLength, out ReceiverSecureRouteKind kind, out int maximumBodyLength, out string error)
    {
        kind = default;
        maximumBodyLength = 0;
        error = "unsupported-route";

        if (string.IsNullOrEmpty(method) || method.Length > 16
            || method.Any(c => !(char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c))))
        {
            error = "invalid-method";
            return false;
        }
        if (string.IsNullOrEmpty(rawTarget) || rawTarget.Length > 8192 || rawTarget[0] != '/'
            || rawTarget.StartsWith("//", StringComparison.Ordinal)
            || rawTarget.Any(c => char.IsControl(c) || c == ' ' || c == '#'))
        {
            error = "invalid-request-target";
            return false;
        }
        if (contentLength < 0)
        {
            error = "invalid-content-length";
            return false;
        }

        string upperMethod = method.ToUpperInvariant();
        int queryIndex = rawTarget.IndexOf('?');
        string path = queryIndex < 0 ? rawTarget : rawTarget.Substring(0, queryIndex);

        if (upperMethod == "GET")
        {
            if (path.Equals("/pair", StringComparison.OrdinalIgnoreCase))
            {
                error = "pairing-code-must-not-be-in-url";
                return false;
            }
            if (path.Equals("/", StringComparison.Ordinal) && contentLength == 0
                && (rawTarget.Equals("/?command=status", StringComparison.OrdinalIgnoreCase)
                    || rawTarget.Equals("/?command=ping", StringComparison.OrdinalIgnoreCase)))
            {
                kind = ReceiverSecureRouteKind.Diagnostics;
                error = string.Empty;
                return true;
            }
            if (path.Equals("/diagnostics/latest", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/diagnostics/recent", StringComparison.OrdinalIgnoreCase))
            {
                if (contentLength != 0)
                {
                    error = "diagnostics-body-not-allowed";
                    return false;
                }
                kind = ReceiverSecureRouteKind.Diagnostics;
                error = string.Empty;
                return true;
            }
            error = "unsupported-get-route";
            return false;
        }

        if (upperMethod != "POST")
        {
            error = "unsupported-method";
            return false;
        }

        if (path.Equals("/pair", StringComparison.Ordinal) && rawTarget == "/pair")
        {
            maximumBodyLength = 1024;
            if (contentLength == 0 || contentLength > maximumBodyLength)
            {
                error = "pairing-body-size-invalid";
                return false;
            }
            string mediaType = (contentType ?? string.Empty).Split(';', 2)[0].Trim();
            if (!mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase))
            {
                error = "pairing-content-type-invalid";
                return false;
            }
            kind = ReceiverSecureRouteKind.Pairing;
            error = string.Empty;
            return true;
        }

        if (path.Equals("/play", StringComparison.Ordinal)
            || path.Equals("/queue", StringComparison.Ordinal)
            || path.Equals("/share/chunk", StringComparison.Ordinal)
            || path.Equals("/share/finish", StringComparison.Ordinal))
        {
            maximumBodyLength = path.Equals("/queue", StringComparison.Ordinal) ? 524288 : 65536;
            if (contentLength > maximumBodyLength)
            {
                error = "request-body-too-large";
                return false;
            }
            kind = ReceiverSecureRouteKind.AuthenticatedCommand;
            error = string.Empty;
            return true;
        }

        error = "unsupported-post-route";
        return false;
    }
}
