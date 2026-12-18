#!/usr/bin/env dotnet
#:package Azure.Identity@1.21.0
#:package Arc4u.IdpRegistration@1.0.0-preview.1
#:property PublishAot=false
#:property Nullable=enable
#:property ImplicitUsings=enable

// Deletes, permanently, the Entra ID (Azure AD) applications of one environment of an Arc4u solution, as its
// registration manifest defines them: the reverse of Register-EntraId.cs.
//
//   dotnet run Unregister-EntraId.cs -- --solution-path ../../../Guidance -e Development --what-if
//   dotnet run Unregister-EntraId.cs -- --manifest ../../../Guidance/OAuth2/Guidance.Development.registration.json
//   dotnet run Unregister-EntraId.cs -- --solution-path ../../../Guidance            (asks which environment)
//
// Input: OAuth2/<Solution>.<Environment>.registration.json (schema registration/v1.json), the manifest the Arc4u CLI
// wrote and Register-EntraId.cs applied. One manifest, so one environment, per run. It finds the apps by the unique
// names Register-EntraId.cs gives them from the manifest:
//
//   ClientCredentials.<key>    <solution>-<env>-<key>client
//   OpenIdConnect.<key>        <solution>-<env>-<key>
//   OAuth2                     <solution>-<env>-api
//
// and deletes each one (its service principal, client secrets, role assignments and consent grants go with it), the
// clients before the API they call, then removes it from the recycle bin of deleted applications, so it cannot be
// restored and its unique name is free for a new Register-EntraId.cs run. An app already in the recycle bin is removed
// from it too. Use --keep-deleted to leave the apps in the recycle bin (restorable for 30 days).
//
// It reads nothing else: no registration result, no settings file, and it changes none.
//
// It signs in to Microsoft Graph with the Azure CLI (az login --allow-no-subscriptions). It asks to type the
// environment name before it deletes anything, unless --yes. Run with --help for every option.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Arc4u.IdpRegistration;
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
    return await new Unregistrar(options).RunAsync();
}
catch (Exception e) when (e is RegistrationException or GraphException or AuthenticationFailedException or CredentialUnavailableException)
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
    public string? TenantId { get; private set; }
    public bool KeepDeleted { get; private set; }
    public bool Yes { get; private set; }
    public bool WhatIf { get; private set; }
    public bool Help { get; private set; }

    public const string Usage = """
        Deletes, permanently, the Entra ID applications that a registration manifest defines (one environment).

        Usage: dotnet run Unregister-EntraId.cs -- --manifest <file> [options]
               dotnet run Unregister-EntraId.cs -- --solution-path <folder> [-e <environment>] [options]

          --manifest <file>             The manifest whose apps are deleted:
                                        <Solution>.<Environment>.registration.json.
          --solution-path <folder>      The solution folder: the manifest is taken from its OAuth2 folder, for the
                                        environment of -e. Without -e, it lists the manifests and asks which one.
          -e, --environment <env>       The environment whose apps are deleted (one).
          --tenant <id>                 The tenant. Default: the tenant of the current az login.
          --keep-deleted                Only delete the apps: they stay 30 days in the recycle bin, where they can
                                        be restored (Register-EntraId.cs --restore-deleted).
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
                case "--tenant": o.TenantId = Value(); break;
                case "--keep-deleted": o.KeepDeleted = true; break;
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
        return o;
    }
}

#endregion

#region Unregistration

sealed class Unregistrar(Options o)
{
    Graph _graph = null!;

    public async Task<int> RunAsync()
    {
        var path = o.Manifest is not null ? Path.GetFullPath(o.Manifest) : FindManifest();
        var m = LoadManifest(path);
        if (o.Environment is not null && !m.Environment.Equals(o.Environment, StringComparison.OrdinalIgnoreCase))
            throw new RegistrationException($"{path} is the manifest of {m.Environment}, not {o.Environment}.");
        Out.Line($"{m.Solution} {m.Environment}  ({path})");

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
        var tenantId = (string?)claims["tid"] ?? throw new RegistrationException("The Graph token has no tenant id.");
        if (o.TenantId is not null && !tenantId.Equals(o.TenantId, StringComparison.OrdinalIgnoreCase))
            throw new RegistrationException($"az is signed in to tenant {tenantId}, not {o.TenantId}: run \"az login --tenant {o.TenantId} --allow-no-subscriptions\".");
        Out.Line($"Tenant {tenantId}, signed in as {(string?)claims["upn"] ?? (string?)claims["unique_name"] ?? (string?)claims["appid"]}");
        if (o.WhatIf) Out.Line("(what if: nothing is deleted)");

        // 1. The apps of the manifest, by the unique names of Register-EntraId.cs: the clients before the API they call.
        var apps = new List<(string Label, string Unique)>();
        foreach (var key in m.ClientCredentials.Keys) apps.Add(($"ClientCredentials.{key}", UniqueName(m, key + "client")));
        foreach (var key in m.OpenIdConnect.Keys) apps.Add(($"OpenIdConnect.{key}", UniqueName(m, key)));
        apps.Add(("OAuth2", UniqueName(m, "api")));

        Out.Line("");
        var targets = new List<Target>();
        foreach (var (label, unique) in apps)
        {
            var active = (await _graph.FilterAsync("applications", $"uniqueName eq '{unique}'")).FirstOrDefault();
            var deleted = active is null
                ? (await _graph.FilterAsync("directory/deletedItems/microsoft.graph.application", $"uniqueName eq '{unique}'")).FirstOrDefault()
                : null;
            var app = active ?? deleted;
            if (app is null)
            {
                Out.Line($"  not found     {label}  ({unique})");
                continue;
            }
            var t = new Target((string?)app["displayName"] ?? unique, (string)app["id"]!, (string?)app["appId"], deleted is not null, (string?)app["deletedDateTime"]);
            targets.Add(t);
            Out.Line(!t.InRecycleBin
                ? $"  {(o.WhatIf ? "would delete" : "to delete   ")}  {label}: {t.Name} ({t.AppId})"
                : o.KeepDeleted
                    ? $"  already deleted  {label}: {t.Name} ({t.AppId}), in the recycle bin since {t.DeletedAt}"
                    : $"  {(o.WhatIf ? "would purge " : "to purge    ")}  {label}: {t.Name} ({t.AppId}), in the recycle bin since {t.DeletedAt}");
        }

        var work = targets.Where(t => !t.InRecycleBin || !o.KeepDeleted).ToList();
        Out.Line("");
        if (work.Count == 0)
        {
            Out.Line("Nothing to delete.");
            return 0;
        }
        if (o.WhatIf)
        {
            Out.Line(o.KeepDeleted
                ? $"Would delete {work.Count} app(s) of {m.Environment}; they would stay 30 days in the recycle bin."
                : $"Would delete {work.Count} app(s) of {m.Environment} permanently.");
            return 0;
        }

        // 2. Confirm.
        if (!o.Yes)
        {
            if (Console.IsInputRedirected) throw new RegistrationException("No console to confirm: run again with --yes.");
            Out.Warn(o.KeepDeleted
                ? $"{work.Count} app(s) of {m.Solution} {m.Environment} will be deleted. Users and services that sign in with them will fail."
                : $"{work.Count} app(s) of {m.Solution} {m.Environment} will be deleted permanently, with their secrets and grants: this cannot be undone.");
            Console.Write($"Type the environment name ({m.Environment}) to continue: ");
            if (!string.Equals(Console.ReadLine()?.Trim(), m.Environment, StringComparison.Ordinal))
            {
                Out.Line("Cancelled: nothing was deleted.");
                return 1;
            }
        }

        // 3. Delete, then purge from the recycle bin.
        var failures = 0;
        foreach (var t in work)
        {
            try
            {
                if (!t.InRecycleBin)
                {
                    await _graph.SendAsync(HttpMethod.Delete, $"/applications/{t.Id}");
                    Out.Line($"  deleted  {t.Name} ({t.AppId})");
                }
                if (!o.KeepDeleted)
                {
                    // A just-deleted app takes a few seconds to reach the recycle bin of every Graph replica.
                    await _graph.SendAsync(HttpMethod.Delete, $"/directory/deletedItems/{t.Id}", retry: t.InRecycleBin ? 0 : 6);
                    Out.Line($"  purged   {t.Name} ({t.AppId}) from the recycle bin");
                }
            }
            catch (GraphException e)
            {
                failures++;
                Out.Warn($"{t.Name}: {e.Message}");
            }
        }

        Out.Line("");
        if (failures > 0)
        {
            Out.Error($"{failures} app(s) could not be deleted; run again to retry.");
            return 1;
        }
        Out.Line(o.KeepDeleted
            ? "Done. The apps stay 30 days in the recycle bin: run again without --keep-deleted to remove them for good."
            : "Done. Run Register-EntraId.cs to register the environment again.");
        return 0;
    }

    // As Register-EntraId.cs names the apps.
    static string UniqueName(RegistrationManifest m, string suffix) => $"{m.Solution}-{m.Environment}-{suffix}".ToLowerInvariant();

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
            if (!Regex.IsMatch(value, "^[A-Za-z][A-Za-z0-9_.-]*$")) errors.Add($"{name}: '{value}' cannot be part of an Entra ID unique name.");
        if (errors.Count > 0) throw new RegistrationException($"{path} is not valid:\n  {string.Join("\n  ", errors)}");
        return manifest;
    }

    sealed record Target(string Name, string Id, string? AppId, bool InRecycleBin, string? DeletedAt);
}

sealed class RegistrationException(string message) : Exception(message);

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

            // Throttling and server errors are retried; other errors only for calls that follow a deletion, which
            // can fail until the change reaches every Graph replica.
            var transient = response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500;
            if (attempt < (transient ? Math.Max(retry, 3) : retry))
            {
                await Task.Delay(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(5 * (attempt + 1)));
                continue;
            }
            throw new GraphException($"Graph {method} {path} failed ({(int)response.StatusCode} {response.StatusCode}): {ErrorMessage(text)}", response.StatusCode);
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

sealed class GraphException(string message, HttpStatusCode status) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
}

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
