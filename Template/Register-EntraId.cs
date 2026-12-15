#!/usr/bin/env dotnet
#:package Azure.Identity@1.21.0
#:property PublishAot=false
#:property Nullable=enable
#:property ImplicitUsings=enable

// Registers in Entra ID (Azure AD) the applications a generated Arc4u solution needs, per environment, and writes
// the values into the solution's settings.
//
//   dotnet run Register-EntraId.cs -- --solution-path ../../Guidance --what-if
//   dotnet run Register-EntraId.cs -- --solution-path ../../Guidance
//
// The solution has one gateway, which signs users in with OpenID Connect and also accepts OAuth2 bearer tokens, and
// services behind it (Contract, ...) that only validate OAuth2 bearer tokens. The script finds them by their
// appsettings.<Environment>.json files: a host whose Authentication section has OpenId.Settings is the Gtw, any other
// host with an Authentication section is an OAuth2-only service.
//
// Per environment it creates or updates:
//
//   <Solution> API (<Env>)             The resource every token is issued for. Identifier URI
//                                      api://<app id of the API>, delegated scope user_impersonation,
//                                      application role Service.Access, v2 access tokens (aud = app id of the API,
//                                      issuer https://login.microsoftonline.com/<tenant>/v2.0, the issuer of the
//                                      metadata address https://login.microsoftonline.com/<tenant>/v2.0).
//   <Solution> Gtw (<Env>)             The OpenID Connect web client of the gateway: /signin-oidc and
//                                      /signout-callback-oidc redirects, openid profile offline_access User.Read and
//                                      the API scope (pre-authorized), a client secret.
//   <Solution> Service client (<Env>)  The client-credentials caller (ClientTokens.Service of the services), granted
//                                      Service.Access. Skip it with --skip-service-client.
//
// The services get no registration of their own: they validate tokens issued for the API.
//
// It signs in to Microsoft Graph with the Azure CLI (az login --allow-no-subscriptions). It can run again: it finds the
// apps by unique name (<solution>-<environment>-api, -gtw, -serviceclient), keeps what it does not manage, leaves the
// API with only its current identifier URI, and adds a client secret only to a new app or with --new-secret. Run with --help for every option.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Azure.Core;
using Azure.Identity;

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
    return await new Registrar(options).RunAsync();
}
catch (Exception e) when (e is RegistrationException or GraphException or AuthenticationFailedException or CredentialUnavailableException)
{
    Out.Error(e.Message);
    return 1;
}

#region Options

sealed class Options
{
    public string? SolutionPath { get; private set; }
    public string? Solution { get; private set; }
    public List<string> Environments { get; } = [];
    public string? TenantId { get; private set; }
    public Dictionary<string, string> GtwUrls { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string IdentifierUriFormat { get; private set; } = "api://{appId}";
    public string Scope { get; private set; } = "user_impersonation";
    public string CallbackPath { get; private set; } = "/signin-oidc";
    public string SignedOutCallbackPath { get; private set; } = "/signout-callback-oidc";
    public bool EnableIdTokenIssuance { get; private set; }
    public bool SkipServiceClient { get; private set; }
    public bool NewSecret { get; private set; }
    public int SecretMonths { get; private set; } = 12;
    public bool GrantAdminConsent { get; private set; }
    public bool NoSettings { get; private set; }
    public bool RestoreDeleted { get; private set; }
    public bool WriteSecrets { get; private set; }
    public string? OutFile { get; private set; }
    public bool WhatIf { get; private set; }
    public bool Help { get; private set; }

    public const string Usage = """
        Registers the Entra ID applications of a generated Arc4u solution (Gtw: OpenID Connect + OAuth2, services: OAuth2).

        Usage: dotnet run Register-EntraId.cs -- --solution-path <folder> [options]

          --solution-path <folder>      The solution folder (required). Its hosts are found by their
                                        appsettings.<Environment>.json files with an Authentication section.
          --solution <name>             The solution name. Default: the name of the only .slnx/.sln in the folder.
          -e, --environment <env>       The environment to register and the settings to update: Development uses
                                        appsettings.Development.json, Staging appsettings.Staging.json, ...
                                        Repeat it, or separate names with commas, for more (-e Development,Staging).
                                        Default: every environment that has an appsettings.<env>.json.
          --tenant <id>                 The tenant. Default: the tenant of the current az login.
          --gtw-url [<env>=]<url>       The base URL of the Gtw for an environment; repeat it per environment.
                                        Default: the https applicationUrl of launchSettings.json for Development,
                                        else the origin of HealthChecksUI.HealthChecks[0].Uri in the Gtw settings.
          --identifier-uri-format <f>   The identifier URI of the API; {solution}, {environment}, {tenantId} and
                                        {appId} are replaced. Default: api://{appId}, the app id of the API,
                                        unique and accepted by every tenant. Other accepted forms:
                                        api://{tenantId}/{solution}.{environment}, or
                                        https://<verified domain>/{solution}/{environment}.
          --scope <name>                The delegated scope of the API. Default: user_impersonation.
          --callback-path <path>        The OpenID Connect redirect path of the Gtw. Default: /signin-oidc.
          --signed-out-callback-path <path>
                                        The post-logout redirect path. Default: /signout-callback-oidc.
          --enable-id-token-issuance    Let the Gtw receive ID tokens from the authorize endpoint (hybrid flow).
          --skip-service-client         Do not register the client-credentials client.
          --new-secret                  Add a new client secret to the existing Gtw and Service client apps.
          --secret-months <n>           The lifetime of a new secret, 1-24 months. Default: 12.
          --grant-admin-consent         Grant tenant-wide consent to the Gtw for openid, profile, offline_access
                                        and User.Read (needs an administrator).
          --restore-deleted             Restore an app that was deleted (it stays 30 days in the recycle bin and
                                        keeps its unique name, so no new app can be created), and give it a new
                                        client secret.
          --no-settings                 Do not change the settings files; only print the values.
          --write-secrets               Write new secrets, in clear text, into the settings files. Without it they
                                        are only printed: encrypt them for the settings (Decrypt:<value>).
          --out-file <file>             Also write the result, secrets included, to this JSON file.
          --what-if                     Show what would be created or changed, and change nothing.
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
                case "--solution-path": o.SolutionPath = Value(); break;
                case "--solution": o.Solution = Value(); break;
                case "-e" or "--environment" or "--env": o.Environments.AddRange(Value().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)); break;
                case "--tenant": o.TenantId = Value(); break;
                case "--gtw-url":
                    var v = Value();
                    var eq = v.IndexOf('=');
                    if (eq > 0 && !v[..eq].Contains("://", StringComparison.Ordinal)) o.GtwUrls[v[..eq]] = v[(eq + 1)..].TrimEnd('/');
                    else o.GtwUrls[""] = v.TrimEnd('/');
                    break;
                case "--identifier-uri-format": o.IdentifierUriFormat = Value(); break;
                case "--scope": o.Scope = Value(); break;
                case "--callback-path": o.CallbackPath = Value(); break;
                case "--signed-out-callback-path": o.SignedOutCallbackPath = Value(); break;
                case "--enable-id-token-issuance": o.EnableIdTokenIssuance = true; break;
                case "--skip-service-client": o.SkipServiceClient = true; break;
                case "--new-secret": o.NewSecret = true; break;
                case "--secret-months":
                    o.SecretMonths = int.TryParse(Value(), out var m) && m is >= 1 and <= 24 ? m : throw new ArgumentException("--secret-months must be 1 to 24.");
                    break;
                case "--grant-admin-consent": o.GrantAdminConsent = true; break;
                case "--no-settings": o.NoSettings = true; break;
                case "--restore-deleted": o.RestoreDeleted = true; break;
                case "--write-secrets": o.WriteSecrets = true; break;
                case "--out-file": o.OutFile = Value(); break;
                case "--what-if" or "--dry-run": o.WhatIf = true; break;
                case "-h" or "--help" or "-?": o.Help = true; break;
                default: throw new ArgumentException($"Unknown option '{arg}'.");
            }
        }
        if (!o.Help && o.SolutionPath is null) throw new ArgumentException("--solution-path is required.");
        if (o.GtwUrls.ContainsKey("") && o.Environments.Count != 1)
            throw new ArgumentException("--gtw-url without '<env>=' needs exactly one --environment.");
        return o;
    }
}

#endregion

#region Registration

sealed class Registrar(Options o)
{
    const string GraphAppId = "00000003-0000-0000-c000-000000000000";
    const string RoleValue = "Service.Access";
    const string Tool = "Register-EntraId.cs";

    static readonly (string Name, string Id)[] GraphScopes =
    [
        ("openid", "37f7f235-527c-4136-accd-4a02d197296e"),
        ("profile", "14dad69e-099b-42c9-810b-d002981feec1"),
        ("offline_access", "7427e0e9-2fba-42fe-b0c0-848c9e6a8182"),
        ("User.Read", "e1fe6dd8-ba31-4d61-89e7-88639da4683d"),
    ];

    static readonly string[] EntraClaimsIdentifier = ["http://schemas.microsoft.com/identity/claims/objectidentifier", "oid"];

    Graph _graph = null!;
    string _solution = "";
    string _solutionLower = "";
    string _tenantId = "";

    public async Task<int> RunAsync()
    {
        var root = Path.GetFullPath(o.SolutionPath!);
        if (!Directory.Exists(root)) throw new RegistrationException($"No folder {root}.");

        _solution = o.Solution ?? FindSolutionName(root);
        if (!Regex.IsMatch(_solution, "^[A-Za-z][A-Za-z0-9_.-]*$")) throw new RegistrationException($"Invalid solution name '{_solution}'.");
        _solutionLower = _solution.ToLowerInvariant();

        var hosts = Host.Discover(root);
        var gtws = hosts.Where(h => h.IsGtw).ToList();
        if (gtws.Count != 1)
            throw new RegistrationException($"Found {gtws.Count} hosts whose settings have Authentication.OpenId.Settings in {root}; expected one Gtw.");
        var gtwHost = gtws[0];
        var services = hosts.Where(h => !h.IsGtw).ToList();

        var known = hosts.SelectMany(h => h.Files.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Order(EnvironmentOrder.Instance).ToList();
        var environments = o.Environments.Count > 0 ? o.Environments : known;
        foreach (var env in environments)
            if (!known.Contains(env, StringComparer.OrdinalIgnoreCase))
                throw new RegistrationException($"Unknown environment '{env}'; found: {string.Join(", ", known)}.");
        environments = [.. environments.Select(e => known.First(k => k.Equals(e, StringComparison.OrdinalIgnoreCase)))];

        Out.Line($"Solution {_solution}  ({root})");
        Out.Line($"  Gtw       {gtwHost.Name}  (OpenID Connect + OAuth2)");
        foreach (var s in services) Out.Line($"  Service   {s.Name}  (OAuth2{(s.HasClientTokens ? ", client credentials" : "")})");

        // Microsoft Graph through the Azure CLI sign-in.
        var credential = new AzureCliCredential(new AzureCliCredentialOptions { TenantId = o.TenantId });
        _graph = new Graph(credential);
        AccessToken token;
        try
        {
            token = await _graph.TokenAsync();
        }
        catch (Exception e) when (e is AuthenticationFailedException or CredentialUnavailableException)
        {
            var login = o.TenantId is null ? "az login --allow-no-subscriptions" : $"az login --tenant {o.TenantId} --allow-no-subscriptions";
            throw new RegistrationException($"Cannot get a Microsoft Graph token from the Azure CLI: run \"{login}\" first. ({e.Message.Split('\n')[0]})");
        }
        var claims = Jwt.Payload(token.Token);
        var tenantId = (string?)claims["tid"] ?? throw new RegistrationException("The Graph token has no tenant id.");
        if (o.TenantId is not null && !tenantId.Equals(o.TenantId, StringComparison.OrdinalIgnoreCase))
            throw new RegistrationException($"az is signed in to tenant {tenantId}, not {o.TenantId}: run \"az login --tenant {o.TenantId} --allow-no-subscriptions\".");
        Out.Line($"Tenant {tenantId}, signed in as {(string?)claims["upn"] ?? (string?)claims["unique_name"] ?? (string?)claims["appid"]}");
        if (o.WhatIf) Out.Line("(what if: nothing is created or changed)");

        var results = new List<Result>();
        foreach (var env in environments)
        {
            var gtwBase = ResolveGtwUrl(gtwHost, env);
            _tenantId = tenantId;
            results.Add(await RegisterAsync(env, tenantId, gtwBase));
        }

        if (!o.NoSettings)
        {
            Out.Line("");
            Out.Line(o.WhatIf ? "Settings that would change" : "Settings");
            foreach (var r in results) UpdateSettings(r, gtwHost, services);
        }

        Report(results);
        return 0;
    }

    static string FindSolutionName(string root)
    {
        var files = Directory.GetFiles(root, "*.slnx").Concat(Directory.GetFiles(root, "*.sln")).ToList();
        var names = files.Select(Path.GetFileNameWithoutExtension).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return names.Count == 1 ? names[0]! : throw new RegistrationException($"Found {names.Count} solution files in {root}; pass the name with --solution.");
    }

    string ResolveGtwUrl(Host gtw, string env)
    {
        if (o.GtwUrls.TryGetValue(env, out var url) || o.GtwUrls.TryGetValue("", out url)) return url;

        if (env.Equals("Development", StringComparison.OrdinalIgnoreCase))
        {
            var launch = Path.Combine(gtw.ProjectDir, "Properties", "launchSettings.json");
            if (File.Exists(launch) && SettingsFile.Load(launch).Root["profiles"] is JsonObject profiles)
            {
                var https = profiles.Select(p => (string?)p.Value?["applicationUrl"])
                    .SelectMany(u => (u ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    .FirstOrDefault(u => u.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
                if (https is not null) return https.TrimEnd('/');
            }
        }

        if (gtw.Files.TryGetValue(env, out var file) &&
            SettingsFile.Load(file).Root["HealthChecksUI"]?["HealthChecks"] is JsonArray checks &&
            checks.Select(c => (string?)c?["Uri"]).FirstOrDefault(u => Uri.TryCreate(u, UriKind.Absolute, out _)) is { } check)
            return new Uri(check).GetLeftPart(UriPartial.Authority);

        throw new RegistrationException($"Cannot find the Gtw URL for {env}: pass --gtw-url {env}=https://<host>.");
    }

    async Task<Result> RegisterAsync(string env, string tenantId, string gtwBase)
    {
        var envLower = env.ToLowerInvariant();
        string[] redirectUris = [gtwBase + o.CallbackPath, gtwBase + o.SignedOutCallbackPath];
        Out.Line("");
        Out.Line($"{env}  (Gtw {gtwBase})");

        // 1. API: the audience of the Gtw and of the services.
        var apiName = $"{_solution} API ({env})";
        string scopeId = "", roleId = "";
        var (api, _) = await SetApplicationAsync($"{_solutionLower}-{envLower}-api", apiName, app =>
            ApiBody(app, IdentifierUri(env, (string)app["appId"]!), null, out scopeId, out roleId));
        var apiAppId = (string)api["appId"]!;
        var identifierUri = IdentifierUri(env, apiAppId);
        var apiSpId = await EnsureServicePrincipalAsync(apiAppId, apiName);

        // 2. Gtw: the OpenID Connect web client, which asks for the API scope.
        var gtwName = $"{_solution} Gtw ({env})";
        var (gtw, gtwCreated) = await SetApplicationAsync($"{_solutionLower}-{envLower}-gtw", gtwName, app =>
        {
            var web = app["web"] as JsonObject;
            var others = Strings(web?["redirectUris"]).Where(u => !redirectUris.Contains(u, StringComparer.Ordinal));
            var webBody = web?.DeepClone().AsObject() ?? [];
            webBody.Remove("redirectUriSettings"); // mirrors redirectUris: sending both could contradict.
            webBody["redirectUris"] = Array(redirectUris.Concat(others));
            webBody["implicitGrantSettings"] = new JsonObject { ["enableIdTokenIssuance"] = o.EnableIdTokenIssuance, ["enableAccessTokenIssuance"] = false };
            var graphAccess = new JsonObject
            {
                ["resourceAppId"] = GraphAppId,
                ["resourceAccess"] = new JsonArray([.. GraphScopes.Select(s => (JsonNode)new JsonObject { ["id"] = s.Id, ["type"] = "Scope" })]),
            };
            var apiAccess = new JsonObject
            {
                ["resourceAppId"] = apiAppId,
                ["resourceAccess"] = new JsonArray(new JsonObject { ["id"] = scopeId, ["type"] = "Scope" }),
            };
            return new JsonObject
            {
                ["web"] = webBody,
                ["requiredResourceAccess"] = Merge(app["requiredResourceAccess"], "resourceAppId", [GraphAppId, apiAppId], [graphAccess, apiAccess]),
            };
        });
        var gtwAppId = (string)gtw["appId"]!;
        var gtwSpId = await EnsureServicePrincipalAsync(gtwAppId, gtwName);
        var gtwSecret = gtwCreated || o.NewSecret ? await AddSecretAsync(gtw) : null;

        // 3. API again: pre-authorize the Gtw on the scope, so users get no consent prompt for it.
        if (api["id"] is not null && !Placeholder(gtwAppId))
        {
            var body = ApiBody(api, identifierUri, gtwAppId, out _, out _);
            await WriteAsync(HttpMethod.Patch, $"/applications/{api["id"]}", new JsonObject { ["api"] = body["api"]!.DeepClone() }, $"pre-authorize {gtwName} on {apiName}", retry: 3);
        }

        if (o.GrantAdminConsent && !Placeholder(gtwSpId)) await GrantGraphConsentAsync(gtwSpId, gtwName);

        // 4. Service client: client credentials, with the Service.Access role of the API.
        string? clientAppId = null, clientSecret = null;
        if (!o.SkipServiceClient)
        {
            var clientName = $"{_solution} Service client ({env})";
            var (client, clientCreated) = await SetApplicationAsync($"{_solutionLower}-{envLower}-serviceclient", clientName, app =>
            {
                var access = new JsonObject
                {
                    ["resourceAppId"] = apiAppId,
                    ["resourceAccess"] = new JsonArray(new JsonObject { ["id"] = roleId, ["type"] = "Role" }),
                };
                return new JsonObject { ["requiredResourceAccess"] = Merge(app["requiredResourceAccess"], "resourceAppId", [apiAppId], [access]) };
            });
            clientAppId = (string)client["appId"]!;
            var clientSpId = await EnsureServicePrincipalAsync(clientAppId, clientName);
            if (clientCreated || o.NewSecret) clientSecret = await AddSecretAsync(client);
            if (!Placeholder(clientSpId) && !Placeholder(apiSpId)) await GrantRoleAsync(clientSpId, apiSpId, roleId, clientName, apiName);
        }

        var authority = $"https://login.microsoftonline.com/{tenantId}";
        return new Result(env, tenantId, authority, $"{authority}/v2.0", identifierUri, apiAppId,
            $"{identifierUri}/{o.Scope}", gtwAppId, gtwSecret, redirectUris, clientAppId, clientSecret);
    }

    string IdentifierUri(string env, string appId) => o.IdentifierUriFormat
        .Replace("{solution}", _solutionLower).Replace("{environment}", env.ToLowerInvariant())
        .Replace("{tenantId}", _tenantId).Replace("{appId}", appId);

    JsonObject ApiBody(JsonObject app, string identifierUri, string? preAuthorizedAppId, out string scopeId, out string roleId)
    {
        var api = app["api"] as JsonObject;
        // An existing scope or role is kept as is: Graph refuses to change one that is enabled.
        var scope = Objects(api?["oauth2PermissionScopes"]).FirstOrDefault(s => (string?)s["value"] == o.Scope)?.DeepClone().AsObject()
            ?? new JsonObject
            {
                ["id"] = Guid.NewGuid().ToString(),
                ["value"] = o.Scope,
                ["type"] = "User",
                ["isEnabled"] = true,
                ["adminConsentDisplayName"] = $"Access {_solution}",
                ["adminConsentDescription"] = $"Allows the app to call {_solution} on behalf of the signed-in user.",
                ["userConsentDisplayName"] = $"Access {_solution}",
                ["userConsentDescription"] = $"Allows the app to call {_solution} on your behalf.",
            };
        var role = Objects(app["appRoles"]).FirstOrDefault(r => (string?)r["value"] == RoleValue)?.DeepClone().AsObject()
            ?? new JsonObject
            {
                ["id"] = Guid.NewGuid().ToString(),
                ["value"] = RoleValue,
                ["displayName"] = $"{_solution} service access",
                ["description"] = $"Allows a service to call {_solution} with its own identity (client credentials).",
                ["allowedMemberTypes"] = new JsonArray("Application"),
                ["isEnabled"] = true,
            };
        scopeId = (string)scope["id"]!;
        roleId = (string)role["id"]!;

        var apiBody = api?.DeepClone().AsObject() ?? [];
        // v2 tokens: "aud" is the app id of the API and "iss" https://login.microsoftonline.com/<tenant>/v2.0, the
        // issuer of the v2.0 metadata address the settings use.
        apiBody["requestedAccessTokenVersion"] = 2;
        apiBody["oauth2PermissionScopes"] = Merge(api?["oauth2PermissionScopes"], "value", [o.Scope], [scope]);
        if (preAuthorizedAppId is not null)
        {
            var existing = Objects(api?["preAuthorizedApplications"]).FirstOrDefault(p => (string?)p["appId"] == preAuthorizedAppId);
            var ids = Strings(existing?["delegatedPermissionIds"]).Append(scopeId).Distinct();
            apiBody["preAuthorizedApplications"] = Merge(api?["preAuthorizedApplications"], "appId", [preAuthorizedAppId],
                [new JsonObject { ["appId"] = preAuthorizedAppId, ["delegatedPermissionIds"] = Array(ids) }]);
        }

        // The API has one identifier URI, the audience of the settings: the others, such as one of an earlier
        // --identifier-uri-format, are removed. Tokens requested for a removed URI are no longer issued.
        if (preAuthorizedAppId is null)
            foreach (var old in Strings(app["identifierUris"]).Where(u => u != identifierUri))
                Out.Line($"  {(o.WhatIf ? "would remove" : "removes")} the identifier URI {old} of {app["displayName"]}");
        string[] uris = [identifierUri];
        return new JsonObject
        {
            ["identifierUris"] = Array(uris),
            ["appRoles"] = Merge(app["appRoles"], "value", [RoleValue], [role]),
            ["api"] = apiBody,
        };
    }

    // Finds the app by its unique name, creates it when missing, then applies the properties.
    async Task<(JsonObject App, bool Created)> SetApplicationAsync(string uniqueName, string displayName, Func<JsonObject, JsonObject> properties)
    {
        var app = (await _graph.FilterAsync("applications", $"uniqueName eq '{uniqueName}'")).FirstOrDefault();
        var created = app is null;

        // A deleted app stays in the recycle bin for 30 days and keeps its unique name: no new app can take it.
        var deleted = app is null
            ? (await _graph.FilterAsync("directory/deletedItems/microsoft.graph.application", $"uniqueName eq '{uniqueName}'")).FirstOrDefault()
            : null;
        if (deleted is not null)
        {
            var id = (string)deleted["id"]!;
            var when = (string?)deleted["deletedDateTime"];
            if (!o.RestoreDeleted)
            {
                var message = $"{displayName} ({deleted["appId"]}) was deleted on {when} and still holds the unique name '{uniqueName}'. " +
                    "Run again with --restore-deleted to restore it (it gets a new client secret), or delete it permanently: " +
                    $"Entra admin center > App registrations > Deleted applications > Delete permanently, or " +
                    $"az rest --method DELETE --url https://graph.microsoft.com/v1.0/directory/deletedItems/{id}";
                if (!o.WhatIf) throw new RegistrationException(message);
                Out.Warn(message);
            }
            else if (o.WhatIf)
            {
                app = new JsonObject { ["id"] = id, ["appId"] = deleted["appId"]?.DeepClone(), ["displayName"] = displayName };
                Out.Line($"  would restore {displayName} ({deleted["appId"]}), deleted on {when}");
            }
            else
            {
                await _graph.SendAsync(HttpMethod.Post, $"/directory/deletedItems/{id}/restore");
                app = (await _graph.SendAsync(HttpMethod.Get, $"/applications/{id}", retry: 4))!.AsObject();
                Out.Line($"  restored {displayName} ({app["appId"]}), deleted on {when}");
            }
        }

        if (app is null)
        {
            if (o.WhatIf)
            {
                app = new JsonObject { ["appId"] = $"<new {uniqueName}>", ["displayName"] = displayName };
                Out.Line($"  would create  {displayName}");
            }
            else
            {
                app = (await _graph.SendAsync(HttpMethod.Post, "/applications", new JsonObject
                {
                    ["displayName"] = displayName,
                    ["uniqueName"] = uniqueName,
                    ["signInAudience"] = "AzureADMyOrg",
                }))!.AsObject();
                Out.Line($"  created  {displayName} ({app["appId"]})");
            }
        }
        else if (deleted is null)
        {
            Out.Line($"  found    {displayName} ({app["appId"]})");
        }

        var body = properties(app);
        body["displayName"] = displayName;
        if (app["id"] is not null)
        {
            try
            {
                await WriteAsync(HttpMethod.Patch, $"/applications/{app["id"]}", body, $"update {displayName}", retry: 3);
            }
            catch (GraphException e) when (e.Message.Contains("identifierUris", StringComparison.OrdinalIgnoreCase))
            {
                throw new GraphException($"{e.Message}\nThe tenant only accepts identifier URIs on a verified domain. Run again with " +
                    "--identifier-uri-format \"api://{appId}\" (the default), \"api://{tenantId}/{solution}.{environment}\", or " +
                    "\"https://<verified domain>/{solution}/{environment}\". The apps already created are reused.");
            }
            if (!o.WhatIf) app = (await _graph.SendAsync(HttpMethod.Get, $"/applications/{app["id"]}", retry: 3))!.AsObject();
        }
        return (app, created);
    }

    async Task<string> EnsureServicePrincipalAsync(string appId, string name)
    {
        if (Placeholder(appId)) return $"<sp of {name}>";
        var sp = (await _graph.FilterAsync("servicePrincipals", $"appId eq '{appId}'")).FirstOrDefault();
        if (sp is not null) return (string)sp["id"]!;
        if (o.WhatIf)
        {
            Out.Line($"  would create the service principal of {name}");
            return $"<sp of {name}>";
        }
        // A new app takes a few seconds to reach every Graph replica.
        sp = (await _graph.SendAsync(HttpMethod.Post, "/servicePrincipals", new JsonObject { ["appId"] = appId }, retry: 4))!.AsObject();
        return (string)sp["id"]!;
    }

    async Task<string?> AddSecretAsync(JsonObject app)
    {
        if (app["id"] is null || o.WhatIf)
        {
            Out.Line($"  would add a client secret to {app["displayName"]}");
            return "<new secret>";
        }
        var cred = await _graph.SendAsync(HttpMethod.Post, $"/applications/{app["id"]}/addPassword", new JsonObject
        {
            ["passwordCredential"] = new JsonObject
            {
                ["displayName"] = $"{Tool} {DateTime.UtcNow:yyyy-MM-dd}",
                ["endDateTime"] = DateTime.UtcNow.AddMonths(o.SecretMonths).ToString("yyyy-MM-ddTHH:mm:ssZ"),
            },
        }, retry: 3);
        Out.Line($"  added a client secret to {app["displayName"]}, valid {o.SecretMonths} months");
        return (string?)cred?["secretText"];
    }

    async Task GrantGraphConsentAsync(string gtwSpId, string gtwName)
    {
        var graphSp = (await _graph.FilterAsync("servicePrincipals", $"appId eq '{GraphAppId}'")).First();
        var graphSpId = (string)graphSp["id"]!;
        var scopes = string.Join(' ', GraphScopes.Select(s => s.Name));
        var grant = (await _graph.FilterAsync("oauth2PermissionGrants",
            $"clientId eq '{gtwSpId}' and resourceId eq '{graphSpId}' and consentType eq 'AllPrincipals'")).FirstOrDefault();
        try
        {
            if (grant is not null)
                await WriteAsync(HttpMethod.Patch, $"/oauth2PermissionGrants/{grant["id"]}", new JsonObject { ["scope"] = scopes }, $"grant admin consent to {gtwName}: {scopes}");
            else
                await WriteAsync(HttpMethod.Post, "/oauth2PermissionGrants", new JsonObject
                {
                    ["clientId"] = gtwSpId,
                    ["consentType"] = "AllPrincipals",
                    ["resourceId"] = graphSpId,
                    ["scope"] = scopes,
                }, $"grant admin consent to {gtwName}: {scopes}");
        }
        catch (GraphException e)
        {
            Out.Warn($"Admin consent for {gtwName} failed ({e.Message}). Grant it in the portal: App registrations > {gtwName} > API permissions > Grant admin consent.");
        }
    }

    async Task GrantRoleAsync(string clientSpId, string apiSpId, string roleId, string clientName, string apiName)
    {
        var assignments = await _graph.SendAsync(HttpMethod.Get, $"/servicePrincipals/{clientSpId}/appRoleAssignments", retry: 3);
        if (Objects(assignments?["value"]).Any(a => (string?)a["resourceId"] == apiSpId && (string?)a["appRoleId"] == roleId)) return;
        try
        {
            await WriteAsync(HttpMethod.Post, $"/servicePrincipals/{apiSpId}/appRoleAssignedTo", new JsonObject
            {
                ["principalId"] = clientSpId,
                ["resourceId"] = apiSpId,
                ["appRoleId"] = roleId,
            }, $"grant {RoleValue} of {apiName} to {clientName}", retry: 3);
        }
        catch (GraphException e)
        {
            Out.Warn($"Granting {RoleValue} to {clientName} failed ({e.Message}). An administrator can grant it in the portal: App registrations > {clientName} > API permissions > Grant admin consent.");
        }
    }

    async Task WriteAsync(HttpMethod method, string path, JsonNode body, string what, int retry = 0)
    {
        if (o.WhatIf)
        {
            Out.Line($"  would {what}");
            return;
        }
        await _graph.SendAsync(method, path, body, retry);
    }

    #region Settings

    void UpdateSettings(Result r, Host gtw, List<Host> services)
    {
        foreach (var host in services.Prepend(gtw))
        {
            if (!host.Files.TryGetValue(r.Environment, out var path))
            {
                Out.Warn($"{host.Name} has no appsettings.{r.Environment}.json.");
                continue;
            }
            var file = SettingsFile.Load(path);
            var edit = new Edits();
            var auth = file.Root["Authentication"]!.AsObject();

            var authority = Obj(auth, "DefaultAuthority");
            var oldAuthority = (string?)authority["Url"];
            edit.Set(authority, "Url", r.Authority, "Authentication.DefaultAuthority.Url");
            // Always written: without it the metadata of Url is the v1 one, whose issuer (sts.windows.net) is not the
            // issuer of the v2 tokens.
            edit.Set(authority, "MetaDataAddress", r.MetadataAddress, "Authentication.DefaultAuthority.MetaDataAddress");

            var oauth2 = Obj(auth, "OAuth2.Settings");
            edit.Set(oauth2, "Audiences", Array([r.Audience]), "Authentication.OAuth2.Settings.Audiences");
            edit.Set(oauth2, "Scopes", Array([r.Scope]), "Authentication.OAuth2.Settings.Scopes");
            edit.Set(auth, "ClaimsIdentifier", Array(EntraClaimsIdentifier), "Authentication.ClaimsIdentifier");

            if (host.IsGtw)
            {
                var openId = Obj(auth, "OpenId.Settings");
                edit.Set(openId, "ClientId", r.GtwClientId, "Authentication.OpenId.Settings.ClientId");
                edit.Set(Obj(openId, "TokenEndpoint"), "resource", r.IdentifierUri, "Authentication.OpenId.Settings.TokenEndpoint.resource");
                edit.Set(openId, "Audiences", Array([r.Audience]), "Authentication.OpenId.Settings.Audiences");
                edit.Set(openId, "Scopes", Array(["openid", "profile", "offline_access", r.Scope]), "Authentication.OpenId.Settings.Scopes");
                if (o.WriteSecrets && r.GtwSecret is not null)
                    edit.Set(openId, "ClientSecret", r.GtwSecret, "Authentication.OpenId.Settings.ClientSecret", secret: true);
                UpdateCsp(file.Root, oldAuthority, edit);
            }

            if (auth["ClientTokens"]?["Service"] is JsonObject service && r.ServiceClientId is not null)
            {
                edit.Set(service, "Scopes", Array([$"{r.IdentifierUri}/.default"]), "Authentication.ClientTokens.Service.Scopes");
                var settings = Obj(service, "Settings");
                edit.Set(settings, "ClientId", r.ServiceClientId, "Authentication.ClientTokens.Service.Settings.ClientId");
                edit.Set(settings, "resource", r.IdentifierUri, "Authentication.ClientTokens.Service.Settings.resource");
                if (o.WriteSecrets && r.ServiceClientSecret is not null)
                    edit.Set(settings, "ClientSecret", r.ServiceClientSecret, "Authentication.ClientTokens.Service.Settings.ClientSecret", secret: true);
            }

            var rel = Path.GetRelativePath(Path.GetFullPath(o.SolutionPath!), path);
            if (edit.Changes.Count == 0)
            {
                Out.Line($"  {rel}: up to date");
                continue;
            }
            Out.Line($"  {rel}");
            foreach (var c in edit.Changes) Out.Line($"    {c}");
            if (o.WhatIf) continue;
            if (file.HadComments) Out.Warn($"{rel} had comments; they were removed when the file was written.");
            file.Save();
            r.UpdatedFiles.Add(rel);
        }
    }

    // The browser of the Gtw talks to the identity provider: point the Csp entries of the old one to Entra ID.
    static void UpdateCsp(JsonObject root, string? oldAuthority, Edits edit)
    {
        if (root["Csp"] is not JsonObject csp ||
            !Uri.TryCreate(oldAuthority, UriKind.Absolute, out var old) ||
            old.Host.Equals("login.microsoftonline.com", StringComparison.OrdinalIgnoreCase)) return;
        var oldOrigin = old.GetLeftPart(UriPartial.Authority);
        foreach (var (key, value) in csp.ToList())
        {
            if (value is not JsonValue v || !v.TryGetValue<string>(out var text)) continue;
            var items = text.Split(',', StringSplitOptions.TrimEntries)
                .Select(i => i.StartsWith(oldOrigin, StringComparison.OrdinalIgnoreCase) ? "https://login.microsoftonline.com" : i)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            edit.Set(csp, key, string.Join(',', items), $"Csp.{key}");
        }
    }

    static JsonObject Obj(JsonObject parent, string key)
    {
        if (parent[key] is JsonObject child) return child;
        child = [];
        parent[key] = child;
        return child;
    }

    #endregion

    void Report(List<Result> results)
    {
        Out.Line("");
        Out.Line("Values for the settings");
        foreach (var r in results)
        {
            Out.Line("");
            Out.Line($"== {r.Environment}");
            Out.Line("  Gtw and services");
            Out.Line($"    DefaultAuthority.Url               {r.Authority}");
            Out.Line($"    DefaultAuthority.MetaDataAddress   {r.MetadataAddress}");
            Out.Line($"    OAuth2.Settings.Audiences          {r.Audience}   (app id of the API: aud of v2 tokens)");
            Out.Line($"    API identifier URI                 {r.IdentifierUri}");
            Out.Line($"    OAuth2.Settings.Scopes             {r.Scope}");
            Out.Line("  Gtw (OpenId.Settings)");
            Out.Line($"    ClientId                           {r.GtwClientId}");
            Out.Line($"    Redirect URIs                      {string.Join(", ", r.RedirectUris)}");
            Out.Line(r.GtwSecret is not null
                ? $"    ClientSecret                       {r.GtwSecret}   (encrypt it: Decrypt:<value>)"
                : "    ClientSecret                       unchanged (use --new-secret for a new one)");
            if (r.ServiceClientId is not null)
            {
                Out.Line("  Services (ClientTokens.Service, client credentials)");
                Out.Line($"    Scopes                             {r.IdentifierUri}/.default");
                Out.Line($"    Settings.resource                  {r.IdentifierUri}");
                Out.Line($"    Settings.ClientId                  {r.ServiceClientId}");
                Out.Line(r.ServiceClientSecret is not null
                    ? $"    Settings.ClientSecret              {r.ServiceClientSecret}   (encrypt it: Decrypt:<value>)"
                    : "    Settings.ClientSecret              unchanged (use --new-secret for a new one)");
            }
        }

        if (o.WhatIf) return;
        if (results.Any(r => r.GtwSecret is not null || r.ServiceClientSecret is not null))
        {
            Out.Warn(o.WriteSecrets
                ? "The new client secrets are in clear text in the settings files: encrypt them (Decrypt:<value>) before you commit."
                : "The client secrets are shown only now: store them in a safe place, encrypt them for the settings, and never commit them.");
        }
        if (o.OutFile is not null)
        {
            var json = new JsonArray([.. results.Select(r => (JsonNode)r.ToJson())]);
            File.WriteAllText(o.OutFile, json.ToJsonString(SettingsFile.WriteOptions("\n")), new UTF8Encoding(false));
            Out.Warn($"{o.OutFile} holds the client secrets: keep it out of any repository.");
        }
    }

    #region Json helpers

    static bool Placeholder(string id) => id.StartsWith('<');

    static IEnumerable<JsonObject> Objects(JsonNode? array) => array is JsonArray a ? a.OfType<JsonObject>() : [];

    static IEnumerable<string> Strings(JsonNode? array) =>
        array is JsonArray a ? a.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>() : [];

    static JsonArray Array(IEnumerable<string> items) => new([.. items.Select(i => (JsonNode)JsonValue.Create(i))]);

    // Keeps the items of a collection that this script does not manage, then adds ours.
    static JsonArray Merge(JsonNode? existing, string key, string[] managed, JsonObject[] ours)
    {
        var result = new JsonArray();
        foreach (var item in Objects(existing))
            if (!managed.Contains((string?)item[key] ?? "", StringComparer.OrdinalIgnoreCase)) result.Add(item.DeepClone());
        foreach (var item in ours) result.Add(item.Parent is null ? item : item.DeepClone());
        return result;
    }

    #endregion
}

sealed record Result(
    string Environment, string TenantId, string Authority, string MetadataAddress, string IdentifierUri, string Audience, string Scope,
    string GtwClientId, string? GtwSecret, string[] RedirectUris, string? ServiceClientId, string? ServiceClientSecret)
{
    public List<string> UpdatedFiles { get; } = [];

    public JsonObject ToJson() => new()
    {
        ["Environment"] = Environment,
        ["TenantId"] = TenantId,
        ["openid_authority"] = Authority,
        ["ida_metadataaddress"] = MetadataAddress,
        ["IdentifierUri"] = IdentifierUri,
        ["oauth2_audiences"] = Audience,
        ["oauth2_scopes"] = Scope,
        ["openid_clientid"] = GtwClientId,
        ["GtwClientSecret"] = GtwSecret,
        ["GtwRedirectUris"] = new JsonArray([.. RedirectUris.Select(u => (JsonNode)JsonValue.Create(u))]),
        ["ServiceClientId"] = ServiceClientId,
        ["ServiceClientSecret"] = ServiceClientSecret,
        ["ServiceScope"] = $"{IdentifierUri}/.default",
        ["UpdatedFiles"] = new JsonArray([.. UpdatedFiles.Select(f => (JsonNode)JsonValue.Create(f))]),
    };
}

sealed class RegistrationException(string message) : Exception(message);

#endregion

#region Solution hosts and settings files

sealed partial class Host
{
    public required string Name { get; init; }
    public required string ProjectDir { get; init; }
    public Dictionary<string, string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool IsGtw { get; set; }
    public bool HasClientTokens { get; set; }

    [GeneratedRegex(@"^appsettings\.(?<env>[A-Za-z][A-Za-z0-9]*)\.json$", RegexOptions.IgnoreCase)]
    private static partial Regex EnvironmentFile();

    static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", "node_modules", ".git", ".vs", ".idea" };

    // The hosts of the solution: the folders with appsettings.<Environment>.json files that have an Authentication section.
    public static List<Host> Discover(string root)
    {
        var hosts = new Dictionary<string, Host>(StringComparer.Ordinal);
        foreach (var path in Enumerate(root))
        {
            var match = EnvironmentFile().Match(Path.GetFileName(path));
            if (!match.Success) continue;
            JsonObject? auth;
            try
            {
                auth = SettingsFile.Load(path).Root["Authentication"] as JsonObject;
            }
            catch (JsonException e)
            {
                Out.Warn($"Skipped {path}: {e.Message}");
                continue;
            }
            if (auth is null) continue;

            var dir = Path.GetDirectoryName(path)!;
            if (!hosts.TryGetValue(dir, out var host))
            {
                var projectDir = Path.GetFileName(dir).Equals("Configs", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(dir)! : dir;
                host = new Host { Name = Path.GetFileName(projectDir), ProjectDir = projectDir };
                hosts[dir] = host;
            }
            host.Files[match.Groups["env"].Value] = path;
            host.IsGtw |= auth["OpenId.Settings"] is JsonObject;
            host.HasClientTokens |= auth["ClientTokens"]?["Service"] is JsonObject;
        }
        if (hosts.Count == 0) throw new RegistrationException($"No appsettings.<Environment>.json with an Authentication section in {root}.");
        return [.. hosts.Values.OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase)];
    }

    static IEnumerable<string> Enumerate(string dir)
    {
        foreach (var file in Directory.EnumerateFiles(dir, "appsettings.*.json")) yield return file;
        foreach (var sub in Directory.EnumerateDirectories(dir))
            if (!SkipDirs.Contains(Path.GetFileName(sub)))
                foreach (var file in Enumerate(sub)) yield return file;
    }
}

sealed class EnvironmentOrder : IComparer<string>
{
    public static readonly EnvironmentOrder Instance = new();
    static readonly string[] Known = ["Development", "Test", "Staging", "Acceptance", "Production"];

    public int Compare(string? x, string? y)
    {
        int Rank(string? s) => System.Array.FindIndex(Known, k => k.Equals(s, StringComparison.OrdinalIgnoreCase)) is var i and >= 0 ? i : Known.Length;
        var byRank = Rank(x).CompareTo(Rank(y));
        return byRank != 0 ? byRank : string.Compare(x, y, StringComparison.OrdinalIgnoreCase);
    }
}

// A JSON settings file, written back with its encoding, line endings and final newline.
sealed class SettingsFile
{
    public required string Path { get; init; }
    public required JsonObject Root { get; init; }
    public bool HadComments { get; private init; }
    bool _bom;
    string _newLine = "\n";
    bool _finalNewLine;

    public static SettingsFile Load(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        var json = bom ? bytes.AsSpan(3) : bytes.AsSpan();
        var text = Encoding.UTF8.GetString(json);

        var hadComments = false;
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Allow, AllowTrailingCommas = true });
        while (reader.Read())
            if (reader.TokenType == JsonTokenType.Comment) { hadComments = true; break; }

        var root = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
            ?? throw new JsonException($"{path} is not a JSON object.");
        return new SettingsFile
        {
            Path = path,
            Root = root,
            HadComments = hadComments,
            _bom = bom,
            _newLine = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n",
            _finalNewLine = text.EndsWith('\n'),
        };
    }

    public static JsonSerializerOptions WriteOptions(string newLine) => new()
    {
        WriteIndented = true,
        IndentSize = 2,
        NewLine = newLine,
        // Keeps "Decrypt:" values, URLs and non-ASCII text as they are (no + for '+').
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public void Save()
    {
        var text = Root.ToJsonString(WriteOptions(_newLine));
        if (_finalNewLine) text += _newLine;
        File.WriteAllText(Path, text, new UTF8Encoding(_bom));
    }
}

sealed class Edits
{
    public List<string> Changes { get; } = [];

    public void Set(JsonObject parent, string key, JsonNode value, string path, bool secret = false)
    {
        var old = parent[key];
        if (JsonNode.DeepEquals(old, value)) return;
        Changes.Add($"{path}: {(secret ? "***" : Show(old))} -> {(secret ? "<new secret>" : Show(value))}");
        parent[key] = value;
    }

    static string Show(JsonNode? node)
    {
        if (node is null) return "(none)";
        var text = node.ToJsonString(SettingsFile.WriteOptions("\n").With(o => o.WriteIndented = false));
        return text.Length > 120 ? text[..117] + "..." : text;
    }
}

static class OptionsExtensions
{
    public static JsonSerializerOptions With(this JsonSerializerOptions options, Action<JsonSerializerOptions> change)
    {
        change(options);
        return options;
    }
}

#endregion

#region Microsoft Graph

sealed class Graph(TokenCredential credential)
{
    const string Root = "https://graph.microsoft.com/v1.0";
    static readonly TokenRequestContext Context = new(["https://graph.microsoft.com/.default"]);
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(100) };
    AccessToken _token;

    public async Task<AccessToken> TokenAsync()
    {
        if (_token.ExpiresOn < DateTimeOffset.UtcNow.AddMinutes(5)) _token = await credential.GetTokenAsync(Context, default);
        return _token;
    }

    public async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body = null, int retry = 0)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, Root + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", (await TokenAsync()).Token);
            if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var response = await _http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            if (response.IsSuccessStatusCode) return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);

            // Throttling and server errors are retried; other errors only for calls that follow a creation, which
            // can fail until the new object reaches every Graph replica.
            var transient = response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500;
            if (attempt < (transient ? Math.Max(retry, 3) : retry))
            {
                await Task.Delay(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(5 * (attempt + 1)));
                continue;
            }
            throw new GraphException($"Graph {method} {path} failed ({(int)response.StatusCode} {response.StatusCode}): {ErrorMessage(text)}");
        }
    }

    public async Task<List<JsonObject>> FilterAsync(string collection, string filter)
    {
        var result = await SendAsync(HttpMethod.Get, $"/{collection}?$filter={Uri.EscapeDataString(filter)}");
        return result?["value"] is JsonArray values ? [.. values.OfType<JsonObject>()] : [];
    }

    static string ErrorMessage(string text)
    {
        try
        {
            return (string?)JsonNode.Parse(text)?["error"]?["message"] ?? text;
        }
        catch (JsonException)
        {
            return text;
        }
    }
}

sealed class GraphException(string message) : Exception(message);

static class Jwt
{
    public static JsonObject Payload(string token)
    {
        var part = token.Split('.')[1].Replace('-', '+').Replace('_', '/');
        part = part.PadRight(part.Length + (4 - part.Length % 4) % 4, '=');
        return JsonNode.Parse(Convert.FromBase64String(part))!.AsObject();
    }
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
