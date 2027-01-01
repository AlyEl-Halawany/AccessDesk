using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;

namespace AccessDesk.IntegrationTests;

/// <summary>
/// Edge cases on the API surface: the inputs a client sends by accident or on purpose, and what
/// the service answers. These are not happy-path tests; each one is a boundary the API has to
/// hold, and the QA pack in docs/qa records what running them found.
/// </summary>
public class QaApiEdgeCases : IClassFixture<AccessDeskWebApplicationFactory>
{
    private readonly AccessDeskWebApplicationFactory _factory;

    public QaApiEdgeCases(AccessDeskWebApplicationFactory factory) => _factory = factory;

    private async Task<HttpClient> AsAsync(string email, string password)
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/auth/login", new { email, password });
        response.StatusCode.Should().Be(HttpStatusCode.OK, "the seeded accounts must be able to sign in");
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private Task<HttpClient> EmployeeAsync() => AsAsync("charlie@accessdesk.dev", "Employee@123!");
    private Task<HttpClient> AdminAsync() => AsAsync("admin@accessdesk.dev", "Admin@123!");

    private static StringContent Raw(string body, string contentType = "application/json")
        => new(body, Encoding.UTF8, contentType);

    /* ------------------------------------------------------------------ sign-in */

    [Fact]
    public async Task A_wrong_password_is_refused_and_an_unknown_address_answers_the_same_way()
    {
        var client = _factory.CreateClient();

        var wrongPassword = await client.PostAsJsonAsync("/api/auth/login",
            new { email = "charlie@accessdesk.dev", password = "not-the-password" });
        var unknownAddress = await client.PostAsJsonAsync("/api/auth/login",
            new { email = "nobody@accessdesk.dev", password = "not-the-password" });

        wrongPassword.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        unknownAddress.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "a different answer for an unknown address tells an attacker which accounts exist");
    }

    [Fact]
    public async Task A_login_without_a_password_is_a_bad_request()
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/auth/login", new { email = "charlie@accessdesk.dev" });
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_login_body_that_is_not_json_is_a_bad_request_not_a_server_error()
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsync("/api/auth/login", Raw("{\"email\": \""));
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_login_sent_as_plain_text_is_an_unsupported_media_type()
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsync("/api/auth/login",
            Raw("""{"email":"charlie@accessdesk.dev","password":"Employee@123!"}""", "text/plain"));
        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
    }

    [Fact]
    public async Task An_address_that_carries_sql_never_reaches_the_database_as_sql()
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/auth/login",
            new { email = "' OR 1=1 --", password = "x" });
        response.StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_refresh_token_that_is_not_a_token_is_refused()
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = "not-a-token" });
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_tampered_access_token_is_refused()
    {
        var client = await EmployeeAsync();
        var original = client.DefaultRequestHeaders.Authorization!.Parameter!;
        // Flip one character of the payload, leaving the signature as it was.
        var parts = original.Split('.');
        var payload = parts[1].ToCharArray();
        payload[payload.Length - 2] = payload[payload.Length - 2] == 'A' ? 'B' : 'A';
        var tampered = $"{parts[0]}.{new string(payload)}.{parts[2]}";

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tampered);
        var response = await client.GetAsync("/api/auth/me");
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_current_user_endpoint_needs_a_token()
    {
        var client = _factory.CreateClient();
        (await client.GetAsync("/api/auth/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    /* ------------------------------------------------------------------ requests */

    [Fact]
    public async Task A_request_for_an_application_that_does_not_exist_is_refused()
    {
        var client = await EmployeeAsync();
        var response = await client.PostAsJsonAsync("/api/requests", new
        {
            applicationId = 99999,
            requestedLevel = "Read",
            justification = "QA edge case: an application id that is not in the catalogue.",
            durationDays = 10
        });
        response.StatusCode.Should().BeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(100000)]
    public async Task A_grant_length_outside_the_allowed_window_is_refused(int days)
    {
        var client = await EmployeeAsync();
        var response = await client.PostAsJsonAsync("/api/requests", new
        {
            applicationId = 1,
            requestedLevel = "Read",
            justification = "QA edge case: a grant length outside the allowed window.",
            durationDays = days
        });
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "a grant of {0} days should never be created", days);
    }

    [Theory]
    [InlineData("")]
    [InlineData("      ")]
    public async Task A_request_without_a_real_justification_is_refused(string justification)
    {
        var client = await EmployeeAsync();
        var response = await client.PostAsJsonAsync("/api/requests", new
        {
            applicationId = 1,
            requestedLevel = "Read",
            justification,
            durationDays = 10
        });
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_justification_far_over_any_sane_length_is_refused_rather_than_stored()
    {
        var client = await EmployeeAsync();
        var response = await client.PostAsJsonAsync("/api/requests", new
        {
            applicationId = 1,
            requestedLevel = "Read",
            justification = new string('a', 20000),
            durationDays = 10
        });
        response.StatusCode.Should().BeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task A_request_that_does_not_exist_is_not_found()
    {
        var client = await EmployeeAsync();
        (await client.GetAsync("/api/requests/999999")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_page_number_below_one_is_not_a_server_error()
    {
        var client = await EmployeeAsync();
        var response = await client.GetAsync("/api/requests/my?page=0&pageSize=20");
        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_page_size_of_one_hundred_thousand_does_not_return_everything()
    {
        var client = await EmployeeAsync();
        var response = await client.GetAsync("/api/requests/my?page=1&pageSize=100000");
        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.BadRequest);
        if (response.StatusCode == HttpStatusCode.OK)
        {
            var body = await response.Content.ReadAsStringAsync();
            body.Length.Should().BeLessThan(2_000_000, "an unbounded page size is a denial-of-service lever");
        }
    }

    [Fact]
    public async Task Nobody_can_approve_their_own_request()
    {
        var client = await EmployeeAsync();
        var created = await client.PostAsJsonAsync("/api/requests", new
        {
            applicationId = 3,
            requestedLevel = "Read",
            justification = "QA edge case: a request the requester then tries to approve himself.",
            durationDays = 10
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("requestId").GetInt32();

        var approval = await client.PostAsJsonAsync($"/api/requests/{id}/approve", new { note = "self approval" });
        approval.StatusCode.Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.BadRequest);
    }

    /* ------------------------------------------------------------------ applications */

    [Fact]
    public async Task An_application_without_a_name_is_refused()
    {
        var client = await AdminAsync();
        var response = await client.PostAsJsonAsync("/api/applications",
            new { name = "", description = "QA edge case: no name.", ownerId = 3 });
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task An_application_owned_by_nobody_is_refused()
    {
        var client = await AdminAsync();
        var response = await client.PostAsJsonAsync("/api/applications",
            new { name = "QA ownerless", description = "QA edge case: an owner that does not exist.", ownerId = 99999 });
        response.StatusCode.Should().BeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.NotFound);
    }

    /* ------------------------------------------------------------------ campaigns and provisioning */

    [Fact]
    public async Task A_review_campaign_that_does_not_exist_is_not_found()
    {
        var client = await AdminAsync();
        (await client.GetAsync("/api/reviews/999999")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_decision_on_an_item_that_does_not_exist_is_not_found()
    {
        var client = await AdminAsync();
        var response = await client.PostAsJsonAsync("/api/reviews/items/999999/decide",
            new { decision = "Approve", note = "QA edge case." });
        response.StatusCode.Should().BeOneOf(HttpStatusCode.NotFound, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_leaver_for_a_user_that_does_not_exist_is_not_found()
    {
        var client = await AdminAsync();
        var response = await client.PostAsJsonAsync("/api/jml/leaver", new { userId = 999999 });
        response.StatusCode.Should().BeOneOf(HttpStatusCode.NotFound, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_joiner_with_an_address_that_is_already_taken_is_refused()
    {
        var client = await AdminAsync();
        var response = await client.PostAsJsonAsync("/api/jml/joiner", new
        {
            firstName = "Duplicate",
            lastName = "Person",
            email = "charlie@accessdesk.dev",
            managerId = (int?)null,
            role = "Employee",
            initialPassword = (string?)null
        });
        response.StatusCode.Should().BeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task A_joiner_with_an_address_that_is_not_an_address_is_refused()
    {
        var client = await AdminAsync();
        var response = await client.PostAsJsonAsync("/api/jml/joiner", new
        {
            firstName = "Bad",
            lastName = "Address",
            email = "not-an-email",
            managerId = (int?)null,
            role = "Employee",
            initialPassword = (string?)null
        });
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Replaying_a_dead_letter_that_does_not_exist_is_not_found()
    {
        var client = await AdminAsync();
        var response = await client.PostAsync("/api/outbox/dead-letters/999999/replay", null);
        response.StatusCode.Should().BeOneOf(HttpStatusCode.NotFound, HttpStatusCode.BadRequest);
    }

    /* ------------------------------------------------------------------ protocol and headers */

    [Fact]
    public async Task An_unknown_route_is_not_found_and_the_wrong_method_is_method_not_allowed()
    {
        var client = await AdminAsync();
        (await client.GetAsync("/api/does-not-exist")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.DeleteAsync("/api/auth/login")).StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task Api_responses_are_not_sniffable_and_carry_no_server_banner()
    {
        var client = await AdminAsync();
        var response = await client.GetAsync("/api/dashboard");

        response.Headers.Should().ContainKey("X-Content-Type-Options");
        response.Headers.GetValues("X-Content-Type-Options").Should().Contain("nosniff");
        response.Headers.Should().NotContainKey("Server");
    }

    [Fact]
    public async Task Readiness_answers_with_a_status()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/health/ready");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("status");
    }

    /* ------------------------------------------------------------------ sessions */

    [Fact]
    public async Task One_person_cannot_end_a_session_that_is_not_theirs()
    {
        var employee = await EmployeeAsync();
        var response = await employee.DeleteAsync($"/api/auth/sessions/{Guid.NewGuid()}");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound,
            "answering anything else would confirm that a session id exists");
    }

    [Fact]
    public async Task Only_a_security_admin_can_list_another_persons_sessions()
    {
        var employee = await EmployeeAsync();
        var admin = await AdminAsync();

        (await employee.GetAsync("/api/auth/users/2/sessions")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await admin.GetAsync("/api/auth/users/2/sessions")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /* ------------------------------------------------------------------ notifications */

    [Fact]
    public async Task A_notification_that_is_not_the_callers_is_not_found()
    {
        var employee = await EmployeeAsync();
        (await employee.PostAsync("/api/notifications/999999/read", null))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /* ------------------------------------------------------------------ review campaigns */

    [Fact]
    public async Task A_bulk_decision_without_items_is_refused()
    {
        var admin = await AdminAsync();
        var response = await admin.PostAsJsonAsync("/api/reviews/1/items/bulk-decide", new { itemIds = Array.Empty<int>() });
        response.StatusCode.Should().BeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_bulk_decision_on_a_campaign_that_does_not_exist_is_not_found()
    {
        var admin = await AdminAsync();
        var response = await admin.PostAsJsonAsync("/api/reviews/999999/items/bulk-decide", new { itemIds = new[] { 1, 2 } });
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /* ------------------------------------------------------------------ provisioning */

    [Fact]
    public async Task A_provisioning_target_for_an_application_that_does_not_exist_is_refused()
    {
        var admin = await AdminAsync();
        var response = await admin.PostAsJsonAsync("/api/provisioning/targets", new
        {
            name = "QA target",
            applicationId = 99999,
            baseUrl = "https://scim.example.test",
            groupDisplayName = "qa-users"
        });
        response.StatusCode.Should().BeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_provisioning_target_whose_base_url_is_not_a_url_is_refused()
    {
        var admin = await AdminAsync();
        var response = await admin.PostAsJsonAsync("/api/provisioning/targets", new
        {
            name = "QA target",
            applicationId = 6,
            baseUrl = "not a url at all",
            groupDisplayName = "qa-users"
        });
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Disabling_a_target_that_does_not_exist_is_not_found()
    {
        var admin = await AdminAsync();
        (await admin.PostAsync("/api/provisioning/targets/999999/disable", null))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /* ------------------------------------------------------------------ applications */

    [Fact]
    public async Task Deleting_an_application_that_does_not_exist_is_not_found()
    {
        var admin = await AdminAsync();
        (await admin.DeleteAsync("/api/applications/999999")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Renaming_an_application_to_nothing_is_refused()
    {
        var admin = await AdminAsync();
        var response = await admin.PutAsJsonAsync("/api/applications/1",
            new { name = "", description = "QA edge case: a blank name.", ownerId = 3 });
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    /* ------------------------------------------------------------------ separation of duties */

    [Fact]
    public async Task Only_a_security_admin_can_resolve_a_separation_of_duties_flag()
    {
        var employee = await EmployeeAsync();
        var response = await employee.PostAsJsonAsync("/api/requests/1/sod-resolve",
            new { approve = true, note = "QA edge case." });
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    /* ------------------------------------------------------------------ second factor */

    [Fact]
    public async Task A_second_factor_code_that_is_wrong_is_refused()
    {
        var employee = await EmployeeAsync();
        var response = await employee.PostAsJsonAsync("/api/auth/mfa/verify", new { code = "000000" });
        response.StatusCode.Should().BeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.Unauthorized);
    }

    /* ------------------------------------------------------------------ admin surfaces that should work */

    [Fact]
    public async Task The_audit_chain_verifies_and_the_security_queue_reads()
    {
        var admin = await AdminAsync();

        var verify = await admin.GetAsync("/api/audit-logs/verify");
        verify.StatusCode.Should().Be(HttpStatusCode.OK);

        var queue = await admin.GetAsync("/api/security/queue");
        queue.StatusCode.Should().Be(HttpStatusCode.OK);

        var dashboard = await admin.GetAsync("/api/dashboard");
        dashboard.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /* ------------------------------------------------------------------ cross-origin */

    [Fact]
    public async Task A_cross_origin_request_from_a_host_that_is_not_allowed_gets_no_permission_header()
    {
        var client = await AdminAsync();
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/dashboard");
        request.Headers.Add("Origin", "https://evil.example");
        var response = await client.SendAsync(request);

        response.Headers.Should().NotContainKey("Access-Control-Allow-Origin");
    }

    /* ------------------------------------------------------------------ malformed payloads */

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    public async Task A_request_body_that_is_not_an_object_is_a_bad_request(string body)
    {
        var client = await EmployeeAsync();
        var response = await client.PostAsync("/api/requests", Raw(body));
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "a body of '{0}' is not a request and must not reach the handler", body);
    }

    [Fact]
    public async Task A_request_level_that_is_not_a_level_is_refused()
    {
        var client = await EmployeeAsync();
        var response = await client.PostAsJsonAsync("/api/requests", new
        {
            applicationId = 1,
            requestedLevel = "Superuser",
            justification = "QA edge case: a level the product does not define.",
            durationDays = 10
        });
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_grant_length_sent_as_a_string_is_refused()
    {
        var client = await EmployeeAsync();
        var response = await client.PostAsync("/api/requests", Raw(
            """{"applicationId":1,"requestedLevel":"Read","justification":"QA edge case: the length arrives as text.","durationDays":"ten"}"""));
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_negative_application_id_is_refused()
    {
        var client = await EmployeeAsync();
        var response = await client.PostAsJsonAsync("/api/requests", new
        {
            applicationId = -1,
            requestedLevel = "Read",
            justification = "QA edge case: a negative application id.",
            durationDays = 10
        });
        response.StatusCode.Should().BeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.NotFound);
    }

    /* ------------------------------------------------------------------ repeated actions */

    [Fact]
    public async Task A_request_cannot_be_approved_twice()
    {
        var employee = await EmployeeAsync();
        var manager = await AsAsync("alice@accessdesk.dev", "Manager@123!");

        var created = await employee.PostAsJsonAsync("/api/requests", new
        {
            applicationId = 4,
            requestedLevel = "Read",
            justification = "QA edge case: the same request is approved twice by the same manager.",
            durationDays = 10
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("requestId").GetInt32();

        var first = await manager.PostAsJsonAsync($"/api/requests/{id}/approve", new { note = "first" });
        first.StatusCode.Should().Be(HttpStatusCode.OK);

        var second = await manager.PostAsJsonAsync($"/api/requests/{id}/approve", new { note = "second" });
        second.StatusCode.Should().BeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task A_request_cannot_be_cancelled_twice()
    {
        var employee = await EmployeeAsync();
        var created = await employee.PostAsJsonAsync("/api/requests", new
        {
            applicationId = 5,
            requestedLevel = "Read",
            justification = "QA edge case: the same request is cancelled twice.",
            durationDays = 10
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("requestId").GetInt32();

        (await employee.PostAsync($"/api/requests/{id}/cancel", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await employee.PostAsync($"/api/requests/{id}/cancel", null))
            .StatusCode.Should().BeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.Conflict);
    }

    /* ------------------------------------------------------------------ text that is not ascii */

    [Fact]
    public async Task A_justification_in_another_script_round_trips_unchanged()
    {
        var employee = await EmployeeAsync();
        const string justification = "مراجعة وصول ربع سنوية — QA edge case, mixed script and punctuation.";

        var created = await employee.PostAsJsonAsync("/api/requests", new
        {
            applicationId = 2,
            requestedLevel = "Read",
            justification,
            durationDays = 10
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("requestId").GetInt32();

        var read = await employee.GetAsync($"/api/requests/{id}");
        read.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await read.Content.ReadAsStringAsync();
        body.Should().Contain("مراجعة وصول");
    }

    [Fact]
    public async Task A_justification_carrying_markup_is_stored_as_text()
    {
        var employee = await EmployeeAsync();
        const string justification = "<script>alert('qa')</script> QA edge case: markup in a justification field.";

        var created = await employee.PostAsJsonAsync("/api/requests", new
        {
            applicationId = 2,
            requestedLevel = "Read",
            justification,
            durationDays = 10
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("requestId").GetInt32();

        var body = await (await employee.GetAsync($"/api/requests/{id}")).Content.ReadAsStringAsync();
        // The API is a JSON service: markup is data, and escaping it here would corrupt a
        // justification that legitimately quotes HTML. What matters is that it round-trips as
        // text and that the client never hands it to an HTML sink, which the SPA does not do
        // (no dangerouslySetInnerHTML anywhere in the frontend).
        body.Should().Contain("<script>alert", "markup in a text field is stored and returned as text");
    }

    /* ------------------------------------------------------------------ list bounds */

    [Fact]
    public async Task A_negative_page_size_is_not_a_server_error()
    {
        var client = await EmployeeAsync();
        var response = await client.GetAsync("/api/requests/my?page=1&pageSize=-1");
        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.BadRequest);
    }

    /* ------------------------------------------------------------------ the boundaries themselves */

    [Theory]
    [InlineData(1)]
    [InlineData(365)]
    public async Task The_ends_of_the_grant_length_window_are_accepted(int days)
    {
        var client = await EmployeeAsync();
        var response = await client.PostAsJsonAsync("/api/requests", new
        {
            applicationId = 6,
            requestedLevel = "Read",
            justification = "QA edge case: a grant length at the edge of the documented window.",
            durationDays = days
        });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task One_day_past_the_window_is_refused()
    {
        var client = await EmployeeAsync();
        var response = await client.PostAsJsonAsync("/api/requests", new
        {
            applicationId = 6,
            requestedLevel = "Read",
            justification = "QA edge case: a grant length one day past the documented window.",
            durationDays = 366
        });
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
