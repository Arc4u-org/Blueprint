// Copyright (c) 2026 Gilles Flisch.
// Licensed under the MIT License. See LICENSE in the IDP-Registration folder.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Arc4u.IdpRegistration;

/// <summary>
/// What a solution needs from its identity provider (IDP) in one environment, described without any IDP term.
/// <para>
/// The CLI writes and grows it (<c>OAuth2/&lt;Solution&gt;.&lt;Environment&gt;.registration.json</c>). The CLI does not
/// register anything: a registration tool chosen by the company (an example single C# file, a script, a pipeline)
/// reads it and creates or updates the matching IDP objects. The identifiers the IDP assigns (client ids,
/// audiences) are never in it: they are the output of the registration,
/// in a <see cref="RegistrationResult"/>, which also carries the client secrets. The manifest never contains a secret.
/// </para>
/// </summary>
public sealed class RegistrationManifest
{
    /// <summary>The schema version this model reads and writes.</summary>
    public const int CurrentVersion = 1;

    /// <summary>Optional reference to the JSON Schema, for editor support. Ignored by the tools.</summary>
    [JsonPropertyName("$schema")]
    public string? Schema { get; set; }

    /// <summary>The schema version of the file. Must be <see cref="CurrentVersion"/>.</summary>
    public int Version { get; set; } = CurrentVersion;

    /// <summary>The solution name, as in the generated solution (<c>&lt;Solution&gt;.slnx</c>).</summary>
    public string Solution { get; set; } = string.Empty;

    /// <summary>The environment this file describes, as named in the company configuration (e.g. <c>Development</c>).</summary>
    public string Environment { get; set; } = string.Empty;

    /// <summary>The solution API: the one resource the gateway and every service accept bearer tokens for.</summary>
    public OAuth2Api OAuth2 { get; set; } = new();

    /// <summary>The applications a user signs in to, by stable key (e.g. <c>gtw</c>).</summary>
    public Dictionary<string, OpenIdConnectClient> OpenIdConnect { get; set; } = [];

    /// <summary>The service accounts, by client token name as in the company configuration (e.g. <c>Service</c>).</summary>
    public Dictionary<string, ClientCredentialsClient> ClientCredentials { get; set; } = [];

    /// <summary>
    /// IDP-specific settings, by STS name as in the company configuration (e.g. <c>Keycloak</c>), for the
    /// registration tool of that IDP; the others ignore it.
    /// </summary>
    public Dictionary<string, JsonElement> Extensions { get; set; } = [];
}

/// <summary>The solution API (OAuth2 resource server).</summary>
public sealed class OAuth2Api
{
    /// <summary>
    /// The audiences a token must carry to be accepted, e.g. <c>http://mysol/api</c>. The first one is the
    /// identifier asked for when the API is created; an IDP that assigns its own identifier returns it in
    /// <see cref="RegistrationResult.OAuth2"/>.
    /// </summary>
    public List<string> Audiences { get; set; } = [];

    /// <summary>Delegated permissions: what an application a user signed in to may ask for on behalf of the user.</summary>
    public List<ApiPermissionDefinition> Scopes { get; set; } = [];

    /// <summary>Application permissions: what a service account may be granted.</summary>
    public List<ApiPermissionDefinition> Roles { get; set; } = [];
}

/// <summary>A scope or a role exposed by the solution API.</summary>
public sealed class ApiPermissionDefinition
{
    /// <summary>The value written in the token (<c>scp</c> / <c>scope</c> or <c>roles</c> claim), e.g. <c>access</c>.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>A human-readable description, shown on IDP consent screens.</summary>
    public string? Description { get; set; }
}

/// <summary>The kind of application a user signs in to with OpenID Connect.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<OpenIdConnectKind>))]
public enum OpenIdConnectKind
{
    /// <summary>A server-side web application (confidential client with a secret), e.g. the gateway or Blazor Server.</summary>
    Web = 0,

    /// <summary>A browser application (public client, PKCE, no secret), e.g. Blazor WebAssembly.</summary>
    Spa = 1,

    /// <summary>A desktop or mobile application (public client, PKCE, no secret), e.g. MAUI or Avalonia.</summary>
    Native = 2,
}

/// <summary>An application a user signs in to with OpenID Connect.</summary>
public sealed class OpenIdConnectClient
{
    /// <summary>The kind of application. Omitted when <see cref="OpenIdConnectKind.Web"/>, the default.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public OpenIdConnectKind Kind { get; set; } = OpenIdConnectKind.Web;

    /// <summary>The name shown in the IDP and on its sign-in and consent pages.</summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>Where the IDP may send the user back after sign-in.</summary>
    public List<string> RedirectUris { get; set; } = [];

    /// <summary>Where the IDP may send the user back after sign-out.</summary>
    public List<string> PostLogoutRedirectUris { get; set; } = [];

    /// <summary>The scopes of <see cref="RegistrationManifest.OAuth2"/> the application asks for.</summary>
    public List<string> Scopes { get; set; } = [];

    /// <summary>
    /// Where the secret the IDP returns goes in the hosts. Only for <see cref="OpenIdConnectKind.Web"/>:
    /// a public client has no secret.
    /// </summary>
    public SecretDestination? Secret { get; set; }
}

/// <summary>A service account: code that runs outside any user request and authenticates as itself (client credentials).</summary>
public sealed class ClientCredentialsClient
{
    /// <summary>The name shown in the IDP.</summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>The roles of <see cref="RegistrationManifest.OAuth2"/> granted to the service account.</summary>
    public List<string> Roles { get; set; } = [];

    /// <summary>Where the secret the IDP returns goes in the hosts.</summary>
    public SecretDestination? Secret { get; set; }
}

/// <summary>How a secret is installed in the hosts.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SecretStore>))]
public enum SecretStore
{
    /// <summary><c>dotnet user-secrets</c> of the host, under <see cref="SecretDestination.Key"/>.</summary>
    UserSecrets = 0,

    /// <summary>The <c>appsettings.&lt;Environment&gt;.json</c> of the host, at <see cref="SecretDestination.Key"/>.</summary>
    AppSettings = 1,

    /// <summary>
    /// Printed as an environment variable assignment, the name being <see cref="SecretDestination.Key"/> with
    /// <c>:</c> replaced by <c>__</c>.
    /// </summary>
    EnvironmentVariable = 2,

    /// <summary>Shown once on the console and stored nowhere. <see cref="SecretDestination.Key"/> is not used.</summary>
    Display = 3,
}

/// <summary>Where a secret the IDP returns goes in the hosts, and how it is installed there.</summary>
public sealed class SecretDestination
{
    /// <summary>The store.</summary>
    public SecretStore Store { get; set; } = SecretStore.UserSecrets;

    /// <summary>The configuration key, with <c>:</c> separators, e.g. <c>Authentication:OpenId.Settings:ClientSecret</c>.</summary>
    public string? Key { get; set; }
}
