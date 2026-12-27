#!/usr/bin/env dotnet
#:package Azure.Identity@1.21.0
#:package Arc4u.IdpRegistration@1.0.0-preview.1
#:package Arc4u@9.1.1
#:property PublishAot=false
#:property Nullable=enable
#:property ImplicitUsings=enable

// Applies the IDP registration manifests of an Arc4u solution to Entra ID (Azure AD), and writes the registration
// results. The registration tool of section 7 of the IDP-Registration README, for Entra ID.
//
//   dotnet run Register-EntraId.cs -- --solution-path ../../../Guidance --what-if
//   dotnet run Register-EntraId.cs -- --solution-path ../../../Guidance -e Development
//   dotnet run Register-EntraId.cs -- --manifest ../../../Guidance/OAuth2/Guidance.Staging.registration.json --certificate encryptor.crt.pem
//
// Input: OAuth2/<Solution>.<Environment>.registration.json (schema registration/v1.json), written by the Arc4u CLI.
// Output: OAuth2/<Solution>.<Environment>.EntraId.registration.result.json (schema registration-result/v1.json), next to
// it: the provider is in the name, so the results of several IDPs can sit side by side.
//
// Per manifest it creates, or updates when needed, these app registrations, found again by their unique name:
//
//   OAuth2                     <Solution> API (<Env>)            <solution>-<env>-api
//                              Identifier URI: api://<app id> (the Entra ID default; the OAuth2.Audiences are not used),
//                              OAuth2.Scopes as delegated scopes, OAuth2.Roles as application roles, v2 tokens (--token-version).
//   OpenIdConnect.<key>        <DisplayName> (<Env>)             <solution>-<env>-<key>
//                              Web, SPA or mobile/desktop platform with the redirect URIs, Graph openid profile
//                              offline_access User.Read and its scopes of the API (pre-authorized), a client secret
//                              for a Web client.
//   ClientCredentials.<key>    <DisplayName> (<Env>)             <solution>-<env>-<key>client
//                              A client secret, and its roles of the API granted (needs an administrator).
//
// It only adds: an identifier URI, a redirect URI, a scope, a role or a permission that is already there is kept, and
// nothing it does not manage is removed. An app that is up to date is not changed. A client secret is added only to a
// new app or with --new-secret; otherwise the secret of the previous result file is kept.
//
// The secrets in the result are Plain in Development and encrypted for the hosts otherwise (Decrypt:<value>, with the
// certificate of --certificate / --certificate-name, by the Arc4u encryption the configuration decryptor reads).
// The console never shows a secret: only its first characters.
//
// It reads only the manifests and writes only the results: it changes no settings file of the hosts. Apply a result to
// the hosts with Apply-RegistrationResult.cs.
//
// It signs in to Microsoft Graph with the Azure CLI (az login --allow-no-subscriptions). Run with --help for every
// option.

using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Arc4u.IdpRegistration;
using Arc4u.Security.Cryptography;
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
catch (Exception e) when (e is RegistrationException or GraphException or AuthenticationFailedException or CredentialUnavailableException or JsonException or HttpRequestException or TaskCanceledException)
{
    Out.Error(e.Message);
    return 1;
}

#region Options

sealed class Options
{
    public List<string> Manifests { get; } = [];
    public string? SolutionPath { get; private set; }
    public List<string> Environments { get; } = [];
    public string? TenantId { get; private set; }
    public string Provider { get; private set; } = "EntraId";
    public string? IdentifierUriFormat { get; private set; }
    public bool EnableIdTokenIssuance { get; private set; }
    public bool NewSecret { get; private set; }
    public int SecretMonths { get; private set; } = 12;
    public int TokenVersion { get; private set; } = 2;
    public string? CertificateFile { get; private set; }
    public string? CertificateName { get; private set; }
    public bool GrantAdminConsent { get; private set; }
    public bool RestoreDeleted { get; private set; }
    public bool WhatIf { get; private set; }
    public bool Help { get; private set; }

    public const string Usage = """
        Applies the IDP registration manifests of an Arc4u solution to Entra ID and writes the registration results.

        Usage: dotnet run Register-EntraId.cs -- (--solution-path <folder> | --manifest <file>) [options]

          --solution-path <folder>      The solution folder: its OAuth2/<Solution>.<Environment>.registration.json
                                        files are applied.
          --manifest <file>             A manifest to apply; repeat it for more. The solution folder is then the
                                        parent of its OAuth2 folder, unless --solution-path is given.
          -e, --environment <env>       Only the manifests of this environment. Repeat it, or separate names with
                                        commas (-e Development,Staging). Default: every manifest.
          --tenant <id>                 The tenant. Default: the tenant of the current az login.
          --provider <name>             The Provider written in the result and in its file name
                                        (<Solution>.<Env>.<provider>.registration.result.json): the STS name of the
                                        company configuration. Default: EntraId.
          --identifier-uri <format>     The identifier URI of the API, instead of the default api://{appId}; {solution},
                                        {environment}, {tenantId} and {appId} are replaced, e.g. https://<verified
                                        domain>/{solution}/{environment}. The OAuth2.Audiences of the manifest are not
                                        used. If the tenant refuses it, the registration stops.
          --enable-id-token-issuance    Let the Web clients receive ID tokens from the authorize endpoint (hybrid).
          --new-secret                  Add a new client secret to the existing confidential clients.
          --secret-months <n>           The lifetime of a new secret, 1-24 months. Default: 12.
          --token-version <1|2>         The access token version of the API. 2: the audience of the tokens is the app id
                                        (GUID) only. 1: it is the identifier URI (api://<app id>) only. Default: 2.
          --certificate <file>          The certificate (PEM or DER, public key only) the secrets are encrypted for:
                                        the EncryptionCertificate of the environment. Required outside Development
                                        when a secret is created; in Development the secrets are Plain without it.
          --certificate-name <name>     The same, found by subject name or thumbprint in CurrentUser\My, then
                                        LocalMachine\My.
          --grant-admin-consent         Grant tenant-wide consent to the OpenID Connect clients for openid, profile,
                                        offline_access and User.Read (needs an administrator).
          --restore-deleted             Restore an app that was deleted (it stays 30 days in the recycle bin and
                                        keeps its unique name, so no new app can be created), and give it a new
                                        client secret.
          --what-if                     Show what would be created or changed, and change nothing (no result file).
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
                case "--manifest": o.Manifests.Add(Value()); break;
                case "-e" or "--environment" or "--env": o.Environments.AddRange(Value().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)); break;
                case "--tenant": o.TenantId = Value(); break;
                case "--provider":
                    o.Provider = Regex.IsMatch(Value(), "^[A-Za-z0-9][A-Za-z0-9_-]*$") ? args[i] : throw new ArgumentException("--provider takes letters, digits, '_' and '-' only: it is part of the result file name.");
                    break;
                case "--identifier-uri": o.IdentifierUriFormat = Value(); break;
                case "--enable-id-token-issuance": o.EnableIdTokenIssuance = true; break;
                case "--new-secret": o.NewSecret = true; break;
                case "--secret-months":
                    o.SecretMonths = int.TryParse(Value(), out var m) && m is >= 1 and <= 24 ? m : throw new ArgumentException("--secret-months must be 1 to 24.");
                    break;
                case "--token-version":
                    o.TokenVersion = int.TryParse(Value(), out var tv) && tv is 1 or 2 ? tv : throw new ArgumentException("--token-version must be 1 or 2.");
                    break;
                case "--certificate": o.CertificateFile = Value(); break;
                case "--certificate-name": o.CertificateName = Value(); break;
                case "--grant-admin-consent": o.GrantAdminConsent = true; break;
                case "--restore-deleted": o.RestoreDeleted = true; break;
                case "--what-if" or "--dry-run": o.WhatIf = true; break;
                case "-h" or "--help" or "-?": o.Help = true; break;
                default: throw new ArgumentException($"Unknown option '{arg}'.");
            }
        }
        if (!o.Help && o.SolutionPath is null && o.Manifests.Count == 0) throw new ArgumentException("--solution-path or --manifest is required.");
        if (o.CertificateFile is not null && o.CertificateName is not null) throw new ArgumentException("Pass --certificate or --certificate-name, not both.");
        return o;
    }
}

#endregion

#region Registration

// One manifest to apply, and what its registration gave.
sealed class Job
{
    public required string ManifestPath { get; init; }
    public required RegistrationManifest Manifest { get; init; }
    public required string Root { get; init; }
    public required string Provider { get; init; }
    // <Solution>.<Environment>.<Provider>.registration.result.json, as the contract names it (section 2 of the IDP-Registration
    // README): the provider tells which IDP the ids and secrets are of. Built here until a package with
    // RegistrationFiles.ResultFileName(solution, environment, provider) is published.
    public string ResultPath => Path.Combine(Path.GetDirectoryName(ManifestPath)!, $"{Manifest.Solution}.{Manifest.Environment}.{Provider}.registration.result.json");
    // The name without the provider, written by an earlier version: moved to ResultPath.
    public string LegacyResultPath => Path.Combine(Path.GetDirectoryName(ManifestPath)!, RegistrationFiles.ResultFileName(Manifest.Solution, Manifest.Environment));
    public RegistrationResult? Previous { get; set; }
    public RegistrationResult Result { get; set; } = null!;
    public string ApiAppId { get; set; } = "";
    public string IdentifierUri { get; set; } = "";
    public bool IsDevelopment => Manifest.Environment.Equals(RegistrationResultValidator.DevelopmentEnvironment, StringComparison.OrdinalIgnoreCase);
}

sealed class Registrar(Options o)
{
    const string GraphAppId = "00000003-0000-0000-c000-000000000000";
    const string Tool = "Register-EntraId.cs";

    static readonly (string Name, string Id)[] GraphScopes =
    [
        ("openid", "37f7f235-527c-4136-accd-4a02d197296e"),
        ("profile", "14dad69e-099b-42c9-810b-d002981feec1"),
        ("offline_access", "7427e0e9-2fba-42fe-b0c0-848c9e6a8182"),
        ("User.Read", "e1fe6dd8-ba31-4d61-89e7-88639da4683d"),
    ];

    Graph _graph = null!;
    string _tenantId = "";
    X509Certificate2? _certificate;
    // Per manifest: the ids of the scopes and roles of the API, by name.
    readonly Dictionary<string, string> _scopeIds = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> _roleIds = new(StringComparer.Ordinal);

    public async Task<int> RunAsync()
    {
        var jobs = LoadManifests();
        _certificate = LoadCertificate();

        foreach (var job in jobs)
        {
            if (!File.Exists(job.ResultPath) && File.Exists(job.LegacyResultPath) && IsResultOf(job.LegacyResultPath, o.Provider))
            {
                if (o.WhatIf)
                {
                    Out.Line($"(what if) would rename {Rel(job, job.LegacyResultPath)} to {Path.GetFileName(job.ResultPath)}");
                    job.Previous = await RegistrationJson.LoadResultAsync(job.LegacyResultPath);
                }
                else
                {
                    File.Move(job.LegacyResultPath, job.ResultPath);
                    Out.Line($"Renamed {Rel(job, job.LegacyResultPath)} to {Path.GetFileName(job.ResultPath)}");
                }
            }
            if (File.Exists(job.ResultPath))
            {
                try
                {
                    job.Previous = await RegistrationJson.LoadResultAsync(job.ResultPath);
                }
                catch (JsonException e)
                {
                    Out.Warn($"{Rel(job, job.ResultPath)} is not a registration result, it is ignored ({e.Message}).");
                }
            }

            // Outside Development a secret must be encrypted (registration-result schema): check before anything is created.
            var confidential = job.Manifest.ClientCredentials.Count > 0 || job.Manifest.OpenIdConnect.Values.Any(c => c.Kind == OpenIdConnectKind.Web);
            if (!job.IsDevelopment && _certificate is null && confidential && (job.Previous is null || o.NewSecret || o.RestoreDeleted))
            {
                var message = $"{job.Manifest.Environment}: outside Development the client secrets are encrypted for the hosts. Pass " +
                    "--certificate <file> or --certificate-name <name> with the EncryptionCertificate of the environment.";
                if (!o.WhatIf) throw new RegistrationException(message);
                Out.Warn(message);
            }
        }

        // Microsoft Graph through the Azure CLI sign-in.
        _graph = new Graph(new AzureCliCredential(new AzureCliCredentialOptions { TenantId = o.TenantId }));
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
        _tenantId = (string?)claims["tid"] ?? throw new RegistrationException("The Graph token has no tenant id.");
        if (o.TenantId is not null && !_tenantId.Equals(o.TenantId, StringComparison.OrdinalIgnoreCase))
            throw new RegistrationException($"az is signed in to tenant {_tenantId}, not {o.TenantId}: run \"az login --tenant {o.TenantId} --allow-no-subscriptions\".");
        Out.Line($"Tenant {_tenantId}, signed in as {(string?)claims["upn"] ?? (string?)claims["unique_name"] ?? (string?)claims["appid"]}");
        if (_certificate is not null) Out.Line($"Secrets encrypted for {_certificate.Subject} (thumbprint {_certificate.Thumbprint}, expires {_certificate.NotAfter:yyyy-MM-dd})");
        if (o.WhatIf) Out.Line("(what if: nothing is created or changed, no file is written)");

        foreach (var job in jobs)
        {
            await RegisterAsync(job);
            await SaveResultAsync(job);
            Report(job);
        }

        if (!o.WhatIf && jobs.Any(j => SecretsOf(j.Result).Any(s => s.Protection == SecretProtection.Plain)))
            Out.Warn("The Development result files hold the client secrets in clear: never commit them.");
        return 0;
    }

    List<Job> LoadManifests()
    {
        var paths = new List<string>(o.Manifests.Select(Path.GetFullPath));
        if (paths.Count == 0)
        {
            var folder = Path.Combine(Path.GetFullPath(o.SolutionPath!), RegistrationFiles.Folder);
            if (!Directory.Exists(folder)) throw new RegistrationException($"No folder {folder}: the Arc4u CLI writes the registration manifests there.");
            paths.AddRange(Directory.GetFiles(folder, "*.registration.json"));
            if (paths.Count == 0) throw new RegistrationException($"No *.registration.json in {folder}.");
        }

        var jobs = new List<Job>();
        var invalid = false;
        foreach (var path in paths)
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
            errors.AddRange(UniqueNameErrors(manifest));
            if (errors.Count > 0)
            {
                Out.Error($"{path} is not valid:");
                foreach (var e in errors) Console.Error.WriteLine($"  {e}");
                invalid = true;
                continue;
            }

            var dir = Path.GetDirectoryName(path)!;
            var root = o.SolutionPath is not null ? Path.GetFullPath(o.SolutionPath)
                : Path.GetFileName(dir).Equals(RegistrationFiles.Folder, StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(dir)! : dir;
            jobs.Add(new Job { ManifestPath = path, Manifest = manifest, Root = root, Provider = o.Provider });
        }
        if (invalid) throw new RegistrationException("Fix the manifests first: nothing was registered.");

        if (o.Environments.Count > 0)
        {
            var known = jobs.Select(j => j.Manifest.Environment).ToList();
            foreach (var env in o.Environments)
                if (!known.Contains(env, StringComparer.OrdinalIgnoreCase))
                    throw new RegistrationException($"No manifest for the environment '{env}'; found: {string.Join(", ", known)}.");
            jobs = [.. jobs.Where(j => o.Environments.Contains(j.Manifest.Environment, StringComparer.OrdinalIgnoreCase))];
        }

        var duplicate = jobs.GroupBy(j => (j.Manifest.Solution.ToLowerInvariant(), j.Manifest.Environment.ToLowerInvariant())).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null) throw new RegistrationException($"Two manifests for {duplicate.First().Manifest.Solution} {duplicate.First().Manifest.Environment}.");
        return [.. jobs.OrderBy(j => j.Manifest.Environment, EnvironmentOrder.Instance)];
    }

    // The unique names of the apps of a manifest must differ: the keys become part of them.
    static IEnumerable<string> UniqueNameErrors(RegistrationManifest m)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [UniqueName(m, "api")] = "OAuth2" };
        foreach (var key in m.OpenIdConnect.Keys)
            if (!names.TryAdd(UniqueName(m, key), $"OpenIdConnect.{key}"))
                yield return $"OpenIdConnect.{key}: its Entra ID unique name {UniqueName(m, key)} is the one of {names[UniqueName(m, key)]}; choose another key.";
        foreach (var key in m.ClientCredentials.Keys)
            if (!names.TryAdd(UniqueName(m, key + "client"), $"ClientCredentials.{key}"))
                yield return $"ClientCredentials.{key}: its Entra ID unique name {UniqueName(m, key + "client")} is the one of {names[UniqueName(m, key + "client")]}; choose another key.";
        if (!Regex.IsMatch(m.Solution, "^[A-Za-z][A-Za-z0-9_.-]*$")) yield return $"Solution: '{m.Solution}' cannot be part of an Entra ID unique name.";
        if (!Regex.IsMatch(m.Environment, "^[A-Za-z][A-Za-z0-9_.-]*$")) yield return $"Environment: '{m.Environment}' cannot be part of an Entra ID unique name.";
    }

    static string UniqueName(RegistrationManifest m, string suffix) => $"{m.Solution}-{m.Environment}-{suffix}".ToLowerInvariant();

    // A result file without the provider in its name is moved only when it is a result of this provider.
    static bool IsResultOf(string path, string provider)
    {
        try
        {
            return RegistrationJson.ReadResult(File.ReadAllText(path)).Provider.Equals(provider, StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    X509Certificate2? LoadCertificate()
    {
        X509Certificate2? cert = null;
        if (o.CertificateFile is not null)
        {
            if (!File.Exists(o.CertificateFile)) throw new RegistrationException($"No certificate file {o.CertificateFile}.");
            try
            {
                // The public key only: encrypting never needs the private key.
                cert = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificateFromFile(o.CertificateFile);
            }
            catch (System.Security.Cryptography.CryptographicException e)
            {
                throw new RegistrationException($"Cannot read the certificate {o.CertificateFile}: {e.Message}");
            }
        }
        else if (o.CertificateName is not null)
        {
            foreach (var location in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
            {
                using var store = new X509Store(StoreName.My, location);
                store.Open(OpenFlags.ReadOnly);
                var found = store.Certificates.Find(X509FindType.FindByThumbprint, o.CertificateName, false);
                if (found.Count == 0) found = store.Certificates.Find(X509FindType.FindBySubjectName, o.CertificateName, false);
                if (found.Count > 0)
                {
                    cert = found.OrderByDescending(c => c.NotAfter).First();
                    break;
                }
            }
            if (cert is null) throw new RegistrationException($"No certificate '{o.CertificateName}' in CurrentUser\\My or LocalMachine\\My.");
        }
        if (cert is null) return null;
        if (cert.GetRSAPublicKey() is null && cert.GetECDiffieHellmanPublicKey() is null)
            throw new RegistrationException($"The certificate {cert.Subject} has no RSA or EC key: Arc4u cannot encrypt with it.");
        if (cert.NotAfter < DateTime.Now) Out.Warn($"The certificate {cert.Subject} expired on {cert.NotAfter:yyyy-MM-dd}.");
        return cert;
    }

    async Task RegisterAsync(Job job)
    {
        var m = job.Manifest;
        _scopeIds.Clear();
        _roleIds.Clear();
        Out.Line("");
        Out.Line($"{m.Solution} {m.Environment}  ({Rel(job, job.ManifestPath)})");

        // 1. The API: the audience of the gateway and of every service.
        var apiName = $"{m.Solution} API ({m.Environment})";
        var (api, _) = await SetApplicationAsync(UniqueName(m, "api"), apiName,
            app => ApiBody(app, m, DesiredIdentifierUris(m, (string)app["appId"]!), null),
            o.IdentifierUriFormat is null ? app => ApiBody(app, m, [$"api://{app["appId"]}"], null) : null);
        var apiAppId = (string)api["appId"]!;
        var apiSpId = await EnsureServicePrincipalAsync(apiAppId, apiName);
        job.ApiAppId = apiAppId;
        job.IdentifierUri = PrimaryIdentifierUri(api, m, apiAppId);

        // 2. The applications a user signs in to.
        var result = new RegistrationResult
        {
            Schema = RegistrationSchemas.ResultV1Url,
            Solution = m.Solution,
            Environment = m.Environment,
            Provider = o.Provider,
            RegisteredAt = DateTimeOffset.UtcNow,
            Authority = new RegisteredAuthority { Url = $"https://login.microsoftonline.com/{_tenantId}/v2.0" },
            // The audience of the tokens follows the token version: the app id (v2) or the identifier URI (v1).
            OAuth2 = new RegisteredApi
            {
                Audiences = o.TokenVersion == 2 ? new List<string> { apiAppId } : new List<string> { job.IdentifierUri },
                ObjectId = (string?)api["id"],
            },
        };
        var preAuthorized = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, client) in m.OpenIdConnect)
        {
            var name = $"{client.DisplayName} ({m.Environment})";
            var (app, created) = await SetApplicationAsync(UniqueName(m, key), name, a => OpenIdConnectBody(a, client, apiAppId));
            var appId = (string)app["appId"]!;
            var spId = await EnsureServicePrincipalAsync(appId, name);
            if (client.Scopes.Count > 0) preAuthorized[appId] = client.Scopes;
            if (o.GrantAdminConsent && !Placeholder(spId)) await GrantGraphConsentAsync(spId, name);
            result.OpenIdConnect[key] = new RegisteredClient
            {
                ClientId = appId,
                ObjectId = (string?)app["id"],
                Secret = client.Kind == OpenIdConnectKind.Web ? await SecretAsync(job, app, created, job.Previous?.OpenIdConnect.GetValueOrDefault(key), name) : null,
            };
        }

        // 3. The API again: pre-authorize those applications on their scopes, so users get no consent prompt for them.
        var real = preAuthorized.Where(p => !Placeholder(p.Key)).ToDictionary(p => p.Key, p => p.Value);
        if (real.Count > 0) await PatchAsync(api, ApiBody(api, m, Strings(api["identifierUris"]), real), apiName, retry: 3);

        // 4. The service accounts: client credentials, with their roles of the API granted.
        foreach (var (key, client) in m.ClientCredentials)
        {
            var name = $"{client.DisplayName} ({m.Environment})";
            var (app, created) = await SetApplicationAsync(UniqueName(m, key + "client"), name, a => new JsonObject
            {
                ["requiredResourceAccess"] = AddAccess(a["requiredResourceAccess"], [(apiAppId, client.Roles.Select(r => (_roleIds[r], "Role")))]),
            });
            var appId = (string)app["appId"]!;
            var spId = await EnsureServicePrincipalAsync(appId, name);
            if (!Placeholder(spId) && !Placeholder(apiSpId))
                foreach (var role in client.Roles) await GrantRoleAsync(spId, apiSpId, _roleIds[role], role, name, apiName);
            result.ClientCredentials[key] = new RegisteredClient
            {
                ClientId = appId,
                ObjectId = (string?)app["id"],
                Secret = await SecretAsync(job, app, created, job.Previous?.ClientCredentials.GetValueOrDefault(key), name),
            };
        }
        job.Result = result;
    }

    // The identifier URI of the API: api://<app id>, the default of Entra ID, unless --identifier-uri gives another one.
    // The OAuth2.Audiences of the manifest are not used for it.
    IEnumerable<string> DesiredIdentifierUris(RegistrationManifest m, string appId)
    {
        if (o.IdentifierUriFormat is not null)
            return [o.IdentifierUriFormat.Replace("{solution}", m.Solution.ToLowerInvariant()).Replace("{environment}", m.Environment.ToLowerInvariant())
                .Replace("{tenantId}", _tenantId).Replace("{appId}", appId)];
        return [$"api://{appId}"];
    }

    // The identifier URI the scopes are named after: the wanted one when the API has it, else api://<app id>.
    string PrimaryIdentifierUri(JsonObject api, RegistrationManifest m, string appId)
    {
        var uris = Strings(api["identifierUris"]).ToList();
        var desired = DesiredIdentifierUris(m, appId).ToList();
        if (o.WhatIf && api["id"] is null) return desired[0];
        return desired.FirstOrDefault(uris.Contains) ?? uris.FirstOrDefault(u => u == $"api://{appId}") ?? uris.FirstOrDefault() ?? desired[0];
    }

    JsonObject ApiBody(JsonObject app, RegistrationManifest m, IEnumerable<string> identifierUris, Dictionary<string, List<string>>? preAuthorized)
    {
        var api = app["api"] as JsonObject;
        var apiBody = api?.DeepClone().AsObject() ?? [];
        // v2 tokens: "aud" is the app id of the API, "iss" https://login.microsoftonline.com/<tenant>/v2.0.
        // v1 tokens: "aud" is the identifier URI of the API. The audiences of the result follow the same version.
        apiBody["requestedAccessTokenVersion"] = o.TokenVersion;

        // A scope or role that is there keeps its id, value and state; only its texts follow the manifest.
        var scopes = Objects(api?["oauth2PermissionScopes"]).Select(s => s.DeepClone().AsObject()).ToList();
        foreach (var s in m.OAuth2.Scopes)
        {
            var text = s.Description ?? $"Access {m.Solution} ({s.Name})";
            var scope = scopes.FirstOrDefault(x => (string?)x["value"] == s.Name);
            if (scope is null)
            {
                scope = new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["value"] = s.Name, ["type"] = "User", ["isEnabled"] = true };
                scopes.Add(scope);
            }
            if (scope["adminConsentDisplayName"] is null || s.Description is not null)
                foreach (var k in new[] { "adminConsentDisplayName", "adminConsentDescription", "userConsentDisplayName", "userConsentDescription" })
                    scope[k] = text;
            _scopeIds[s.Name] = (string)scope["id"]!;
        }
        apiBody["oauth2PermissionScopes"] = new JsonArray([.. scopes]);

        if (preAuthorized is not null)
        {
            var list = Objects(api?["preAuthorizedApplications"]).Select(p => p.DeepClone().AsObject()).ToList();
            foreach (var (appId, names) in preAuthorized)
            {
                var entry = list.FirstOrDefault(p => (string?)p["appId"] == appId);
                if (entry is null) list.Add(entry = new JsonObject { ["appId"] = appId, ["delegatedPermissionIds"] = new JsonArray() });
                entry["delegatedPermissionIds"] = Union(entry["delegatedPermissionIds"], names.Select(n => _scopeIds[n]));
            }
            apiBody["preAuthorizedApplications"] = new JsonArray([.. list]);
        }

        var roles = Objects(app["appRoles"]).Select(r => r.DeepClone().AsObject()).ToList();
        foreach (var r in m.OAuth2.Roles)
        {
            var role = roles.FirstOrDefault(x => (string?)x["value"] == r.Name);
            if (role is null)
            {
                role = new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["value"] = r.Name, ["allowedMemberTypes"] = new JsonArray("Application"), ["isEnabled"] = true };
                roles.Add(role);
            }
            if (role["displayName"] is null || r.Description is not null)
            {
                role["displayName"] = r.Description ?? r.Name;
                role["description"] = r.Description ?? $"The {r.Name} role of {m.Solution}.";
            }
            _roleIds[r.Name] = (string)role["id"]!;
        }

        return new JsonObject
        {
            ["identifierUris"] = Union(app["identifierUris"], identifierUris),
            ["appRoles"] = new JsonArray([.. roles]),
            ["api"] = apiBody,
        };
    }

    JsonObject OpenIdConnectBody(JsonObject app, OpenIdConnectClient client, string apiAppId)
    {
        // Entra ID only sends the user back after sign-out to a registered redirect URI.
        var uris = client.RedirectUris.Concat(client.PostLogoutRedirectUris).Distinct(StringComparer.Ordinal).ToList();
        var body = new JsonObject();
        switch (client.Kind)
        {
            case OpenIdConnectKind.Web:
                var web = (app["web"] as JsonObject)?.DeepClone().AsObject() ?? [];
                web.Remove("redirectUriSettings"); // mirrors redirectUris: sending both could contradict.
                web["redirectUris"] = Union(web["redirectUris"], uris);
                if (o.EnableIdTokenIssuance)
                {
                    var grant = (web["implicitGrantSettings"] as JsonObject)?.DeepClone().AsObject() ?? [];
                    grant["enableIdTokenIssuance"] = true;
                    web["implicitGrantSettings"] = grant;
                }
                body["web"] = web;
                break;
            case OpenIdConnectKind.Spa:
                var spa = (app["spa"] as JsonObject)?.DeepClone().AsObject() ?? [];
                spa["redirectUris"] = Union(spa["redirectUris"], uris);
                body["spa"] = spa;
                break;
            case OpenIdConnectKind.Native:
                var native = (app["publicClient"] as JsonObject)?.DeepClone().AsObject() ?? [];
                native["redirectUris"] = Union(native["redirectUris"], uris);
                body["publicClient"] = native;
                body["isFallbackPublicClient"] = true;
                break;
        }
        var access = new List<(string, IEnumerable<(string, string)>)> { (GraphAppId, GraphScopes.Select(s => (s.Id, "Scope"))) };
        if (client.Scopes.Count > 0) access.Add((apiAppId, client.Scopes.Select(s => (_scopeIds[s], "Scope"))));
        body["requiredResourceAccess"] = AddAccess(app["requiredResourceAccess"], access);
        return body;
    }

    // Finds the app by its unique name, creates it when missing, then applies the properties that differ.
    async Task<(JsonObject App, bool Created)> SetApplicationAsync(string uniqueName, string displayName, Func<JsonObject, JsonObject> properties,
        Func<JsonObject, JsonObject>? identifierFallback = null)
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
                    "Entra admin center > App registrations > Deleted applications > Delete permanently, or " +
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
            created = true; // a restored app gets a new secret: the old one is not known.
        }

        if (app is null)
        {
            if (o.WhatIf)
            {
                app = new JsonObject { ["appId"] = $"<new {uniqueName}>", ["displayName"] = displayName };
                Out.Line($"  would create {displayName}  ({uniqueName})");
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
            Out.Line($"  found    {(string?)app["displayName"]} ({app["appId"]})");
        }

        var body = properties(app);
        body["displayName"] = displayName;
        try
        {
            app = await PatchAsync(app, body, displayName, retry: created ? 4 : 0);
        }
        catch (GraphException e) when (e.Message.Contains("identifierUris", StringComparison.OrdinalIgnoreCase))
        {
            if (identifierFallback is null)
                throw new GraphException($"{e.Message}\nThe tenant only accepts identifier URIs on a verified domain or of the form api://{{appId}} " +
                    "or api://{tenantId}/<name>: change --identifier-uri. The apps already created are reused.");
            Out.Warn($"The tenant refuses the identifier URI {string.Join(", ", Strings(body["identifierUris"]).Except(Strings(app["identifierUris"])))} " +
                $"of {displayName} ({e.Message.Split('\n')[0]}). It uses api://{app["appId"]}; the result gives the audiences the tokens carry.");
            body = identifierFallback(app);
            body["displayName"] = displayName;
            app = await PatchAsync(app, body, displayName, retry: 3);
        }
        return (app, created);
    }

    // Sends only the properties that differ, and returns the app as Graph has it now.
    async Task<JsonObject> PatchAsync(JsonObject app, JsonObject body, string name, int retry = 0)
    {
        var changes = body.Where(p => !Covers(app[p.Key], p.Value)).ToList();
        if (changes.Count == 0)
        {
            Out.Line($"           {name}: up to date");
            return app;
        }
        foreach (var (key, value) in changes)
            foreach (var line in Describe(key, app[key], value))
                Out.Line($"  {(o.WhatIf ? "would set" : "sets     ")} {line}");
        if (o.WhatIf || app["id"] is null) return app;
        var patch = new JsonObject();
        foreach (var (key, value) in changes) patch[key] = value!.DeepClone();
        await _graph.SendAsync(HttpMethod.Patch, $"/applications/{app["id"]}", patch, retry);
        return (await _graph.SendAsync(HttpMethod.Get, $"/applications/{app["id"]}", retry: 3))!.AsObject();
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

    // A new secret for a new (or restored) app or with --new-secret; otherwise the one of the previous result.
    async Task<RegisteredSecret?> SecretAsync(Job job, JsonObject app, bool created, RegisteredClient? previous, string name)
    {
        var appId = (string)app["appId"]!;
        if (!created && !o.NewSecret)
        {
            if (previous?.Secret is { } kept && previous.ClientId == appId)
            {
                if (kept.Protection == SecretProtection.Plain && _certificate is not null) kept = Protect(kept.Value, kept.CreatedAt, kept.ExpiresAt);
                Out.Line($"           {name}: keeps the client secret of the previous result{(kept.ExpiresAt is { } exp ? $", expires {exp:yyyy-MM-dd}" : "")}");
                if (kept.ExpiresAt < DateTimeOffset.UtcNow.AddDays(30)) Out.Warn($"The client secret of {name} expires on {kept.ExpiresAt:yyyy-MM-dd}: run again with --new-secret.");
                return kept;
            }
            Out.Warn($"{name}: its client secret is not in the previous result. Run again with --new-secret to add one, or put it in {Rel(job, job.ResultPath)} yourself.");
            return null;
        }

        if (app["id"] is null || o.WhatIf)
        {
            Out.Line($"  would add a client secret to {name}, valid {o.SecretMonths} months");
            return new RegisteredSecret { Protection = _certificate is null ? SecretProtection.Plain : SecretProtection.Certificate, Value = "<new secret>" };
        }
        var cred = await _graph.SendAsync(HttpMethod.Post, $"/applications/{app["id"]}/addPassword", new JsonObject
        {
            ["passwordCredential"] = new JsonObject
            {
                ["displayName"] = $"{Tool} {DateTime.UtcNow:yyyy-MM-dd}",
                ["endDateTime"] = DateTime.UtcNow.AddMonths(o.SecretMonths).ToString("yyyy-MM-ddTHH:mm:ssZ"),
            },
        }, retry: 3);
        var text = (string?)cred?["secretText"] ?? throw new GraphException($"Graph returned no secret for {name}.");
        Out.Line($"  added a client secret to {name}, valid {o.SecretMonths} months");
        return Protect(text, Date(cred?["startDateTime"]), Date(cred?["endDateTime"]));
    }

    // Plain without a certificate (Development only, checked before), else the Decrypt: value of the Arc4u decryptor.
    RegisteredSecret Protect(string secret, DateTimeOffset? created, DateTimeOffset? expires) => _certificate is null
        ? new RegisteredSecret { Protection = SecretProtection.Plain, Value = secret, CreatedAt = created, ExpiresAt = expires }
        : new RegisteredSecret
        {
            Protection = SecretProtection.Certificate,
            Value = RegistrationResultValidator.DecryptPrefix + _certificate.Encrypt(secret),
            CertificateThumbprint = _certificate.Thumbprint,
            CreatedAt = created,
            ExpiresAt = expires,
        };

    async Task GrantGraphConsentAsync(string spId, string name)
    {
        var graphSp = (await _graph.FilterAsync("servicePrincipals", $"appId eq '{GraphAppId}'")).First();
        var graphSpId = (string)graphSp["id"]!;
        var wanted = GraphScopes.Select(s => s.Name).ToList();
        var grant = (await _graph.FilterAsync("oauth2PermissionGrants",
            $"clientId eq '{spId}' and resourceId eq '{graphSpId}' and consentType eq 'AllPrincipals'")).FirstOrDefault();
        var current = ((string?)grant?["scope"] ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var scopes = string.Join(' ', current.Union(wanted, StringComparer.OrdinalIgnoreCase));
        if (grant is not null && wanted.All(w => current.Contains(w, StringComparer.OrdinalIgnoreCase))) return;
        try
        {
            if (grant is not null)
                await WriteAsync(HttpMethod.Patch, $"/oauth2PermissionGrants/{grant["id"]}", new JsonObject { ["scope"] = scopes }, $"grant admin consent to {name}: {scopes}");
            else
                await WriteAsync(HttpMethod.Post, "/oauth2PermissionGrants", new JsonObject
                {
                    ["clientId"] = spId,
                    ["consentType"] = "AllPrincipals",
                    ["resourceId"] = graphSpId,
                    ["scope"] = scopes,
                }, $"grant admin consent to {name}: {scopes}");
        }
        catch (GraphException e)
        {
            Out.Warn($"Admin consent for {name} failed ({e.Message}). Grant it in the portal: App registrations > {name} > API permissions > Grant admin consent.");
        }
    }

    async Task GrantRoleAsync(string clientSpId, string apiSpId, string roleId, string role, string clientName, string apiName)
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
            }, $"grant the role {role} of {apiName} to {clientName}", retry: 3);
        }
        catch (GraphException e)
        {
            Out.Warn($"Granting {role} to {clientName} failed ({e.Message}). An administrator can grant it in the portal: App registrations > {clientName} > API permissions > Grant admin consent.");
        }
    }

    async Task WriteAsync(HttpMethod method, string path, JsonNode body, string what, int retry = 0)
    {
        if (o.WhatIf)
        {
            Out.Line($"  would {what}");
            return;
        }
        Out.Line($"  {what}");
        await _graph.SendAsync(method, path, body, retry);
    }

    #region Result and report

    async Task SaveResultAsync(Job job)
    {
        var errors = RegistrationResultValidator.Validate(job.Result, job.Manifest);
        if (o.WhatIf) return;
        if (errors.Count > 0)
            throw new RegistrationException($"The result of {job.Manifest.Environment} is not valid, it was not written:\n  {string.Join("\n  ", errors)}");
        await RegistrationJson.SaveResultAsync(job.ResultPath, job.Result);
        Out.Line($"  wrote    {Rel(job, job.ResultPath)}");

        if (SecretsOf(job.Result).Any(s => s.Protection == SecretProtection.Plain))
        {
            var gitignore = Path.Combine(job.Root, ".gitignore");
            var ignored = File.Exists(gitignore) && File.ReadAllLines(gitignore).Any(l => l.Contains("registration.result.json", StringComparison.OrdinalIgnoreCase));
            if (!ignored)
                Out.Warn($"{Rel(job, job.ResultPath)} holds a secret in clear and the solution .gitignore does not exclude it: add " +
                    $"{RegistrationFiles.Folder}/*.{RegistrationResultValidator.DevelopmentEnvironment}.*.registration.result.json to it.");
        }
    }

    void Report(Job job)
    {
        var r = job.Result;
        var m = job.Manifest;
        Out.Line("");
        Out.Line($"== {m.Environment}  {(o.WhatIf ? "(would be written to " : "(")}{Rel(job, job.ResultPath)})");
        Out.Line($"  Authority                {r.Authority.Url}");
        Out.Line($"  API app id               {job.ApiAppId}");
        Out.Line($"  API identifier URI       {job.IdentifierUri}{(o.WhatIf && Placeholder(job.ApiAppId) && o.IdentifierUriFormat is null ? "   (api://<app id> if the tenant refuses it)" : "")}");
        Out.Line($"  OAuth2 audiences         {string.Join(", ", r.OAuth2.Audiences)}");
        if (m.OAuth2.Scopes.Count > 0) Out.Line($"  OAuth2 scopes            {string.Join(", ", m.OAuth2.Scopes.Select(s => $"{job.IdentifierUri}/{s.Name}"))}");
        if (m.OAuth2.Roles.Count > 0) Out.Line($"  OAuth2 roles             {string.Join(", ", m.OAuth2.Roles.Select(s => s.Name))}");
        foreach (var (key, c) in r.OpenIdConnect)
        {
            Out.Line($"  OpenIdConnect.{key}");
            Out.Line($"    ClientId               {c.ClientId}");
            if (m.OpenIdConnect[key].Kind == OpenIdConnectKind.Web)
                Out.Line($"    Secret                 {ShowSecret(c.Secret, m.OpenIdConnect[key].Secret, DefaultSecret(null))}");
        }
        foreach (var (key, c) in r.ClientCredentials)
        {
            Out.Line($"  ClientCredentials.{key}");
            Out.Line($"    ClientId               {c.ClientId}");
            Out.Line($"    Scope                  {job.IdentifierUri}/.default");
            Out.Line($"    Secret                 {ShowSecret(c.Secret, m.ClientCredentials[key].Secret, DefaultSecret(key))}");
        }
    }

    static string ShowSecret(RegisteredSecret? s, SecretDestination? destination, SecretDestination fallback)
    {
        if (s is null) return "none (use --new-secret)";
        var d = destination ?? fallback;
        var where = d.Store == SecretStore.Display ? "" : $"  -> {d.Store} {d.Key}";
        var expires = s.ExpiresAt is { } e ? $", expires {e:yyyy-MM-dd}" : "";
        return $"{Mask(s.Value)}  ({s.Protection}{expires}){where}";
    }

    // Never the whole secret on the console: its first characters only. The result file holds it.
    static string Mask(string value)
    {
        if (value.StartsWith('<')) return value;
        if (value.StartsWith(RegistrationResultValidator.DecryptPrefix, StringComparison.Ordinal))
            return value[..Math.Min(value.Length, RegistrationResultValidator.DecryptPrefix.Length + 6)] + "...";
        return value[..Math.Min(4, value.Length / 4)] + new string('*', 8) + $" ({value.Length} characters)";
    }

    static IEnumerable<RegisteredSecret> SecretsOf(RegistrationResult? r) => r is null ? [] :
        r.OpenIdConnect.Values.Concat(r.ClientCredentials.Values).Select(c => c.Secret).OfType<RegisteredSecret>();

    static SecretDestination DefaultSecret(string? clientToken) => clientToken is null
        ? new() { Store = SecretStore.UserSecrets, Key = "Authentication:OpenId.Settings:ClientSecret" }
        : new() { Store = SecretStore.UserSecrets, Key = $"Authentication:ClientTokens:{clientToken}:Settings:ClientSecret" };

    #endregion

    static string Rel(Job job, string path) => Path.GetRelativePath(job.Root, path);

    #region Json helpers

    static bool Placeholder(string id) => id.StartsWith('<');

    static DateTimeOffset? Date(JsonNode? node) => DateTimeOffset.TryParse((string?)node, out var d) ? d : null;

    static IEnumerable<JsonObject> Objects(JsonNode? array) => array is JsonArray a ? a.OfType<JsonObject>() : [];

    static IEnumerable<string> Strings(JsonNode? array) =>
        array is JsonArray a ? a.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>() : [];

    static JsonArray Array(IEnumerable<string> items) => new([.. items.Select(i => (JsonNode)JsonValue.Create(i))]);

    // The strings already there, then the missing ones: nothing is removed.
    static JsonArray Union(JsonNode? existing, IEnumerable<string> items) => Array(Strings(existing).Concat(items).Distinct(StringComparer.Ordinal));

    // Adds the missing permissions to requiredResourceAccess, keeping every other one.
    static JsonArray AddAccess(JsonNode? existing, IEnumerable<(string Resource, IEnumerable<(string Id, string Type)> Items)> wanted)
    {
        var list = Objects(existing).Select(e => e.DeepClone().AsObject()).ToList();
        foreach (var (resource, items) in wanted)
        {
            var entry = list.FirstOrDefault(e => string.Equals((string?)e["resourceAppId"], resource, StringComparison.OrdinalIgnoreCase));
            if (entry is null) list.Add(entry = new JsonObject { ["resourceAppId"] = resource, ["resourceAccess"] = new JsonArray() });
            var access = entry["resourceAccess"] as JsonArray ?? [];
            foreach (var (id, type) in items)
                if (!Objects(access).Any(a => (string?)a["id"] == id && (string?)a["type"] == type))
                    access.Add(new JsonObject { ["id"] = id, ["type"] = type });
            entry["resourceAccess"] = access;
        }
        return new JsonArray([.. list]);
    }

    // True when what Graph has already holds the wanted value: an object only for the properties we send.
    static bool Covers(JsonNode? current, JsonNode? wanted) => wanted switch
    {
        JsonObject w => current is JsonObject c && w.All(p => Covers(c[p.Key], p.Value)),
        JsonArray w => current is JsonArray c && c.Count == w.Count && w.Zip(c).All(p => Covers(p.Second, p.First)),
        _ => JsonNode.DeepEquals(current, wanted),
    };

    static IEnumerable<string> Describe(string path, JsonNode? current, JsonNode? wanted)
    {
        if (Covers(current, wanted)) yield break;
        if (wanted is JsonObject w && current is JsonObject or null)
        {
            var c = current as JsonObject ?? [];
            foreach (var (key, value) in w)
                foreach (var line in Describe($"{path}.{key}", c[key], value))
                    yield return line;
            yield break;
        }
        if (wanted is JsonArray items)
        {
            var old = current as JsonArray ?? [];
            var labels = items.Where(i => !old.Any(x => Covers(x, i)))
                .Select(i => (old.Any(x => x?["id"] is not null && JsonNode.DeepEquals(x["id"], i?["id"])) ? "~" : "+") + Label(i));
            yield return $"{path}: {string.Join(", ", labels)}";
            yield break;
        }
        yield return $"{path}: {Json.Show(current)} -> {Json.Show(wanted)}";
    }

    static string Label(JsonNode? item) => item switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonObject o => (string?)o["value"] ?? (string?)o["appId"] ?? (string?)o["resourceAppId"] ?? (string?)o["id"] ?? Json.Show(o),
        _ => Json.Show(item),
    };

    #endregion
}

sealed class RegistrationException(string message) : Exception(message);

#endregion

#region Helpers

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

static class Json
{
    static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Show(JsonNode? node)
    {
        if (node is null) return "(none)";
        var text = node.ToJsonString(Compact);
        return text.Length > 120 ? text[..117] + "..." : text;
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
