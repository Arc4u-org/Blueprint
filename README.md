# Arc4u Blueprint

Public companion content for **Arc4u Blueprint**, the tool that generates .NET micro-service solutions (Aspire AppHost,
YARP gateway, back-end services) and grows them command by command.

This repository contains:

- **[Skills](#skills)**: teach a coding agent to write feature code the way a Blueprint solution expects it.
- **[Templates](#templates)**: ready-to-adapt company configurations, so you can start with the Guidance quickly.

The generator is not in this repository. It is the .NET tool
[`Arc4u.Cli.2026.1`](https://www.nuget.org/packages/Arc4u.Cli.2026.1), and it needs a license key: see the
[wiki](https://github.com/Arc4u-org/Blueprint/wiki).

> **Status:** in preparation. The skills are in this repository; the templates and the release branches are not
> available yet.

## Repository structure

```text
.
├── README.md
├── skills/                          One folder per skill, installable on its own
│   ├── domain-model/SKILL.md
│   ├── efcore-persistence/SKILL.md
│   ├── grpc-service/SKILL.md
│   ├── result-extensions/SKILL.md
│   ├── use-case/SKILL.md
│   └── usecase-naming/SKILL.md
└── templates/                       One folder per scenario
    ├── entraid-opentelemetry/
    │   ├── README.md                What to create in Entra ID, what to replace, how to check it
    │   └── 2026.1.0/                The template pack, for one template version
    │       ├── config.json          Company, environments, hosts, identity provider, client tokens
    │       ├── apm.yml.t4           Skills installed in the generated solution
    │       ├── Authentication/      Gateway and service settings, per environment
    │       ├── OpenTelemetry/       Exporter settings and Aspire collector
    │       └── ...                  Caching, Csp, Dapr, Kestrel, Nuget, Rest, Serilog, ...
    └── logto-opentelemetry/
        ├── README.md
        └── 2026.1.0/
```

## Skills

| Skill | Use it to |
|---|---|
| `domain-model` | Design a business concept: aggregate root, value objects and persistence port. |
| `efcore-persistence` | Persist a domain concept with EF Core: mapping, adapter and migration. |
| `use-case` | Implement a business need as a use case that returns a `Result`. |
| `usecase-naming` | Name use cases, their files and their methods consistently. |
| `result-extensions` | Chain results with `Arc4u.Results` and choose the right overload. |
| `grpc-service` | Expose a feature over gRPC, from the `.proto` to the gateway route. |

A new concept usually goes through them in this order: `domain-model`, `efcore-persistence`, `use-case`, `grpc-service`.
The other two are references that apply throughout.

Once the release branch exists, install a skill from the root of your solution with
[APM](https://github.com/microsoft/apm). The part after `#` is the branch for your Guidance version:

```bash
apm install "Arc4u-org/Blueprint/skills/domain-model#release/2026.1"
```

You can also copy a skill's folder from that branch into `.claude/skills/`.

### Skill versions

Skills follow the Guidance **minor** version (2026.1, 2026.2). Each minor has its own branch:

| Branch | Content |
|---|---|
| `release/2026.1` | Skills for solutions generated with any 2026.1.x version. |
| `main` | Skills for the next minor, in preparation. Do not install from here. |

Your solution's version is `<GuidanceVersion>` in its `Directory.Build.props`.

- **Get the fixes for your version:** run `apm update`. Commit `apm.lock.yaml`, so the whole team uses the same skills.
- **Move to another minor:** change the branch of each Blueprint skill in `apm.yml`, then run `apm install`.

Each `SKILL.md` records the Guidance minor that last required a change to the skill:

```yaml
metadata:
  guidance-since: "2026.1"
```

A skill that still says `2026.1` on the `release/2026.2` branch is valid for both versions.

## Templates

A template pack holds the settings that belong to **your company**: identity provider, hosts, logging, telemetry,
caching and build files. Blueprint combines it with its own code templates when it generates a solution.

| Template | Identity provider | Telemetry | For | Status |
|---|---|---|---|---|
| `entraid-opentelemetry` | Microsoft Entra ID (Azure AD) | OpenTelemetry (OTLP) | The basic scenario. Start here. | Planned |
| `logto-opentelemetry` | Logto | OpenTelemetry (OTLP), Seq | A fuller example, based on a real configuration. | Planned |

### Using a template

1. Choose the scenario, then the folder that matches your template version (`arc4u.2026.1 version` shows it).
2. Copy that version folder to a **private** repository of your own, with `Rename-Config.cs` and `Deploy.txt` next to it.
3. Rename the config model to your company. The name is part of the file names (`appsettings.Development.<Id>.json`),
   of `config.json` (`Id`, `Company`) and of the deploy command (`-c <Id>`). The script changes all of them:

   ```bash
   dotnet run Rename-Config.cs -- MyCompany
   ```

   It needs the .NET 10 SDK or later. Add `--what-if` to see the changes first, and `--company` when the namespace
   root differs from the config Id. The name may contain letters, digits and `_`, but no dot.
4. Replace the placeholders, following the scenario's README.
5. Publish the pack to the template server for your company.
6. Generate a solution, using the company and identity provider names from your `config.json`:

   ```bash
   arc4u.2026.1 create -n Guidance -l ./Guidance --company MyCompany --sts AzureAD -p 7184
   ```

7. Register the applications in your identity provider. For Entra ID, the scripts of the `RegistrationTools` folder, next to the packs, create, per
   environment, these registrations (`Register-EntraId.cs` from the solution's registration manifests), with the [Azure CLI](https://learn.microsoft.com/cli/azure/) sign-in:

   | Registration | Role | Settings it feeds |
   |---|---|---|
   | `<Solution> API (<Env>)` | The audience of the Gtw and of every service behind it: identifier URI `api://<app id of the API>`, delegated scope `user_impersonation`, app role `Service.Access`, v1 tokens. | `OAuth2.Settings` (Gtw and services) |
   | `<Solution> Gtw (<Env>)` | OpenID Connect web client of the gateway: `/signin-oidc` redirect, client secret, pre-authorized on the API scope. | `OpenId.Settings` (Gtw only) |
   | `<Solution> Service client (<Env>)` | OAuth2 client-credentials caller, granted `Service.Access`. Skip it with `--skip-service-client` / `-SkipServiceClient`. | `ClientTokens.Service` (services) |

   The services behind the Gtw get no registration of their own: they only validate OAuth2 bearer tokens for the API.
   `Register-EntraId.ps1` can run again: it finds the apps by unique name, leaves the API with only its current
   identifier URI (an older one is removed), and adds a client secret only to a new app, or on request. The secrets
   are printed once: encrypt them for the settings (`Decrypt:<value>`) and never commit them.

   **On a generated solution**, run `RegistrationTools/Register-EntraId.cs`, a .NET file-based app (.NET 10 or later). It is the Entra
   ID registration tool of the [IDP registration contract](IDP-Registration/README.md): it reads the manifests the CLI
   wrote (`OAuth2/<Solution>.<Env>.registration.json`) and writes, next to each one, the registration result
   (`OAuth2/<Solution>.<Env>.EntraId.registration.result.json`) with the client ids and the client secrets. A result
   written by an earlier version, without `EntraId` in its name, is renamed.

   | Manifest | App registration (unique name) |
   |---|---|
   | `OAuth2` | `<Solution> API (<Env>)` (`<solution>-<env>-api`): the identifier URI `api://<app id>` (the default; `--identifier-uri` overrides it), the scopes and roles, the token version of `--token-version` (v2 by default; the audience is the app id for v2, the identifier URI for v1) |
   | `OpenIdConnect.<key>` | `<DisplayName> (<Env>)` (`<solution>-<env>-<key>`): the redirect URIs, its scopes pre-authorized, a client secret for a `Web` client |
   | `ClientCredentials.<key>` | `<DisplayName> (<Env>)` (`<solution>-<env>-<key>client`): a client secret, its roles granted |

   It can run again: it finds the apps by unique name and only adds what is missing (identifier URI, redirect URI,
   scope, role, permission); an app that is up to date is not changed. A client secret is added only to a new app, or
   with `--new-secret`; otherwise the secret of the previous result is kept. In Development the secrets are `Plain` in
   the result (add `OAuth2/*.Development.*.registration.result.json` to the `.gitignore`); outside Development pass the
   environment's `EncryptionCertificate` (`--certificate <file>` or `--certificate-name <name>`) and they are written
   as `Decrypt:<value>`. The console only shows the first characters of a secret.

   ```bash
   az login --allow-no-subscriptions
   dotnet run RegistrationTools/Register-EntraId.cs -- --solution-path ./Guidance --what-if         # see what would be created and changed
   dotnet run RegistrationTools/Register-EntraId.cs -- --solution-path ./Guidance -e Development
   dotnet run RegistrationTools/Register-EntraId.cs -- --solution-path ./Guidance -e Staging --certificate encryptor.crt.pem
   ```

   It reads only the manifests and writes only the results: it changes no `appsettings.<Env>.json`.

   `Apply-RegistrationResult.cs` then writes a result into the hosts. It reads the result and the manifest next to
   it, validates both, and updates the `Authentication` section of every `appsettings.<Env>.json` of the solution:
   `DefaultAuthority` (`Url`; `MetaDataAddress`, the full discovery document, only when the file already has one or the
   result gives another one than `<Url>/.well-known/openid-configuration`, the default the hosts derive from the `Url`;
   `Issuer` when the result has one), `OAuth2.Settings` (audiences, scopes),
   `ClaimsIdentifier` (`oid` for Entra ID), `OpenId.Settings` and `Csp` in the Gtw, and `ClientTokens.<key>` in the
   hosts that have it. The secrets go where the manifest's `Secret` says: an encrypted one (`Decrypt:...`) in the
   appsettings, a `Plain` one in the host's user secrets. A file it cannot write is reported with its changes, to copy
   by hand. It works for the result of any IDP; the Entra ID conventions (`<identifier URI>/<scope>`, `/.default`,
   `oid`, no `resource` parameter) apply when the result's `Provider` is `EntraId`.

   ```bash
   dotnet run Apply-RegistrationResult.cs -- --result ./Guidance/OAuth2/Guidance.Development.EntraId.registration.result.json --solution-path ./Guidance --what-if
   dotnet run Apply-RegistrationResult.cs -- --result ./Guidance/OAuth2/Guidance.Development.EntraId.registration.result.json --solution-path ./Guidance
   ```
   A deleted app stays 30 days in the recycle bin and keeps its unique name: the script stops and tells you which one;
   add `--restore-deleted` to restore it, or delete it permanently in the Entra admin center
   (App registrations > Deleted applications). `dotnet run RegistrationTools/Register-EntraId.cs -- --help` lists every option.

   `Unregister-EntraId.cs` is the reverse, for one environment: it reads the environment's manifest and deletes,
   permanently, the apps `Register-EntraId.cs` created for it, found by the unique names it derives from the
   manifest keys, the clients before the API. It reads no registration result and changes no file. It asks to type
   the environment name first, unless `--yes`. Pass the manifest with `--manifest`, or `--solution-path` with
   `-e <environment>` (without `-e` it lists the manifests and asks which one). `--keep-deleted` leaves the apps 30
   days in the recycle bin.

   ```bash
   dotnet run RegistrationTools/Unregister-EntraId.cs -- --solution-path ./Guidance -e Development --what-if
   dotnet run RegistrationTools/Unregister-EntraId.cs -- --solution-path ./Guidance -e Development
   ```

   **For Logto**, `RegistrationTools/Register-Logto.cs` is the same tool for Logto Cloud and for a self-hosted Logto
   OSS (a container or not): both have the same Management API, only the address and the Management API resource
   differ. It writes `OAuth2/<Solution>.<Env>.Logto.registration.result.json`.

   | Logto | `--endpoint` | Management API resource (automatic) | Authority of the hosts |
   |---|---|---|---|
   | Cloud | `https://<tenant id>.logto.app` (not a custom domain) | `https://<tenant id>.logto.app/api` | `<endpoint>/oidc`, or `--authority https://<custom domain>/oidc` |
   | OSS | its `ENDPOINT`, e.g. `http://localhost:3001` (not the admin console of port 3002) | `https://default.logto.app/api` | `<endpoint>/oidc` |

   It signs in with a machine-to-machine application of the tenant that has the *Logto Management API access* role:
   its App ID in `--client-id` or `LOGTO_M2M_CLIENT_ID`, its secret in `LOGTO_M2M_CLIENT_SECRET` (never on the command
   line).

   | Manifest | Logto |
   |---|---|
   | `OAuth2` | API resource `<Solution> API (<Env>)`, indicator the first audience (or `--indicator`), the scopes and roles as permissions; user role `<solution>-<env>-users` with the scopes; machine-to-machine role `<solution>-<env>-<role>` per role |
   | `OpenIdConnect.<key>` | Traditional web, single page or native application `<DisplayName> (<Env>)`: redirect and post sign-out redirect URIs; for `Web`, a client secret and always a refresh token |
   | `ClientCredentials.<key>` | Machine-to-machine application `<DisplayName> (<Env>)`: a client secret, its machine-to-machine roles |

   It finds the applications again by the unique name it keeps in their custom data (`arc4u.uniqueName`), the API by
   its indicator and the roles by name, and, like the Entra ID tool, only adds what is missing and keeps the secret of
   the previous result unless `--new-secret`. Logto gives a user only the permissions of their roles: assign the user
   role to the users, or pass `--default-user-role` so that every new user gets it. A tenant has one API resource per
   indicator: register each environment in its own tenant, or pass `--indicator {audience}/{environment}`.

   ```bash
   export LOGTO_M2M_CLIENT_ID=<app id> LOGTO_M2M_CLIENT_SECRET=<app secret>
   dotnet run RegistrationTools/Register-Logto.cs -- --solution-path ./Guidance --endpoint http://localhost:3001 -e Development --what-if
   dotnet run RegistrationTools/Register-Logto.cs -- --solution-path ./Guidance --endpoint https://<tenant id>.logto.app -e Staging --certificate encryptor.crt.pem
   ```

   `Unregister-Logto.cs` is the reverse, for one environment, with the same sign-in: it reads the environment's
   manifest and deletes the applications `Register-Logto.cs` created for it (found by their `arc4u.uniqueName`), then
   its roles, then the API resource and its permissions. The API resource is deleted only while its name is still
   `<Solution> API (<Env>)`; `--keep-api` keeps it. Logto has no recycle bin: a deletion cannot be undone. It reads no
   registration result and changes no file, and asks to type the environment name first, unless `--yes`. Pass the
   same `--indicator` as to `Register-Logto.cs`, if you gave one.

   ```bash
   dotnet run RegistrationTools/Unregister-Logto.cs -- --solution-path ./Guidance -e Development --endpoint http://localhost:3001 --what-if
   dotnet run RegistrationTools/Unregister-Logto.cs -- --solution-path ./Guidance -e Development --endpoint http://localhost:3001
   ```

   **Before a solution is generated**, `Register-EntraId.ps1` (PowerShell 7 or Windows PowerShell 5.1) registers the
   apps from the pack's `config.json` (environments and hosts). It changes no file: it prints the values to copy into
   the settings (`$(oauth2_audiences)`, `$(openid_authority)`, the client ids, ...).

   ```powershell
   az login --allow-no-subscriptions
   ./Register-EntraId.ps1 -Solution Guidance -WhatIf    # see what would be created
   ./Register-EntraId.ps1 -Solution Guidance
   ```

   `Get-Help ./Register-EntraId.ps1 -Full` lists every option.

### Conventions

- **Versions are folders, on `main`.** Unlike skills, templates do not use the release branches: a pack is published for
  one exact template version, such as `2026.1.0`.
- **A pack installs the matching skills.** The `apm.yml.t4` of a `2026.1.x` pack points to `release/2026.1`.
- **Each pack is complete.** It can be copied and published alone, without merging it with another folder.
- **Documentation stays outside the version folder**, because everything inside it is published to the template server.
- **Two placeholder styles.** Blueprint fills in `$(solutionname)` and similar keys: leave them as they are. You replace
  values such as `<your-tenant-id>`.

## Contributing

This repository is public. Never commit a secret, even an encrypted one, or a license key, a connection string with a
password, a real tenant or client ID, or an internal host name. Use a `<your-...>` placeholder instead.

### Changing a skill

- **For the next minor only:** change it on `main` and set `guidance-since` to that minor.
- **A fix for a released minor:** change it on the oldest supported release branch it applies to, then merge that branch
  forward into each newer release branch and `main`. Leave `guidance-since` as it is.
- Do not write "if 2026.1, else 2026.2" in a skill. Each branch describes one version.

### Releasing a minor

1. Generate a solution with the new version, try every skill on it and check that it builds.
2. Create `release/<minor>` from `main`.
3. Point the `apm.yml.t4` of the new template packs to that branch, and add it to the [branch table](#skill-versions).
