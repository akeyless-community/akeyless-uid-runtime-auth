using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

// SecretConsumer: retrieve a secret from Akeyless at runtime with no credential
// baked into the application.
//
// The only material this process touches is a short-lived Universal Identity
// child token that a separate systemd timer rotates on disk. The token is sent
// over HTTPS in the JSON request body (never passed on process command-line
// arguments where it would be visible via /proc/<pid>/cmdline).

static string Env(string name, string fallback)
    => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;

static (string? gatewayUrl, string? accessId) ReadProfileConfig(string home, string profile)
{
    if (!Regex.IsMatch(profile, @"^[A-Za-z0-9._-]+$") || profile.Contains(".."))
    {
        throw new InvalidOperationException($"Invalid Akeyless profile name: {profile}");
    }
    var profilePath = Path.Combine(home, ".akeyless", "profiles", $"{profile}.toml");
    if (!File.Exists(profilePath))
    {
        return (null, null);
    }
    var content = File.ReadAllText(profilePath);
    var gwMatch = Regex.Match(content, @"gateway_url\s*=\s*['""]([^'""]+)['""]");
    var idMatch = Regex.Match(content, @"access_id\s*=\s*['""]([^'""]+)['""]");
    return (
        gwMatch.Success ? gwMatch.Groups[1].Value.Trim() : null,
        idMatch.Success ? idMatch.Groups[1].Value.Trim() : null
    );
}

var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
var profile = Env("AKEYLESS_PROFILE", "app-uid");
var tokenFile = Env("UID_TOKEN_FILE",
    Path.Combine(home, ".akeyless-uid", "token", "uid-token"));
var secretName = args.Length > 0 ? args[0] : Env("SECRET_NAME", "/demo/db-password");

if (!File.Exists(tokenFile))
{
    Console.Error.WriteLine($"UID token file not found: {tokenFile}");
    Console.Error.WriteLine("Is the rotation timer installed and has it run at least once?");
    return 2;
}

var (profileGateway, profileAccessId) = ReadProfileConfig(home, profile);
var gateway = Env("AKEYLESS_GATEWAY", profileGateway ?? "").TrimEnd('/');
var accessId = Env("AKEYLESS_ACCESS_ID", profileAccessId ?? "");

if (!Uri.TryCreate(gateway, UriKind.Absolute, out var gatewayUri) ||
    !string.Equals(gatewayUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine("Akeyless gateway URL must be a valid https:// URL (set AKEYLESS_GATEWAY or configure profile).");
    return 2;
}
if (string.IsNullOrWhiteSpace(accessId))
{
    Console.Error.WriteLine("Akeyless access ID not found (set AKEYLESS_ACCESS_ID or configure profile).");
    return 2;
}

// Read the current token at call time so we always use the freshest rotation.
var uidToken = (await File.ReadAllTextAsync(tokenFile)).Trim();
if (uidToken.Length == 0)
{
    Console.Error.WriteLine($"UID token file is empty: {tokenFile}");
    return 2;
}

using var http = new HttpClient();

var authResp = await http.PostAsJsonAsync($"{gateway}/api/v2/auth", new Dictionary<string, object>
{
    ["access-type"] = "universal_identity",
    ["access-id"] = accessId,
    ["uid-token"] = uidToken,
});
if (!authResp.IsSuccessStatusCode)
{
    Console.Error.WriteLine($"Akeyless auth failed (HTTP {(int)authResp.StatusCode}).");
    return 1;
}
var authJson = await authResp.Content.ReadFromJsonAsync<JsonElement>();
var token = authJson.GetProperty("token").GetString();
if (string.IsNullOrWhiteSpace(token))
{
    Console.Error.WriteLine("Akeyless auth response did not include a token.");
    return 1;
}

var secretResp = await http.PostAsJsonAsync($"{gateway}/api/v2/get-secret-value", new Dictionary<string, object>
{
    ["names"] = new[] { secretName },
    ["token"] = token,
});
if (!secretResp.IsSuccessStatusCode)
{
    Console.Error.WriteLine($"Akeyless get-secret-value failed (HTTP {(int)secretResp.StatusCode}).");
    return 1;
}
var secretJson = await secretResp.Content.ReadFromJsonAsync<JsonElement>();
var secret = secretJson.GetProperty(secretName).GetString();

Console.WriteLine($"Retrieved secret '{secretName}' from Akeyless.");
Console.WriteLine($"Value: {secret}");
Console.WriteLine("No access key or long-lived credential was used or stored by this application.");
return 0;
