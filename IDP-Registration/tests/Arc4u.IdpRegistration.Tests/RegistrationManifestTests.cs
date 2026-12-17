// Copyright (c) 2026 Gilles Flisch.
// Licensed under the MIT License. See LICENSE in the IDP-Registration folder.

using System.Text.Json.Nodes;
using Arc4u.IdpRegistration;

namespace Arc4u.IdpRegistration.Tests;

public class RegistrationManifestTests
{
    /// <summary>The example of the IDP-Registration README.</summary>
    private const string Sample = """
        {
          "Version": 1,
          "Solution": "MySol",
          "Environment": "Development",
          "OAuth2": {
            "Audiences": [ "http://mysol/api" ],
            "Scopes": [ { "Name": "access", "Description": "Access MySol" } ],
            "Roles":  [ { "Name": "service", "Description": "Service account" } ]
          },
          "OpenIdConnect": {
            "gtw": {
              "DisplayName": "MySol Gateway",
              "RedirectUris": [ "https://localhost:7001/signin-oidc" ],
              "PostLogoutRedirectUris": [ "https://localhost:7001/" ],
              "Scopes": [ "access" ],
              "Secret": { "Store": "UserSecrets", "Key": "Authentication:OpenId.Settings:ClientSecret" }
            }
          },
          "ClientCredentials": {
            "Service": {
              "DisplayName": "MySol Core service account",
              "Roles": [ "service" ],
              "Secret": { "Store": "UserSecrets", "Key": "Authentication:ClientTokens:Service:ClientSecret" }
            }
          },
          "Extensions": { "Keycloak": { "Realm": "mysol" } }
        }
        """;

    [Fact]
    public void Sample_IsReadAndValid()
    {
        var manifest = RegistrationJson.ReadManifest(Sample);

        Assert.Empty(RegistrationManifestValidator.Validate(manifest));
        Assert.Equal(OpenIdConnectKind.Web, manifest.OpenIdConnect["gtw"].Kind);
        Assert.Equal("mysol", manifest.Extensions["Keycloak"].GetProperty("Realm").GetString());
    }

    [Fact]
    public void Write_UsesPascalCase_AndOmitsTheDefaultKind()
    {
        var manifest = RegistrationJson.ReadManifest(Sample);
        manifest.OpenIdConnect["mobile"] = new OpenIdConnectClient
        {
            Kind = OpenIdConnectKind.Native,
            DisplayName = "MySol Mobile",
            RedirectUris = ["mysol://callback"],
            Scopes = ["access"],
        };

        var json = JsonNode.Parse(RegistrationJson.WriteManifest(manifest))!;

        Assert.NotNull(json["OAuth2"]!["Audiences"]);
        Assert.Null(json["OpenIdConnect"]!["gtw"]!["Kind"]);
        Assert.Equal("Native", json["OpenIdConnect"]!["mobile"]!["Kind"]!.GetValue<string>());
        Assert.Null(json["OpenIdConnect"]!["mobile"]!["Secret"]);
        Assert.Null(json["$schema"]);
    }

    [Fact]
    public void Read_IgnoresPropertyCase_CommentsAndTrailingCommas()
    {
        const string json = """
            {
              // hand-edited
              "version": 1, "solution": "MySol", "environment": "Test",
              "oAuth2": { "audiences": [ "http://mysol/api" ], "scopes": [ { "name": "access" } ], },
              "openIdConnect": { "gtw": { "displayName": "Gtw", "redirectUris": [ "https://gtw.test/signin-oidc" ], "scopes": [ "access" ] } }
            }
            """;

        var manifest = RegistrationJson.ReadManifest(json);

        Assert.Equal("Test", manifest.Environment);
        Assert.Empty(RegistrationManifestValidator.Validate(manifest));
    }

    [Fact]
    public void Result_RoundTrips()
    {
        var result = new RegistrationResult
        {
            Solution = "MySol",
            Environment = "Development",
            Provider = "Keycloak",
            RegisteredAt = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero),
            Authority = new RegisteredAuthority { Url = "https://sso.example.com/realms/mysol" },
            OAuth2 = new RegisteredApi { Audiences = ["http://mysol/api"] },
            OpenIdConnect = { ["gtw"] = new RegisteredClient { ClientId = "mysol-gtw", ObjectId = "0b1c" } },
            ClientCredentials = { ["Service"] = new RegisteredClient { ClientId = "mysol-service" } },
        };

        var read = RegistrationJson.ReadResult(RegistrationJson.WriteResult(result));

        Assert.Equal("mysol-gtw", read.OpenIdConnect["gtw"].ClientId);
        Assert.Equal("mysol-service", read.ClientCredentials["Service"].ClientId);
        Assert.Equal(result.RegisteredAt, read.RegisteredAt);
    }

    [Theory]
    [InlineData("""{ "Version": 2 }""", "Version: 2 is not supported")]
    [InlineData("""{ "OAuth2": { "Audiences": [] } }""", "OAuth2.Audiences: at least one audience")]
    [InlineData("""{ "OAuth2": { "Audiences": [ "http://mysol/api" ], "Scopes": [ { "Name": "a" }, { "Name": "a" } ] } }""", "OAuth2.Scopes: the value 'a' appears more than once")]
    [InlineData("""{ "OAuth2": { "Audiences": [ "http://mysol/api" ], "Roles": [ { "Name": "bad name" } ] } }""", "OAuth2.Roles[0].Name")]
    public void Validate_ReportsApiErrors(string patch, string expected)
        => AssertError(patch, expected);

    [Theory]
    [InlineData("""{ "OpenIdConnect": { "gtw": { "Scopes": [ "read" ] } } }""", "OpenIdConnect.gtw.Scopes[0]: 'read' is not a scope of OAuth2.Scopes.")]
    [InlineData("""{ "OpenIdConnect": { "gtw": { "RedirectUris": [ "http://gtw.example.com/signin-oidc" ] } } }""", "OpenIdConnect.gtw.RedirectUris[0]")]
    [InlineData("""{ "OpenIdConnect": { "gtw": { "RedirectUris": [ "/signin-oidc" ] } } }""", "is not an absolute URI")]
    [InlineData("""{ "OpenIdConnect": { "gtw": { "RedirectUris": [ "https://gtw/cb#x" ] } } }""", "must not contain a fragment")]
    [InlineData("""{ "OpenIdConnect": { "gtw": { "Kind": "Spa" } } }""", "OpenIdConnect.gtw.Secret: a Spa application is a public client")]
    [InlineData("""{ "OpenIdConnect": { "gtw": { "Secret": { "Store": "AppSettings", "Key": null } } } }""", "OpenIdConnect.gtw.Secret.Key")]
    [InlineData("""{ "OpenIdConnect": { "Gtw": { "DisplayName": "Twice", "RedirectUris": [ "https://gtw/cb" ] } } }""", "OpenIdConnect: the key 'gtw' appears more than once")]
    [InlineData("""{ "OpenIdConnect": { "my gtw": { "DisplayName": "Gtw", "RedirectUris": [ "https://gtw/cb" ] } } }""", "OpenIdConnect.my gtw: the key must start")]
    public void Validate_ReportsOpenIdConnectErrors(string patch, string expected)
        => AssertError(patch, expected);

    [Theory]
    [InlineData("mysol://callback")]
    [InlineData("http://127.0.0.1/callback")]
    [InlineData("http://[::1]:5000/callback")]
    public void Validate_AcceptsNativeRedirectUris(string redirect)
    {
        var manifest = RegistrationJson.ReadManifest(Sample);
        manifest.OpenIdConnect["desktop"] = new OpenIdConnectClient
        {
            Kind = OpenIdConnectKind.Native,
            DisplayName = "MySol Desktop",
            RedirectUris = [redirect],
        };

        Assert.Empty(RegistrationManifestValidator.Validate(manifest));
    }

    [Theory]
    [InlineData("https://mysol.example.com/callback", "not https")]
    [InlineData("http://mysol.example.com/callback", "http is only allowed on a loopback address")]
    public void Validate_RejectsNativeRedirectUris(string redirect, string expected)
    {
        var manifest = RegistrationJson.ReadManifest(Sample);
        manifest.OpenIdConnect["desktop"] = new OpenIdConnectClient
        {
            Kind = OpenIdConnectKind.Native,
            DisplayName = "MySol Desktop",
            RedirectUris = [redirect],
        };

        Assert.Contains(RegistrationManifestValidator.Validate(manifest), e => e.Contains(expected, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{ "ClientCredentials": { "Service": { "Roles": [ "admin" ] } } }""", "ClientCredentials.Service.Roles[0]: 'admin' is not a role of OAuth2.Roles.")]
    [InlineData("""{ "ClientCredentials": { "Service": { "Roles": [] } } }""", "ClientCredentials.Service.Roles: at least one role")]
    [InlineData("""{ "ClientCredentials": { "Service": { "DisplayName": "" } } }""", "ClientCredentials.Service.DisplayName: is required.")]
    public void Validate_ReportsClientCredentialsErrors(string patch, string expected)
        => AssertError(patch, expected);

    [Fact]
    public void Validate_AcceptsDisplayStoreWithoutKey()
    {
        var manifest = RegistrationJson.ReadManifest(Sample);
        manifest.ClientCredentials["Service"].Secret = new SecretDestination { Store = SecretStore.Display };

        Assert.Empty(RegistrationManifestValidator.Validate(manifest));
    }

    /// <summary>The hand-written schemas describe exactly the properties the model reads and writes.</summary>
    [Theory]
    [InlineData("manifest", "", typeof(RegistrationManifest))]
    [InlineData("manifest", "OAuth2Api", typeof(OAuth2Api))]
    [InlineData("manifest", "ApiPermissionDefinition", typeof(ApiPermissionDefinition))]
    [InlineData("manifest", "OpenIdConnectClient", typeof(OpenIdConnectClient))]
    [InlineData("manifest", "ClientCredentialsClient", typeof(ClientCredentialsClient))]
    [InlineData("manifest", "SecretDestination", typeof(SecretDestination))]
    [InlineData("result", "", typeof(RegistrationResult))]
    [InlineData("result", "RegisteredAuthority", typeof(RegisteredAuthority))]
    [InlineData("result", "RegisteredApi", typeof(RegisteredApi))]
    [InlineData("result", "RegisteredClient", typeof(RegisteredClient))]
    [InlineData("result", "RegisteredSecret", typeof(RegisteredSecret))]
    public void Schema_MatchesModel(string schema, string definition, Type type)
    {
        var root = JsonNode.Parse(schema == "manifest" ? RegistrationSchemas.ManifestV1 : RegistrationSchemas.ResultV1)!;
        var node = string.IsNullOrEmpty(definition) ? root : root["$defs"]![definition]!;

        var schemaProperties = node["properties"]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal);
        var modelProperties = RegistrationJsonContext.Default.GetTypeInfo(type)!.Properties.Select(p => p.Name).Order(StringComparer.Ordinal);

        Assert.Equal(modelProperties, schemaProperties);
    }

    [Theory]
    [InlineData("OpenIdConnectClient", "Kind", typeof(OpenIdConnectKind))]
    [InlineData("SecretDestination", "Store", typeof(SecretStore))]
    public void Schema_EnumsMatchModel(string definition, string property, Type enumType)
    {
        var root = JsonNode.Parse(RegistrationSchemas.ManifestV1)!;
        var values = root["$defs"]![definition]!["properties"]![property]!["enum"]!.AsArray().Select(v => v!.GetValue<string>());

        Assert.Equal(Enum.GetNames(enumType), values);
    }

    [Fact]
    public void Schemas_IdIsThePublicUrl()
    {
        Assert.Equal(RegistrationSchemas.ManifestV1Url, JsonNode.Parse(RegistrationSchemas.ManifestV1)!["$id"]!.GetValue<string>());
        Assert.Equal(RegistrationSchemas.ResultV1Url, JsonNode.Parse(RegistrationSchemas.ResultV1)!["$id"]!.GetValue<string>());
    }

    /// <summary>Merges <paramref name="patch"/> into the sample (objects merged, other values replaced), then validates.</summary>
    private static void AssertError(string patch, string expected)
    {
        var json = JsonNode.Parse(Sample)!.AsObject();
        Merge(json, JsonNode.Parse(patch)!.AsObject());

        var errors = RegistrationManifestValidator.Validate(RegistrationJson.ReadManifest(json.ToJsonString()));

        Assert.Contains(errors, e => e.Contains(expected, StringComparison.Ordinal));
    }

    private static void Merge(JsonObject target, JsonObject patch)
    {
        foreach (var (key, value) in patch.ToList())
        {
            if (value is JsonObject patchObject && target[key] is JsonObject targetObject)
            {
                Merge(targetObject, patchObject);
            }
            else
            {
                target[key] = value?.DeepClone();
            }
        }
    }
}
