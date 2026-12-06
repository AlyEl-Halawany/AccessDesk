using Microsoft.AspNetCore.Mvc;
using AccessDesk.Application.Authorization;

namespace AccessDesk.Api.Authorization;

/// <summary>
/// Turns an authorization refusal into an HTTP answer, the same way everywhere.
///
/// A caller with no standing on the resource gets 403. A caller whose request breaks a workflow
/// rule gets 400 carrying the rule's own sentence, because the useful thing to tell them is what
/// the rule is, not that they are unwelcome.
/// </summary>
public static class AccessDenialResult
{
    public static IActionResult For(AccessDecision decision) => For(decision.DenialKind, decision.DenialReason);

    public static IActionResult For(AccessDenialKind? kind, string? message) =>
        kind == AccessDenialKind.NotPermitted
            ? new ObjectResult(new { message }) { StatusCode = StatusCodes.Status403Forbidden }
            : new BadRequestObjectResult(new { message });
}
