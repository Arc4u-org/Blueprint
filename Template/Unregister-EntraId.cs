#!/usr/bin/env dotnet
#:package Azure.Identity@1.21.0
#:property PublishAot=false
#:property Nullable=enable
#:property ImplicitUsings=enable

// Deletes, permanently, the Entra ID (Azure AD) applications that Register-EntraId.cs created for a generated Arc4u
// solution: the reverse of Register-EntraId.cs.
//
//   dotnet run Unregister-EntraId.cs -- --solution-path ../../Guidance --what-if
//   dotnet run Unregister-EntraId.cs -- --solution-path ../../Guidance
//
// Per environment it finds the apps by their unique name, as Register-EntraId.cs set it:
//
//   <solution>-<environment>-api              <Solution> API (<Env>)
//   <solution>-<environment>-gtw              <Solution> Gtw (<Env>)
//   <solution>-<environment>-serviceclient    <Solution> Service client (<Env>)
//
// deletes each one (its service principal, client secrets, role assignments and consent grants go with it), then
// removes it from the recycle bin of deleted applications, so it cannot be restored and its unique name is free for a
// new Register-EntraId.cs run. An app already in the recycle bin is removed from it too. Use --keep-deleted to leave
// the apps in the recycle bin (restorable for 30 days).
//
// It does not change the settings files: the ids they hold no longer work once the apps are gone.
//
// It signs in to Microsoft Graph with the Azure CLI (az login --allow-no-subscriptions). It asks to type the solution
// name before it deletes anything, unless --yes. Run with --help for every option.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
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
    public string? SolutionPath { get; private set; }
    public string? Solution { get; private set; }
    public List<string> Environments { get; } = [];
    public string? TenantId { get; private set; }
    public bool SkipServiceClient { get; private set; }
    public bool KeepDeleted { get; private set; }
    public bool Yes { get; private set; }
    public bool WhatIf { get; private set; }
    public bool Help { get; private set; }

    public const string Usage = """
        Deletes, permanently, the Entra ID applications that Register-EntraId.cs created for an Arc4u solution.

        Usage: dotnet run Unregister-EntraId.cs -- --solution-path <folder> [options]
               dotnet run Unregister-EntraId.cs -- --solution <name> -e <env>[,<env>...] [options]

          --solution-path <folder>      The solution folder. Its environments are found by the
                                        appsettings.<Environment>.json files with an Authentication section.
          --solution <name>             The solution name. Default: the name of the only .slnx/.sln in the folder.
          -e, --environment <env>       The environment whose apps are deleted. Repeat it, or separate names with
                                        commas (-e Development,Staging). Default: every environment that has an
                                        appsettings.<env>.json; required without --solution-path.
          --tenant <id>                 The tenant. Default: the tenant of the current az login.
          --skip-service-client         Keep the client-credentials client (<solution>-<env>-serviceclient).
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
                case "--solution-path": o.SolutionPath = Value(); break;
                case "--solution": o.Solution = Value(); break;
                case "-e" or "--environment" or "--env": o.Environments.AddRange(Value().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)); break;
                case "--tenant": o.TenantId = Value(); break;
                case "--skip-service-client": o.SkipServiceClient = true; break;
                case "--keep-deleted": o.KeepDeleted = true; break;
                case "-y" or "--yes": o.Yes = true; break;
                case "--what-if" or "--dry-run": o.WhatIf = true; break;
                case "-h" or "--help" or "-?": o.Help = true; break;
                default: throw new ArgumentException($"Unknown option '{arg}'.");
            }
        }
        if (o.Help) return o;
        if (o.SolutionPath is null && o.Solution is null) throw new ArgumentException("--solution-path or --solution is required.");
        if (o.SolutionPath is null && o.Environments.Count == 0) throw new ArgumentException("Without --solution-path, name the environments with -e.");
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
        string? root = null;
        if (o.SolutionPath is not null)
        {
            root = Path.GetFullPath(o.SolutionPath);
            if (!Directory.Exists(root)) throw new RegistrationException($"No folder {root}.");
        }

        var solution = o.Solution ?? FindSolutionName(root!);
        if (!Regex.IsMatch(solution, "^[A-Za-z][A-Za-z0-9_.-]*$")) throw new RegistrationException($"Invalid solution name '{solution}'.");
        var solutionLower = solution.ToLowerInvariant();

        List<string> environments;
        if (root is not null)
        {
            var known = Settings.Environments(root);
            environments = o.Environments.Count > 0 ? o.Environments : known;
            if (environments.Count == 0) throw new RegistrationException($"No appsettings.<Environment>.json with an Authentication section in {root}: name the environments with -e.");
            foreach (var env in environments)
                if (!known.Contains(env, StringComparer.OrdinalIgnoreCase))
                    Out.Warn($"No appsettings.{env}.json with an Authentication section in {root}; looking for its apps anyway.");
        }
        else
        {
            environments = o.Environments;
        }
        environments = [.. environments.Distinct(StringComparer.OrdinalIgnoreCase)];

        Out.Line($"Solution {solution}{(root is null ? "" : $"  ({root})")}");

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
        if (o.WhatIf) Out.Line("(what if: nothing is deleted)");

        // 1. Find what is there, active or in the recycle bin. The Gtw and the service client go before the API they
        // call.
        var targets = new List<Target>();
        foreach (var env in environments)
        {
            var envLower = env.ToLowerInvariant();
            var apps = new List<(string Unique, string Name)>
            {
                ($"{solutionLower}-{envLower}-gtw", $"{solution} Gtw ({env})"),
            };
            if (!o.SkipServiceClient) apps.Add(($"{solutionLower}-{envLower}-serviceclient", $"{solution} Service client ({env})"));
            apps.Add(($"{solutionLower}-{envLower}-api", $"{solution} API ({env})"));

            Out.Line("");
            Out.Line(env);
            foreach (var (unique, name) in apps)
            {
                var active = (await _graph.FilterAsync("applications", $"uniqueName eq '{unique}'")).FirstOrDefault();
                var deleted = (await _graph.FilterAsync("directory/deletedItems/microsoft.graph.application", $"uniqueName eq '{unique}'")).FirstOrDefault();
                if (active is not null)
                {
                    targets.Add(new Target(unique, (string?)active["displayName"] ?? name, (string)active["id"]!, (string?)active["appId"], InRecycleBin: false));
                    Out.Line($"  {(o.WhatIf ? "would delete" : "to delete   ")}  {active["displayName"]} ({active["appId"]})");
                }
                else if (deleted is not null)
                {
                    targets.Add(new Target(unique, (string?)deleted["displayName"] ?? name, (string)deleted["id"]!, (string?)deleted["appId"], InRecycleBin: true));
                    Out.Line(o.KeepDeleted
                        ? $"  already deleted  {deleted["displayName"]} ({deleted["appId"]}), in the recycle bin since {deleted["deletedDateTime"]}"
                        : $"  {(o.WhatIf ? "would purge " : "to purge    ")}  {deleted["displayName"]} ({deleted["appId"]}), in the recycle bin since {deleted["deletedDateTime"]}");
                }
                else
                {
                    Out.Line($"  not found     {name}  ({unique})");
                }
            }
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
                ? $"Would delete {work.Count} app(s); they would stay 30 days in the recycle bin."
                : $"Would delete {work.Count} app(s) permanently.");
            return 0;
        }

        // 2. Confirm.
        if (!o.Yes)
        {
            if (Console.IsInputRedirected)
                throw new RegistrationException("No console to confirm: run again with --yes.");
            Out.Warn(o.KeepDeleted
                ? $"{work.Count} app(s) will be deleted. Users and services that sign in with them will fail."
                : $"{work.Count} app(s) will be deleted permanently, with their secrets and grants: this cannot be undone.");
            Console.Write($"Type the solution name ({solution}) to continue: ");
            var answer = Console.ReadLine()?.Trim();
            if (!string.Equals(answer, solution, StringComparison.Ordinal))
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
            : "Done. The settings files still hold the old ids: run Register-EntraId.cs to register the solution again.");
        return 0;
    }

    static string FindSolutionName(string root)
    {
        var files = Directory.GetFiles(root, "*.slnx").Concat(Directory.GetFiles(root, "*.sln")).ToList();
        var names = files.Select(Path.GetFileNameWithoutExtension).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return names.Count == 1 ? names[0]! : throw new RegistrationException($"Found {names.Count} solution files in {root}; pass the name with --solution.");
    }

    sealed record Target(string UniqueName, string Name, string Id, string? AppId, bool InRecycleBin);
}

sealed class RegistrationException(string message) : Exception(message);

#endregion

#region Settings files

static partial class Settings
{
    [GeneratedRegex(@"^appsettings\.(?<env>[A-Za-z][A-Za-z0-9]*)\.json$", RegexOptions.IgnoreCase)]
    private static partial Regex EnvironmentFile();

    static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", "node_modules", ".git", ".vs", ".idea" };
    static readonly string[] Known = ["Development", "Test", "Staging", "Acceptance", "Production"];

    // The environments of the solution: those of the appsettings.<Environment>.json files with an Authentication section.
    public static List<string> Environments(string root)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Enumerate(root))
        {
            var match = EnvironmentFile().Match(Path.GetFileName(path));
            if (!match.Success) continue;
            try
            {
                var node = JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                if (node?["Authentication"] is JsonObject) found.Add(match.Groups["env"].Value);
            }
            catch (JsonException e)
            {
                Out.Warn($"Skipped {path}: {e.Message}");
            }
        }
        int Rank(string s) => Array.FindIndex(Known, k => k.Equals(s, StringComparison.OrdinalIgnoreCase)) is var i and >= 0 ? i : Known.Length;
        return [.. found.OrderBy(Rank).ThenBy(s => s, StringComparer.OrdinalIgnoreCase)];
    }

    static IEnumerable<string> Enumerate(string dir)
    {
        foreach (var file in Directory.EnumerateFiles(dir, "appsettings.*.json")) yield return file;
        foreach (var sub in Directory.EnumerateDirectories(dir))
            if (!SkipDirs.Contains(Path.GetFileName(sub)))
                foreach (var file in Enumerate(sub)) yield return file;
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

            // Throttling and server errors are retried; other errors only for calls that follow a deletion, which
            // can fail until the change reaches every Graph replica.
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
