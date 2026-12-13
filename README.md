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
2. Copy that version folder to a **private** repository of your own, with the rename scripts and `Deploy.txt` next to it.
3. Rename the config model to your company. The name is part of the file names (`appsettings.Development.<Id>.json`),
   of `config.json` (`Id`, `Company`) and of the deploy command (`-c <Id>`). The script changes all of them:

   ```bash
   ./rename-config.sh MyCompany
   ```

   ```powershell
   ./Rename-Config.ps1 MyCompany
   ```

   Add `--dry-run` (bash) or `-WhatIf` (PowerShell) to see the changes first, and `--company` / `-Company` when the
   namespace root differs from the config Id. The name may contain letters, digits and `_`, but no dot.
4. Replace the placeholders, following the scenario's README.
5. Publish the pack to the template server for your company.
6. Generate a solution, using the company and identity provider names from your `config.json`:

   ```bash
   arc4u.2026.1 create -n Guidance -l ./Guidance --company MyCompany --sts AzureAD -p 7184
   ```

7. Register the applications in your identity provider. For Entra ID, two scripts next to the packs create, per
   environment, the same registrations, with the [Azure CLI](https://learn.microsoft.com/cli/azure/) sign-in:

   | Registration | Role | Settings it feeds |
   |---|---|---|
   | `<Solution> API (<Env>)` | The audience of the Gtw and of every service behind it: identifier URI `api://<app id of the API>`, delegated scope `user_impersonation`, app role `Service.Access`, v1 tokens. | `OAuth2.Settings` (Gtw and services) |
   | `<Solution> Gtw (<Env>)` | OpenID Connect web client of the gateway: `/signin-oidc` redirect, client secret, pre-authorized on the API scope. | `OpenId.Settings` (Gtw only) |
   | `<Solution> Service client (<Env>)` | OAuth2 client-credentials caller, granted `Service.Access`. Skip it with `--skip-service-client` / `-SkipServiceClient`. | `ClientTokens.Service` (services) |

   The services behind the Gtw get no registration of their own: they only validate OAuth2 bearer tokens for the API.
   Both scripts can run again: they find the apps by unique name, leave the API with only its current identifier URI
   (an older one is removed), and add a client secret only to a new app, or on request. The secrets are printed
   once: encrypt them for the settings (`Decrypt:<value>`) and never commit them.

   **On a generated solution**, run `Register-EntraId.cs`, a .NET file-based app (.NET 10 or later). It reads the
   solution's hosts and writes the Entra ID values into their `appsettings.<Env>.json`:

   - The Gtw is the host whose `Authentication` section has `OpenId.Settings` (OpenID Connect and OAuth2). The script
     sets `DefaultAuthority`, `OAuth2.Settings`, `ClaimsIdentifier`, `OpenId.Settings` (client id, scopes,
     audiences, `TokenEndpoint.resource`), and points the old identity provider in `Csp` to Entra ID.
   - Every other host with an `Authentication` section is an OAuth2-only service, such as Contract. The script sets
     `DefaultAuthority`, `OAuth2.Settings`, `ClaimsIdentifier` and, when it is there, `ClientTokens.Service` (client
     id, `/.default` scope, resource).

   ```bash
   az login --allow-no-subscriptions
   dotnet run Register-EntraId.cs -- --solution-path ./Guidance --what-if   # see what would be created and changed
   dotnet run Register-EntraId.cs -- --solution-path ./Guidance
   ```

   By default it handles every environment that has an `appsettings.<Env>.json`. Pass `-e` (`--environment`) to
   choose: `-e Development` registers the Development apps and updates only the `appsettings.Development.json`
   files; repeat it, or separate the names with commas (`-e Staging,Production`), for more.

   It takes the Gtw URL from `launchSettings.json` for Development and from `HealthChecksUI` for the other
   environments; pass `--gtw-url Staging=https://...` to set it. The new secrets are only printed, unless you add
   `--write-secrets`. The identifier URI of the API is `api://<app id of the API>` by default: unique, and accepted
   by every tenant, even one that only allows verified domains. Choose another one with `--identifier-uri-format`
   (`"api://{tenantId}/{solution}.{environment}"`, `"https://<verified domain>/{solution}/{environment}"`, ...). The
   audiences and scopes in the settings follow it. In the pack, `<your-api-app-id>` (`<your-<env>-api-app-id>` in
   `config.json`) marks where the app id of the API goes; `Register-EntraId.cs` writes it; with the PowerShell
   script, you copy it from its report.
   A deleted app stays 30 days in the recycle bin and keeps its unique name: the script stops and tells you which one;
   add `--restore-deleted` to restore it, or delete it permanently in the Entra admin center
   (App registrations > Deleted applications). `dotnet run Register-EntraId.cs -- --help` lists every option.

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
