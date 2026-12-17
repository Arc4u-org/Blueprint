// Copyright (c) 2026 Gilles Flisch.
// Licensed under the MIT License. See LICENSE in the IDP-Registration folder.

using System.Text.Json.Serialization;

namespace Arc4u.IdpRegistration;

/// <summary>
/// What a registration created in the IDP for one <see cref="RegistrationManifest"/>: the identifiers the IDP
/// assigned and the client secrets, which the CLI writes into the appsettings of the hosts. Written next to the
/// manifest (<c>OAuth2/&lt;Solution&gt;.&lt;Environment&gt;.&lt;Provider&gt;.registration.result.json</c>).
/// <para>
/// The registration of an environment can be done by another team than the one that develops the solution (an
/// infrastructure team for Staging and Production): the result is what it gives back. Because it can carry the
/// secrets, it is kept in a secure, backed-up place. Outside Development a secret is never in clear: it is either
/// encrypted for the hosts of the environment or a reference to a vault (<see cref="RegisteredSecret"/>).
/// </para>
/// <para>
/// The keys of <see cref="OpenIdConnect"/> and <see cref="ClientCredentials"/> are the keys of the manifest.
/// </para>
/// </summary>
public sealed class RegistrationResult
{
    /// <summary>The schema version this model reads and writes.</summary>
    public const int CurrentVersion = 1;

    /// <summary>Optional reference to the JSON Schema, for editor support. Ignored by the tools.</summary>
    [JsonPropertyName("$schema")]
    public string? Schema { get; set; }

    /// <summary>The schema version of the file. Must be <see cref="CurrentVersion"/>.</summary>
    public int Version { get; set; } = CurrentVersion;

    /// <summary>The solution of the manifest.</summary>
    public string Solution { get; set; } = string.Empty;

    /// <summary>The environment of the manifest.</summary>
    public string Environment { get; set; } = string.Empty;

    /// <summary>The IDP the registration was done in, as the STS name of the company configuration (e.g. <c>Keycloak</c>).</summary>
    public string Provider { get; set; } = string.Empty;

    /// <summary>When the manifest was applied.</summary>
    public DateTimeOffset RegisteredAt { get; set; }

    /// <summary>The authority tokens are issued by.</summary>
    public RegisteredAuthority Authority { get; set; } = new();

    /// <summary>The solution API as the IDP knows it.</summary>
    public RegisteredApi OAuth2 { get; set; } = new();

    /// <summary>The applications a user signs in to, by manifest key.</summary>
    public Dictionary<string, RegisteredClient> OpenIdConnect { get; set; } = [];

    /// <summary>The service accounts, by manifest key (client token name).</summary>
    public Dictionary<string, RegisteredClient> ClientCredentials { get; set; } = [];
}

/// <summary>The authority of the IDP.</summary>
public sealed class RegisteredAuthority
{
    /// <summary>The authority URL, e.g. <c>https://login.microsoftonline.com/&lt;tenant&gt;/v2.0</c> or <c>https://sso.example.com/realms/mysol</c>.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>The OpenID Connect discovery document, when it is not <c>&lt;Url&gt;/.well-known/openid-configuration</c>.</summary>
    public string? MetadataAddress { get; set; }

    /// <summary>The <c>iss</c> claim of the tokens, when it differs from <see cref="Url"/>.</summary>
    public string? Issuer { get; set; }
}

/// <summary>The solution API in the IDP.</summary>
public sealed class RegisteredApi
{
    /// <summary>The audiences the IDP writes in the tokens for the API; the hosts accept these.</summary>
    public List<string> Audiences { get; set; } = [];

    /// <summary>The IDP's own id of the API object (e.g. the Entra application id), when it has one.</summary>
    public string? ObjectId { get; set; }
}

/// <summary>A client created in the IDP.</summary>
public sealed class RegisteredClient
{
    /// <summary>The client id the application sends to the IDP.</summary>
    public string ClientId { get; set; } = string.Empty;

    /// <summary>The IDP's own id of the client object, when it differs from <see cref="ClientId"/>.</summary>
    public string? ObjectId { get; set; }

    /// <summary>
    /// The client secret of a confidential client (a <c>Web</c> application or a service account). Null for a public
    /// client, or when the secret is handed over another way.
    /// </summary>
    public RegisteredSecret? Secret { get; set; }
}

/// <summary>How a <see cref="RegisteredSecret.Value"/> is protected.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SecretProtection>))]
public enum SecretProtection
{
    /// <summary>The secret itself. Only allowed in the Development environment.</summary>
    Plain = 0,

    /// <summary>
    /// Encrypted for the hosts of the environment, as the Arc4u configuration decryptor reads it: the value is the
    /// <c>Decrypt:...</c> string written as-is in <c>appsettings.&lt;Environment&gt;.json</c>, decrypted at start-up with
    /// the private key of the environment's <c>EncryptionCertificate</c>. Whoever holds the file cannot read it.
    /// </summary>
    Certificate = 1,

    /// <summary>
    /// Not in the file: the value is the URI of the secret in a vault (Azure Key Vault, HashiCorp Vault, AWS Secrets
    /// Manager, ...), e.g. <c>https://mysol-prod.vault.azure.net/secrets/gtw-client-secret</c>.
    /// </summary>
    Reference = 2,
}

/// <summary>A client secret as handed over by whoever performed the registration.</summary>
public sealed class RegisteredSecret
{
    /// <summary>How <see cref="Value"/> is protected.</summary>
    public SecretProtection Protection { get; set; } = SecretProtection.Certificate;

    /// <summary>The secret, its <c>Decrypt:...</c> form or the vault URI, depending on <see cref="Protection"/>.</summary>
    public string Value { get; set; } = string.Empty;

    /// <summary>
    /// With <see cref="SecretProtection.Certificate"/>: the thumbprint of the certificate the value is encrypted for,
    /// so the CLI can check it matches the <c>EncryptionCertificate</c> of the environment.
    /// </summary>
    public string? CertificateThumbprint { get; set; }

    /// <summary>When the IDP created the secret.</summary>
    public DateTimeOffset? CreatedAt { get; set; }

    /// <summary>When the IDP lets the secret expire; null when it does not. The secret must be rotated before.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }
}
