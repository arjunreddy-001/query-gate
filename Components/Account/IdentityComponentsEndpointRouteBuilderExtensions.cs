using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using DbAccessManager.Data;

namespace Microsoft.AspNetCore.Routing;

public static class IdentityComponentsEndpointRouteBuilderExtensions
{
    // These endpoints are required by the Identity Razor components defined in the /Components/Account/Pages directory of this project.
    public static IEndpointConventionBuilder MapAdditionalIdentityEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var accountGroup = endpoints.MapGroup("/Account");
        var loggerFactory = endpoints.ServiceProvider.GetRequiredService<ILoggerFactory>();
        var antiforgeryLogger = loggerFactory.CreateLogger("DbAccessManager.Antiforgery");

        static async Task<IResult> PerformLogoutAsync(
            ClaimsPrincipal user,
            SignInManager<ApplicationUser> signInManager,
            HttpContext http,
            DbAccessManager.Services.AuditService audit,
            string? returnUrl)
        {
            var userId = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? "";
            var userName = user.Identity?.Name ?? "";
            if (!string.IsNullOrEmpty(userId) || !string.IsNullOrEmpty(userName))
            {
                await audit.TryWriteAsync(
                    new DbAccessManager.Services.Actor(userId, userName, http.Connection.RemoteIpAddress?.ToString(), http.Request.Headers.UserAgent.ToString()),
                    "Auth", "Logout", "Success");
            }

            await signInManager.SignOutAsync();
            try { await http.SignOutAsync(IdentityConstants.ExternalScheme); } catch { }

            if (!string.IsNullOrWhiteSpace(returnUrl) &&
                !returnUrl.Contains("dashboard", StringComparison.OrdinalIgnoreCase) &&
                returnUrl != "/" && returnUrl != "~/")
            {
                var target = returnUrl.StartsWith('/') ? returnUrl : $"/{returnUrl}";
                return TypedResults.LocalRedirect(target);
            }

            return TypedResults.LocalRedirect("/Account/Login");
        }

        accountGroup.MapPost("/Logout", (
            ClaimsPrincipal user,
            [FromServices] SignInManager<ApplicationUser> signInManager,
            HttpContext http,
            [FromServices] DbAccessManager.Services.AuditService audit,
            [FromForm] string? returnUrl) => PerformLogoutAsync(user, signInManager, http, audit, returnUrl));

        accountGroup.MapGet("/Logout", (
            ClaimsPrincipal user,
            [FromServices] SignInManager<ApplicationUser> signInManager,
            HttpContext http,
            [FromServices] DbAccessManager.Services.AuditService audit,
            [FromQuery] string? returnUrl) => PerformLogoutAsync(user, signInManager, http, audit, returnUrl));

        accountGroup.MapPost("/PasskeyCreationOptions", async (
            HttpContext context,
            [FromServices] UserManager<ApplicationUser> userManager,
            [FromServices] SignInManager<ApplicationUser> signInManager,
            [FromServices] IAntiforgery antiforgery) =>
        {
            try
            {
                await antiforgery.ValidateRequestAsync(context);
            }
            catch (AntiforgeryValidationException ex)
            {
                antiforgeryLogger.LogWarning(
                    ex, "PasskeyCreationOptions antiforgery validation failed for {User}", context.User.Identity?.Name ?? "anonymous");
                return Results.BadRequest("Invalid or expired security token. Please refresh the page and try again.");
            }

            var user = await userManager.GetUserAsync(context.User);
            if (user is null)
            {
                return Results.NotFound($"Unable to load user with ID '{userManager.GetUserId(context.User)}'.");
            }

            var userId = await userManager.GetUserIdAsync(user);
            var userName = await userManager.GetUserNameAsync(user) ?? "User";
            var optionsJson = await signInManager.MakePasskeyCreationOptionsAsync(new()
            {
                Id = userId,
                Name = userName,
                DisplayName = userName
            });
            return TypedResults.Content(optionsJson, contentType: "application/json");
        });

        accountGroup.MapPost("/PasskeyRequestOptions", async (
            HttpContext context,
            [FromServices] UserManager<ApplicationUser> userManager,
            [FromServices] SignInManager<ApplicationUser> signInManager,
            [FromServices] IAntiforgery antiforgery,
            [FromQuery] string? username) =>
        {
            try
            {
                await antiforgery.ValidateRequestAsync(context);
            }
            catch (AntiforgeryValidationException ex)
            {
                antiforgeryLogger.LogWarning(
                    ex, "PasskeyRequestOptions antiforgery validation failed for {User}", username ?? "anonymous");
                return Results.BadRequest("Invalid or expired security token. Please refresh the page and try again.");
            }

            var user = string.IsNullOrEmpty(username) ? null : await userManager.FindByNameAsync(username);
            var optionsJson = await signInManager.MakePasskeyRequestOptionsAsync(user);
            return TypedResults.Content(optionsJson, contentType: "application/json");
        });

        var manageGroup = accountGroup.MapGroup("/Manage").RequireAuthorization();

        var downloadLogger = loggerFactory.CreateLogger("DownloadPersonalData");

        manageGroup.MapPost("/DownloadPersonalData", async (
            HttpContext context,
            [FromServices] UserManager<ApplicationUser> userManager,
            [FromServices] AuthenticationStateProvider authenticationStateProvider) =>
        {
            var user = await userManager.GetUserAsync(context.User);
            if (user is null)
            {
                return Results.NotFound($"Unable to load user with ID '{userManager.GetUserId(context.User)}'.");
            }

            var userId = await userManager.GetUserIdAsync(user);
            downloadLogger.LogInformation("User with ID '{UserId}' asked for their personal data.", userId);

            // Only include personal data for download
            var personalData = new Dictionary<string, string>();
            var personalDataProps = typeof(ApplicationUser).GetProperties().Where(
                prop => Attribute.IsDefined(prop, typeof(PersonalDataAttribute)));
            foreach (var p in personalDataProps)
            {
                personalData.Add(p.Name, p.GetValue(user)?.ToString() ?? "null");
            }

            var logins = await userManager.GetLoginsAsync(user);
            foreach (var l in logins)
            {
                personalData.Add($"{l.LoginProvider} external login provider key", l.ProviderKey);
            }

            personalData.Add("Authenticator Key", (await userManager.GetAuthenticatorKeyAsync(user))!);
            var fileBytes = JsonSerializer.SerializeToUtf8Bytes(personalData);

            context.Response.Headers.TryAdd("Content-Disposition", "attachment; filename=PersonalData.json");
            return TypedResults.File(fileBytes, contentType: "application/json", fileDownloadName: "PersonalData.json");
        });

        return accountGroup;
    }
}
