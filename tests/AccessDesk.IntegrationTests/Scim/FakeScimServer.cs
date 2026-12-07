using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace AccessDesk.IntegrationTests.Scim;

/// <summary>
/// A SCIM 2.0 target that is allowed to misbehave, because the interesting cases in provisioning
/// are the ones where the target does not simply work.
///
/// It speaks enough of RFC 7643/7644 for the client to do its job: filter users by
/// <c>userName</c>, page through users, create one, replace <c>active</c>, and add or remove a
/// group member. What it adds is three ways to be wrong:
///
///   * <b>fail</b> - answer 503 for the next N calls, before doing anything.
///   * <b>lag</b>  - accept a write, then keep reporting the old state for the next N reads. This
///                   is a real target's eventual consistency, and it is what reconciliation
///                   exists for.
///   * <b>lie</b>  - accept a write and not apply it, or apply it and answer 500. The second is
///                   the case a delivery receipt cannot cover: the target has the person, the
///                   product never learned it, and only a lookup before the retry stops a
///                   duplicate.
///
/// It deliberately does <em>not</em> honour the <c>Idempotency-Key</c> header. A target that
/// deduplicated would hide the client's own guard, and the guard is what has to work against a
/// target that does not support the header at all. The keys it receives are recorded so a test can
/// still prove they were sent.
/// </summary>
public sealed class FakeScimServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly object _gate = new();

    /// <summary>What writes have done.</summary>
    private readonly Dictionary<string, FakeUser> _actual = new(StringComparer.Ordinal);

    /// <summary>What reads are allowed to see. Equal to <see cref="_actual"/> unless a write is lagging.</summary>
    private readonly Dictionary<string, FakeUser> _visible = new(StringComparer.Ordinal);

    private readonly Dictionary<string, HashSet<string>> _members = new(StringComparer.Ordinal);
    private int _promoteAfterReads;
    private int _nextId;

    private FakeScimServer(string groupDisplayName)
    {
        GroupDisplayName = groupDisplayName;
        GroupId = "grp-" + Guid.NewGuid().ToString("N")[..8];
        _members[GroupId] = [];

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        _app = builder.Build();
        Map(_app);
    }

    public string GroupDisplayName { get; }

    public string GroupId { get; }

    public string BaseUrl { get; private set; } = string.Empty;

    /// <summary>Answer 503 for this many calls, doing nothing else.</summary>
    public int FailNextRequests { get; set; }

    /// <summary>After a write, keep reporting the pre-write state for this many reads.</summary>
    public int LagReads { get; set; }

    /// <summary>Accept a create, answer 201, and store nothing.</summary>
    public bool IgnoreCreates { get; set; }

    /// <summary>Store the create, then answer 500. The worst case for a retry.</summary>
    public bool FailCreateAfterApplying { get; set; }

    /// <summary>Answer 200 to an <c>active</c> patch and leave the value alone.</summary>
    public bool IgnoreActivePatch { get; set; }

    /// <summary>Answer 200 to a group patch and leave the membership alone.</summary>
    public bool IgnoreGroupPatch { get; set; }

    /// <summary>Every <c>Idempotency-Key</c> the target was sent, with how many times.</summary>
    public ConcurrentDictionary<string, int> IdempotencyKeys { get; } = new(StringComparer.Ordinal);

    public int CreateCalls { get; private set; }

    public int PatchCalls { get; private set; }

    public static async Task<FakeScimServer> StartAsync(string groupDisplayName = "app-users")
    {
        var server = new FakeScimServer(groupDisplayName);
        await server._app.StartAsync();

        var address = server._app.Urls.First();
        server.BaseUrl = address.TrimEnd('/') + "/scim/v2";
        return server;
    }

    /// <summary>What the target currently holds, as a test would assert on it.</summary>
    public IReadOnlyList<FakeUser> Users()
    {
        lock (_gate)
            return _actual.Values.OrderBy(u => u.UserName, StringComparer.Ordinal).ToList();
    }

    public FakeUser? Find(string userName)
    {
        lock (_gate)
            return _actual.Values.FirstOrDefault(u => string.Equals(u.UserName, userName, StringComparison.OrdinalIgnoreCase));
    }

    public bool IsMember(string userName)
    {
        lock (_gate)
        {
            var user = _actual.Values.FirstOrDefault(u =>
                string.Equals(u.UserName, userName, StringComparison.OrdinalIgnoreCase));

            return user is not null && _members[GroupId].Contains(user.Id);
        }
    }

    /// <summary>Puts the target straight into a state, for setting up a drift case.</summary>
    public void Seed(string userName, bool active = true, bool inGroup = false)
    {
        lock (_gate)
        {
            var user = new FakeUser("u-" + Guid.NewGuid().ToString("N")[..8], userName, active);
            _actual[user.Id] = user;
            _visible[user.Id] = user;
            if (inGroup) _members[GroupId].Add(user.Id);
        }
    }

    /// <summary>Changes a person outside AccessDesk, which is the other half of what drift means.</summary>
    public void Tamper(string userName, bool? active = null, bool? inGroup = null)
    {
        lock (_gate)
        {
            var user = _actual.Values.FirstOrDefault(u =>
                string.Equals(u.UserName, userName, StringComparison.OrdinalIgnoreCase));

            if (user is null) return;

            if (active is not null)
            {
                var updated = user with { Active = active.Value };
                _actual[user.Id] = updated;
                _visible[user.Id] = updated;
            }

            if (inGroup is true) _members[GroupId].Add(user.Id);
            else if (inGroup is false) _members[GroupId].Remove(user.Id);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private void Map(WebApplication app)
    {
        app.MapGet("/scim/v2/Users", async (HttpContext context) =>
        {
            if (await Gate(context) is { } blocked) return blocked;

            var query = context.Request.Query;
            var filter = query["filter"].ToString();
            var startIndex = int.TryParse(query["startIndex"], out var s) ? Math.Max(s, 1) : 1;
            var count = int.TryParse(query["count"], out var c) ? Math.Clamp(c, 1, 1000) : 100;

            List<FakeUser> page;
            int total;

            lock (_gate)
            {
                var snapshot = _visible.Values.ToList();
                ConsumeLagRead();

                if (!string.IsNullOrWhiteSpace(filter))
                {
                    var wanted = ParseUserNameFilter(filter);
                    snapshot = wanted is null
                        ? []
                        : snapshot.Where(u => string.Equals(u.UserName, wanted, StringComparison.OrdinalIgnoreCase)).ToList();
                }

                total = snapshot.Count;
                page = snapshot
                    .OrderBy(u => u.Id, StringComparer.Ordinal)
                    .Skip(startIndex - 1)
                    .Take(count)
                    .ToList();
            }

            return Results.Json(ListResponse(page), ScimJson);
        });

        app.MapPost("/scim/v2/Users", async (HttpContext context) =>
        {
            RecordKey(context);

            if (await Gate(context) is { } blocked) return blocked;

            var body = await JsonNode.ParseAsync(context.Request.Body) as JsonObject;
            var userName = body?["userName"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(userName))
                return ScimError(400, "invalidValue", "userName is required");

            FakeUser created;

            lock (_gate)
            {
                CreateCalls++;

                if (IgnoreCreates)
                    return Results.Json(Single(NewUser(userName, active: true, stored: false)), ScimJson, statusCode: 201);

                created = NewUser(userName, active: body?["active"]?.GetValue<bool>() ?? true, stored: true);
                _actual[created.Id] = created;

                // A create that has not been promoted yet is invisible to reads until the lag is
                // consumed, which is how a lagging target behaves.
                if (LagReads > 0) _promoteAfterReads = LagReads;
                else _visible[created.Id] = created;
            }

            if (FailCreateAfterApplying)
            {
                // The person exists now and the caller will never hear about it.
                return ScimError(500, "internalError", "the server failed after applying the change");
            }

            return Results.Json(Single(created), ScimJson, statusCode: 201);
        });

        app.MapGet("/scim/v2/Users/{id}", async (string id, HttpContext context) =>
        {
            if (await Gate(context) is { } blocked) return blocked;

            lock (_gate)
            {
                var found = _visible.TryGetValue(id, out var user) ? user : null;
                ConsumeLagRead();
                return found is null ? ScimError(404, "notFound", "no such user") : Results.Json(Single(found), ScimJson);
            }
        });

        app.MapPatch("/scim/v2/Users/{id}", async (string id, HttpContext context) =>
        {
            RecordKey(context);

            if (await Gate(context) is { } blocked) return blocked;

            var body = await JsonNode.ParseAsync(context.Request.Body) as JsonObject;
            var operations = body?["Operations"] as JsonArray ?? [];

            lock (_gate)
            {
                PatchCalls++;

                if (!_actual.TryGetValue(id, out var user))
                    return ScimError(404, "notFound", "no such user");

                foreach (var operation in operations.OfType<JsonObject>())
                {
                    var path = operation["path"]?.GetValue<string>();
                    if (!string.Equals(path, "active", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (IgnoreActivePatch)
                        continue;

                    var active = operation["value"]?.GetValue<bool>() ?? false;
                    user = user with { Active = active };
                    _actual[id] = user;

                    if (LagReads > 0) _promoteAfterReads = LagReads;
                    else _visible[id] = user;
                }

                var answer = _actual[id];
                return Results.Json(Single(answer), ScimJson);
            }
        });

        app.MapGet("/scim/v2/Groups", async (HttpContext context) =>
        {
            if (await Gate(context) is { } blocked) return blocked;

            var filter = context.Request.Query["filter"].ToString();
            var wanted = ParseDisplayNameFilter(filter);

            if (wanted is not null && !string.Equals(wanted, GroupDisplayName, StringComparison.OrdinalIgnoreCase))
                return Results.Json(new JsonObject { ["schemas"] = Schemas("ListResponse"), ["totalResults"] = 0, ["Resources"] = new JsonArray() }, ScimJson);

            return Results.Json(new JsonObject
            {
                ["schemas"] = Schemas("ListResponse"),
                ["totalResults"] = 1,
                ["Resources"] = new JsonArray(GroupResource())
            }, ScimJson);
        });

        app.MapPatch("/scim/v2/Groups/{id}", async (string id, HttpContext context) =>
        {
            RecordKey(context);

            if (await Gate(context) is { } blocked) return blocked;

            if (!string.Equals(id, GroupId, StringComparison.Ordinal))
                return ScimError(404, "notFound", "no such group");

            var body = await JsonNode.ParseAsync(context.Request.Body) as JsonObject;
            var operations = body?["Operations"] as JsonArray ?? [];

            lock (_gate)
            {
                PatchCalls++;

                foreach (var operation in operations.OfType<JsonObject>())
                {
                    if (IgnoreGroupPatch) continue;

                    var op = operation["op"]?.GetValue<string>();
                    var values = operation["value"] as JsonArray ?? [];
                    var add = string.Equals(op, "add", StringComparison.OrdinalIgnoreCase);

                    foreach (var value in values.OfType<JsonObject>())
                    {
                        var memberId = value["value"]?.GetValue<string>();
                        if (string.IsNullOrWhiteSpace(memberId)) continue;

                        if (add) _members[GroupId].Add(memberId);
                        else _members[GroupId].Remove(memberId);
                    }
                }

                return Results.Json(GroupResource(), ScimJson);
            }
        });
    }

    private static readonly JsonSerializerOptions ScimJson = new(JsonSerializerDefaults.Web);

    /// <summary>Answers a 503 and consumes one unit of the failure budget, or null to carry on.</summary>
    private Task<IResult?> Gate(HttpContext context)
    {
        lock (_gate)
        {
            if (FailNextRequests <= 0)
                return Task.FromResult<IResult?>(null);

            FailNextRequests--;
        }

        return Task.FromResult<IResult?>(
            ScimError(503, "serviceUnavailable", "the target is unavailable"));
    }

    private void ConsumeLagRead()
    {
        if (_promoteAfterReads <= 0)
            return;

        _promoteAfterReads--;
        if (_promoteAfterReads > 0)
            return;

        _visible.Clear();
        foreach (var (id, user) in _actual)
            _visible[id] = user;
    }

    private FakeUser NewUser(string userName, bool active, bool stored)
    {
        var user = new FakeUser("u-" + (++_nextId).ToString("D4"), userName, active);
        return stored ? user : user;
    }

    private JsonObject Single(FakeUser user) => UserResource(user);

    private JsonObject ListResponse(IEnumerable<FakeUser> users)
    {
        var array = new JsonArray();
        foreach (var user in users)
            array.Add(UserResource(user));

        return new JsonObject
        {
            ["schemas"] = Schemas("ListResponse"),
            ["totalResults"] = array.Count,
            ["startIndex"] = 1,
            ["itemsPerPage"] = array.Count,
            ["Resources"] = array
        };
    }

    private JsonObject UserResource(FakeUser user)
    {
        var groups = new JsonArray();
        foreach (var groupId in _members.Where(m => m.Value.Contains(user.Id)).Select(m => m.Key))
        {
            groups.Add(new JsonObject
            {
                ["value"] = groupId,
                ["display"] = groupId == GroupId ? GroupDisplayName : groupId,
                ["type"] = "direct"
            });
        }

        return new JsonObject
        {
            ["schemas"] = Schemas("User"),
            ["id"] = user.Id,
            ["userName"] = user.UserName,
            ["active"] = user.Active,
            ["groups"] = groups
        };
    }

    private JsonObject GroupResource()
    {
        var members = new JsonArray();
        foreach (var memberId in _members[GroupId])
            members.Add(new JsonObject { ["value"] = memberId });

        return new JsonObject
        {
            ["schemas"] = Schemas("Group"),
            ["id"] = GroupId,
            ["displayName"] = GroupDisplayName,
            ["members"] = members
        };
    }

    private static JsonArray Schemas(string kind) =>
        new(kind switch
        {
            "User" => "urn:ietf:params:scim:schemas:core:2.0:User",
            "Group" => "urn:ietf:params:scim:schemas:core:2.0:Group",
            _ => "urn:ietf:params:scim:api:messages:2.0:ListResponse"
        });

    private static IResult ScimError(int status, string scimType, string detail) =>
        Results.Json(new JsonObject
        {
            ["schemas"] = new JsonArray("urn:ietf:params:scim:api:messages:2.0:Error"),
            ["status"] = status.ToString(),
            ["scimType"] = scimType,
            ["detail"] = detail
        }, ScimJson, statusCode: status);

    private void RecordKey(HttpContext context)
    {
        if (context.Request.Headers.TryGetValue("Idempotency-Key", out var key) && !string.IsNullOrWhiteSpace(key))
            IdempotencyKeys.AddOrUpdate(key.ToString(), 1, (_, existing) => existing + 1);
    }

    /// <summary>Reads <c>userName eq "value"</c>, which is the only filter the client sends.</summary>
    private static string? ParseUserNameFilter(string filter)
    {
        var match = System.Text.RegularExpressions.Regex.Match(
            filter, "userName\\s+eq\\s+\"(?<value>(?:[^\"\\\\]|\\\\.)*)\"",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        return match.Success
            ? match.Groups["value"].Value.Replace("\\\"", "\"", StringComparison.Ordinal)
                  .Replace("\\\\", "\\", StringComparison.Ordinal)
            : null;
    }

    private static string? ParseDisplayNameFilter(string filter)
    {
        if (string.IsNullOrWhiteSpace(filter)) return null;

        var match = System.Text.RegularExpressions.Regex.Match(
            filter, "displayName\\s+eq\\s+\"(?<value>[^\"]*)\"",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        return match.Success ? match.Groups["value"].Value : null;
    }
}

/// <summary>One person as the fake target holds them.</summary>
public sealed record FakeUser(string Id, string UserName, bool Active);
