# IDP registration contract for Arc4u solutions

An Arc4u solution needs objects in its identity provider (IDP): the API that the gateway and the services accept
tokens for, the gateway client a user signs in to, and the service accounts of background jobs. This folder defines
two JSON files that describe those objects without any IDP term, so that one file works for Azure Entra ID, Logto,
Auth0, Keycloak or any other OpenID Connect provider:

- the **manifest**: what the solution needs, written by the Arc4u CLI;
- the **result**: what a registration created (client ids, protected secrets), written by whoever performs it.

It contains their JSON Schemas (`schemas/`), and `Arc4u.IdpRegistration`, a .NET library with the models, the JSON
reading and writing and the validation rules, published as a NuGet package for registration tools written in C#.

The folder is self-contained (its own `global.json`, `Directory.*.props`, `nuget.config` and solution) so it can
move to a repository of its own. Licensed under the [MIT License](LICENSE).

## Contents

1. [How it works](#1-how-it-works)
2. [Files](#2-files)
3. [Manifest](#3-manifest)
4. [Validation rules](#4-validation-rules)
5. [Result](#5-result)
6. [How each IDP maps the manifest](#6-how-each-idp-maps-the-manifest)
7. [Registration tools](#7-registration-tools)
8. [Who writes the manifest](#8-who-writes-the-manifest)
9. [The NuGet package](#9-the-nuget-package)
10. [Schemas](#10-schemas)
11. [Build, test and publish](#11-build-test-and-publish)

## 1. How it works

```mermaid
flowchart LR
    cli["arc4u.2026.1<br/>create, add-hangfire, ..."]
    manifest["OAuth2/&lt;Sol&gt;.&lt;Env&gt;.registration.json<br/>WHAT the solution needs"]
    provider["Registration tool<br/>chosen by the company<br/>HOW one IDP creates it"]
    idp["IDP<br/>Entra ID, Logto, Auth0, Keycloak"]
    result["OAuth2/&lt;Sol&gt;.&lt;Env&gt;.&lt;Provider&gt;.registration.result.json<br/>ids the IDP assigned, secrets"]
    hosts["appsettings.&lt;Env&gt;.json<br/>of the hosts"]

    cli -- "writes and grows" --> manifest
    manifest -- "read by" --> provider
    provider -- "creates / updates" --> idp
    provider -- "writes" --> result
    result -- "CLI writes the ids and secrets into" --> hosts
```

- The **manifest** says what is needed. It never holds an identifier the IDP assigns (a client id, an object id)
  and never holds a secret.
- The **registration tool** is not part of the CLI. It can be a single C# file, a script or a pipeline step,
  whatever fits the company (section 7). It reads the manifest, creates or updates the IDP objects, and writes the
  result with the secrets, protected as section 5 says.
- The **result** holds what the IDP assigned, and the client secrets. Only Keycloak lets the caller choose a client
  id; Entra ID, Auth0 and Logto assign their own. That is why the client id is an output, not an input.

The registration does not have to be done by the developers. For Staging and Production, an infrastructure team
can run its registration tool with its own IDP credentials, keep the result in a secure, backed-up place, and give it
back to the developers. That is why the result carries the secrets, and why, outside Development, a secret in it is
never in clear (section 5).

## 2. Files

All files are in the `OAuth2` folder of the solution: one manifest per environment of the company configuration, and
one result per environment and IDP the manifest was applied to (`RegistrationFiles` gives the names in code).

| File | Written by | Contains |
|---|---|---|
| `OAuth2/<Solution>.<Environment>.registration.json` | the CLI | the manifest (section 3) |
| `OAuth2/<Solution>.<Environment>.<Provider>.registration.result.json` | the registration tool (section 7) | the result (section 5) |

`<Provider>` is the `Provider` of the result, the STS name of the company configuration, for example
`MySol.Development.EntraId.registration.result.json`. It says which IDP the client ids and secrets belong to, so a
solution that moves to another IDP, or tries two, keeps one result per IDP side by side. It starts with a letter or
digit and contains only letters, digits, `_` or `-` (no dot, so the name stays unambiguous).
`RegistrationFiles.ResultFileName(solution, environment, provider)` builds the name, and
`RegistrationFiles.FindResultFiles(folder, solution, environment)` lists the results of an environment by provider.

The files are JSON. Property names are written in PascalCase, like the `appsettings` files. They are read ignoring
case, and comments and trailing commas are accepted, so a hand-edited file still loads. Map keys (`gtw`, `Service`)
and values (`access`) are data: their case is kept.

## 3. Manifest

### Example

```json
{
  "Version": 1,
  "Solution": "MySol",
  "Environment": "Development",

  "OAuth2": {
    "Audiences": [ "http://mysol/api" ],
    "Scopes":    [ { "Name": "access", "Description": "Access MySol" } ],
    "Roles":     [ { "Name": "service", "Description": "Service account" } ]
  },

  "OpenIdConnect": {
    "gtw": {
      "DisplayName": "MySol Gateway",
      "RedirectUris":           [ "https://localhost:7001/signin-oidc" ],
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

  "Extensions": {
    "Keycloak": { "Realm": "mysol" }
  }
}
```

Section 7 says where the CLI takes the values of this example from.

### Root

| Property | Type | Required | Description |
|---|---|---|---|
| `$schema` | string | no | Reference to the schema, for editor support: `https://raw.githubusercontent.com/Arc4u-org/Blueprint/refs/heads/release/2026.1/IDP-Registration/schemas/registration/v1.json`. Written by the Arc4u CLI; ignored when reading. |
| `Version` | integer | yes | Always `1`. |
| `Solution` | string | yes | The solution name, as in `<Solution>.slnx`. |
| `Environment` | string | yes | The environment, as named in the company configuration. |
| `OAuth2` | [OAuth2](#oauth2) | yes | The solution API. |
| `OpenIdConnect` | map of key → [OpenIdConnect client](#openidconnect-client) | no | The applications a user signs in to. |
| `ClientCredentials` | map of client token name → [ClientCredentials client](#clientcredentials-client) | no | The service accounts. |
| `Extensions` | map of STS name → any JSON | no | IDP-specific settings. For the registration tool of that STS; the others ignore it. |

The keys of `OpenIdConnect` and `ClientCredentials` are the stable ids of the objects. The CLI adds and updates
entries by key, and the registration tool finds the IDP object it created before by key, so running either again never
creates a duplicate. A `ClientCredentials` key is the client token name of the company configuration (for example
`Service`), the same name as the `Authentication:ClientTokens:<name>` section of the hosts.

### OAuth2

The solution API. The gateway and every service accept the same audience: a service receives the caller's token
unchanged (the `OAuth2HttpHandler` / `OAuth2GrpcInterceptor` of the generated hosts), so
there is one API registration for the whole solution, not one per micro-service.

| Property | Type | Required | Description |
|---|---|---|---|
| `Audiences` | string[] | yes, 1 or more | The audiences a token must carry, for example `http://mysol/api`. The first one is the identifier asked for when the API is created. The audiences the IDP really uses are in the result. |
| `Scopes` | [permission](#permission)[] | no | Delegated permissions: what an application a user signed in to may ask for on behalf of the user. |
| `Roles` | [permission](#permission)[] | no | Application permissions: what a service account may be granted. |

### Permission

| Property | Type | Required | Description |
|---|---|---|---|
| `Name` | string | yes | The value written in the token (`scp` / `scope` claim for a scope, `roles` claim for a role). |
| `Description` | string | no | Shown on IDP consent screens. |

### OpenIdConnect client

An application a user signs in to.

| Property | Type | Required | Description |
|---|---|---|---|
| `Kind` | `Web` \| `Spa` \| `Native` | no, default `Web` | See the table below. Not written when `Web`. |
| `DisplayName` | string | yes | Shown in the IDP and on its sign-in and consent pages. |
| `RedirectUris` | string[] | yes, 1 or more | Where the IDP may send the user back after sign-in. |
| `PostLogoutRedirectUris` | string[] | no | Where the IDP may send the user back after sign-out. |
| `Scopes` | string[] | no | Names of `OAuth2.Scopes` the application asks for. |
| `Secret` | [secret](#secret) | no | Only for `Web`. |

| `Kind` | For | Client type | Redirect URIs |
|---|---|---|---|
| `Web` | the gateway, Blazor Server | confidential, with a secret | `https://...`, or `http://` on a loopback host |
| `Spa` | Blazor WebAssembly | public, PKCE, no secret | `https://...`, or `http://` on a loopback host |
| `Native` | MAUI, Avalonia | public, PKCE, no secret | a custom scheme (`mysol://callback`) or `http://` on a loopback host |

Today the gateway is the only OpenIdConnect client, so its entry has no `Kind`.

### ClientCredentials client

A service account: code that runs outside any user request (a Hangfire job, a Dapr subscription) and
authenticates as itself.

| Property | Type | Required | Description |
|---|---|---|---|
| `DisplayName` | string | yes | Shown in the IDP. |
| `Roles` | string[] | yes, 1 or more | Names of `OAuth2.Roles` granted to the service account. |
| `Secret` | [secret](#secret) | no | Where the secret goes in the hosts. |

### Secret

Where the secret goes in the hosts (`Key`) and how it is installed there (`Store`). The secret itself is never in
the manifest: the IDP returns it, and it is handed over in the result (section 5).

| Property | Type | Required | Description |
|---|---|---|---|
| `Store` | `UserSecrets` \| `AppSettings` \| `EnvironmentVariable` \| `Display` | no, default `UserSecrets` | See below. |
| `Key` | string | yes, except with `Display` | A configuration key with `:` separators, for example `Authentication:OpenId.Settings:ClientSecret`. |

| `Store` | How the secret is installed in the hosts |
|---|---|
| `UserSecrets` | Sets `Key` in the `dotnet user-secrets` of each host that uses the client. |
| `AppSettings` | Writes `Key` in the `appsettings.<Environment>.json` of each host that uses the client. Avoid it outside Development. |
| `EnvironmentVariable` | Prints the assignment, the name being `Key` with `:` replaced by `__`. |
| `Display` | Shows the secret once on the console and stores it nowhere. |

Without a `Secret`, the registration tool or the team installing the result chooses.

## 4. Validation rules

The JSON Schema (section 10) describes the shape. `RegistrationManifestValidator.Validate` checks the required values
and formats again, and also the rules a schema cannot express (references between sections, redirect URIs that fit
the kind). It does not report unknown properties: the reader ignores them. A registration tool must not apply a manifest that has errors. Each error
starts with the JSON path of the value, for example
`OpenIdConnect.gtw.Scopes[0]: 'read' is not a scope of OAuth2.Scopes.`

| Rule | Where |
|---|---|
| `Version` is `1`; `Solution` and `Environment` are not empty. | root |
| At least one audience; no empty audience, no space in an audience, no duplicate. | `OAuth2.Audiences` |
| A permission name starts with a letter or digit and contains only letters, digits, `.`, `_`, `:` or `-`; no duplicate name. | `OAuth2.Scopes`, `OAuth2.Roles` |
| A key starts with a letter or digit and contains only letters, digits, `.`, `_` or `-`. Two keys that differ only by case are a duplicate, because most IDPs compare object names ignoring case. | `OpenIdConnect`, `ClientCredentials` |
| `DisplayName` is not empty. | each client |
| At least one redirect URI. Each one is absolute, with its scheme written, without a fragment, and fits the `Kind` (table in section 3). No duplicate. | `RedirectUris`, `PostLogoutRedirectUris` |
| Each scope is a name of `OAuth2.Scopes`, without duplicate. | `OpenIdConnect.<key>.Scopes` |
| A `Spa` or `Native` client has no `Secret`. | `OpenIdConnect.<key>.Secret` |
| At least one role; each role is a name of `OAuth2.Roles`, without duplicate. | `ClientCredentials.<key>.Roles` |
| `Key` is a configuration key, unless `Store` is `Display`. | each `Secret` |

## 5. Result

Written by the registration tool after it applied the manifest: the identifiers the IDP assigned and the client
secrets. The keys of `OpenIdConnect` and `ClientCredentials` are the keys of the manifest.

```json
{
  "Version": 1,
  "Solution": "MySol",
  "Environment": "Production",
  "Provider": "Keycloak",
  "RegisteredAt": "2026-12-17T09:00:00+00:00",
  "Authority": { "Url": "https://sso.example.com/realms/mysol" },
  "OAuth2": { "Audiences": [ "http://mysol/api" ] },
  "OpenIdConnect": {
    "gtw": {
      "ClientId": "mysol-gtw",
      "ObjectId": "0b1c...",
      "Secret": {
        "Protection": "Certificate",
        "Value": "Decrypt:MIIB...",
        "CertificateThumbprint": "0123456789ABCDEF0123456789ABCDEF01234567",
        "CreatedAt": "2026-12-17T09:00:00+00:00",
        "ExpiresAt": "2027-12-17T09:00:00+00:00"
      }
    }
  },
  "ClientCredentials": {
    "Service": {
      "ClientId": "mysol-service",
      "Secret": { "Protection": "Reference", "Value": "https://mysol-prod.vault.azure.net/secrets/service-client-secret" }
    }
  }
}
```

| Property | Type | Required | Description |
|---|---|---|---|
| `$schema` | string | no | Reference to the schema, for editor support: `https://raw.githubusercontent.com/Arc4u-org/Blueprint/refs/heads/release/2026.1/IDP-Registration/schemas/registration-result/v1.json`. |
| `Version` | integer | yes | Always `1`. |
| `Solution`, `Environment` | string | yes | Copied from the manifest. |
| `Provider` | string | yes | The IDP the registration was done in, as the STS name of the company configuration. It is also in the file name (section 2), so it takes only letters, digits, `_` and `-`. |
| `RegisteredAt` | date-time | yes | When the manifest was applied. |
| `Authority.Url` | URI | yes | The authority the tokens are issued by. |
| `Authority.MetadataAddress` | URI | no | The discovery document, when it is not `<Url>/.well-known/openid-configuration`. |
| `Authority.Issuer` | string | no | The `iss` claim, when it differs from `Url`. |
| `OAuth2.Audiences` | string[] | yes | The audiences the IDP writes in the tokens. The hosts accept these. |
| `OAuth2.ObjectId` | string | no | The IDP's own id of the API object, when it has one. |
| `OpenIdConnect.<key>.ClientId`, `ClientCredentials.<key>.ClientId` | string | yes | The client id the application sends to the IDP. |
| `OpenIdConnect.<key>.ObjectId`, `ClientCredentials.<key>.ObjectId` | string | no | The IDP's own id of the client object, when it differs from the client id. |
| `OpenIdConnect.<key>.Secret`, `ClientCredentials.<key>.Secret` | [secret](#result-secret) | no | The client secret of a confidential client. None for a `Spa` or `Native` client, or when the secret is handed over another way. |

### Result secret

| Property | Type | Required | Description |
|---|---|---|---|
| `Protection` | `Plain` \| `Certificate` \| `Reference` | yes | How `Value` is protected (table below). |
| `Value` | string | yes | The secret, its encrypted form or the vault URI. |
| `CertificateThumbprint` | string | no | With `Certificate`: the SHA-1 or SHA-256 thumbprint of the certificate the value is encrypted for. |
| `CreatedAt` | date-time | no | When the IDP created the secret. |
| `ExpiresAt` | date-time | no | When the IDP lets it expire. It must be rotated before. |

| `Protection` | `Value` | Allowed in | Who can read the secret |
|---|---|---|---|
| `Plain` | the secret itself | Development only | anyone with the file |
| `Certificate` | `Decrypt:...`, the form the Arc4u configuration decryptor reads (`AddCertificateDecryptorConfiguration` in the generated `Program.cs`) | every environment | only a host with the private key of the environment's `EncryptionCertificate`. The value is written as-is in `appsettings.<Env>.json`. |
| `Reference` | the URI of the secret in a vault, e.g. `https://mysol-prod.vault.azure.net/secrets/gtw-client-secret` | every environment | whoever the vault grants access to. The secret is not in the file. |

`Certificate` is the recommended choice outside Development: the result can then be given to the developers, stored
and backed up without exposing anything, and the value goes straight into the appsettings. `Reference` fits a
deployment that already reads its secrets from a vault. The registration tool does the encryption or the vault write.
The thumbprint lets the CLI check that the value was encrypted for the certificate of the environment.

Handling the file:

- A result with a `Plain` secret is a secret itself. Do not commit it: add
  `OAuth2/*.Development.*.registration.result.json` to the solution `.gitignore`.
- The infrastructure team keeps the result of each environment in a secure, backed-up store (a vault, a protected
  share). Losing it does not lose access: the secret can be rotated in the IDP and a new result written.

### Result validation rules

`RegistrationResultValidator.Validate(result, manifest)` checks a result before the CLI uses it:

| Rule | Where |
|---|---|
| `Version` is `1`; `Solution`, `Environment` and `Provider` are not empty. | root |
| `Provider` starts with a letter or digit and contains only letters, digits, `_` or `-`. | `Provider` |
| `Authority.Url` is an absolute https URI (http only on a loopback address). | `Authority` |
| At least one non-empty audience. | `OAuth2.Audiences` |
| `ClientId` is not empty. | each client |
| `Value` is not empty. A `Plain` secret only in the `Development` environment; a `Certificate` value starts with `Decrypt:`; a `Reference` value is an absolute URI. | each `Secret` |
| `CertificateThumbprint` only with `Certificate`, as 40 or 64 hexadecimal characters. `ExpiresAt` after `CreatedAt`. | each `Secret` |
| With the manifest: same solution and environment, every manifest client is in the result, and a `Spa` or `Native` client has no secret. | root, `OpenIdConnect`, `ClientCredentials` |

## 6. How each IDP maps the manifest

Indicative mapping for registration tools. Each tool documents its own choices.

| Manifest | Entra ID | Logto | Auth0 | Keycloak |
|---|---|---|---|---|
| `OAuth2` | App registration with an App ID URI, exposed scopes (`oauth2PermissionScopes`) and app roles (`appRoles`) | API resource with permissions | API (resource server) with scopes | client scopes plus an audience mapper |
| `OpenIdConnect`, `Web` | App registration, Web platform, client secret | Traditional web application | Regular Web Application | confidential client, standard flow |
| `OpenIdConnect`, `Spa` | App registration, SPA platform | Single page application | Single Page Application | public client, standard flow + PKCE, web origins |
| `OpenIdConnect`, `Native` | App registration, Mobile and desktop platform | Native application | Native | public client, standard flow + PKCE |
| `ClientCredentials` | App registration with a client secret and the app roles granted | Machine-to-machine application with roles | Machine to Machine application with a client grant | confidential client, `serviceAccountsEnabled`, roles granted |
| Client id in the result | assigned (`appId`) | assigned | assigned | the tool's choice |

On Entra ID, a registration tool may put `OAuth2` on the gateway's app registration instead of a separate one. The
result then gives the same id for both.

## 7. Registration tools

The CLI does not register anything and ships no registration tool. The two JSON files and their schemas (section 10)
are the contract: anything that reads a manifest, creates or updates the IDP objects, and writes a valid result
can do the registration. Each company chooses what fits its own guidelines, for example:

- a single C# file run with `dotnet run` (a .NET file-based app, taking its packages from `#:package` directives);
- a script or an infrastructure-as-code module (Terraform, Bicep, Pulumi) run by the infrastructure team;
- a step of a deployment pipeline that writes the secrets straight to a vault.

Example single C# files, one per IDP, are planned in the `samples/` folder, for users to copy and adapt. They are
not generated into the solution and are not run by the CLI.

What a registration tool should do, whatever its form:

- Validate the manifest first (`RegistrationManifestValidator`, or the JSON Schema), and stop on an error.
- Find the IDP objects it created before by manifest key, so that running it again updates them instead of
  creating duplicates. A dry-run mode that shows the changes first is recommended.
- Take the IDP connection (tenant, realm, management credentials) from its own configuration, never from the
  manifest.
- Write the result with the secrets protected as section 5 requires (`Certificate` or `Reference` outside
  Development), and validate it (`RegistrationResultValidator`, or the JSON Schema).

A tool written in C# can use the `Arc4u.IdpRegistration` library for the models, the JSON reading and writing, and
the validation rules:

```csharp
using Arc4u.IdpRegistration;

var manifest = await RegistrationJson.LoadManifestAsync(manifestPath);
var errors = RegistrationManifestValidator.Validate(manifest);
if (errors.Count > 0) { foreach (var e in errors) Console.Error.WriteLine(e); return 1; }

// ... create or update the IDP objects, keyed by manifest key, and fill the result ...

errors = RegistrationResultValidator.Validate(result, manifest);
if (errors.Count > 0) { foreach (var e in errors) Console.Error.WriteLine(e); return 1; }
await RegistrationJson.SaveResultAsync(resultPath, result);
```

A tool in another language uses the JSON Schemas instead.

## 8. Who writes the manifest

The Arc4u CLI (`arc4u.2026.1`) writes one manifest per environment of the company configuration and grows it as the
solution grows. It only adds what is missing (an entry whose key is not there, a scope or role, a redirect URI), so
hand edits are kept and running a command again changes nothing.

| CLI command | Adds |
|---|---|
| `create` | `OAuth2` (audience `http://<solution>/api`, scope `access`) and `OpenIdConnect.gtw`, with the gateway's `signin-oidc` and `signout-callback-oidc` URIs |
| `add-hangfire-job`, Dapr subscriptions, `add-service-client`, `add-client-token` | the role `service` and `ClientCredentials.<client token name>`, for a `ClientCredentials` client token of the solution's own authority |
| `add-microservice` | nothing: a service accepts the solution API audience |

Any other tool may write a manifest too, as long as it is valid.

## 9. The NuGet package

```bash
dotnet add package Arc4u.IdpRegistration
```

From a single C# file (a .NET file-based app, .NET 10 SDK or later):

```csharp
#:package Arc4u.IdpRegistration@1.*
using Arc4u.IdpRegistration;
```

| Type | What for |
|---|---|
| `RegistrationManifest`, `OAuth2Api`, `OpenIdConnectClient`, `ClientCredentialsClient`, `SecretDestination` | the manifest |
| `RegistrationResult`, `RegisteredAuthority`, `RegisteredApi`, `RegisteredClient`, `RegisteredSecret` | the result |
| `RegistrationJson` | read and write both files (source-generated, Native AOT and trimming safe) |
| `RegistrationManifestValidator`, `RegistrationResultValidator` | the rules of sections 4 and 5 |
| `RegistrationFiles` | the file names (`<Solution>.<Environment>.registration.json`, `<Solution>.<Environment>.<Provider>.registration.result.json`) and `FindResultFiles` |
| `RegistrationSchemas` | the JSON Schemas, embedded |

The package targets `net10.0` and `net11.0`. Its major version follows the schema `Version`: package 1.x reads and
writes `Version: 1` files.

## 10. Schemas

| File | Describes | `$id` |
|---|---|---|
| [`schemas/registration/v1.json`](schemas/registration/v1.json) | the manifest | `https://raw.githubusercontent.com/Arc4u-org/Blueprint/refs/heads/release/2026.1/IDP-Registration/schemas/registration/v1.json` |
| [`schemas/registration-result/v1.json`](schemas/registration-result/v1.json) | the result | `https://raw.githubusercontent.com/Arc4u-org/Blueprint/refs/heads/release/2026.1/IDP-Registration/schemas/registration-result/v1.json` |

JSON Schema draft 2020-12. They are the source of truth: the library embeds them, the package ships them under
`schemas/`, and a test checks that each object of the schemas lists exactly the properties of the matching C# type
and that the enums match.

Version 1 only ever changes in a way that keeps every existing file valid: an optional property may be added to
`v1.json` (the schemas reject unknown properties, so that is the only way a new property can be used without editor
errors). A change that a version 1 reader cannot read (a renamed or removed property, a new required property, a
narrower rule) gets `Version` 2, a `v2.json` file and package 2.x.

The `$id` of each schema is its raw GitHub address on the release branch of the Guidance minor version, like the
skills of this repository (`release/2026.1` for every 2026.1.x solution). It is also available in code as
`RegistrationSchemas.ManifestV1Url` and `RegistrationSchemas.ResultV1Url`. The Arc4u CLI writes it as `$schema` in
every manifest, so VS Code, Rider and Visual Studio validate the file and offer completion.

The address uses the full branch name (`refs/heads/release/2026.1`) because a short branch name containing `/` is
ambiguous in a raw GitHub address.

- **A fix or an optional property for 2026.1:** change the schema on `release/2026.1` and merge it forward into
  each newer release branch and `main`. Every 2026.1 solution sees it, because they all point to that branch.
- **A new minor (2026.2):** create `release/2026.2` from `main`, then point `ManifestV1Url` / `ResultV1Url` (and the
  `$id` of the schemas on that branch) to it. Solutions generated with 2026.1 keep using `release/2026.1`.
- **A breaking change:** a `v2.json` file next to `v1.json`, on the branch of the minor that introduces it.

Generated solutions keep their address for years: never delete a release branch, and keep `schemas/` at this path
on it. If the folder ever moves to another repository, leave a copy of `schemas/` on each release branch here.

### Registering on SchemaStore

With SchemaStore, editors also recognise the files by their name, without `$schema`. The schemas stay hosted here;
SchemaStore only needs an entry in its catalog:

1. Fork [SchemaStore/schemastore](https://github.com/SchemaStore/schemastore).
2. Add these two entries to `src/api/json/catalog.json`, in alphabetical order:

   ```json
   {
     "name": "Arc4u IDP registration manifest",
     "description": "What an Arc4u solution needs from its identity provider in one environment",
     "fileMatch": ["**/OAuth2/*.registration.json"],
     "url": "https://raw.githubusercontent.com/Arc4u-org/Blueprint/refs/heads/release/2026.1/IDP-Registration/schemas/registration/v1.json",
     "versions": { "1": "https://raw.githubusercontent.com/Arc4u-org/Blueprint/refs/heads/release/2026.1/IDP-Registration/schemas/registration/v1.json" }
   },
   {
     "name": "Arc4u IDP registration result",
     "description": "What a registration created in the identity provider for an Arc4u solution",
     "fileMatch": ["**/OAuth2/*.registration.result.json"],
     "url": "https://raw.githubusercontent.com/Arc4u-org/Blueprint/refs/heads/release/2026.1/IDP-Registration/schemas/registration-result/v1.json",
     "versions": { "1": "https://raw.githubusercontent.com/Arc4u-org/Blueprint/refs/heads/release/2026.1/IDP-Registration/schemas/registration-result/v1.json" }
   }
   ```

   The `**/OAuth2/` prefix keeps the patterns specific, as SchemaStore requires (it rejects generic patterns).
3. Run `npm clean-install`, `node ./cli.js check` and `npm run prettier:fix`, then open the pull request.

Do this once these files are on `release/2026.1`: the addresses answer 404 before that. When a new minor adds its
own branch, add its address to `versions` in another pull request.

## 11. Build, test and publish

From this folder:

```bash
dotnet test -c Release
```

```bash
dotnet pack src/Arc4u.IdpRegistration -c Release -o out
```

Two workflows at the root of the repository (GitHub only runs workflows from there) handle this folder:

| Workflow | Started by | Does |
|---|---|---|
| `.github/workflows/idp-registration.yml` | only a manual run (Actions > IDP-Registration > Run workflow, on the branch to check) | builds and tests. Never packs or publishes. |
| `.github/workflows/idp-registration-publish.yml` | only a pushed tag `idp-registration-v<version>` | checks the tag, tests, packs that version and pushes it to nuget.org |

A commit, a merge or a manual run never publishes. To publish, tag a commit of `main` or of a release branch:

```bash
git tag idp-registration-v1.0.0 origin/release/2026.1
```

```bash
git push origin idp-registration-v1.0.0
```

Before packing, the publish workflow stops with an error when:

- the tag does not end with a semantic version (`1.0.0`, `1.1.0-preview.1`);
- the tagged commit is on no `main` or `release/*` branch (a tag on a feature branch publishes nothing);
- `schemas/registration/v<major>.json` does not exist (the package major version follows the schema version);
- a test fails.

The push runs in the GitHub environment `nuget` and uses nuget.org Trusted Publishing, so no API key is stored: the
workflow trades a GitHub OIDC token for a temporary nuget.org key, valid one hour. It needs a Trusted Publishing
policy on nuget.org (repository `Arc4u-org/Blueprint`, workflow file `idp-registration-publish.yml`, environment
`nuget`) and the `NUGET_USER` secret in the `nuget` environment (Settings > Environments > nuget): the nuget.org user
name of the policy owner, its profile name and not its e-mail address. Add required reviewers to that environment if a
publish must also be approved by someone. A version already on nuget.org is skipped, not replaced: nuget.org never
lets a published version change.
