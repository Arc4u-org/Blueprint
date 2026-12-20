#!/usr/bin/env dotnet
#:package Arc4u.IdpRegistration@1.0.0-preview.1
#:package Arc4u@9.1.1
#:property PublishAot=false
#:property Nullable=enable
#:property ImplicitUsings=enable

// Applies the IDP registration manifests of an Arc4u solution to Logto (Logto Cloud or a self-hosted Logto OSS, in a
// container or not), and writes the registration results. The registration tool of section 7 of the IDP-Registration
// README, for Logto.
//
//   dotnet run Register-Logto.cs -- --solution-path ../../../Guidance --endpoint https://abc123.logto.app --what-if
//   dotnet run Register-Logto.cs -- --solution-path ../../../Guidance --endpoint http://localhost:3001 -e Development
//   dotnet run Register-Logto.cs -- --manifest ../../../Guidance/OAuth2/Guidance.Staging.registration.json --certificate encryptor.crt.pem
//
// Input: OAuth2/<Solution>.<Environment>.registration.json (schema registration/v1.json), written by the Arc4u CLI.
// Output: OAuth2/<Solution>.<Environment>.Logto.registration.result.json (schema registration-result/v1.json), next to
// it: the provider is in the name, so the results of several IDPs can sit side by side.
//
// Logto Cloud and Logto OSS have the same Management API; only the address and the Management API resource differ:
//
//   Logto Cloud       --endpoint https://<tenant id>.logto.app    Management API https://<tenant id>.logto.app/api
//   Logto OSS         --endpoint http://localhost:3001            Management API https://default.logto.app/api
//                     (the user endpoint, the ENDPOINT of the container, not the admin console of port 3002)
//
// It signs in with a machine-to-machine application of the tenant that has the "Logto Management API access" role
// (Console > Applications > Machine-to-machine): its App ID in --client-id or LOGTO_M2M_CLIENT_ID, its secret in the
// LOGTO_M2M_CLIENT_SECRET environment variable (never on the command line). --endpoint can come from LOGTO_ENDPOINT.
//
// Per manifest it creates, or updates when needed, these objects:
//
//   OAuth2                     API resource "<Solution> API (<Env>)", found by its indicator: the first
//                              OAuth2.Audiences (or --indicator). Its permissions: the OAuth2.Scopes and OAuth2.Roles.
//                              User role <solution>-<env>-users: the scopes of the OpenID Connect clients. Logto gives
//                              a user only the permissions of their roles: assign it to the users, or make it a
//                              default role of new users with --default-user-role.
//                              Machine-to-machine role <solution>-<env>-<role> per OAuth2.Roles: that permission.
//   OpenIdConnect.<key>        Traditional web, single page or native application "<DisplayName> (<Env>)", with the
//                              redirect and post sign-out redirect URIs; a Web client always gets a refresh token
//                              and a client secret.
//   ClientCredentials.<key>    Machine-to-machine application "<DisplayName> (<Env>)", a client secret, and the
//                              machine-to-machine roles of its OAuth2.Roles.
//
// An application is found again by its unique name, <solution>-<env>-<key> (<key>client for a ClientCredentials
// client), kept in its custom data (arc4u.uniqueName): renaming it in the console does not lose it.
//
// It only adds: a redirect URI, a permission or a role that is already there is kept, and nothing it does not manage
// is removed. An object that is up to date is not changed. A client secret is added only to a new application or with
// --new-secret; otherwise the secret of the previous result file is kept.
//
// The tokens: the audience (aud) is the indicator, the permissions are in the scope claim, a scope is asked for by its
// bare name with the indicator as resource parameter, and a machine-to-machine client gets the permissions of its
// roles (its roles are in no "roles" claim: add one with a Logto custom JWT claim if a host needs it).
//
// The secrets in the result are Plain in Development and encrypted for the hosts otherwise (Decrypt:<value>, with the
// certificate of --certificate / --certificate-name, by the Arc4u encryption the configuration decryptor reads).
// The console never shows a secret: only its first characters.
//
// It reads only the manifests and writes only the results: it changes no settings file of the hosts. Apply a result to
// the hosts with Apply-RegistrationResult.cs. Run with --help for every option.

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
catch (Exception e) when (e is RegistrationException or LogtoException or JsonException or HttpRequestException or TaskCanceledException)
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
    public string? Endpoint { get; private set; } = Environment.GetEnvironmentVariable("LOGTO_ENDPOINT");
    public string? ManagementResource { get; private set; }
    public string? ClientId { get; private set; } = Environment.GetEnvironmentVariable("LOGTO_M2M_CLIENT_ID");
    public string ClientSecretVariable { get; private set; } = "LOGTO_M2M_CLIENT_SECRET";
    public string? Authority { get; private set; }
    public string Provider { get; private set; } = "Logto";
    public string? IndicatorFormat { get; private set; }
    public bool DefaultUserRole { get; private set; }
    public bool NewSecret { get; private set; }
    public int SecretMonths { get; private set; } = 12;
    public string? CertificateFile { get; private set; }
    public string? CertificateName { get; private set; }
    public bool WhatIf { get; private set; }
    public bool Help { get; private set; }

    public const string Usage = """
        Applies the IDP registration manifests of an Arc4u solution to Logto (Cloud or OSS) and writes the registration
        results.

        Usage: dotnet run Register-Logto.cs -- (--solution-path <folder> | --manifest <file>) --endpoint <url> [options]

          --solution-path <folder>      The solution folder: its OAuth2/<Solution>.<Environment>.registration.json
                                        files are applied.
          --manifest <file>             A manifest to apply; repeat it for more. The solution folder is then the
                                        parent of its OAuth2 folder, unless --solution-path is given.
          -e, --environment <env>       Only the manifests of this environment. Repeat it, or separate names with
                                        commas (-e Development,Staging). Default: every manifest.
          --endpoint <url>              The Logto endpoint the Management API is called on. Logto Cloud:
                                        https://<tenant id>.logto.app (not a custom domain). Logto OSS: its
                                        ENDPOINT, e.g. http://localhost:3001. Default: LOGTO_ENDPOINT.
          --management-resource <uri>   The resource of the Management API token. Default: https://<tenant
                                        id>.logto.app/api for Logto Cloud, https://default.logto.app/api otherwise.
          --client-id <id>              The App ID of the machine-to-machine application with the "Logto Management
                                        API access" role. Default: LOGTO_M2M_CLIENT_ID.
          --client-secret-env <name>    The environment variable holding its secret. Default: LOGTO_M2M_CLIENT_SECRET.
          --authority <url>             The authority of the hosts, e.g. https://auth.example.com/oidc with a custom
                                        domain. Default: <endpoint>/oidc.
          --provider <name>             The Provider written in the result and in its file name
                                        (<Solution>.<Env>.<provider>.registration.result.json): the STS name of the
                                        company configuration. Default: Logto.
          --indicator <format>          The indicator of the API resource, instead of the first OAuth2.Audiences;
                                        {audience}, {solution} and {environment} are replaced, e.g.
                                        {audience}/{environment} when several environments share one tenant.
          --default-user-role           Make the user role a default role: every new user gets the scopes.
          --new-secret                  Add a new client secret to the existing confidential clients.
          --secret-months <n>           The lifetime of a new secret, 1-24 months. Default: 12.
          --certificate <file>          The certificate (PEM or DER, public key only) the secrets are encrypted for:
                                        the EncryptionCertificate of the environment. Required outside Development
                                        when a secret is created; in Development the secrets are Plain without it.
          --certificate-name <name>     The same, found by subject name or thumbprint in CurrentUser\My, then
                                        LocalMachine\My.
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
                case "--endpoint": o.Endpoint = Value(); break;
                case "--management-resource": o.ManagementResource = Value(); break;
                case "--client-id": o.ClientId = Value(); break;
                case "--client-secret-env": o.ClientSecretVariable = Value(); break;
                case "--client-secret":
                    throw new ArgumentException("The secret of the Management API client is never taken from the command line: put it in LOGTO_M2M_CLIENT_SECRET (or the variable of --client-secret-env).");
                case "--authority": o.Authority = Value(); break;
                case "--provider":
                    o.Provider = Regex.IsMatch(Value(), "^[A-Za-z0-9][A-Za-z0-9_-]*$") ? args[i] : throw new ArgumentException("--provider takes letters, digits, '_' and '-' only: it is part of the result file name.");
                    break;
                case "--indicator": o.IndicatorFormat = Value(); break;
                case "--default-user-role": o.DefaultUserRole = true; break;
                case "--new-secret": o.NewSecret = true; break;
                case "--secret-months":
                    o.SecretMonths = int.TryParse(Value(), out var m) && m is >= 1 and <= 24 ? m : throw new ArgumentException("--secret-months must be 1 to 24.");
                    break;
                case "--certificate": o.CertificateFile = Value(); break;
                case "--certificate-name": o.CertificateName = Value(); break;
                case "--what-if" or "--dry-run": o.WhatIf = true; break;
                case "-h" or "--help" or "-?": o.Help = true; break;
                default: throw new ArgumentException($"Unknown option '{arg}'.");
            }
        }
        if (o.Help) return o;
        if (o.SolutionPath is null && o.Manifests.Count == 0) throw new ArgumentException("--solution-path or --manifest is required.");
        if (o.CertificateFile is not null && o.CertificateName is not null) throw new ArgumentException("Pass --certificate or --certificate-name, not both.");
        if (string.IsNullOrWhiteSpace(o.Endpoint)) throw new ArgumentException("--endpoint (or LOGTO_ENDPOINT) is required: https://<tenant id>.logto.app, or the ENDPOINT of a Logto OSS.");
        if (!Uri.TryCreate(o.Endpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("https" or "http"))
            throw new ArgumentException($"--endpoint '{o.Endpoint}' is not an http(s) URL.");
        o.Endpoint = endpoint.GetLeftPart(UriPartial.Authority) + endpoint.AbsolutePath.TrimEnd('/');
        if (o.Endpoint.EndsWith("/oidc", StringComparison.OrdinalIgnoreCase)) o.Endpoint = o.Endpoint[..^5];
        if (o.Authority is not null && !Uri.TryCreate(o.Authority, UriKind.Absolute, out _)) throw new ArgumentException($"--authority '{o.Authority}' is not a URL.");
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
    public required string Indicator { get; init; }
    // <Solution>.<Environment>.<Provider>.registration.result.json, as the contract names it (section 2 of the IDP-Registration README).
    public string ResultPath => Path.Combine(Path.GetDirectoryName(ManifestPath)!, $"{Manifest.Solution}.{Manifest.Environment}.{Provider}.registration.result.json");
    public RegistrationResult? Previous { get; set; }
    public RegistrationResult Result { get; set; } = null!;
    public string? UserRole { get; set; }
    public bool IsDevelopment => Manifest.Environment.Equals(RegistrationResultValidator.DevelopmentEnvironment, StringComparison.OrdinalIgnoreCase);
}

sealed class Registrar(Options o)
{
    const string Tool = "Register-Logto.cs";

    Logto _logto = null!;
    string _authority = "";
    string? _issuer;
    X509Certificate2? _certificate;
    List<JsonObject> _applications = [];
    // Per manifest: the ids of the permissions of the API resource and of the roles, by name.
    readonly Dictionary<string, string> _scopeIds = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> _roleIds = new(StringComparer.Ordinal);

    public async Task<int> RunAsync()
    {
        var jobs = LoadManifests();
        _certificate = LoadCertificate();

        foreach (var job in jobs)
        {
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
            if (!job.IsDevelopment && _certificate is null && confidential && (job.Previous is null || o.NewSecret))
            {
                var message = $"{job.Manifest.Environment}: outside Development the client secrets are encrypted for the hosts. Pass " +
                    "--certificate <file> or --certificate-name <name> with the EncryptionCertificate of the environment.";
                if (!o.WhatIf) throw new RegistrationException(message);
                Out.Warn(message);
            }
        }

        // The Management API, with the client credentials of a machine-to-machine application.
        var endpoint = new Uri(o.Endpoint!);
        var cloud = endpoint.Host.EndsWith(".logto.app", StringComparison.OrdinalIgnoreCase);
        var tenant = cloud ? endpoint.Host.Split('.')[0] : "default";
        var resource = o.ManagementResource ?? $"https://{tenant}.logto.app/api";
        if (string.IsNullOrWhiteSpace(o.ClientId))
            throw new RegistrationException("--client-id (or LOGTO_M2M_CLIENT_ID) is required: the App ID of a machine-to-machine application with the \"Logto Management API access\" role.");
        var secret = Environment.GetEnvironmentVariable(o.ClientSecretVariable);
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

        // The authority of the hosts, and its issuer as the discovery document gives it.
        _authority = (o.Authority ?? o.Endpoint + "/oidc").TrimEnd('/');
        try
        {
            var discovery = await _logto.DiscoveryAsync(_authority);
            var issuer = ((string?)discovery?["issuer"])?.TrimEnd('/');
            if (issuer is not null && !issuer.Equals(_authority, StringComparison.Ordinal))
            {
                _issuer = issuer;
                Out.Warn($"The issuer of {_authority} is {issuer}: the result gives it as Authority.Issuer. On a Logto OSS it is its ENDPOINT; " +
                    "hosts that reach Logto by another address (a container name) must still accept that issuer.");
            }
        }
        catch (Exception e) when (e is HttpRequestException or LogtoException or JsonException or TaskCanceledException)
        {
            Out.Warn($"Cannot read {_authority}/.well-known/openid-configuration ({e.Message.Split('\n')[0]}): the authority is not checked.");
        }
        Out.Line($"Authority {_authority}");
        if (_certificate is not null) Out.Line($"Secrets encrypted for {_certificate.Subject} (thumbprint {_certificate.Thumbprint}, expires {_certificate.NotAfter:yyyy-MM-dd})");
        if (o.WhatIf) Out.Line("(what if: nothing is created or changed, no file is written)");

        _applications = await _logto.ListAsync("/applications", paged: false);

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
            var indicator = Indicator(manifest);
            if (!Uri.TryCreate(indicator, UriKind.Absolute, out _)) errors.Add($"OAuth2.Audiences[0]: the Logto indicator '{indicator}' is not an absolute URI.");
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
            jobs.Add(new Job { ManifestPath = path, Manifest = manifest, Root = root, Provider = o.Provider, Indicator = indicator });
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

        // One run is one tenant: two environments there cannot share an API resource.
        var shared = jobs.GroupBy(j => j.Indicator, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (shared is not null)
            throw new RegistrationException($"The environments {string.Join(", ", shared.Select(j => j.Manifest.Environment).Order(EnvironmentOrder.Instance))} have the same API indicator {shared.Key}, " +
                "and a Logto tenant has one API resource per indicator. Register each environment in its own tenant (-e <env> with its --endpoint), " +
                "or pass --indicator {audience}/{environment}.");
        return [.. jobs.OrderBy(j => j.Manifest.Environment, EnvironmentOrder.Instance)];
    }

    string Indicator(RegistrationManifest m)
    {
        var audience = m.OAuth2.Audiences.FirstOrDefault() ?? "";
        return o.IndicatorFormat is null ? audience
            : o.IndicatorFormat.Replace("{audience}", audience.TrimEnd('/')).Replace("{solution}", m.Solution.ToLowerInvariant()).Replace("{environment}", m.Environment.ToLowerInvariant());
    }

    // The unique names of the applications of a manifest must differ: the keys become part of them.
    static IEnumerable<string> UniqueNameErrors(RegistrationManifest m)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [UniqueName(m, "users")] = "the user role" };
        foreach (var key in m.OpenIdConnect.Keys)
            if (!names.TryAdd(UniqueName(m, key), $"OpenIdConnect.{key}"))
                yield return $"OpenIdConnect.{key}: its Logto unique name {UniqueName(m, key)} is the one of {names[UniqueName(m, key)]}; choose another key.";
        foreach (var key in m.ClientCredentials.Keys)
            if (!names.TryAdd(UniqueName(m, key + "client"), $"ClientCredentials.{key}"))
                yield return $"ClientCredentials.{key}: its Logto unique name {UniqueName(m, key + "client")} is the one of {names[UniqueName(m, key + "client")]}; choose another key.";
        if (m.OAuth2.Roles.Any(r => r.Name.Equals("users", StringComparison.OrdinalIgnoreCase)))
            yield return $"OAuth2.Roles: the role 'users' would have the Logto name {UniqueName(m, "users")} of the user role; choose another name.";
        if (!Regex.IsMatch(m.Solution, "^[A-Za-z][A-Za-z0-9_.-]*$")) yield return $"Solution: '{m.Solution}' cannot be part of a Logto unique name.";
        if (!Regex.IsMatch(m.Environment, "^[A-Za-z][A-Za-z0-9_.-]*$")) yield return $"Environment: '{m.Environment}' cannot be part of a Logto unique name.";
    }

    static string UniqueName(RegistrationManifest m, string suffix) => $"{m.Solution}-{m.Environment}-{suffix}".ToLowerInvariant();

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
        if (o.IndicatorFormat is null && m.OAuth2.Audiences.Count > 1)
            Out.Warn($"A Logto API resource has one indicator: {job.Indicator}. The other audiences ({string.Join(", ", m.OAuth2.Audiences.Skip(1))}) are not registered.");

        // 1. The API resource: the audience of the gateway and of every service, and its permissions.
        var apiName = $"{m.Solution} API ({m.Environment})";
        var resources = await _logto.ListAsync("/resources", paged: false);
        var api = resources.FirstOrDefault(r => (string?)r["indicator"] == job.Indicator);
        if (api is null)
        {
            api = await CreateAsync("/resources", new JsonObject { ["name"] = apiName, ["indicator"] = job.Indicator }, $"the API resource {apiName} ({job.Indicator})");
        }
        else
        {
            Out.Line($"  found    the API resource {(string?)api["name"]} ({job.Indicator})");
            api = await PatchAsync($"/resources/{api["id"]}", api, new JsonObject { ["name"] = apiName }, apiName);
        }
        var apiId = (string)api["id"]!;

        var permissions = m.OAuth2.Scopes.Concat(m.OAuth2.Roles).GroupBy(p => p.Name, StringComparer.Ordinal).Select(g => g.First());
        var existing = Placeholder(apiId) ? [] : await _logto.ListAsync($"/resources/{apiId}/scopes");
        foreach (var p in permissions)
        {
            var description = p.Description ?? $"Access {m.Solution} ({p.Name})";
            var scope = existing.FirstOrDefault(s => (string?)s["name"] == p.Name);
            if (scope is null)
                scope = await CreateAsync($"/resources/{apiId}/scopes", new JsonObject { ["name"] = p.Name, ["description"] = description }, $"the permission {p.Name} of {apiName}");
            else if (p.Description is not null)
                scope = await PatchAsync($"/resources/{apiId}/scopes/{scope["id"]}", scope, new JsonObject { ["description"] = description }, $"{apiName} permission {p.Name}");
            _scopeIds[p.Name] = (string)scope["id"]!;
        }

        // 2. The roles that grant the permissions: Logto gives a token only the permissions of the roles of its subject.
        var roles = await _logto.ListAsync("/roles");
        var userScopes = m.OpenIdConnect.Values.SelectMany(c => c.Scopes).Distinct(StringComparer.Ordinal).ToList();
        if (userScopes.Count > 0)
        {
            job.UserRole = UniqueName(m, "users");
            await SetRoleAsync(roles, job.UserRole, "User", null, $"The users of {m.Solution} ({m.Environment})", userScopes, o.DefaultUserRole);
        }
        foreach (var r in m.OAuth2.Roles)
            _roleIds[r.Name] = await SetRoleAsync(roles, UniqueName(m, r.Name), "MachineToMachine", r.Description, $"The {r.Name} role of {m.Solution} ({m.Environment})", [r.Name], false);

        var result = new RegistrationResult
        {
            Schema = RegistrationSchemas.ResultV1Url,
            Solution = m.Solution,
            Environment = m.Environment,
            Provider = o.Provider,
            RegisteredAt = DateTimeOffset.UtcNow,
            Authority = new RegisteredAuthority { Url = _authority, Issuer = _issuer },
            OAuth2 = new RegisteredApi { Audiences = [job.Indicator], ObjectId = Placeholder(apiId) ? null : apiId },
        };

        // 3. The applications a user signs in to.
        foreach (var (key, client) in m.OpenIdConnect)
        {
            var name = $"{client.DisplayName} ({m.Environment})";
            var type = client.Kind switch { OpenIdConnectKind.Spa => "SPA", OpenIdConnectKind.Native => "Native", _ => "Traditional" };
            var (app, created) = await SetApplicationAsync(UniqueName(m, key), name, type, a => OpenIdConnectBody(a, client));
            var appId = (string)app["id"]!;
            result.OpenIdConnect[key] = new RegisteredClient
            {
                ClientId = appId,
                Secret = client.Kind == OpenIdConnectKind.Web ? await SecretAsync(job, app, created, job.Previous?.OpenIdConnect.GetValueOrDefault(key), name) : null,
            };
        }

        // 4. The service accounts: client credentials, with the machine-to-machine roles of their roles.
        foreach (var (key, client) in m.ClientCredentials)
        {
            var name = $"{client.DisplayName} ({m.Environment})";
            var (app, created) = await SetApplicationAsync(UniqueName(m, key + "client"), name, "MachineToMachine", _ => []);
            var appId = (string)app["id"]!;
            await AssignRolesAsync(appId, name, client.Roles.Select(r => (UniqueName(m, r), _roleIds[r])));
            result.ClientCredentials[key] = new RegisteredClient
            {
                ClientId = appId,
                Secret = await SecretAsync(job, app, created, job.Previous?.ClientCredentials.GetValueOrDefault(key), name),
            };
        }
        job.Result = result;
    }

    JsonObject OpenIdConnectBody(JsonObject app, OpenIdConnectClient client)
    {
        // PATCH replaces an object whole: send it with every property it has.
        var oidc = (app["oidcClientMetadata"] as JsonObject)?.DeepClone().AsObject() ?? [];
        oidc["redirectUris"] = Union(oidc["redirectUris"], client.RedirectUris);
        oidc["postLogoutRedirectUris"] = Union(oidc["postLogoutRedirectUris"], client.PostLogoutRedirectUris);
        var body = new JsonObject { ["oidcClientMetadata"] = oidc };
        if (client.Kind == OpenIdConnectKind.Web)
        {
            // The gateway asks for offline_access: Logto gives a refresh token without prompt=consent only with this.
            var custom = (app["customClientMetadata"] as JsonObject)?.DeepClone().AsObject() ?? [];
            custom["alwaysIssueRefreshToken"] = true;
            body["customClientMetadata"] = custom;
        }
        return body;
    }

    // Finds the application by the unique name of its custom data, creates it when missing, then applies the properties that differ.
    async Task<(JsonObject App, bool Created)> SetApplicationAsync(string uniqueName, string displayName, string type, Func<JsonObject, JsonObject> properties)
    {
        var app = _applications.FirstOrDefault(a => string.Equals((string?)a["customData"]?["arc4u"]?["uniqueName"], uniqueName, StringComparison.OrdinalIgnoreCase));
        var created = app is null;
        if (app is null)
        {
            var body = new JsonObject
            {
                ["name"] = displayName,
                ["type"] = type,
                ["description"] = $"Registered by {Tool} for an Arc4u solution ({uniqueName}).",
                ["oidcClientMetadata"] = new JsonObject { ["redirectUris"] = new JsonArray(), ["postLogoutRedirectUris"] = new JsonArray() },
                ["customData"] = new JsonObject { ["arc4u"] = new JsonObject { ["uniqueName"] = uniqueName } },
            };
            app = await CreateAsync("/applications", body, $"{displayName} ({type}, {uniqueName})");
            _applications.Add(app);
        }
        else
        {
            Out.Line($"  found    {(string?)app["name"]} ({app["id"]})");
            if (!string.Equals((string?)app["type"], type, StringComparison.Ordinal))
                throw new RegistrationException($"{displayName} ({app["id"]}) is a {app["type"]} application, not {type}: Logto cannot change the type of an " +
                    "application. Delete it in the Logto console (Applications) and run again.");
        }

        var patch = properties(app);
        patch["name"] = displayName;
        app = await PatchAsync($"/applications/{app["id"]}", app, patch, displayName);
        return (app, created);
    }

    // Finds the role by its name (unique in a tenant), creates it when missing, and links the missing permissions.
    // Its description follows the manifest only when the manifest gives one; the default text is only for a role without one.
    async Task<string> SetRoleAsync(List<JsonObject> roles, string name, string type, string? manifestDescription, string defaultDescription,
        IEnumerable<string> permissions, bool isDefault)
    {
        var description = manifestDescription ?? defaultDescription;
        var ids = permissions.Select(p => _scopeIds[p]).ToList();
        var role = roles.FirstOrDefault(r => string.Equals((string?)r["name"], name, StringComparison.OrdinalIgnoreCase));
        if (role is null)
        {
            var body = new JsonObject { ["name"] = name, ["description"] = description, ["type"] = type, ["scopeIds"] = Array(ids.Where(i => !Placeholder(i))) };
            if (isDefault) body["isDefault"] = true;
            role = await CreateAsync("/roles", body, $"the {(type == "User" ? "user" : "machine-to-machine")} role {name} ({string.Join(", ", permissions)}{(isDefault ? ", default" : "")})");
            roles.Add(role);
            if (ids.Any(Placeholder) && !Placeholder((string)role["id"]!))
                await WriteAsync(HttpMethod.Post, $"/roles/{role["id"]}/scopes", new JsonObject { ["scopeIds"] = Array(ids.Where(i => !Placeholder(i))) }, $"link the permissions to {name}");
            return (string)role["id"]!;
        }

        Out.Line($"  found    the role {name}");
        if (!string.Equals((string?)role["type"], type, StringComparison.Ordinal))
            throw new RegistrationException($"The role {name} is a {role["type"]} role, not {type}: Logto cannot change the type of a role. Delete it in the Logto console (Roles) and run again.");
        var roleId = (string)role["id"]!;
        var patch = new JsonObject();
        if (manifestDescription is not null || string.IsNullOrEmpty((string?)role["description"])) patch["description"] = description;
        if (isDefault) patch["isDefault"] = true;
        await PatchAsync($"/roles/{roleId}", role, patch, $"the role {name}");

        var linked = (await _logto.ListAsync($"/roles/{roleId}/scopes")).Select(s => (string?)s["id"]).ToHashSet();
        var missing = ids.Where(i => !linked.Contains(i)).ToList();
        if (missing.Count > 0)
        {
            var names = _scopeIds.Where(p => missing.Contains(p.Value)).Select(p => p.Key);
            var real = missing.Where(i => !Placeholder(i)).ToList();
            if (o.WhatIf || real.Count > 0)
                await WriteAsync(HttpMethod.Post, $"/roles/{roleId}/scopes", new JsonObject { ["scopeIds"] = Array(real) }, $"link {string.Join(", ", names)} to the role {name}");
        }
        return roleId;
    }

    async Task AssignRolesAsync(string appId, string name, IEnumerable<(string Name, string Id)> roles)
    {
        var wanted = roles.ToList();
        var assigned = Placeholder(appId) ? [] : (await _logto.ListAsync($"/applications/{appId}/roles")).Select(r => (string?)r["id"]).ToHashSet();
        var missing = wanted.Where(r => !assigned.Contains(r.Id)).ToList();
        if (missing.Count == 0) return;
        var what = $"assign the role{(missing.Count > 1 ? "s" : "")} {string.Join(", ", missing.Select(r => r.Name))} to {name}";
        if (Placeholder(appId) || missing.Any(r => Placeholder(r.Id)))
        {
            Out.Line($"  would {what}");
            return;
        }
        await WriteAsync(HttpMethod.Post, $"/applications/{appId}/roles", new JsonObject { ["roleIds"] = Array(missing.Select(r => r.Id)) }, what);
    }

    // Creates an object, or in what-if returns a stand-in for it.
    async Task<JsonObject> CreateAsync(string path, JsonObject body, string what)
    {
        if (o.WhatIf)
        {
            Out.Line($"  would create {what}");
            var stand = body.DeepClone().AsObject();
            stand["id"] = $"<new {(string?)body["name"]}>";
            return stand;
        }
        var created = (await _logto.SendAsync(HttpMethod.Post, path, body))!.AsObject();
        Out.Line($"  created  {what}{(created["id"] is { } id ? $" ({id})" : "")}");
        return created;
    }

    // Sends only the properties that differ, and returns the object as Logto has it now.
    async Task<JsonObject> PatchAsync(string path, JsonObject current, JsonObject body, string name)
    {
        var changes = body.Where(p => !Covers(current[p.Key], p.Value)).ToList();
        if (changes.Count == 0)
        {
            Out.Line($"           {name}: up to date");
            return current;
        }
        foreach (var (key, value) in changes)
            foreach (var line in Describe(key, current[key], value))
                Out.Line($"  {(o.WhatIf ? "would set" : "sets     ")} {line}");
        if (o.WhatIf || Placeholder((string?)current["id"] ?? "<"))
        {
            var stand = current.DeepClone().AsObject();
            foreach (var (key, value) in changes) stand[key] = value?.DeepClone();
            return stand;
        }
        var patch = new JsonObject();
        foreach (var (key, value) in changes) patch[key] = value?.DeepClone();
        return (await _logto.SendAsync(HttpMethod.Patch, path, patch))!.AsObject();
    }

    // A new secret for a new application or with --new-secret; otherwise the one of the previous result.
    async Task<RegisteredSecret?> SecretAsync(Job job, JsonObject app, bool created, RegisteredClient? previous, string name)
    {
        var appId = (string)app["id"]!;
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

        if (Placeholder(appId) || o.WhatIf)
        {
            Out.Line($"  would add a client secret to {name}, valid {o.SecretMonths} months{(created ? ", and remove the secret Logto created without expiry" : "")}");
            return new RegisteredSecret { Protection = _certificate is null ? SecretProtection.Plain : SecretProtection.Certificate, Value = "<new secret>" };
        }

        var secretName = $"{Tool} {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}";
        JsonNode? secret;
        try
        {
            secret = await _logto.SendAsync(HttpMethod.Post, $"/applications/{appId}/secrets", new JsonObject
            {
                ["name"] = secretName,
                ["expiresAt"] = DateTimeOffset.UtcNow.AddMonths(o.SecretMonths).ToUnixTimeMilliseconds(),
            });
        }
        catch (LogtoException e) when (e.Status == HttpStatusCode.NotFound && created && (string?)app["secret"] is { Length: > 0 } legacy)
        {
            // A Logto older than the application secrets API: the application has one secret, without expiry.
            Out.Warn($"This Logto has no application secrets API: {name} keeps the secret it was created with, which never expires. Upgrade Logto to rotate it.");
            return Protect(legacy, DateTimeOffset.UtcNow, null);
        }
        var text = (string?)secret?["value"] ?? throw new LogtoException($"Logto returned no secret for {name}.");
        Out.Line($"  added a client secret to {name}, valid {o.SecretMonths} months");

        // A new application comes with a secret of its own that never expires, and that nobody was given: remove it.
        if (created)
        {
            try
            {
                foreach (var other in await _logto.ListAsync($"/applications/{appId}/secrets", paged: false))
                    if ((string?)other["name"] is { } n && n != secretName)
                        await _logto.SendAsync(HttpMethod.Delete, $"/applications/{appId}/secrets/{Uri.EscapeDataString(n)}");
            }
            catch (LogtoException e)
            {
                Out.Warn($"Cannot remove the initial secret of {name} ({e.Message}): delete it in the Logto console (Applications > {name} > Endpoints & Credentials).");
            }
        }
        return Protect(text, Date(secret?["createdAt"]), Date(secret?["expiresAt"]));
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

    async Task WriteAsync(HttpMethod method, string path, JsonNode body, string what)
    {
        if (o.WhatIf)
        {
            Out.Line($"  would {what}");
            return;
        }
        Out.Line($"  {what}");
        await _logto.SendAsync(method, path, body);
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
        Out.Line($"  Authority                {r.Authority.Url}{(r.Authority.Issuer is { } iss ? $"   (issuer {iss})" : "")}");
        Out.Line($"  API resource (audience)  {job.Indicator}");
        if (m.OAuth2.Scopes.Count > 0) Out.Line($"  OAuth2 scopes            {string.Join(", ", m.OAuth2.Scopes.Select(s => s.Name))}   (resource {job.Indicator})");
        if (m.OAuth2.Roles.Count > 0) Out.Line($"  OAuth2 roles             {string.Join(", ", m.OAuth2.Roles.Select(s => $"{s.Name} (role {UniqueName(m, s.Name)})"))}");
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
            Out.Line($"    Scope                  {string.Join(' ', m.ClientCredentials[key].Roles)}   (resource {job.Indicator})");
            Out.Line($"    Secret                 {ShowSecret(c.Secret, m.ClientCredentials[key].Secret, DefaultSecret(key))}");
        }
        if (job.UserRole is not null && !o.DefaultUserRole)
            Out.Line($"  Users get the scopes with the role {job.UserRole}: assign it in the Logto console (User management, or Roles > {job.UserRole} > Users), " +
                "or run again with --default-user-role so every new user gets it.");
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

    // Logto gives its dates as epoch milliseconds.
    static DateTimeOffset? Date(JsonNode? node) => node is JsonValue v && v.TryGetValue<long>(out var ms) ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
        : node is JsonValue d && d.TryGetValue<double>(out var msd) ? DateTimeOffset.FromUnixTimeMilliseconds((long)msd)
        : DateTimeOffset.TryParse((string?)(node as JsonValue)?.ToString(), out var t) ? t : null;

    static IEnumerable<string> Strings(JsonNode? array) =>
        array is JsonArray a ? a.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>() : [];

    static JsonArray Array(IEnumerable<string> items) => new([.. items.Select(i => (JsonNode)JsonValue.Create(i))]);

    // The strings already there, then the missing ones: nothing is removed.
    static JsonArray Union(JsonNode? existing, IEnumerable<string> items) => Array(Strings(existing).Concat(items).Distinct(StringComparer.Ordinal));

    // True when what Logto has already holds the wanted value: an object only for the properties we send.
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
            var labels = items.Where(i => !old.Any(x => Covers(x, i))).Select(i => "+" + Label(i));
            yield return $"{path}: {string.Join(", ", labels)}";
            yield break;
        }
        yield return $"{path}: {Json.Show(current)} -> {Json.Show(wanted)}";
    }

    static string Label(JsonNode? item) => item switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonObject o => (string?)o["name"] ?? (string?)o["id"] ?? Json.Show(o),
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

    public async Task<JsonNode?> DiscoveryAsync(string authority)
    {
        var text = await _http.GetStringAsync($"{authority}/.well-known/openid-configuration");
        return JsonNode.Parse(text);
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
