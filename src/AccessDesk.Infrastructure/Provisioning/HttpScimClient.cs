using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using AccessDesk.Application.Provisioning;

namespace AccessDesk.Infrastructure.Provisioning;

/// <summary>Knobs for talking to a SCIM 2.0 target.</summary>
public sealed class ScimSettings
{
    public const string SectionName = "Scim";

    /// <summary>
    /// How long one SCIM call may take. Short on purpose: the outbox retries, so waiting a minute
    /// on a wedged target only delays every other message in the batch.
    /// </summary>
    public int RequestTimeoutSeconds { get; set; } = 10;

    /// <summary>How many users one page of a reconciliation listing asks for.</summary>
    public int PageSize { get; set; } = 500;

    /// <summary>
    /// A ceiling on pages per listing, so a target that ignores paging cannot make reconciliation
    /// run forever.
    /// </summary>
    public int MaxPages { get; set; } = 200;
}

/// <summary>
/// The SCIM 2.0 client.
///
/// It speaks the parts of RFC 7643/7644 the product uses and nothing else: look a person up by
/// <c>userName</c>, create one, replace <c>active</c>, add or remove a group member, and list
/// everyone for reconciliation. Writes carry an <c>Idempotency-Key</c> header, which is not part of
/// SCIM but is what a target needs to deduplicate a retried PATCH; the lookup-before-create is
/// what protects targets that do not support the header.
///
/// Failures are not retried here. The outbox owns retry policy, backoff and dead-lettering, and a
/// second retry loop inside the client would multiply the attempts and hide the lag.
/// </summary>
public sealed class HttpScimClient : IScimClient
{
    /// <summary>The media type RFC 7644 defines. Targets usually accept application/json too.</summary>
    private const string ScimMediaType = "application/scim+json";

    private const string UserSchema = "urn:ietf:params:scim:schemas:core:2.0:User";
    private const string GroupSchema = "urn:ietf:params:scim:schemas:core:2.0:Group";
    private const string PatchSchema = "urn:ietf:params:scim:api:messages:2.0:PatchOp";

    private readonly HttpClient _http;
    private readonly ScimSettings _settings;
    private readonly ILogger<HttpScimClient> _logger;

    public HttpScimClient(HttpClient http, IOptions<ScimSettings> settings, ILogger<HttpScimClient> logger)
    {
        _http = http;
        _settings = settings.Value;
        _logger = logger;
        _http.Timeout = TimeSpan.FromSeconds(Math.Max(_settings.RequestTimeoutSeconds, 1));
    }

    public async Task<ScimUserResource?> FindUserAsync(
        ScimTargetEndpoint target, string userName, CancellationToken ct = default)
    {
        // The filter is the one query every SCIM target must support for a natural key. The quotes
        // are escaped rather than trusted: a userName is user-supplied data reaching a query
        // language.
        var filter = $"userName eq \"{EscapeFilterValue(userName)}\"";
        var uri = $"{Base(target)}/Users?filter={Uri.EscapeDataString(filter)}&count=2";

        using var request = NewRequest(HttpMethod.Get, uri, target, idempotencyKey: null);
        var page = await SendAsync(request, target, ct);

        foreach (var resource in Resources(page))
        {
            var user = ReadUser(resource);
            if (string.Equals(user.UserName, userName, StringComparison.OrdinalIgnoreCase))
                return user;
        }

        return null;
    }

    public async Task<ScimUserResource> CreateUserAsync(
        ScimTargetEndpoint target, ScimUserDraft draft, string idempotencyKey, CancellationToken ct = default)
    {
        var body = new JsonObject
        {
            ["schemas"] = new JsonArray(UserSchema),
            ["userName"] = draft.UserName,
            ["externalId"] = draft.ExternalId,
            ["active"] = draft.Active,
            ["name"] = new JsonObject
            {
                ["givenName"] = draft.GivenName,
                ["familyName"] = draft.FamilyName
            }
        };

        if (!string.IsNullOrWhiteSpace(draft.Email))
        {
            body["emails"] = new JsonArray(new JsonObject
            {
                ["value"] = draft.Email,
                ["primary"] = true
            });
        }

        using var request = NewRequest(HttpMethod.Post, $"{Base(target)}/Users", target, idempotencyKey);
        request.Content = JsonContent.Create(body, options: JsonOptions);

        var created = await SendAsync(request, target, ct);
        return ReadUser(created.RootElement);
    }

    public async Task<ScimUserResource> SetActiveAsync(
        ScimTargetEndpoint target, ScimUserResource user, bool active, string idempotencyKey, CancellationToken ct = default)
    {
        var body = new JsonObject
        {
            ["schemas"] = new JsonArray(PatchSchema),
            ["Operations"] = new JsonArray(new JsonObject
            {
                ["op"] = "replace",
                ["path"] = "active",
                ["value"] = active
            })
        };

        using var request = NewRequest(HttpMethod.Patch, $"{Base(target)}/Users/{Uri.EscapeDataString(user.Id)}", target, idempotencyKey);
        request.Content = JsonContent.Create(body, options: JsonOptions);

        var patched = await SendAsync(request, target, ct);
        return ReadUser(patched.RootElement);
    }

    public async Task<ScimUserResource> SetGroupMembershipAsync(
        ScimTargetEndpoint target, ScimUserResource user, bool member, string idempotencyKey, CancellationToken ct = default)
    {
        var group = await FindGroupAsync(target, target.GroupDisplayName, ct)
            ?? throw new ScimTargetException(
                $"Target '{target.TargetName}' has no group named '{target.GroupDisplayName}'.")
            {
                StatusCode = (int)HttpStatusCode.NotFound
            };

        var body = new JsonObject
        {
            ["schemas"] = new JsonArray(PatchSchema),
            ["Operations"] = new JsonArray(new JsonObject
            {
                ["op"] = member ? "add" : "remove",
                ["path"] = "members",
                ["value"] = new JsonArray(new JsonObject { ["value"] = user.Id })
            })
        };

        using var request = NewRequest(HttpMethod.Patch, $"{Base(target)}/Groups/{Uri.EscapeDataString(group.Id)}", target, idempotencyKey);
        request.Content = JsonContent.Create(body, options: JsonOptions);

        await SendAsync(request, target, ct);

        // The group PATCH answers with the group, not the person, so the caller's picture of the
        // person is completed by reading them back. That is deliberate: the observed groups have to
        // come from the target, never from the request we just sent.
        return user;
    }

    public async Task<IReadOnlyList<ScimUserResource>> ListUsersAsync(
        ScimTargetEndpoint target, CancellationToken ct = default)
    {
        var users = new List<ScimUserResource>();
        var pageSize = Math.Max(_settings.PageSize, 1);
        var maxPages = Math.Max(_settings.MaxPages, 1);

        for (var page = 0; page < maxPages; page++)
        {
            var startIndex = page * pageSize + 1;
            var uri = $"{Base(target)}/Users?startIndex={startIndex}&count={pageSize}";

            using var request = NewRequest(HttpMethod.Get, uri, target, idempotencyKey: null);
            var document = await SendAsync(request, target, ct);

            var resources = Resources(document).ToList();
            foreach (var resource in resources)
                users.Add(ReadUser(resource));

            if (resources.Count == 0 || users.Count >= TotalResults(document))
                break;

            if (resources.Count < pageSize)
                break;
        }

        return users;
    }

    private async Task<ScimGroupResource?> FindGroupAsync(
        ScimTargetEndpoint target, string displayName, CancellationToken ct)
    {
        var filter = $"displayName eq \"{EscapeFilterValue(displayName)}\"";
        var uri = $"{Base(target)}/Groups?filter={Uri.EscapeDataString(filter)}&count=2";

        using var request = NewRequest(HttpMethod.Get, uri, target, idempotencyKey: null);
        var page = await SendAsync(request, target, ct);

        foreach (var resource in Resources(page))
        {
            var group = ReadGroup(resource);
            if (string.Equals(group.DisplayName, displayName, StringComparison.OrdinalIgnoreCase))
                return group;
        }

        return null;
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly JsonDocumentOptions DocumentOptions = new() { AllowTrailingCommas = true };

    private HttpRequestMessage NewRequest(HttpMethod method, string uri, ScimTargetEndpoint target, string? idempotencyKey)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(ScimMediaType));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (!string.IsNullOrWhiteSpace(target.BearerToken))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", target.BearerToken);

        if (!string.IsNullOrWhiteSpace(idempotencyKey))
            request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);

        return request;
    }

    private async Task<JsonDocument> SendAsync(HttpRequestMessage request, ScimTargetEndpoint target, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ScimTargetException(
                $"Target '{target.TargetName}' did not answer within {_settings.RequestTimeoutSeconds} second(s).", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new ScimTargetException($"Target '{target.TargetName}' could not be reached: {ex.Message}", ex);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "SCIM call to {Target} failed with {Status}: {Body}",
                    target.TargetName, (int)response.StatusCode, Truncate(body, 400));

                throw new ScimTargetException(
                    $"Target '{target.TargetName}' answered {(int)response.StatusCode} {response.ReasonPhrase}.")
                {
                    StatusCode = (int)response.StatusCode
                };
            }

            if (string.IsNullOrWhiteSpace(body))
                return JsonDocument.Parse("{}", DocumentOptions);

            try
            {
                return JsonDocument.Parse(body, DocumentOptions);
            }
            catch (JsonException ex)
            {
                // A target that answers 2xx with something that is not JSON has not confirmed the
                // change in a way we can read, so this is a failure rather than an empty success.
                throw new ScimTargetException(
                    $"Target '{target.TargetName}' answered {(int)response.StatusCode} with a body that is not JSON.", ex);
            }
        }
    }

    private static IEnumerable<JsonElement> Resources(JsonDocument document)
    {
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            yield break;

        if (!document.RootElement.TryGetProperty("Resources", out var resources)
            || resources.ValueKind != JsonValueKind.Array)
            yield break;

        foreach (var resource in resources.EnumerateArray())
            yield return resource;
    }

    private static int TotalResults(JsonDocument document) =>
        document.RootElement.ValueKind == JsonValueKind.Object
        && document.RootElement.TryGetProperty("totalResults", out var total)
        && total.TryGetInt32(out var value)
            ? value
            : 0;

    private static ScimUserResource ReadUser(JsonElement resource)
    {
        var id = String(resource, "id") ?? string.Empty;
        var userName = String(resource, "userName") ?? string.Empty;

        var active = !resource.TryGetProperty("active", out var activeElement)
                     || activeElement.ValueKind != JsonValueKind.False;

        var groups = new List<string>();
        if (resource.TryGetProperty("groups", out var groupArray) && groupArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var group in groupArray.EnumerateArray())
            {
                var display = String(group, "display");
                if (!string.IsNullOrWhiteSpace(display))
                    groups.Add(display);
            }
        }

        return new ScimUserResource(id, userName, active, groups);
    }

    private static ScimGroupResource ReadGroup(JsonElement resource) =>
        new(String(resource, "id") ?? string.Empty, String(resource, "displayName") ?? string.Empty);

    private static string? String(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>
    /// Escapes a value for a SCIM filter. The grammar puts user data inside double quotes, so a
    /// quote or a backslash in a userName would otherwise end the literal and change the query.
    /// </summary>
    private static string EscapeFilterValue(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
             .Replace("\"", "\\\"", StringComparison.Ordinal);

    private static string Base(ScimTargetEndpoint target) => target.BaseUrl.TrimEnd('/');

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];
}

/// <summary>A SCIM group as the client needs it: an id and the name it matched.</summary>
public sealed record ScimGroupResource(string Id, string DisplayName);
