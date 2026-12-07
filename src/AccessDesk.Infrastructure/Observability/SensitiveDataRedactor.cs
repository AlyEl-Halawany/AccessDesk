using System.Text.RegularExpressions;
using Serilog.Events;
using Serilog.Parsing;

namespace AccessDesk.Infrastructure.Observability;

/// <summary>
/// Decides what may leave the process in a log record. Two mechanisms, because log records
/// leak in two ways:
/// <list type="bullet">
/// <item><description><b>By property name.</b> A property called <c>Email</c>, <c>Password</c>
/// or <c>AuthenticatorKey</c> is replaced whatever it holds, so a new call site that logs one
/// cannot leak it by being written carelessly.</description></item>
/// <item><description><b>By text pattern.</b> Values that reach the message as text (an
/// interpolated string, an exception message from an SMTP relay, a connection string) are
/// matched and replaced, so a value that was never a named property is still caught.</description></item>
/// </list>
/// <para>
/// This is the redaction layer <c>docs/THREAT_MODEL.md</c> T21 says is missing. It runs in the
/// sink, on the way out, rather than at each call site: a rule at the sink cannot be forgotten
/// by the next handler someone adds.
/// </para>
/// </summary>
public static partial class SensitiveDataRedactor
{
    private static readonly MessageTemplateParser MessageTemplateParser = new();
    public const string EmailPlaceholder = "[redacted-email]";
    public const string SecretPlaceholder = "[redacted-secret]";
    public const string NamePlaceholder = "[redacted-name]";

    /// <summary>
    /// Property names whose value is never written. Matched case-insensitively and exactly, so
    /// <c>TokenVersion</c> and <c>SessionId</c> survive while <c>Token</c> and <c>Password</c>
    /// do not. A user id is not personal data here: it is the join key an operator needs.
    /// </summary>
    private static readonly HashSet<string> SecretPropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "password", "passwords", "pwd", "passphrase", "passcode", "pin",
        "newpassword", "currentpassword", "confirmpassword", "plaintextpassword",
        "secret", "secrets", "clientsecret", "jwtsecret", "sharedsecret", "signingkey",
        "privatekey", "apikey", "api_key", "accesskey", "connectionstring",
        "authenticatorkey", "totpsecret", "totpkey", "totp", "otp", "otpcode", "mfacode",
        "recoverycode", "recoverycodes", "backupcode",
        "token", "tokens", "accesstoken", "refreshtoken", "idtoken", "bearertoken",
        "sessiontoken", "csrftoken", "authorization", "cookie", "setcookie", "credential",
        "credentials", "codeverifier"
    };

    private static readonly HashSet<string> EmailPropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "email", "emails", "emailaddress", "mail", "recipient", "recipientemail",
        "toaddress", "fromaddress", "toemail", "fromemail", "useremail", "username"
    };

    private static readonly HashSet<string> PersonalNamePropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "name", "fullname", "firstname", "lastname", "surname", "givenname", "displayname",
        "actorname", "approvername", "requestername", "employeename", "managername",
        "ownername", "personname"
    };

    /// <summary>True when the property's value must be replaced wholesale.</summary>
    public static bool IsSensitivePropertyName(string name) => MaskFor(name) is not null;

    /// <summary>The placeholder for a property name, or null when the value may be written.</summary>
    public static string? MaskFor(string name)
    {
        var leaf = Leaf(name);

        if (SecretPropertyNames.Contains(leaf))
            return SecretPlaceholder;
        if (EmailPropertyNames.Contains(leaf))
            return EmailPlaceholder;
        if (PersonalNamePropertyNames.Contains(leaf))
            return NamePlaceholder;

        return null;
    }

    /// <summary>
    /// Scrubs a rendered value: email addresses, bearer tokens, JSON web tokens and
    /// <c>key=value</c> credential pairs. Everything else is returned unchanged.
    /// </summary>
    public static string RedactText(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return value ?? string.Empty;

        var redacted = EmailPattern().Replace(value, EmailPlaceholder);
        redacted = JsonWebTokenPattern().Replace(redacted, SecretPlaceholder);
        redacted = BearerTokenPattern().Replace(redacted, "Bearer " + SecretPlaceholder);
        redacted = CredentialPairPattern().Replace(redacted, m => m.Groups[1].Value + m.Groups[2].Value + SecretPlaceholder);

        return redacted;
    }

    /// <summary>
    /// Rewrites one structured value. Strings are scrubbed, structures and sequences are walked
    /// so a destructured object cannot smuggle a field past the name check.
    /// </summary>
    public static LogEventPropertyValue RedactValue(string name, LogEventPropertyValue value)
    {
        if (MaskFor(name) is { } placeholder)
            return new ScalarValue(placeholder);

        return value switch
        {
            ScalarValue { Value: string text } => new ScalarValue(RedactText(text)),
            StructureValue structure => new StructureValue(
                structure.Properties.Select(p => new LogEventProperty(p.Name, RedactValue(p.Name, p.Value))),
                structure.TypeTag),
            SequenceValue sequence => new SequenceValue(
                sequence.Elements.Select((element, index) => RedactValue(name + "[" + index + "]", element))),
            DictionaryValue dictionary => new DictionaryValue(
                dictionary.Elements.Select(pair => new KeyValuePair<ScalarValue, LogEventPropertyValue>(
                    pair.Key,
                    RedactValue(pair.Key.Value?.ToString() ?? name, pair.Value)))),
            _ => value
        };
    }

    /// <summary>
    /// Produces the record a sink is allowed to write: redacted properties, a redacted template
    /// text (an interpolated message puts values in the text, not in a property) and a redacted
    /// exception. The original event is left alone.
    /// </summary>
    public static LogEvent Redact(LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);

        var properties = logEvent.Properties
            .Select(p => new LogEventProperty(p.Key, RedactValue(p.Key, p.Value)))
            .ToList();

        var text = RedactText(logEvent.MessageTemplate.Text);
        var template = string.Equals(text, logEvent.MessageTemplate.Text, StringComparison.Ordinal)
            ? logEvent.MessageTemplate
            : MessageTemplateParser.Parse(text);

        return new LogEvent(
            logEvent.Timestamp,
            logEvent.Level,
            RedactException(logEvent.Exception),
            template,
            properties);
    }

    /// <summary>
    /// A stack trace is the most useful thing in a failure record and the easiest place for a
    /// recipient address to appear (SMTP rejections quote it). The type name and the trace stay;
    /// the text is scrubbed.
    /// </summary>
    private static Exception? RedactException(Exception? exception)
    {
        if (exception is null)
            return null;

        var rendered = exception.ToString();
        var redacted = RedactText(rendered);

        return string.Equals(rendered, redacted, StringComparison.Ordinal)
            ? exception
            : new RedactedLogException(exception.GetType().FullName ?? exception.GetType().Name, redacted);
    }

    private static string Leaf(string name)
    {
        var dot = name.LastIndexOf('.');
        return dot >= 0 && dot < name.Length - 1 ? name[(dot + 1)..] : name;
    }

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)+", RegexOptions.CultureInvariant)]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_\-]{5,}\.[A-Za-z0-9_\-]{5,}\.[A-Za-z0-9_\-]{5,}", RegexOptions.CultureInvariant)]
    private static partial Regex JsonWebTokenPattern();

    [GeneratedRegex(@"\bBearer\s+[A-Za-z0-9\-._~+/]{8,}=*", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex BearerTokenPattern();

    [GeneratedRegex(
        @"\b(password|pwd|passphrase|passcode|secret|client_secret|api[_-]?key|access[_-]?key|token|authorization|authenticator[_-]?key|totp[_-]?secret|otp)\b(\s*[=:]\s*)(""[^""]*""|'[^']*'|[^\s,;&""']+)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CredentialPairPattern();
}

/// <summary>
/// The redacted rendering of an exception, kept in the record so the failure is still readable
/// and the stack trace still points at the frame that threw.
/// </summary>
public sealed class RedactedLogException : Exception
{
    private readonly string _rendered;

    public RedactedLogException(string originalTypeName, string renderedRedacted)
        : base(renderedRedacted)
    {
        OriginalTypeName = originalTypeName;
        _rendered = renderedRedacted;
    }

    /// <summary>The type of the exception that was actually thrown.</summary>
    public string OriginalTypeName { get; }

    public override string ToString() => _rendered;
}
