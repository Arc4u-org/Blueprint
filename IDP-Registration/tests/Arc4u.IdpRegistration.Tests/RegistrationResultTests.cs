// Copyright (c) 2026 Gilles Flisch.
// Licensed under the MIT License. See LICENSE in the IDP-Registration folder.

using System.Text.Json.Nodes;
using Arc4u.IdpRegistration;

namespace Arc4u.IdpRegistration.Tests;

public class RegistrationResultTests
{
    private const string Thumbprint = "0123456789ABCDEF0123456789ABCDEF01234567";

    private static RegistrationResult Result(string environment = "Production") => new()
    {
        Solution = "MySol",
        Environment = environment,
        Provider = "Keycloak",
        RegisteredAt = new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero),
        Authority = new RegisteredAuthority { Url = "https://sso.example.com/realms/mysol" },
        OAuth2 = new RegisteredApi { Audiences = ["http://mysol/api"] },
        OpenIdConnect =
        {
            ["gtw"] = new RegisteredClient
            {
                ClientId = "mysol-gtw",
                Secret = new RegisteredSecret
                {
                    Protection = SecretProtection.Certificate,
                    Value = "Decrypt:MIIB...",
                    CertificateThumbprint = Thumbprint,
                    CreatedAt = new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero),
                    ExpiresAt = new DateTimeOffset(2027, 12, 17, 9, 0, 0, TimeSpan.Zero),
                },
            },
        },
        ClientCredentials =
        {
            ["Service"] = new RegisteredClient
            {
                ClientId = "mysol-service",
                Secret = new RegisteredSecret
                {
                    Protection = SecretProtection.Reference,
                    Value = "https://mysol-prod.vault.azure.net/secrets/service-client-secret",
                },
            },
        },
    };

    private static RegistrationManifest Manifest(string environment = "Production") => new()
    {
        Solution = "MySol",
        Environment = environment,
        OAuth2 = new OAuth2Api { Audiences = ["http://mysol/api"], Scopes = [new() { Name = "access" }], Roles = [new() { Name = "service" }] },
        OpenIdConnect = { ["gtw"] = new OpenIdConnectClient { DisplayName = "Gtw", RedirectUris = ["https://gtw/signin-oidc"], Scopes = ["access"] } },
        ClientCredentials = { ["Service"] = new ClientCredentialsClient { DisplayName = "Service", Roles = ["service"] } },
    };

    [Fact]
    public void ProtectedSecrets_AreValid_AndRoundTrip()
    {
        var result = Result();

        Assert.Empty(RegistrationResultValidator.Validate(result, Manifest()));

        var json = JsonNode.Parse(RegistrationJson.WriteResult(result))!;
        Assert.Equal("Certificate", json["OpenIdConnect"]!["gtw"]!["Secret"]!["Protection"]!.GetValue<string>());
        Assert.Equal("Reference", json["ClientCredentials"]!["Service"]!["Secret"]!["Protection"]!.GetValue<string>());

        var read = RegistrationJson.ReadResult(json.ToJsonString());
        Assert.Equal(Thumbprint, read.OpenIdConnect["gtw"].Secret!.CertificateThumbprint);
        Assert.Equal(SecretProtection.Reference, read.ClientCredentials["Service"].Secret!.Protection);
    }

    [Fact]
    public void PlainSecret_IsAllowedInDevelopmentOnly()
    {
        var development = Result("Development");
        development.ClientCredentials["Service"].Secret = new RegisteredSecret { Protection = SecretProtection.Plain, Value = "s3cret" };
        Assert.Empty(RegistrationResultValidator.Validate(development));

        var production = Result();
        production.ClientCredentials["Service"].Secret = new RegisteredSecret { Protection = SecretProtection.Plain, Value = "s3cret" };
        Assert.Contains(RegistrationResultValidator.Validate(production),
            e => e.StartsWith("ClientCredentials.Service.Secret.Protection: a Plain secret is only allowed in Development", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(SecretProtection.Certificate, "MIIB...", null, "a Certificate secret is the 'Decrypt:...' value")]
    [InlineData(SecretProtection.Certificate, "Decrypt:", null, "a Certificate secret is the 'Decrypt:...' value")]
    [InlineData(SecretProtection.Certificate, "Decrypt:MIIB", "ABC", "must be a SHA-1 (40) or SHA-256 (64)")]
    [InlineData(SecretProtection.Reference, "service-client-secret", null, "a Reference secret is the absolute URI")]
    [InlineData(SecretProtection.Reference, "/secrets/service", null, "a Reference secret is the absolute URI")]
    [InlineData(SecretProtection.Reference, "https://vault/secrets/s", Thumbprint, "CertificateThumbprint: only for a Certificate secret")]
    [InlineData(SecretProtection.Certificate, "", null, "Secret.Value: is required")]
    public void InvalidSecret_IsReported(SecretProtection protection, string value, string? thumbprint, string expected)
    {
        var result = Result();
        result.ClientCredentials["Service"].Secret = new RegisteredSecret { Protection = protection, Value = value, CertificateThumbprint = thumbprint };

        Assert.Contains(RegistrationResultValidator.Validate(result), e => e.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void ExpiryBeforeCreation_IsReported()
    {
        var result = Result();
        var secret = result.OpenIdConnect["gtw"].Secret!;
        secret.ExpiresAt = secret.CreatedAt!.Value.AddDays(-1);

        Assert.Contains(RegistrationResultValidator.Validate(result), e => e == "OpenIdConnect.gtw.Secret.ExpiresAt: must be after CreatedAt.");
    }

    [Fact]
    public void Result_MustAnswerTheManifest()
    {
        var result = Result();
        result.ClientCredentials.Remove("Service");
        var manifest = Manifest();
        manifest.OpenIdConnect["mobile"] = new OpenIdConnectClient { Kind = OpenIdConnectKind.Native, DisplayName = "Mobile", RedirectUris = ["mysol://cb"] };
        result.OpenIdConnect["mobile"] = new RegisteredClient
        {
            ClientId = "mysol-mobile",
            Secret = new RegisteredSecret { Protection = SecretProtection.Reference, Value = "https://vault/secrets/mobile" },
        };

        var errors = RegistrationResultValidator.Validate(result, manifest);

        Assert.Contains("ClientCredentials.Service: the manifest service account is missing from the result.", errors);
        Assert.Contains("OpenIdConnect.mobile.Secret: a Native application is a public client and has no secret.", errors);
        Assert.Contains(RegistrationResultValidator.Validate(result, Manifest("Staging")), e => e.StartsWith("Environment:", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("http://sso.example.com", "Authority.Url")]
    [InlineData("", "Authority.Url")]
    public void Authority_MustBeHttps(string authority, string expected)
    {
        var result = Result();
        result.Authority.Url = authority;

        Assert.Contains(RegistrationResultValidator.Validate(result), e => e.StartsWith(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void ResultFileName_HasTheProvider()
    {
        Assert.Equal("MySol.Development.EntraId.registration.result.json", RegistrationFiles.ResultFileName("MySol", "Development", "EntraId"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Entra Id")]
    [InlineData("Entra.Id")]
    [InlineData("-EntraId")]
    public void ResultFileName_RefusesAnInvalidProvider(string provider)
    {
        Assert.Throws<ArgumentException>(() => RegistrationFiles.ResultFileName("MySol", "Development", provider));
    }

    [Fact]
    public void InvalidProvider_IsReported()
    {
        var result = Result();
        result.Provider = "Entra.Id";

        Assert.Contains(RegistrationResultValidator.Validate(result), e => e.StartsWith("Provider:", StringComparison.Ordinal));
    }

    [Fact]
    public void FindResultFiles_FindsEveryProvider()
    {
        var folder = Directory.CreateTempSubdirectory("idp-registration-").FullName;
        try
        {
            foreach (var name in new[]
            {
                "MySol.Development.EntraId.registration.result.json",
                "MySol.Development.Keycloak.registration.result.json",
                "MySol.Development.registration.json",          // the manifest
                "MySol.Staging.EntraId.registration.result.json", // another environment
                "MySol.Development.Bad.Name.registration.result.json",
            })
            {
                File.WriteAllText(Path.Combine(folder, name), "{}");
            }

            var files = RegistrationFiles.FindResultFiles(folder, "MySol", "Development");

            Assert.Equal(["EntraId", "Keycloak"], files.Keys.Order(StringComparer.Ordinal));
            Assert.Equal(Path.Combine(folder, "MySol.Development.EntraId.registration.result.json"), files["entraid"]);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void FindResultFiles_MissingFolder_IsEmpty()
    {
        Assert.Empty(RegistrationFiles.FindResultFiles(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()), "MySol", "Development"));
    }

    [Fact]
    public void Schema_ProtectionMatchesModel()
    {
        var root = JsonNode.Parse(RegistrationSchemas.ResultV1)!;
        var values = root["$defs"]!["RegisteredSecret"]!["properties"]!["Protection"]!["enum"]!.AsArray().Select(v => v!.GetValue<string>());

        Assert.Equal(Enum.GetNames<SecretProtection>(), values);
    }
}
