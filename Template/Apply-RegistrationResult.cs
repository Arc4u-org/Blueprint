#!/usr/bin/env dotnet
#:package Arc4u.IdpRegistration@1.0.0-preview.1
#:property PublishAot=false
#:property Nullable=enable
#:property ImplicitUsings=enable

// Writes a registration result into the appsettings.<Environment>.json of the hosts of an Arc4u solution: the step
// that follows the registration (Register-EntraId.cs or the tool of another IDP).
//
//   dotnet run Apply-RegistrationResult.cs -- --result ../../Guidance/OAuth2/Guidance.Development.EntraId.registration.result.json --solution-path ../../Guidance --what-if
//   dotnet run Apply-RegistrationResult.cs -- --result ../../Guidance/OAuth2/Guidance.Development.EntraId.registration.result.json --solution-path ../../Guidance
//
// Input: the result (schema registration-result/v1.json) and its manifest (schema registration/v1.json), the
// <Solution>.<Environment>.registration.json next to it, for the scope names and the secret destinations. Both are
// validated, and the result must answer the manifest.
//
// The hosts are the folders of the solution with an appsettings.<Environment>.json that has an Authentication
// section. In each one it sets:
//
//   DefaultAuthority      Url (Authority.Url), MetaDataAddress (the discovery document: Authority.MetadataAddress, or
//                         <Url>/.well-known/openid-configuration; only when the file already has it or the result gives
//                         another document, since the hosts derive that default from the Url) and Issuer (Authority.Issuer;
//                         removed when the result has none, so the issuer of the metadata is used).
//   OAuth2.Settings       Audiences (OAuth2.Audiences) and Scopes (the OAuth2.Scopes of the manifest).
//   ClaimsIdentifier      the claims that identify a user, for the providers that need other ones than the
//                         generated sub (EntraId: oid).
//   OpenId.Settings       in the host with that section (the Gtw), for the OpenIdConnect client: ClientId, Audiences,
//                         Scopes (openid profile offline_access and its scopes), TokenEndpoint.resource (removed for
//                         EntraId, which takes the API from the scopes); and the Csp entries of the old authority.
//   ClientTokens.<key>    in each host with that client token, for the ClientCredentials client <key>: ClientId,
//                         and resource, or for EntraId the <API>/.default scope and no resource.
//
// The secrets go where the manifest says (Secret.Store / Secret.Key): a Certificate secret (Decrypt:...) as-is in the
// appsettings; a Plain one (Development) in the user secrets of the host, or in the appsettings with Store AppSettings.
// A Reference or an EnvironmentVariable secret is only reported. The console never shows a secret.
//
// A file that cannot be written (read-only, no permission) is reported with the changes to copy by hand. Run with
// --help for every option.

using System.Text;
using System.Text.Encodings.Web;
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
    return new Applier(options).Run();
}
catch (Exception e) when (e is ApplyException or JsonException)
{
    Out.Error(e.Message);
    return 1;
}

#region Options

sealed class Options
{
    public string? ResultFile { get; private set; }
    public string? SolutionPath { get; private set; }
    public string? ManifestFile { get; private set; }
    public bool WhatIf { get; private set; }
    public bool Help { get; private set; }

    public const string Usage = """
        Writes a registration result into the appsettings.<Environment>.json of the hosts of an Arc4u solution.

        Usage: dotnet run Apply-RegistrationResult.cs -- --result <file> --solution-path <folder> [options]

          --result <file>               The registration result: <Solution>.<Environment>.<Provider>.registration.result.json.
          --solution-path <folder>      The solution folder: every host with an appsettings.<Environment>.json that has
                                        an Authentication section is updated.
          --manifest <file>             The manifest of the result. Default: <Solution>.<Environment>.registration.json
                                        next to the result.
          --what-if                     Show the changes, and write nothing.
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
                case "--result": o.ResultFile = Value(); break;
                case "--solution-path": o.SolutionPath = Value(); break;
                case "--manifest": o.ManifestFile = Value(); break;
                case "--what-if" or "--dry-run": o.WhatIf = true; break;
                case "-h" or "--help" or "-?": o.Help = true; break;
                default: throw new ArgumentException($"Unknown option '{arg}'.");
            }
        }
        if (o.Help) return o;
        if (o.ResultFile is null) throw new ArgumentException("--result is required.");
        if (o.SolutionPath is null) throw new ArgumentException("--solution-path is required.");
        return o;
    }
}

#endregion

#region Apply

sealed class Applier(Options o)
{
    const string EntraId = "EntraId";
    const string WellKnown = "/.well-known/openid-configuration";
    const string NoResource = "removed: Entra ID takes the API from the scopes";

    // The claims that identify a user, for the providers whose tokens need other ones than the generated sub.
    static readonly Dictionary<string, string[]> ClaimsIdentifiers = new(StringComparer.OrdinalIgnoreCase)
    {
        // Entra ID: sub is pairwise (different for each application), oid is the same user in every application.
        [EntraId] = ["http://schemas.microsoft.com/identity/claims/objectidentifier", "oid"],
    };

    string _root = "";

    public int Run()
    {
        _root = Path.GetFullPath(o.SolutionPath!);
        if (!Directory.Exists(_root)) throw new ApplyException($"No folder {_root}.");
        var resultPath = Path.GetFullPath(o.ResultFile!);
        var result = LoadResult(resultPath);
        var manifestPath = o.ManifestFile is not null
            ? Path.GetFullPath(o.ManifestFile)
            : Path.Combine(Path.GetDirectoryName(resultPath)!, RegistrationFiles.ManifestFileName(result.Solution, result.Environment));
        var manifest = LoadManifest(manifestPath);

        var errors = RegistrationResultValidator.Validate(result, manifest);
        if (errors.Count > 0) throw new ApplyException($"{resultPath} does not answer {manifestPath}:\n  {string.Join("\n  ", errors)}");

        var api = ApiOf(result);
        Out.Line($"{result.Solution} {result.Environment}, registered in {result.Provider} on {result.RegisteredAt:yyyy-MM-dd HH:mm}");
        Out.Line($"  result    {Rel(resultPath)}");
        Out.Line($"  manifest  {Rel(manifestPath)}");
        Out.Line($"  authority {result.Authority.Url}");
        Out.Line($"  metadata  {api.MetadataAddress}");
        if (o.WhatIf) Out.Line("(what if: no file is written)");

        var hosts = Host.Discover(_root, result.Environment);
        if (hosts.Count == 0) throw new ApplyException($"No appsettings.{result.Environment}.json with an Authentication section in {_root}.");
        var signInHosts = hosts.Where(h => h.IsGtw).ToList();
        foreach (var key in manifest.OpenIdConnect.Keys)
            if (!signInHosts.Any(h => UsesClient(h, key, manifest, signInHosts)))
                Out.Warn($"No host has the OpenId.Settings of OpenIdConnect.{key}: its client id is in the result only.");
        foreach (var key in manifest.ClientCredentials.Keys)
            if (!hosts.Any(h => h.ClientTokens.Contains(key)))
                Out.Warn($"No host has Authentication.ClientTokens.{key}: the client id of ClientCredentials.{key} is in the result only.");

        var failed = 0;
        var notes = new List<string>();
        foreach (var host in hosts)
            if (!Apply(host, result, manifest, api, signInHosts, notes)) failed++;

        Out.Line("");
        foreach (var note in notes.Distinct()) Out.Line(note);
        if (failed > 0)
        {
            Out.Error($"{failed} file(s) could not be written: copy their changes by hand, from the lines above or from {Rel(resultPath)}.");
            return 1;
        }
        Out.Line(o.WhatIf ? "Nothing was written." : "Done.");
        return 0;
    }

    // What the hosts need from the result, as the provider of the result names it.
    // CustomMetadata: the discovery document is not <Url>/.well-known/openid-configuration, the one the hosts derive from the Url.
    sealed record Api(string Authority, string MetadataAddress, bool CustomMetadata, string? Issuer, List<string> Audiences, string Resource, string ScopePrefix, bool EntraId);

    static Api ApiOf(RegistrationResult r)
    {
        var url = r.Authority.Url.TrimEnd('/');
        var metadata = r.Authority.MetadataAddress ?? url + WellKnown;
        var custom = !metadata.TrimEnd('/').Equals(url + WellKnown, StringComparison.OrdinalIgnoreCase);
        var entra = r.Provider.Equals(EntraId, StringComparison.OrdinalIgnoreCase);
        // Entra ID: the audience of the v2 tokens is the app id of the API; a scope is <identifier URI>/<name>.
        var resource = entra
            ? r.OAuth2.Audiences.FirstOrDefault(a => !Guid.TryParse(a, out _)) ?? $"api://{r.OAuth2.Audiences[0]}"
            : r.OAuth2.Audiences[0];
        return new Api(url, metadata, custom, r.Authority.Issuer, r.OAuth2.Audiences, resource, entra ? resource + "/" : "", entra);
    }

    bool Apply(Host host, RegistrationResult r, RegistrationManifest m, Api api, List<Host> signInHosts, List<string> notes)
    {
        var path = host.Files[r.Environment];
        var file = SettingsFile.Load(path);
        var edit = new Edits();
        var auth = file.Root["Authentication"]!.AsObject();
        var scopes = m.OAuth2.Scopes.Select(s => api.ScopePrefix + s.Name).ToList();

        // The authority. The hosts derive <Url>/.well-known/openid-configuration from the Url: MetaDataAddress is written
        // only when the file already has one (kept in step with the Url) or the discovery document is another one.
        var authority = Obj(auth, "DefaultAuthority");
        var oldAuthority = (string?)authority["Url"];
        edit.Set(authority, "Url", api.Authority, "Authentication.DefaultAuthority.Url");
        if (authority.ContainsKey("MetaDataAddress") || api.CustomMetadata)
            edit.Set(authority, "MetaDataAddress", api.MetadataAddress, "Authentication.DefaultAuthority.MetaDataAddress");
        if (api.Issuer is not null) edit.Set(authority, "Issuer", api.Issuer, "Authentication.DefaultAuthority.Issuer");
        else edit.Remove(authority, "Issuer", "Authentication.DefaultAuthority.Issuer", "removed: the issuer of the metadata is used");
        CheckAuthority(host, authority, notes);

        var oauth2 = Obj(auth, "OAuth2.Settings");
        edit.Set(oauth2, "Audiences", Array(api.Audiences), "Authentication.OAuth2.Settings.Audiences");
        if (scopes.Count > 0) edit.Set(oauth2, "Scopes", Array(scopes), "Authentication.OAuth2.Settings.Scopes");
        if (ClaimsIdentifiers.TryGetValue(r.Provider, out var claims)) edit.Set(auth, "ClaimsIdentifier", Array(claims), "Authentication.ClaimsIdentifier");

        var secrets = new List<(RegisteredSecret Secret, SecretDestination Destination, string Client)>();

        // An OpenID Connect client goes to the host with OpenId.Settings: the only one, or the one named after its key.
        foreach (var (key, client) in m.OpenIdConnect)
        {
            if (!UsesClient(host, key, m, signInHosts)) continue;
            var registered = r.OpenIdConnect[key];
            var openId = Obj(auth, "OpenId.Settings");
            edit.Set(openId, "ClientId", registered.ClientId, "Authentication.OpenId.Settings.ClientId");
            edit.Set(openId, "Audiences", Array(api.Audiences), "Authentication.OpenId.Settings.Audiences");
            edit.Set(openId, "Scopes", Array(["openid", "profile", "offline_access", .. client.Scopes.Select(s => api.ScopePrefix + s)]), "Authentication.OpenId.Settings.Scopes");
            // TokenEndpoint holds extra parameters of the token request. Entra ID v2 takes the API from the scopes:
            // a resource (the indicator Logto needs) is not sent.
            if (api.EntraId)
            {
                if (openId["TokenEndpoint"] is JsonObject tokenEndpoint)
                {
                    edit.Remove(tokenEndpoint, "resource", "Authentication.OpenId.Settings.TokenEndpoint.resource", NoResource);
                    if (tokenEndpoint.Count == 0) openId.Remove("TokenEndpoint");
                }
            }
            else edit.Set(Obj(openId, "TokenEndpoint"), "resource", api.Resource, "Authentication.OpenId.Settings.TokenEndpoint.resource");
            if (registered.Secret is { } s) secrets.Add((s, client.Secret ?? new SecretDestination { Key = "Authentication:OpenId.Settings:ClientSecret" }, $"OpenIdConnect.{key}"));
            UpdateCsp(file.Root, oldAuthority, api.Authority, edit);
        }

        // A service account goes to every host with the client token of its name.
        foreach (var (key, client) in m.ClientCredentials)
        {
            if (auth["ClientTokens"]?[key] is not JsonObject token) continue;
            var registered = r.ClientCredentials[key];
            if (api.EntraId) edit.Set(token, "Scopes", Array([$"{api.Resource}/.default"]), $"Authentication.ClientTokens.{key}.Scopes");
            var settings = Obj(token, "Settings");
            edit.Set(settings, "ClientId", registered.ClientId, $"Authentication.ClientTokens.{key}.Settings.ClientId");
            // A key of Settings other than ClientId / ClientSecret is an extra parameter of the token request: see TokenEndpoint.
            if (api.EntraId) edit.Remove(settings, "resource", $"Authentication.ClientTokens.{key}.Settings.resource", NoResource);
            else edit.Set(settings, "resource", api.Resource, $"Authentication.ClientTokens.{key}.Settings.resource");
            if (registered.Secret is { } s) secrets.Add((s, client.Secret ?? new SecretDestination { Key = $"Authentication:ClientTokens:{key}:Settings:ClientSecret" }, $"ClientCredentials.{key}"));
        }

        var userSecrets = new List<(string Key, string Value)>();
        foreach (var (secret, destination, clientName) in secrets)
        {
            if (secret.Protection == SecretProtection.Certificate)
                edit.SetPath(file.Root, destination.Key!, secret.Value, secret: true);
            else if (secret.Protection == SecretProtection.Plain && destination.Store == SecretStore.AppSettings)
                edit.SetPath(file.Root, destination.Key!, secret.Value, secret: true);
            else if (secret.Protection == SecretProtection.Plain && destination.Store == SecretStore.UserSecrets)
                userSecrets.Add((destination.Key!, secret.Value));
            else if (secret.Protection == SecretProtection.Reference)
                notes.Add($"{host.Name}: the {clientName} secret is in the vault ({secret.Value}): give it to the host as {destination.Key}.");
            else if (destination.Store == SecretStore.EnvironmentVariable)
                notes.Add($"{host.Name}: set the environment variable {destination.Key!.Replace(":", "__", StringComparison.Ordinal)} to the {clientName} secret of the result.");
            else
                notes.Add($"{host.Name}: the {clientName} secret ({secret.Protection}) is in the result file only (Store {destination.Store}).");
        }

        var rel = Rel(path);
        var ok = true;
        Out.Line("");
        if (edit.Changes.Count == 0) Out.Line($"  {rel}: up to date");
        else
        {
            Out.Line($"  {rel}");
            foreach (var c in edit.Changes) Out.Line($"    {c}");
            if (edit.ReplacedTokens) notes.Add($"{host.Name}: pipeline tokens $(...) of {rel} were replaced by values; restore them if a deployment pipeline sets them.");
            if (!o.WhatIf)
            {
                if (CanWrite(path, out var reason))
                {
                    if (file.HadComments) Out.Warn($"{rel} had comments; they were removed when the file was written.");
                    file.Save();
                }
                else
                {
                    Out.Warn($"Cannot write {rel} ({reason}).");
                    ok = false;
                }
            }
        }
        foreach (var (key, value) in userSecrets) ok &= SetUserSecret(host, key, value);
        return ok;
    }

    // An authority the hosts cannot use is reported, not written silently.
    static void CheckAuthority(Host host, JsonObject authority, List<string> notes)
    {
        var url = (string?)authority["Url"];
        var metadata = (string?)authority["MetaDataAddress"];
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps && !u.IsLoopback)
            notes.Add($"{host.Name}: DefaultAuthority.Url '{url}' is not an https address.");
        if (metadata is null) return;
        if (!Uri.TryCreate(metadata, UriKind.Absolute, out var md) || md.Scheme != Uri.UriSchemeHttps && !md.IsLoopback)
            notes.Add($"{host.Name}: DefaultAuthority.MetaDataAddress '{metadata}' is not an https address: JwtBearer refuses it.");
        else if (!md.AbsolutePath.EndsWith(WellKnown, StringComparison.OrdinalIgnoreCase))
            notes.Add($"{host.Name}: DefaultAuthority.MetaDataAddress '{metadata}' is not a {WellKnown} document: check that it is the discovery document of the IDP.");
    }

    static bool UsesClient(Host host, string key, RegistrationManifest m, List<Host> signInHosts) =>
        host.IsGtw && (m.OpenIdConnect.Count == 1 && signInHosts.Count == 1 || host.Name.Contains(key, StringComparison.OrdinalIgnoreCase));

    bool SetUserSecret(Host host, string key, string value)
    {
        var id = host.UserSecretsId(_root);
        if (id is null)
        {
            Out.Line($"    user secret {key} of {host.Name}: the project has no UserSecretsId. Run \"dotnet user-secrets init\" in it, " +
                $"then \"dotnet user-secrets set {key} <secret of the result>\", or run this again.");
            return true;
        }
        var path = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "UserSecrets", id, "secrets.json")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".microsoft", "usersecrets", id, "secrets.json");
        var json = File.Exists(path) ? SettingsFile.Load(path).Root : [];
        if ((string?)json[key] == value)
        {
            Out.Line($"    user secret {key} of {host.Name}: up to date");
            return true;
        }
        Out.Line($"    user secret {key} of {host.Name}: {(json[key] is null ? "(none)" : "***")} -> {Edits.Mask(value)}");
        if (o.WhatIf) return true;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            json[key] = value;
            File.WriteAllText(path, json.ToJsonString(SettingsFile.WriteOptions("\n")) + "\n", new UTF8Encoding(false));
            return true;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            Out.Warn($"Cannot write the user secrets of {host.Name} ({e.Message}): run \"dotnet user-secrets set {key} <secret of the result>\" in it.");
            return false;
        }
    }

    // The browser of the Gtw talks to the identity provider: point the Csp entries of the old one to the new one.
    static void UpdateCsp(JsonObject root, string? oldAuthority, string newAuthority, Edits edit)
    {
        if (root["Csp"] is not JsonObject csp ||
            !Uri.TryCreate(oldAuthority, UriKind.Absolute, out var old) ||
            !Uri.TryCreate(newAuthority, UriKind.Absolute, out var @new) ||
            old.Host.Equals(@new.Host, StringComparison.OrdinalIgnoreCase)) return;
        var oldOrigin = old.GetLeftPart(UriPartial.Authority);
        var newOrigin = @new.GetLeftPart(UriPartial.Authority);
        foreach (var (key, value) in csp.ToList())
        {
            if (value is not JsonValue v || !v.TryGetValue<string>(out var text)) continue;
            var items = text.Split(',', StringSplitOptions.TrimEntries)
                .Select(i => i.StartsWith(oldOrigin, StringComparison.OrdinalIgnoreCase) ? newOrigin : i)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            edit.Set(csp, key, string.Join(',', items), $"Csp.{key}");
        }
    }

    static bool CanWrite(string path, out string reason)
    {
        reason = "";
        try
        {
            if (new FileInfo(path).IsReadOnly)
            {
                reason = "read-only";
                return false;
            }
            using var _ = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            return true;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            reason = e.Message;
            return false;
        }
    }

    static RegistrationResult LoadResult(string path)
    {
        if (!File.Exists(path)) throw new ApplyException($"No file {path}.");
        try
        {
            return RegistrationJson.ReadResult(File.ReadAllText(path));
        }
        catch (JsonException e)
        {
            throw new ApplyException($"{path} is not a registration result: {e.Message}");
        }
    }

    static RegistrationManifest LoadManifest(string path)
    {
        if (!File.Exists(path)) throw new ApplyException($"No manifest {path}: pass it with --manifest.");
        RegistrationManifest manifest;
        try
        {
            manifest = RegistrationJson.ReadManifest(File.ReadAllText(path));
        }
        catch (JsonException e)
        {
            throw new ApplyException($"{path} is not a registration manifest: {e.Message}");
        }
        var errors = RegistrationManifestValidator.Validate(manifest);
        if (errors.Count > 0) throw new ApplyException($"{path} is not valid:\n  {string.Join("\n  ", errors)}");
        return manifest;
    }

    static JsonObject Obj(JsonObject parent, string key)
    {
        if (parent[key] is JsonObject child) return child;
        child = [];
        parent[key] = child;
        return child;
    }

    static JsonArray Array(IEnumerable<string> items) => new([.. items.Select(i => (JsonNode)JsonValue.Create(i))]);

    string Rel(string path) => Path.GetRelativePath(_root, path);
}

sealed class ApplyException(string message) : Exception(message);

#endregion

#region Hosts and settings files

sealed partial class Host
{
    public required string Name { get; init; }
    public required string ProjectDir { get; init; }
    public Dictionary<string, string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool IsGtw { get; set; }
    public HashSet<string> ClientTokens { get; } = new(StringComparer.Ordinal);

    [GeneratedRegex(@"<UserSecretsId>\s*(?<id>[^<\s]+)\s*</UserSecretsId>", RegexOptions.IgnoreCase)]
    private static partial Regex UserSecretsIdElement();

    static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", "node_modules", ".git", ".vs", ".idea" };

    // The hosts of the environment: the folders with an appsettings.<Environment>.json that has an Authentication section.
    public static List<Host> Discover(string root, string environment)
    {
        var hosts = new List<Host>();
        foreach (var path in Enumerate(root, $"appsettings.{environment}.json"))
        {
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
            var projectDir = Path.GetFileName(dir).Equals("Configs", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(dir)! : dir;
            var host = new Host { Name = Path.GetFileName(projectDir), ProjectDir = projectDir, IsGtw = auth["OpenId.Settings"] is JsonObject };
            host.Files[environment] = path;
            if (auth["ClientTokens"] is JsonObject tokens) host.ClientTokens.UnionWith(tokens.Select(t => t.Key));
            hosts.Add(host);
        }
        return [.. hosts.OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase)];
    }

    // The UserSecretsId of the project, or of a Directory.Build.props above it.
    public string? UserSecretsId(string root)
    {
        foreach (var csproj in Directory.GetFiles(ProjectDir, "*.csproj"))
            if (UserSecretsIdElement().Match(File.ReadAllText(csproj)) is { Success: true } m) return m.Groups["id"].Value;
        for (var dir = ProjectDir; dir is not null && dir.StartsWith(root, StringComparison.Ordinal); dir = Path.GetDirectoryName(dir))
        {
            var props = Path.Combine(dir, "Directory.Build.props");
            if (File.Exists(props) && UserSecretsIdElement().Match(File.ReadAllText(props)) is { Success: true } m) return m.Groups["id"].Value;
        }
        return null;
    }

    static IEnumerable<string> Enumerate(string dir, string name)
    {
        foreach (var file in Directory.EnumerateFiles(dir, name)) yield return file;
        foreach (var sub in Directory.EnumerateDirectories(dir))
            if (!SkipDirs.Contains(Path.GetFileName(sub)))
                foreach (var file in Enumerate(sub, name)) yield return file;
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
    public bool ReplacedTokens { get; private set; }

    public void Set(JsonObject parent, string key, JsonNode value, string path, bool secret = false)
    {
        var old = parent[key];
        if (JsonNode.DeepEquals(old, value)) return;
        if (old?.ToJsonString().Contains("$(", StringComparison.Ordinal) == true) ReplacedTokens = true;
        Changes.Add($"{path}: {(secret ? old is null ? "(none)" : "***" : Show(old))} -> {(secret ? Mask((string?)value ?? "") : Show(value))}");
        parent[key] = value;
    }

    public void Remove(JsonObject parent, string key, string path, string why)
    {
        if (!parent.ContainsKey(key)) return;
        Changes.Add($"{path}: {Show(parent[key])} -> ({why})");
        parent.Remove(key);
    }

    // Sets a configuration key with ':' separators (Authentication:OpenId.Settings:ClientSecret).
    public void SetPath(JsonObject root, string key, string value, bool secret)
    {
        var parts = key.Split(':');
        var parent = root;
        foreach (var part in parts[..^1])
        {
            if (parent[part] is not JsonObject child) parent[part] = child = [];
            parent = child;
        }
        Set(parent, parts[^1], value, key.Replace(':', '.'), secret);
    }

    // Never the whole secret on the console: its first characters only.
    public static string Mask(string value) =>
        value.StartsWith("Decrypt:", StringComparison.Ordinal) ? value[..Math.Min(value.Length, 14)] + "..."
        : value[..Math.Min(4, value.Length / 4)] + new string('*', 8) + $" ({value.Length} characters)";

    static string Show(JsonNode? node)
    {
        if (node is null) return "(none)";
        var options = SettingsFile.WriteOptions("\n");
        options.WriteIndented = false;
        var text = node.ToJsonString(options);
        return text.Length > 120 ? text[..117] + "..." : text;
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
