namespace AccessDesk.Infrastructure.Services;

/// <summary>
/// Turns a user agent into the short label a person recognises in their session list
/// ("Chrome on Windows", "Safari on iPhone").
/// <para>
/// This is deliberately a small, ordered match rather than a full user-agent database: it exists
/// so a session is identifiable at a glance, and the raw user agent is stored next to it for
/// anything this cannot name.
/// </para>
/// </summary>
public static class DeviceLabel
{
    public static string? From(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent))
            return null;

        var browser = DetectBrowser(userAgent);
        var platform = DetectPlatform(userAgent);

        return (browser, platform) switch
        {
            (null, null) => "Unrecognised client",
            (null, _) => platform,
            (_, null) => browser,
            _ => $"{browser} on {platform}"
        };
    }

    private static string? DetectBrowser(string userAgent)
    {
        // Order matters: Edge and Opera both contain "Chrome", and every Chromium browser
        // contains "Safari".
        if (userAgent.Contains("Edg/", StringComparison.OrdinalIgnoreCase) ||
            userAgent.Contains("EdgA/", StringComparison.OrdinalIgnoreCase))
            return "Edge";

        if (userAgent.Contains("OPR/", StringComparison.OrdinalIgnoreCase) ||
            userAgent.Contains("Opera", StringComparison.OrdinalIgnoreCase))
            return "Opera";

        if (userAgent.Contains("Firefox/", StringComparison.OrdinalIgnoreCase) ||
            userAgent.Contains("FxiOS", StringComparison.OrdinalIgnoreCase))
            return "Firefox";

        if (userAgent.Contains("Chrome/", StringComparison.OrdinalIgnoreCase) ||
            userAgent.Contains("CriOS", StringComparison.OrdinalIgnoreCase))
            return "Chrome";

        if (userAgent.Contains("Safari/", StringComparison.OrdinalIgnoreCase))
            return "Safari";

        if (userAgent.Contains("curl/", StringComparison.OrdinalIgnoreCase) ||
            userAgent.Contains("python-requests", StringComparison.OrdinalIgnoreCase) ||
            userAgent.Contains("PostmanRuntime", StringComparison.OrdinalIgnoreCase))
            return "API client";

        return null;
    }

    private static string? DetectPlatform(string userAgent)
    {
        if (userAgent.Contains("iPhone", StringComparison.OrdinalIgnoreCase))
            return "iPhone";

        if (userAgent.Contains("iPad", StringComparison.OrdinalIgnoreCase))
            return "iPad";

        if (userAgent.Contains("Android", StringComparison.OrdinalIgnoreCase))
            return "Android";

        if (userAgent.Contains("Windows", StringComparison.OrdinalIgnoreCase))
            return "Windows";

        if (userAgent.Contains("Macintosh", StringComparison.OrdinalIgnoreCase) ||
            userAgent.Contains("Mac OS X", StringComparison.OrdinalIgnoreCase))
            return "macOS";

        if (userAgent.Contains("CrOS", StringComparison.OrdinalIgnoreCase))
            return "ChromeOS";

        if (userAgent.Contains("Linux", StringComparison.OrdinalIgnoreCase))
            return "Linux";

        return null;
    }
}
