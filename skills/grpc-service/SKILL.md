---
name: grpc-service
description: Add a new gRPC service (or a new rpc on an existing one) to a backend end to end, on the FrontendApi (GUI-facing, unversioned) or the ServiceApi (service-to-service, versioned v1) — the .proto contract next to its business concept, the C# service implementation and its mapper, the use case and its tests, the MapGrpcService registration in the Host Program.cs, and the YARP route in the gateway's reverseproxy.json. Use this whenever the user wants to expose something over gRPC, add a proto, create a frontend or service api over gRPC, add an rpc/method to a service, or wire a gRPC endpoint through the gateway (Gtw), even if they only mention one of those pieces — the pieces only work together.
---

# Adding a gRPC service to a backend

A gRPC endpoint in this solution is four pieces that must agree with each other. Missing any one of them gives a failure that is far away from its cause (a 404 at the gateway, an `Unimplemented` status, a service that never gets mapped), so always deliver all four and check them against each other at the end.

| # | Piece | Location |
|---|---|---|
| 1 | Contract | `BE/<Svc>/<Solution>.<Svc>.<Api>/<Feature>/<Feature>.proto` |
| 2 | Implementation + mapper | `BE/<Svc>/<Solution>.<Svc>.<Api>/<Feature>/<Feature>Service.cs` and `<Feature>Mapping.cs` |
| 3 | Registration | `BE/<Svc>/Hosting/<Solution>.<Svc>.Host/Program.cs` (the gateway's: `BE/Gtw/Hosting/<Solution>.Gtw.Host/Program.cs`) |
| 4 | Gateway route | `BE/Gtw/Hosting/<Solution>.Gtw.Host/Configs/reverseproxy.json` |

Everything about one business concept lives in its `<Feature>/` folder: the proto, the gRPC service, the mapper, and (on the FrontendApi) the minimal-API endpoints. There is no separate `Protos/` folder.

### Resolve the names first

The solution is generated from a template, so the names differ per project. Never assume them — read them from the repo and use them consistently in every file:

| Placeholder | Meaning | Where to read it | Example |
|---|---|---|---|
| `<Solution>` | Solution name, prefix of every project | the `.slnx`/`.sln` file name at the repo root | `Guidance` |
| `<Company>` | Company, first segment of every namespace | `<Company>` in the root `Directory.Build.props` (`RootNamespace` is `<Company>.$(MSBuildProjectName)`) | `Dev4u` |
| `<Svc>` | Backend hosting the gRPC service | folder under `BE/` | `Core` |
| `<Api>` | Which API project the service belongs to | see "Choose the API" below | `FrontendApi` |
| `<Feature>` | Business concept, PascalCase | from the user's request | `Customer` |

Lowercase forms (`<company>`, `<solution>`, `<svc>`) are used in the proto `package`, YARP route keys and cluster ids.

The reference implementation is the `Environment` feature, which the template generates. Read its files in the target `<Api>` project before starting — if anything below disagrees with the code, the code wins, because it is what actually compiles and runs.

### Choose the API

The two API projects have different audiences and a different contract lifetime, and that decides the proto package and the gateway route:

| | FrontendApi | ServiceApi |
|---|---|---|
| Called by | the solution's own GUIs | other services, external consumers |
| Stability | none promised — changes together with the GUI | a sustained, public contract |
| Versioning | **none** | versioned, starts at `v1` |
| Proto package | `<company>.<solution>.<svc>.frontend` | `<company>.<solution>.<svc>.service.v1` |
| `csharp_namespace` | `<Company>.<Solution>.<Svc>.FrontendApi.Protos` | `<Company>.<Solution>.<Svc>.ServiceApi.Protos` |
| Gateway route key | `<svc>/gRPC/frontend/<feature>` | `<svc>/gRPC/service/<feature>` |
| Client SDK | `Sdks/<Solution>.<Svc>.FrontendApi.Sdk` | `Sdks/<Solution>.<Svc>.ServiceApi.Sdk` |

- The user names it ("frontend api", "for the GUI", "service api", "for other services") → use that.
- Not named → use the one that exists in `BE/<Svc>/`. A new micro-service has neither: if none exists, ask, then add it with `arc4u.2026.1 add-frontend-api` or `add-service-api`. If both exist, pick by caller: a GUI → FrontendApi, another backend or an external system → ServiceApi. If the caller isn't clear either, ask — the choice decides the public path and is painful to change later.
- **FrontendApi has no version** because its only clients are shipped with it; a `v1` would promise a stability nobody maintains. Never add `.v1` to a frontend package.
- Only the ServiceApi carries a version. A breaking change there means a new `v2` package next to `v1`, never an edit of `v1`.

## Before writing code

Find the use case the rpc will call, in `BE/<Svc>/<Solution>.<Svc>.UseCases/<Feature>/`. The gRPC service is a thin transport adapter: it maps the request, calls a use case, maps the result. It must not contain business logic, because the same use case can also be exposed over the frontend minimal API or the other API project, and they must behave identically.

Every rpc goes through a use case, even a trivial one like an echo. That keeps the service a pure adapter and gives every rpc a unit-testable entry point.

If the use case does not exist yet, create it following `GetEnvironmentInfo`:
- `[Export, Scoped] public sealed class <Verb><Feature>(deps...)` in `<Solution>.<Svc>.UseCases/<Feature>/`, namespace `<Company>.<Solution>.<Svc>.UseCases`
- methods return `Task<Result<T>>` (FluentResults) and take a `CancellationToken`
- the domain type `T` lives in `<Solution>.<Svc>.Domain/<Feature>/`, namespace `<Company>.<Solution>.<Svc>.Domain`
- **Data or system access goes through a port, and every port is declared in the Domain project** (`<Solution>.<Svc>.Domain/<Feature>/`, namespace `<Company>.<Solution>.<Svc>.Domain`). Never put a hardcoded sample or an OS call inside the use case.
  - **Process facts** (configuration, machine name, assembly version), like `IEnvironmentProvider`: an `I<Thing>Provider` in the Domain, implemented by an `internal sealed` adapter in `Hosting/<Solution>.<Svc>.Host/Infrastructure/` marked `[Export(typeof(I<Thing>Provider)), Shared]` (copy the `CA1812` suppression from `EnvironmentProvider`).
  - **Business data** (a store, an external system): an `I<Concept>Persistence` next to its aggregate root, implemented in a `BE/<Svc>/<Solution>.<Svc>.Infrastructure.<Infra>` project. Follow the `domain-model` skill for it, including asking which Infrastructure project to use when there are several. If none exists yet, a temporary adapter in `Host/Infrastructure/` may return sample data until the real one replaces it.

`[Export]` is picked up by the generated `services.RegisterUseCasesTypes()` / `RegisterHostTypes()`; no manual DI registration is needed.

### Use-case tests (always)

Every use case the rpc calls gets tests in `BE/<Svc>/Tests/<Solution>.<Svc>.UseCases.Tests/<UseCase>Tests.cs` — also when the use case already existed but had none. Follow `GetEnvironmentInfoTests`: xUnit `[Fact]`, AutoFixture with `AutoMoqCustomization`, ports mocked with `_fixture.Freeze<Mock<I…Provider>>()`, the use case created with `_fixture.Create<…>()`, AwesomeAssertions (`.Should()`), and `// arrange / // act / // assert` sections. Cover at least the success path and each failure the use case can return (e.g. invalid input). Test the use case, not the gRPC service: the service only maps, and its mapping is covered by the build and the final check. Run them:

```bash
dotnet test BE/<Svc>/Tests/<Solution>.<Svc>.UseCases.Tests
```

### Choose the authorization policy

The authorization policy is always a member of the `Access` enum in `Shared/<Solution>.Shared.Domain/Access.cs` (namespace `<Company>.<Solution>.Rights`). Both the backend host and the gateway call `services.AddDefaultAuthorizationPolicies()`, which registers exactly one policy per `Access` member, named after the member. A policy name that is not in the enum therefore doesn't exist anywhere: the service would fail at runtime and the gateway route would be rejected, even though everything compiles.

- **No policy asked for** → use `AccessApplication`.
- **The user asks for a specific policy/right** (e.g. "only people with CanManageCustomers may call it") → check whether it is already a member of `Access`. If not, add it to the enum before writing the service:

  ```csharp
  public enum Access : int
  {
      AccessApplication = 0,
      CanSeeSwaggerFrontendApi = 1,
      CanManageCustomers = 2,   // new: next free value
  }
  ```

  Use PascalCase in the `Can<Verb><Thing>` style of the existing members, and give it the next free integer. Never renumber or reuse existing values: the integer is the operation ID used by the rights configuration, so changing it silently grants or revokes rights.

  Then check how rights are granted: in the template, `Shared/ServiceDefaults/OAuthFiller.cs` is a permissive placeholder that gives **every** `Access` member to any authenticated user (see its TODO). If it still does, the new right restricts nothing yet. Tell the user a new right was added and, if the permissive filler is still in place, that every signed-in user currently has it until the real rights mapping is implemented.

Everywhere the policy appears, refer to that enum member: `nameof(Access.<Member>)` in C#, and the exact member name as the string in `reverseproxy.json`. Never invent a policy string that has no enum member behind it.

## 1. The proto contract

`<Solution>.<Svc>.<Api>/<Feature>/<Feature>.proto`, next to the service and mapper of that concept. FrontendApi example:

```proto
syntax = "proto3";

option csharp_namespace = "<Company>.<Solution>.<Svc>.FrontendApi.Protos";

package <company>.<solution>.<svc>.frontend;

// <One line on what the service offers.>
service <Feature> {
  rpc <Rpc> (<Rpc>Request) returns (<Rpc>Response);   // e.g. rpc GetCustomerById (GetCustomerByIdRequest) returns (GetCustomerByIdResponse);
}

// Intentionally empty: an owned message can gain fields later, google.protobuf.Empty cannot.
message <Rpc>Request {}

message <Rpc>Response {
  string name = 1;
}
```

For the ServiceApi, only these two lines differ: `csharp_namespace = "<Company>.<Solution>.<Svc>.ServiceApi.Protos"` and `package <company>.<solution>.<svc>.service.v1;`.

Conventions and why:
- **The proto lives in its business-concept folder**, not in a shared `Protos/` folder, so everything about a concept is found, reviewed and deleted together.
- **`package` follows the API** (see "Choose the API"). It becomes the URL path — `/<package>.<Service>/<Method>` — which the gateway route matches on. For the ServiceApi that path is a public contract, hence the version.
- **`csharp_namespace` ends in `.Protos`** so generated types never collide with the hand-written mapper/service classes or the domain types.
- **Messages are named `<Rpc>Request` / `<Rpc>Response`**, after the rpc they belong to. All services of one API project share one proto package and one C# namespace (`….Protos`), so message names must be unique across *every* `.proto` of that project. That's why rpc names are a verb plus what they act on — `GetCustomerById`, `ListInvoices`, `GetVersion` — never a bare `Get`/`List` that the next service would repeat. Search the other `.proto` files for the name before using it. (The template's `Environment.Get` / `GetEnvironmentRequest` predates this rule; leave it as is.)
- **Every rpc owns its request and response message**, even when empty. `google.protobuf.Empty` can never gain a field without breaking clients.
- **Data messages must not reuse the service or domain name.** `service Invoice` generates a C# class `Invoice`, so an item message called `Invoice` clashes with it, and the domain type `Invoice` then needs an alias in the mapper. Name item messages after what they carry (`InvoiceSummary`, `InvoiceLine`).
- **Never renumber or reuse field numbers.** Removing a field → `reserved <n>;`.
- Fields are `snake_case`; the generator produces PascalCase properties.
- Adding more rpcs to an existing service: add them to the same `service` block with their own messages; skip steps 3 and 4 (already there).

### Project files

The API project compiles every proto below it as server stubs, and its SDK compiles the same files as client stubs. With protos in the feature folders the entries must be:

```xml
<!-- <Solution>.<Svc>.<Api>.csproj -->
<Protobuf Include="**/*.proto" GrpcServices="Server" />

<!-- Sdks/<Solution>.<Svc>.<Api>.Sdk/<Solution>.<Svc>.<Api>.Sdk.csproj -->
<Protobuf Include="../../<Solution>.<Svc>.<Api>/**/*.proto" GrpcServices="Client" Visible="false" />
```

If the project still uses the older `Protos/` layout — `ProtoRoot="Protos"` on the `Protobuf` item, a `<None Remove="Protos\…" />`, or `AdditionalImportDirs="…/Protos"` in the SDK — it must be migrated first, as one change: `ProtoRoot` applies to every proto, and protoc refuses any file outside it ("File does not reside within any path specified using --proto_path"), so old and new layouts can't coexist.
1. Move each `Protos/<Feature>.proto` to `<Feature>/<Feature>.proto`.
2. Remove `ProtoRoot="Protos"` and the `<None Remove="Protos\…" />` lines from the API csproj.
3. Remove `AdditionalImportDirs="…/Protos"` from the SDK csproj (it points to a folder that no longer exists and only produces warnings).
4. Delete the empty `Protos/` folder.

Package and namespace stay the same, so the migration changes no generated type and no URL. Tell the user it was done.

Build once after writing the proto so the generated `<Feature>.<Feature>Base` exists before writing the service.

## 2. The mapper and the service

`<Feature>/<Feature>Mapping.cs` — the only place that knows both the domain type and the wire type:

```csharp
using <Company>.<Solution>.<Svc>.Domain;
using <Company>.<Solution>.<Svc>.<Api>.Protos;

namespace <Company>.<Solution>.<Svc>.<Api>;

/// <summary>
/// Maps the <feature> domain types to and from their wire (protobuf) representation.
/// </summary>
public static class <Feature>Mapper
{
    /// <summary>
    /// Converts a <see cref="<DomainType>"/> to its gRPC response message.
    /// </summary>
    /// <param name="value">The domain value to convert.</param>
    /// <returns>The wire representation of <paramref name="value"/>.</returns>
    public static <Rpc>Response ToResponse(this <DomainType> value)
    {
        ArgumentNullException.ThrowIfNull(value);

        // Protobuf string fields reject null, the domain ones are optional.
        return new <Rpc>Response
        {
            Name = value.Name ?? string.Empty,
        };
    }
}
```

Protobuf setters throw on `null` strings/messages, so map every nullable domain value explicitly (`?? string.Empty`, or leave an optional message unset). If a request carries data, add a `To<DomainType>(this <Rpc>Request request)` in the same class. The mapper is named `<Feature>Mapper` because all features share the `<Api>` namespace; a plain `Mapper` would clash with the next feature.

`<Feature>/<Feature>Service.cs`:

```csharp
using Arc4u.AspNetCore.gRpc.Results;
using Arc4u.Dependency.Attribute;
using Arc4u.Results;
using <Company>.<Solution>.<Svc>.<Api>.Protos;
using <Company>.<Solution>.<Svc>.UseCases;
using <Company>.<Solution>.Rights;
using FluentResults;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;

namespace <Company>.<Solution>.<Svc>.<Api>;

/// <summary>
/// gRPC service exposing <feature> operations.
/// </summary>
[Export]
[Authorize(Policy = nameof(Access.AccessApplication))]
public class <Feature>Service(<UseCase> useCase) : Protos.<Feature>.<Feature>Base
{
    /// <summary>
    /// <What the rpc returns.>
    /// </summary>
    /// <param name="request">The request message.</param>
    /// <param name="context">The server call context.</param>
    /// <returns>The response message.</returns>
    public override async Task<<Rpc>Response> <Rpc>(<Rpc>Request request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        return await useCase.<Method>Async(context.CancellationToken)
            .Match(value => value.ToResponse(),
                   errors => throw Result.Fail(errors).ToRpcException())
            .ConfigureAwait(false);
    }
}
```

Why it looks like this:
- **Service and mapper live in the `<Api>` root namespace**, whatever folder they are in, like the rest of the project (`ApiDefinitions`, `EnvironmentService`). Program.cs then needs only `using <Company>.<Solution>.<Svc>.<Api>;`.
- **`Protos.<Feature>.<Feature>Base`** is qualified because a bare `<Feature>` is ambiguous: it can also be the domain type, or a framework type brought in by implicit usings (`System.Environment`).
- **`[Authorize(Policy = …)]`** is enforced by the `AuthorizationInterceptor` registered in `AddGrpc`. Put it on the class; override per method only when an rpc needs a stricter right.
- **`Match`** (Arc4u.Results) ends the chain: it calls `value => value.ToResponse()` on success or the failure callback on failure, and returns what that callback produces, so the response is never built in a variable assigned from inside an `OnSuccess*` callback. The failure callback throws, which is how a gRPC service reports an error; the throw propagates out of `Match` to the gRPC pipeline.
  - A use case returning `Task<Result>` (no value) uses `Match(() => new <Rpc>Response(), errors => throw …)`.
  - A use case returning a value declared nullable (`Result<<DomainType>?>`, a legitimately optional value) uses the overload that tells the two successes apart: `Match(value => value.ToResponse(), () => new <Rpc>Response(), errors => throw …)`. A missing item the client asked for is a 404 failure from the use case, not a `null` (see the `use-case` skill).
  - If `Match` does not resolve, the solution references an Arc4u.Results preview older than the one that introduced it: tell the user, and in the meantime write the explicit form: `var result = await useCase.<Method>Async(…).ConfigureAwait(false); if (result.IsFailed) { throw result.ToResult().ToRpcException(); } return result.Value.ToResponse();`.
- **`ToRpcException()`** turns FluentResults errors into a proper gRPC status with the error details, so clients see the same validation messages the minimal API returns as ProblemDetails. Do not throw `RpcException` by hand or catch exceptions here.
- **`context.CancellationToken`** is passed through so a cancelled client call stops the work.
- The project has `GenerateDocumentationFile` and `latest-All` analyzers: every public type/member needs an XML doc comment and `ConfigureAwait(false)` on awaits, or the build produces warnings.

## 3. Register in the Host

In `BE/<Svc>/Hosting/<Solution>.<Svc>.Host/Program.cs`, add the mapping next to the existing ones and before the reflection service:

```csharp
    app.MapGrpcService<EnvironmentService>();
    app.MapGrpcService<<Feature>Service>();   // new
    app.MapGrpcReflectionService();
```

Add a `using <Company>.<Solution>.<Svc>.<Api>;` if it is not already there. `AddGrpc`, the interceptor, and `AddGrpcReflection` are already configured once for the host — don't add them again.

## 4. Route it through the gateway

Add one route per gRPC *service* (not per rpc) to `BE/Gtw/Hosting/<Solution>.Gtw.Host/Configs/reverseproxy.json`, next to the existing gRPC routes:

```json
      "<svc>/gRPC/frontend/<feature-lowercase>": {
        "ClusterId": "<svc>",
        "AuthorizationPolicy": "AccessApplication",
        "Match": {
          "Path": "/<company>.<solution>.<svc>.frontend.<Feature>/{**remainder}"
        }
      }
```

For the ServiceApi the key is `<svc>/gRPC/service/<feature-lowercase>` and the path `/<company>.<solution>.<svc>.service.v1.<Feature>/{**remainder}`.

- **Path = `/` + proto `package` + `.` + proto `service` name**, case-sensitive and exactly as in the proto. This is the most common mistake; copy it from the proto rather than typing it.
- **No `Transforms`.** gRPC clients call `/<package>.<Service>/<Method>` and the backend expects that exact path, unlike the REST routes which strip the `/<svc>` prefix.
- **`AuthorizationPolicy`** is the name of the same `Access` enum member as the `[Authorize]` policy on the service, so unauthorized calls are rejected at the gateway before reaching the backend.
- Routes live in `reverseproxy.json`; the per-environment `reverseproxy.<Env>.json` files only define clusters (addresses, HTTP/2 settings). The `<svc>` cluster already exists for known services. Only for a brand new backend do you add a cluster to each `reverseproxy.<Env>.json`, copying the `core` one (HTTP version `2.0` is required for gRPC).
- **When the gateway itself hosts the service** (`<Svc>` is `Gtw`, e.g. a gRPC service on `Guidance.Gtw.FrontendApi`), there is no route: the gateway serves it directly. Register it in `BE/Gtw/Hosting/<Solution>.Gtw.Host/Program.cs` instead (step 3) and skip this step.
- While here, check that existing gRPC routes still match their proto `package`; a stale path (for example a `…service.v1…` route for a proto that now lives in the FrontendApi) means those calls 404 at the gateway. Report any mismatch to the user.

## Final check

Before reporting done, verify that these agree — they are written in different files and nothing but a runtime call will catch a mismatch:

1. the proto is in `<Api>/<Feature>/`, and its `package` matches the API: `….frontend` (no version) or `….service.v1`
2. proto `package` + `service` == gateway `Match.Path` prefix
3. `[Authorize(Policy = …)]` on the service == gateway `AuthorizationPolicy`, and both are an existing member of the `Access` enum
4. `<Feature>Service` class name == `MapGrpcService<…>` in Program.cs
5. generated base class `Protos.<Feature>.<Feature>Base` == what the service inherits
6. every `<Rpc>Request`/`<Rpc>Response` name is unique across the `<Api>` proto files
7. every use case the rpcs call has a `<UseCase>Tests.cs`

Then build the Host (it references the API project), the SDK, and the gateway, and run the use-case tests:

```bash
dotnet build BE/<Svc>/Hosting/<Solution>.<Svc>.Host
dotnet build BE/<Svc>/Sdks/<Solution>.<Svc>.<Api>.Sdk
dotnet build BE/Gtw/Hosting/<Solution>.Gtw.Host
dotnet test BE/<Svc>/Tests/<Solution>.<Svc>.UseCases.Tests
```

Fix any new warnings, not just errors. In the summary to the user, list the files touched, the test results, and the full gRPC path clients will call through the gateway.
