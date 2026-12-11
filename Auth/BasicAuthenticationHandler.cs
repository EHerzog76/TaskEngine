using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading.Tasks;

namespace TaskEngine.Auth
{
    public class BasicAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public BasicAuthenticationHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder)
            : base(options, logger, encoder) { }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.ContainsKey("Authorization"))
            {
                Logger.LogDebug("Authentication request did not include an Authorization header.");
                return Task.FromResult(AuthenticateResult.Fail("Missing Authorization Header"));
            }

            try
            {
                var authorization = Request.Headers.Authorization.ToString();
                if (!AuthenticationHeaderValue.TryParse(authorization, out var authHeader) ||
                    string.IsNullOrWhiteSpace(authHeader.Parameter) ||
                    authHeader.Scheme != "Basic")
                {
                    Logger.LogDebug("Basic authentication request contained an invalid Authorization header.");
                    return Task.FromResult(AuthenticateResult.Fail("Invalid Authorization Header"));
                }

                var credentialBytes = Convert.FromBase64String(authHeader.Parameter);
                var credentials = Encoding.UTF8.GetString(credentialBytes).Split(':', 2);
                if (credentials.Length != 2)
                {
                    Logger.LogDebug("Basic authentication credentials were malformed.");
                    return Task.FromResult(AuthenticateResult.Fail("Invalid Authorization Header"));
                }

                var username = credentials[0];
                var password = credentials[1];

                var (role, expectedPassword) = GetRoleAndPassword(username);
                if (expectedPassword is null || password != expectedPassword)
                {
                    Logger.LogWarning("Authentication failed.");
                    return Task.FromResult(AuthenticateResult.Fail("Invalid Username or Password"));
                }

                var claims = new[]
                {
                    new Claim(ClaimTypes.Name, username),
                    new Claim(ClaimTypes.Role, role!)
                };
                var identity = new ClaimsIdentity(claims, Scheme.Name);
                var principal = new ClaimsPrincipal(identity);
                var ticket = new AuthenticationTicket(principal, Scheme.Name);

                Logger.LogInformation("Authentication succeeded for role {Role}.", role);
                return Task.FromResult(AuthenticateResult.Success(ticket));
            }
            catch (FormatException)
            {
                Logger.LogDebug("Basic authentication credentials were not valid Base64.");
                return Task.FromResult(AuthenticateResult.Fail("Invalid Authorization Header"));
            }
        }

        private (string? Role, string? Password) GetRoleAndPassword(string username)
        {
            var adminUsername = Environment.GetEnvironmentVariable("ADMIN_USERNAME");
            var adminPassword = Environment.GetEnvironmentVariable("ADMIN_PASSWORD");

            if (!string.IsNullOrEmpty(adminUsername) &&
                !string.IsNullOrEmpty(adminPassword) &&
                username == adminUsername)
            {
                return ("Admin", adminPassword);
            }

            var viewerUsername = Environment.GetEnvironmentVariable("VIEWER_USERNAME");
            var viewerPassword = Environment.GetEnvironmentVariable("VIEWER_PASSWORD");
            if (!string.IsNullOrEmpty(viewerUsername) &&
                !string.IsNullOrEmpty(viewerPassword) &&
                username == viewerUsername)
            {
                return ("Viewer", viewerPassword);
            }

            return (null, null);
        }
    }
}