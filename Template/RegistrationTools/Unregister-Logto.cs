#!/usr/bin/env dotnet
#:package Arc4u.IdpRegistration@1.0.0-preview.1
#:property PublishAot=false
#:property Nullable=enable
#:property ImplicitUsings=enable

// Deletes the Logto objects of one environment of an Arc4u solution, as its registration manifest defines them: the
// reverse of Register-Logto.cs. For Logto Cloud and Logto OSS alike.
//
//   dotnet run Unregister-Logto.cs -- --solution-path ../../../Guidance -e Development --endpoint http://localhost:3001 --what-if
//   dotnet run Unregister-Logto.cs -- --manifest ../../../Guidance/OAuth2/Guidance.Development.registration.json --endpoint https://abc123.logto.app
//   dotnet run Unregister-Logto.cs -- --solution-path ../../../Guidance --endpoint http://localhost:3001     (asks which environment)
//
// Input: OAuth2/<Solution>.<Environment>.registration.json (schema registration/v1.json), the manifest the Arc4u CLI
// wrote and Register-Logto.cs applied. One manifest, so one environment, per run. It finds the objects the way
// Register-Logto.cs does:
//
//   ClientCredentials.<key>    the application whose custom data arc4u.uniqueName is <solution>-<env>-<key>client
//   OpenIdConnect.<key>        the application whose custom data arc4u.uniqueName is <solution>-<env>-<key>
//   OAuth2.Roles               the machine-to-machine role <solution>-<env>-<role>
//   OAuth2.Scopes              the user role <solution>-<env>-users
//   OAuth2                     the API resource of the indicator (the first OAuth2.Audiences, or --indicator), only
//                              when its name is still "<Solution> API (<Env>)": one renamed or made by hand is kept
//
// and deletes them in that order: the applications (their secrets and role assignments go with them), the roles, then
// the API resource (its permissions go with it). Logto has no recycle bin: a deletion cannot be undone, and users who
// had the user role lose it.
//
// It reads nothing else: no registration result, no settings file, and it changes none.
//
// It signs in like Register-Logto.cs: --endpoint (or LOGTO_ENDPOINT), the machine-to-machine application with the
// "Logto Management API access" role in --client-id (or LOGTO_M2M_CLIENT_ID) and LOGTO_M2M_CLIENT_SECRET. It asks to
// type the environment name before it deletes anything, unless --yes. Run with --help for every option.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Arc4u.IdpRegistration;

Options options;
try
{
    options = Options.Parse(args);
}
catch (ArgumentException e)
{
    Console.Error.WriteLine(e.Message);
    Console.Error.WriteLine("Run with --help for the options.");
    return 2;
}
if (options.Help)
{
    Console.WriteLine(Options.Usage);
    return 0;
}

try
{
    return await new Unregistrar(options).RunAsync();
}
catch (Exception e) when (e is RegistrationException or LogtoException or JsonException or HttpRequestException or TaskCanceledException)
{
    Out.Error(e.Message);
    return 1;
}

#region Options

sealed class Options
{
    public string? Manifest { get; private set; }
    public string? SolutionPath { get; private set; }
    public string? Environment { get; private set; }
    public string? Endpoint { get; private set; } = System.Environment.GetEnvironmentVariable("LOGTO_ENDPOINT");
    public string? ManagementResource { get; private set; }
    public string? ClientId { get; private set; } = System.Environment.GetEnvironmentVariable("LOGTO_M2M_CLIENT_ID");
    public string ClientSecretVariable { get; private set; } = "LOGTO_M2M_CLIENT_SECRET";
    public string? IndicatorFormat { get; private set; }
    public bool KeepApi { get; private set; }
    public bool Yes { get; private set; }
    public bool WhatIf { get; private set; }
    public bool Help { get; private set; }

    public const string Usage = """
        Deletes the Logto applications, roles and API resource that a registration manifest defines (one environment).

        Usage: dotnet run Unregister-Logto.cs -- --manifest <file> --endpoint <url> [options]
               dotnet run Unregister-Logto.cs -- --solution-path <folder> [-e <environment>] --endpoint <url> [options]

          --manifest <file>             The manifest whose objects are deleted:
                                        <Solution>.<Environment>.registration.json.
          --solution-path <folder>      The solution folder: the manifest is taken from its OAuth2 folder, for the
                                        environment of -e. Without -e, it lists the manifests and asks which one.
          -e, --environment <env>       The environment whose objects are deleted (one).
          --endpoint <url>              The Logto endpoint: https://<tenant id>.logto.app, or the ENDPOINT of a Logto
                                        OSS, e.g. http://localhost:3001. Default: LOGTO_ENDPOINT.
          --management-resource <uri>   The resource of the Management API token. Default: https://<tenant
                                        id>.logto.app/api for Logto Cloud, https://default.logto.app/api otherwise.
          --client-id <id>              The App ID of the machine-to-machine application with the "Logto Management
                                        API access" role. Default: LOGTO_M2M_CLIENT_ID.
          --client-secret-env <name>    The environment variable holding its secret. Default: LOGTO_M2M_CLIENT_SECRET.
          --indicator <format>          The --indicator given to Register-Logto.cs, if any ({audience}, {solution},
                                        {environment} are replaced).
          --keep-api                    Delete the applications and the roles, and keep the API resource and its
                                        permissions.
          -y, --yes                     Do not ask for confirmation.
          --what-if                     Show what would be deleted, and delete nothing.
          -h, --help                    Show this help.
        """;

    public static Options Parse(string[] args)
    {
        var o = new Options();
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            string Value() => i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)
                ? args[++i]
                : throw new ArgumentException($"{arg} needs a value.");
            switch (arg)
            {
                case "--manifest": o.Manifest = Value(); break;
                case "--solution-path": o.SolutionPath = Value(); break;
                case "-e" or "--environment" or "--env":
                    if (o.Environment is not null) throw new ArgumentException("Name one environment: a run unregisters one manifest.");
                    o.Environment = Value();
                    if (o.Environment.Contains(',', StringComparison.Ordinal)) throw new ArgumentException("Name one environment: a run unregisters one manifest.");
                    break;
                case "--endpoint": o.Endpoint = Value(); break;
                case "--management-resource": o.ManagementResource = Value(); break;
                case "--client-id": o.ClientId = Value(); break;
                case "--client-secret-env": o.ClientSecretVariable = Value(); break;
                case "--client-secret":
                    throw new ArgumentException("The secret of the Management API client is never taken from the command line: put it in LOGTO_M2M_CLIENT_SECRET (or the variable of --client-secret-env).");
                case "--indicator": o.IndicatorFormat = Value(); break;
                case "--keep-api": o.KeepApi = true; break;
                case "-y" or "--yes": o.Yes = true; break;
                case "--what-if" or "--dry-run": o.WhatIf = true; break;
                case "-h" or "--help" or "-?": o.Help = true; break;
                default: throw new ArgumentException($"Unknown option '{arg}'.");
            }
        }
        if (o.Help) return o;
        if (o.Manifest is null && o.SolutionPath is null) throw new ArgumentException("--manifest or --solution-path is required.");
        if (o.Manifest is not null && o.SolutionPath is not null) throw new ArgumentException("Pass --manifest or --solution-path, not both.");
        if (o.Manifest is not null && o.Environment is not null) throw new ArgumentException("-e is for --solution-path: the manifest already names the environment.");
        if (string.IsNullOrWhiteSpace(o.Endpoint)) throw new ArgumentException("--endpoint (or LOGTO_ENDPOINT) is required: https://<tenant id>.logto.app, or the ENDPOINT of a Logto OSS.");
        if (!Uri.TryCreate(o.Endpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("https" or "http"))
            throw new ArgumentException($"--endpoint '{o.Endpoint}' is not an http(s) URL.");
        o.Endpoint = endpoint.GetLeftPart(UriPartial.Authority) + endpoint.AbsolutePath.TrimEnd('/');
        if (o.Endpoint.EndsWith("/oidc", StringComparison.OrdinalIgnoreCase)) o.Endpoint = o.Endpoint[..^5];
        return o;
    }
}

#endregion

#region Unregistration

sealed class Unregistrar(Options o)
{
    Logto _logto = null!;

    public async Task<int> RunAsync()
    {
        var path = o.Manifest is not null ? Path.GetFullPath(o.Manifest) : FindManifest();
        var m = LoadManifest(path);
        if (o.Environment is not null && !m.Environment.Equals(o.Environment, StringComparison.OrdinalIgnoreCase))
            throw new RegistrationException($"{path} is the manifest of {m.Environment}, not {o.Environment}.");
        Out.Line($"{m.Solution} {m.Environment}  ({path})");

        // The Management API, as Register-Logto.cs signs in to it.
        var endpoint = new Uri(o.Endpoint!);
        var cloud = endpoint.Host.EndsWith(".logto.app", StringComparison.OrdinalIgnoreCase);
        var tenant = cloud ? endpoint.Host.Split('.')[0] : "default";
        var resource = o.ManagementResource ?? $"https://{tenant}.logto.app/api";
        if (string.IsNullOrWhiteSpace(o.ClientId))
            throw new RegistrationException("--client-id (or LOGTO_M2M_CLIENT_ID) is required: the App ID of a machine-to-machine application with the \"Logto Management API access\" role.");
        var secret = System.Environment.GetEnvironmentVariable(o.ClientSecretVariable);
        if (string.IsNullOrWhiteSpace(secret))
            throw new RegistrationException($"The environment variable {o.ClientSecretVariable} is empty: set it to the secret of the machine-to-machine application {o.ClientId}.");
        _logto = new Logto(o.Endpoint!, resource, o.ClientId, secret);
        try
        {
            await _logto.TokenAsync();
        }
        catch (HttpRequestException e)
        {
            throw new RegistrationException($"Cannot reach {o.Endpoint} ({e.Message}). Check --endpoint" +
                (cloud ? "." : ": the ENDPOINT of the Logto container, its port published (3001 by default), and that it is running."));
        }
        catch (LogtoException e)
        {
            throw new RegistrationException($"Cannot get a Management API token from {o.Endpoint}/oidc/token for {resource}: {e.Message}\n" +
                "Check the endpoint, the App ID and secret, that the application is machine-to-machine and has the \"Logto Management API access\" role" +
                (cloud ? "." : ", and pass --management-resource if this is not the default tenant of a Logto OSS."));
        }
        Out.Line($"Logto {(cloud ? "Cloud" : "OSS")} {o.Endpoint} (tenant {tenant}), signed in as {o.ClientId}");
        if (o.WhatIf) Out.Line("(what if: nothing is deleted)");

        // 1. What Register-Logto.cs created for this manifest: the applications, the roles, then the API resource.
        Out.Line("");
        var targets = new List<Target>();
        var applications = await _logto.ListAsync("/applications", paged: false);
        var wantedApps = m.ClientCredentials.Keys.Select(k => ($"ClientCredentials.{k}", UniqueName(m, k + "client")))
            .Concat(m.OpenIdConnect.Keys.Select(k => ($"OpenIdConnect.{k}", UniqueName(m, k))));
        foreach (var (label, unique) in wantedApps)
        {
            var app = applications.FirstOrDefault(a => string.Equals((string?)a["customData"]?["arc4u"]?["uniqueName"], unique, StringComparison.OrdinalIgnoreCase));
            if (app is null) Out.Line($"  not found     {label}  ({unique})");
            else targets.Add(Found(new Target(label, $"the application {(string?)app["name"]} ({app["id"]})", $"/applications/{app["id"]}")));
        }

        var roles = await _logto.ListAsync("/roles");
        var wantedRoles = m.OAuth2.Roles.Select(r => ($"OAuth2.Roles.{r.Name}", UniqueName(m, r.Name))).ToList();
        if (m.OAuth2.Scopes.Count > 0) wantedRoles.Add(("OAuth2.Scopes", UniqueName(m, "users")));
        foreach (var (label, name) in wantedRoles)
        {
            var role = roles.FirstOrDefault(r => string.Equals((string?)r["name"], name, StringComparison.OrdinalIgnoreCase));
            if (role is null)
            {
                Out.Line($"  not found     {label}  (role {name})");
                continue;
            }
            var users = (int?)role["usersCount"] ?? 0;
            targets.Add(Found(new Target(label, $"the {((string?)role["type"] == "User" ? "user" : "machine-to-machine")} role {name}" +
                (users > 0 ? $", assigned to {users} user(s)" : ""), $"/roles/{role["id"]}")));
        }

        var indicator = Indicator(m);
        var apiName = $"{m.Solution} API ({m.Environment})";
        var api = (await _logto.ListAsync("/resources", paged: false)).FirstOrDefault(r => (string?)r["indicator"] == indicator);
        if (api is null) Out.Line($"  not found     OAuth2  (API resource {indicator})");
        else if (o.KeepApi) Out.Line($"  kept          OAuth2: the API resource {(string?)api["name"]} ({indicator}), --keep-api");
        else if (!string.Equals((string?)api["name"], apiName, StringComparison.Ordinal))
            Out.Warn($"The API resource {indicator} is named '{(string?)api["name"]}', not '{apiName}': it was renamed or not made by Register-Logto.cs, " +
                "so it is kept. Delete it in the Logto console (API resources) if it must go.");
        else targets.Add(Found(new Target("OAuth2", $"the API resource {apiName} ({indicator}) and its permissions", $"/resources/{api["id"]}")));

        Out.Line("");
        if (targets.Count == 0)
        {
            Out.Line("Nothing to delete.");
            return 0;
        }
        if (o.WhatIf)
        {
            Out.Line($"Would delete {targets.Count} object(s) of {m.Environment}. Logto has no recycle bin: it cannot be undone.");
            return 0;
        }

        // 2. Confirm.
        if (!o.Yes)
        {
            if (Console.IsInputRedirected) throw new RegistrationException("No console to confirm: run again with --yes.");
            Out.Warn($"{targets.Count} object(s) of {m.Solution} {m.Environment} will be deleted, with their secrets, permissions and role assignments: " +
                "this cannot be undone. Users and services that sign in with them will fail.");
            Console.Write($"Type the environment name ({m.Environment}) to continue: ");
            if (!string.Equals(Console.ReadLine()?.Trim(), m.Environment, StringComparison.Ordinal))
            {
                Out.Line("Cancelled: nothing was deleted.");
                return 1;
            }
        }

        // 3. Delete, in order: what uses the API before the API.
        var failures = 0;
        foreach (var t in targets)
        {
            try
            {
                await _logto.SendAsync(HttpMethod.Delete, t.Path);
                Out.Line($"  deleted  {t.What}");
            }
            catch (LogtoException e) when (e.Status == HttpStatusCode.NotFound)
            {
                Out.Line($"  gone     {t.What}: already deleted");
            }
            catch (LogtoException e)
            {
                failures++;
                Out.Warn($"{t.What}: {e.Message}");
            }
        }

        Out.Line("");
        if (failures > 0)
        {
            Out.Error($"{failures} object(s) could not be deleted; run again to retry.");
            return 1;
        }
        Out.Line("Done. Run Register-Logto.cs to register the environment again; its result file is now out of date.");
        return 0;
    }

    Target Found(Target t)
    {
        Out.Line($"  {(o.WhatIf ? "would delete" : "to delete   ")}  {t.Label}: {t.What}");
        return t;
    }

    // As Register-Logto.cs names the objects.
    static string UniqueName(RegistrationManifest m, string suffix) => $"{m.Solution}-{m.Environment}-{suffix}".ToLowerInvariant();

    string Indicator(RegistrationManifest m)
    {
        var audience = m.OAuth2.Audiences.FirstOrDefault() ?? "";
        return o.IndicatorFormat is null ? audience
            : o.IndicatorFormat.Replace("{audience}", audience.TrimEnd('/')).Replace("{solution}", m.Solution.ToLowerInvariant()).Replace("{environment}", m.Environment.ToLowerInvariant());
    }

    // The manifest of -e in the OAuth2 folder, or the one the user picks.
    string FindManifest()
    {
        var folder = Path.Combine(Path.GetFullPath(o.SolutionPath!), RegistrationFiles.Folder);
        if (!Directory.Exists(folder)) throw new RegistrationException($"No folder {folder}.");
        var candidates = Directory.GetFiles(folder, "*.registration.json").Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (o.Environment is not null)
            candidates = [.. candidates.Where(f => Path.GetFileName(f).EndsWith($".{o.Environment}.registration.json", StringComparison.OrdinalIgnoreCase))];

        if (candidates.Count == 0)
            throw new RegistrationException($"No {(o.Environment is null ? "" : $"{o.Environment} ")}registration manifest (*.registration.json) in {folder}.");
        if (candidates.Count == 1 && o.Environment is not null) return candidates[0];
        if (Console.IsInputRedirected || o.Yes)
            throw new RegistrationException($"Choose the manifest with -e <environment> or --manifest: {string.Join(", ", candidates.Select(Path.GetFileName))}.");

        Out.Line($"Registration manifests in {folder}:");
        for (var i = 0; i < candidates.Count; i++) Out.Line($"  {i + 1}. {Path.GetFileName(candidates[i])}");
        Console.Write($"Which environment to unregister (1-{candidates.Count}, empty to cancel)? ");
        if (int.TryParse(Console.ReadLine()?.Trim(), out var n) && n >= 1 && n <= candidates.Count) return candidates[n - 1];
        throw new RegistrationException("Cancelled: nothing was deleted.");
    }

    static RegistrationManifest LoadManifest(string path)
    {
        if (!File.Exists(path)) throw new RegistrationException($"No file {path}.");
        RegistrationManifest manifest;
        try
        {
            manifest = RegistrationJson.ReadManifest(File.ReadAllText(path));
        }
        catch (JsonException e)
        {
            throw new RegistrationException($"{path} is not a registration manifest: {e.Message}");
        }
        var errors = RegistrationManifestValidator.Validate(manifest).ToList();
        foreach (var (name, value) in new[] { ("Solution", manifest.Solution), ("Environment", manifest.Environment) })
            if (!Regex.IsMatch(value, "^[A-Za-z][A-Za-z0-9_.-]*$")) errors.Add($"{name}: '{value}' cannot be part of a Logto unique name.");
        if (errors.Count > 0) throw new RegistrationException($"{path} is not valid:\n  {string.Join("\n  ", errors)}");
        return manifest;
    }

    sealed record Target(string Label, string What, string Path);
}

sealed class RegistrationException(string message) : Exception(message);

#endregion

#region Logto Management API

// The Management API of one Logto tenant, Cloud or OSS: <endpoint>/api, with a client credentials token for <resource>.
sealed class Logto(string endpoint, string resource, string clientId, string clientSecret)
{
    const int PageSize = 100;
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(100) };
    string? _token;
    DateTimeOffset _expires;

    public async Task<string> TokenAsync()
    {
        if (_token is not null && _expires > DateTimeOffset.UtcNow.AddMinutes(5)) return _token;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{endpoint}/oidc/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["resource"] = resource,
                ["scope"] = "all",
            }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Uri.EscapeDataString(clientId)}:{Uri.EscapeDataString(clientSecret)}")));
        using var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new LogtoException($"{(int)response.StatusCode} {response.StatusCode}: {ErrorMessage(text)}", response.StatusCode);
        var json = JsonNode.Parse(text);
        _token = (string?)json?["access_token"] ?? throw new LogtoException("The token response has no access_token.");
        if (!((string?)json?["scope"] ?? "").Split(' ').Contains("all"))
            throw new LogtoException("The token has not the scope 'all': give the application the \"Logto Management API access\" role.");
        _expires = DateTimeOffset.UtcNow.AddSeconds((int?)json?["expires_in"] ?? 3600);
        return _token;
    }

    public async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, $"{endpoint}/api{path}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync());
            if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var response = await _http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            if (response.IsSuccessStatusCode) return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);

            // Throttling and server errors are retried.
            if ((response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500) && attempt < 3)
            {
                await Task.Delay(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(3 * (attempt + 1)));
                continue;
            }
            throw new LogtoException($"Logto {method} /api{path} failed ({(int)response.StatusCode} {response.StatusCode}): {ErrorMessage(text)}", response.StatusCode);
        }
    }

    // Every item of a list: by pages of 100, or in one call for the lists whose paging is optional.
    public async Task<List<JsonObject>> ListAsync(string path, bool paged = true)
    {
        var items = new List<JsonObject>();
        for (var page = 1; ; page++)
        {
            var separator = path.Contains('?') ? '&' : '?';
            var result = await SendAsync(HttpMethod.Get, paged ? $"{path}{separator}page={page}&page_size={PageSize}" : path);
            var values = (result as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            items.AddRange(values);
            if (!paged || values.Count < PageSize) return items;
        }
    }

    static string ErrorMessage(string text)
    {
        try
        {
            var json = JsonNode.Parse(text);
            var message = (string?)json?["message"] ?? (string?)json?["error_description"] ?? (string?)json?["error"];
            var code = (string?)json?["code"];
            return message is null ? text : code is null ? message : $"{message} ({code})";
        }
        catch (JsonException)
        {
            return text;
        }
    }
}

sealed class LogtoException(string message, HttpStatusCode? status = null) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;
}

#endregion

static class Out
{
    public static void Line(string text) => Console.WriteLine(text);

    public static void Warn(string text)
    {
        var color = Console.ForegroundColor;
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.Error.WriteLine($"WARNING: {text}");
        Console.ForegroundColor = color;
    }

    public static void Error(string text)
    {
        var color = Console.ForegroundColor;
        Console.ForegroundColor = ConsoleColor.Red;
        Console.Error.WriteLine($"ERROR: {text}");
        Console.ForegroundColor = color;
    }
}
