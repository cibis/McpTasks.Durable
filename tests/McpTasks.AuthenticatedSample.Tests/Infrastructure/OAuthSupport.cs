using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using ModelContextProtocol.Authentication;

namespace McpTasks.AuthenticatedSample.Tests.Infrastructure;

/// <summary>One request the MCP client sent (bodies reduced to field names; secrets never stored).</summary>
public sealed record LoggedRequest(
    string Method,
    Uri Uri,
    int Status,
    string? WwwAuthenticate,
    IReadOnlyDictionary<string, string> Form);

/// <summary>The requests of one client, in order. Thread safe.</summary>
public sealed class RequestLog
{
    private readonly List<LoggedRequest> _entries = [];
    private readonly Lock _gate = new();

    public LoggedRequest[] Entries
    {
        get
        {
            lock (_gate)
            {
                return [.. _entries];
            }
        }
    }

    public void Add(LoggedRequest entry)
    {
        lock (_gate)
        {
            _entries.Add(entry);
        }
    }

    public LoggedRequest[] To(string pathPart) =>
        [.. Entries.Where(e => e.Uri.AbsolutePath.Contains(pathPart, StringComparison.Ordinal))];
}

/// <summary>
/// Logs every request that goes through the client's HttpClient. A form body is kept as field
/// name to value, except that the values of <c>code</c>, <c>code_verifier</c>, <c>refresh_token</c>,
/// <c>password</c> and <c>client_secret</c> are replaced by their length; no header but
/// <c>WWW-Authenticate</c> of the reply is kept (never the bearer token).
/// </summary>
public sealed class LoggingHandler(RequestLog log) : DelegatingHandler(new HttpClientHandler())
{
    private static readonly string[] Secret = ["code", "code_verifier", "refresh_token", "password", "client_secret"];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var form = new Dictionary<string, string>();
        if (request.Content is not null
            && request.Content.Headers.ContentType?.MediaType == "application/x-www-form-urlencoded")
        {
            var text = await request.Content.ReadAsStringAsync(cancellationToken);
            foreach (var (key, values) in QueryHelpers.ParseQuery(text))
            {
                form[key] = Secret.Contains(key) ? $"<{values.ToString().Length} chars>" : values.ToString();
            }
        }

        var response = await base.SendAsync(request, cancellationToken);
        log.Add(new LoggedRequest(
            request.Method.Method,
            request.RequestUri!,
            (int)response.StatusCode,
            response.Headers.WwwAuthenticate.Count == 0 ? null : string.Join(", ", response.Headers.GetValues("WWW-Authenticate")),
            form));
        return response;
    }
}

/// <summary>
/// The authorization step of the SDK client without a person: follows the authorization URI against
/// Keycloak with its own cookie jar, posts the credentials to the login form, and reads the redirect
/// to the loopback redirect URI (not followed) for <c>code</c>, <c>state</c> and <c>iss</c>.
/// </summary>
public static partial class HeadlessLogin
{
    /// <summary>The authorization URIs the handler was given (they hold no secret: PKCE challenge and state).</summary>
    public static async Task<AuthorizationResult> RunAsync(
        AuthorizationCallbackContext context,
        string user,
        string password,
        CancellationToken cancellationToken)
    {
        // Keycloak marks its session cookies Secure even on http; a browser accepts them for a loopback
        // address, .NET's cookie container does not send them, so the jar is kept here by hand.
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        var jar = new Dictionary<string, string>();

        var cookies = string.Empty;
        var current = context.AuthorizationUri;
        for (var hop = 0; hop < 10; hop++)
        {
            using var response = await SendAsync(http, jar, new HttpRequestMessage(HttpMethod.Get, current), cancellationToken);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                current = new Uri(current, response.Headers.Location!);
                if (IsRedirectUri(current, context.RedirectUri))
                {
                    return Parse(current);
                }

                continue;
            }

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            cookies = response.Headers.TryGetValues("Set-Cookie", out var setCookies)
                ? string.Join(" || ", setCookies.Select(c => Regex.Replace(c, "^([^=]+)=[^;]*", "$1=<value>")))
                : "none";
            var html = await response.Content.ReadAsStringAsync(cancellationToken);
            var match = FormAction().Match(html);
            Assert.True(match.Success, "The login page has no form.");
            var action = new Uri(current, WebUtility.HtmlDecode(match.Groups[1].Value));

            using var post = await SendAsync(
                http,
                jar,
                new HttpRequestMessage(HttpMethod.Post, action)
                {
                    Content = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["username"] = user,
                        ["password"] = password,
                        ["credentialId"] = string.Empty,
                    }),
                },
                cancellationToken);
            if (post.StatusCode != HttpStatusCode.Found)
            {
                var page = await post.Content.ReadAsStringAsync(cancellationToken);
                var message = Regex.Match(page, "id=\"kc-error-message\".*?<p[^>]*>(.*?)</p>", RegexOptions.Singleline).Groups[1].Value;
                Assert.Fail($"The login form post answered {(int)post.StatusCode} (cookies set by the login page: {cookies}):{WebUtility.HtmlDecode(message)}{(message.Length == 0 ? Regex.Replace(page, "<[^>]+>", " ")[..Math.Min(400, page.Length)] : string.Empty)}");
            }

            var location = new Uri(action, post.Headers.Location!);
            Assert.True(IsRedirectUri(location, context.RedirectUri), $"The login did not redirect to the redirect URI ({location.GetLeftPart(UriPartial.Path)}).");
            return Parse(location);
        }

        throw new InvalidOperationException("Too many redirects before the login page.");
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient http,
        Dictionary<string, string> jar,
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (jar.Count > 0)
        {
            request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", jar.Select(c => $"{c.Key}={c.Value}")));
        }

        var response = await http.SendAsync(request, cancellationToken);
        if (response.Headers.TryGetValues("Set-Cookie", out var setCookies))
        {
            foreach (var cookie in setCookies)
            {
                var pair = cookie.Split(';', 2)[0];
                var index = pair.IndexOf('=', StringComparison.Ordinal);
                if (index > 0)
                {
                    jar[pair[..index]] = pair[(index + 1)..];
                }
            }
        }

        return response;
    }

    private static bool IsRedirectUri(Uri location, Uri redirect) =>
        location.Scheme == redirect.Scheme && location.Host == redirect.Host && location.Port == redirect.Port
        && location.AbsolutePath == redirect.AbsolutePath;

    private static AuthorizationResult Parse(Uri redirected)
    {
        var query = QueryHelpers.ParseQuery(redirected.Query);
        if (query.TryGetValue("error", out var error))
        {
            Assert.Fail($"The authorization server answered an error: {error} {query.GetValueOrDefault("error_description")}");
        }

        return new AuthorizationResult
        {
            Code = query["code"].ToString(),
            State = query.TryGetValue("state", out var state) ? state.ToString() : null,
            Iss = query.TryGetValue("iss", out var iss) ? iss.ToString() : null,
        };
    }

    [GeneratedRegex("<form[^>]*\\baction=\"([^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex FormAction();
}
