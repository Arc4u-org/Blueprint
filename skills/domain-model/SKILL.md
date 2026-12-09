---
name: domain-model
description: Design a new business concept in a backend's Domain project (BE/<Svc>/<Solution>.<Svc>.Domain) the way the Contract example does it — an aggregate root with a Result-returning factory, one self-validating value object per property (Parse / ParseOptional / internal FromStored, FluentValidation rules, MaxLength constants), and a persistence port I<Concept>Persistence that an Infrastructure project implements. Use this whenever the user wants to add or model an entity, aggregate, root, value object, domain type or domain model, add a persistence port or repository interface, or "create the domain for <thing>", even if they only mention one piece — the root, its value objects and its port are designed together. It also decides which Infrastructure project implements the port, and asks when more than one exists and the user didn't name it.
metadata:
  guidance-since: "2026.1"
---

# Designing a domain concept

A business concept in the Domain project is three things that are designed together:

| # | Piece | File |
|---|---|---|
| 1 | Aggregate root | `<Concept>s/<Concept>.cs` |
| 2 | Value objects (id + one per property) | `<Concept>s/<Concept>Id.cs`, `<Concept>s/<Concept><Property>.cs` |
| 3 | Persistence port | `<Concept>s/I<Concept>Persistence.cs` |

and one thing outside the Domain: the **adapter** that implements the port, in an Infrastructure project.

The reference implementation is **Contract** in `BE/Contract/<Solution>.Contract.Domain/Contracts/`: `ContractId` (the id), `ContractName` (a required string with `MaxLength`), `ContractLicense` (an optional `int` with `MinValue`/`MaxValue` and `ParseOptional`), the root `Contract` and the port `IContractPersistence`. Read it before starting. If the solution has no Contract concept, use an existing concept of the same shape instead, or the code in this skill when there is none. If anything here disagrees with that code, follow the code, and tell the user about the difference.

## Resolve the names first

The solution comes from a template, so names differ per repo. Read them, don't assume them:

| Placeholder | Meaning | Where to read it | Example |
|---|---|---|---|
| `<Solution>` | Solution name | the `.slnx`/`.sln` at the repo root | `Guidance` |
| `<Company>` | First namespace segment | `<Company>` in the root `Directory.Build.props` | `Dev4u` |
| `<Svc>` | Backend that owns the concept | folder under `BE/` | `Contract` |
| `<Concept>` | Business concept, singular PascalCase | the user's request | `Contract` |
| `<Infra>` | Infrastructure project implementing the port | see "Choose the infrastructure" | `Datalayer` |

Everything in the Domain uses the **flat namespace** `<Company>.<Solution>.<Svc>.Domain`, whatever folder the file is in (the folder is only for grouping: `Contracts/`, plural). Use cases and adapters then need a single `using`.

## Choose the infrastructure (do this before writing anything)

A persistence port is implemented in an Infrastructure project, and that choice also decides the `InternalsVisibleTo` of the Domain project. So settle it first. (This applies to ports that do I/O. A port that only reads process facts, such as `IEnvironmentProvider`, is always implemented in the Host; see step 3.)

1. List the candidates: every `BE/<Svc>/<Solution>.<Svc>.Infrastructure.*` project that references the Domain project (e.g. `<Solution>.<Svc>.Infrastructure.Datalayer`, `…Infrastructure.Repository`, `…Infrastructure.MongoDb`).
2. **The user named one** ("store it in the datalayer", "in Mongo") → use it.
3. **Exactly one exists** → use it, and say so in the summary.
4. **More than one exists and the user didn't name one** → **ask the user which one** before writing code (use AskUserQuestion, one option per project, with a short line on what each one is from its csproj/DbContext). Don't guess: the port's adapter, the mapping, the migrations and the `InternalsVisibleTo` all follow that choice.
5. **None exists** → write the Domain pieces and the port only, and tell the user that nothing implements the port yet, so any use case that depends on it won't resolve at runtime until an adapter is added.

## 1. Value objects

One value object per property of the root, including the id. Never expose a primitive (`string`, `Guid`, `int`) on the root. Each value object validates itself, so a `<Concept>` can't be built from invalid data.

### The id

```csharp
using Arc4u.Validation;
using FluentResults;
using FluentValidation;

namespace <Company>.<Solution>.<Svc>.Domain;

public sealed class <Concept>Id
{
    public Guid Value { get; }

    private <Concept>Id(Guid value) => Value = value;

    public static <Concept>Id New() => new(Guid.CreateVersion7());

    /// <summary>
    /// Reads an id received from outside (an API request, a message), so a use case can look up or change an
    /// existing <concept>. It only checks the shape of the id: whether a <concept> with it exists is the
    /// persistence port's answer.
    /// </summary>
    public static Result<<Concept>Id> Parse(Guid value)
    {
        var validation = Validator.Validate(value);

        return validation.IsValid
            ? Result.Ok(new <Concept>Id(value))
            : Result.Fail(validation.Errors.ToResultErrors());
    }

    internal static <Concept>Id From(Guid stored) => new(stored);

    public override string ToString() => Value.ToString();

    private static readonly IdValidation Validator = new();

    private sealed class IdValidation : AbstractValidator<Guid>
    {
        public IdValidation()
        {
            RuleFor(v => v).NotEmpty()
                .WithMessage("<Concept> id is required.");
        }
    }
}
```

- **The domain mints the id** (`Guid.CreateVersion7()`: time-ordered, so it's index-friendly), never the database. That way an entity has its identity before it is saved, and the adapter maps it with `ValueGeneratedNever()`.
- **Two ways in, for two different callers.** `Parse` is public: an id that arrives from outside (a `Guid` in a request) goes through it, so `Guid.Empty` fails as a `ValidationError` (422 / `InvalidArgument`) before any lookup. `From` is `internal` and skips validation: it only rehydrates ids the database already stored, in the adapter's value converter. A use case never calls `From`, and the adapter never calls `Parse`.

### A validated value

```csharp
using Arc4u.Validation;
using FluentResults;
using FluentValidation;

namespace <Company>.<Solution>.<Svc>.Domain;

public sealed class <Concept><Property>
{
    /// <summary>
    /// The longest <property> the domain accepts. The persistence adapter maps the column to this width, so
    /// the rule and the schema cannot drift apart.
    /// </summary>
    public const int MaxLength = 100;

    public string Value { get; }

    private <Concept><Property>(string value)
    {
        Value = value;
    }

    public static Result<<Concept><Property>> Parse(string value)
    {
        var validation = Validator.Validate(value);

        return validation.IsValid
            ? Result.Ok(new <Concept><Property>(value))
            : Result.Fail(validation.Errors.ToResultErrors());
    }

    /// <summary>
    /// Rebuilds a <property> from a value the persistence adapter already stored, without validating it
    /// again: the value passed <see cref="Parse"/> before it was written, and a row written under an earlier
    /// rule must still load rather than fail the read. Visible only to the infrastructure adapter.
    /// </summary>
    internal static <Concept><Property> FromStored(string stored) => new(stored);

    private static readonly <Property>Validation Validator = new();

    private sealed class <Property>Validation : AbstractValidator<string>
    {
        public <Property>Validation()
        {
            RuleFor(v => v).NotNull().NotEmpty().MaximumLength(MaxLength);
            // business rules go here, each with a message the user can read:
            // RuleFor(v => v).NotEqual("Arc4u", StringComparer.InvariantCultureIgnoreCase)
            //     .WithMessage("<Concept> <property> should not be 'Arc4u'.");
        }
    }
}
```

The rules, and why:

- **Private constructor, `Parse` as the only public way in.** It returns `Result<T>`, not an exception, so a validation failure goes up through the use case to the API as ProblemDetails or a gRPC status, with the FluentValidation messages. `ToResultErrors()` (from `Arc4u.Validation`) does that conversion. Never throw for invalid input.
- **The validator is a private nested `AbstractValidator<T>` held in a `static readonly` field.** It is built once, and it can't be reused or changed from outside, so the value object is the only owner of its rules.
- **Size limits are `public const`** (`MaxLength`, `MinValue`…). The adapter reads the same constant for the column width, so a rule change and a schema change can't drift apart.
- **`FromStored` / `From` are `internal`** and skip validation. They exist only so the adapter can rehydrate stored rows (see step 4). Don't use them in use cases or tests.
- **Optional property** → add `ParseOptional`, which treats absent as success-with-null, and make the root property nullable:

  ```csharp
  public static Result<<Concept><Property>?> ParseOptional(string? value)
  {
      return string.IsNullOrWhiteSpace(value)
          ? Result.Ok<<Concept><Property>?>(null)
          : Parse(value).Map(v => (<Concept><Property>?)v);
  }
  ```

- Value objects are `sealed`, immutable (`get`-only), and wrap exactly one concept. Two properties that share a type (`FirstName`, `LastName`) still get their own value object when their rules differ.

## 2. The aggregate root

```csharp
using FluentResults;

namespace <Company>.<Solution>.<Svc>.Domain;

public sealed class <Concept>
{
    public static Result<<Concept>> Create(<Concept>Name name, <Concept>Description? description)
    {
        // Invariants that span several value objects are checked here and returned as Result.Fail.
        return Result.Ok(new <Concept>(<Concept>Id.New(), name, description));
    }

    private <Concept>(<Concept>Id id, <Concept>Name name, <Concept>Description? description)
    {
        Id = id;
        Name = name;
        Description = description;
    }

    public <Concept>Id Id { get; }

    public <Concept>Name Name { get; }

    public <Concept>Description? Description { get; }
}
```

- **`Create` takes value objects, not primitives.** Per-field validation has already happened in each `Parse`. `Create` only checks rules that involve more than one field, and still returns `Result<T>` so adding such a rule later doesn't change its signature.
- **`Create` mints the id** with `<Concept>Id.New()`. Callers never pass one in.
- **Private constructor whose parameters match the properties.** EF Core (and other mappers) rehydrate through it by constructor binding, so its parameter names must match the property names.
- **No public setters.** A state change is a method on the root that validates and returns `Result` (e.g. `public Result Rename(<Concept>Name name)`), never a settable property. The property it changes gets a `private set` (see `Contract.ChangeLicense`).
- **Concept named like a namespace segment** (`Contract` inside `Dev4u.Guidance.Contract.…`): keep the business name, add the `CA1724` suppression with its justification as `Contract.cs` does, and say in the class summary that code outside the Domain refers to it through an alias (`using <Concept>Entity = <Company>.<Solution>.<Svc>.Domain.<Concept>;`).
- The root has no knowledge of persistence, DTOs, protobuf or EF attributes. The Domain project references only `Arc4u.Data`, `Arc4u.Results` and `Arc4u.FluentValidation`.

## 3. The persistence port

```csharp
using FluentResults;

namespace <Company>.<Solution>.<Svc>.Domain;

public interface I<Concept>Persistence
{
    Task<Result<<Concept>>> SaveAsync(<Concept> <concept>, CancellationToken cancellationToken = default);

    IAsyncEnumerable<<Concept>> GetAllAsync(CancellationToken cancellationToken);
}
```

- **The port lives in the Domain, next to the root it persists**, and speaks only domain types, never entities, DbContexts or DTOs. The use cases depend on this interface, and the Infrastructure adapter implements it (dependency inversion: Infrastructure → Domain, never the reverse).
- Only add the operations a use case actually needs now (`GetByIdAsync(<Concept>Id id, …)`, `DeleteAsync`…). Take ids as `<Concept>Id`, not `Guid`.
- Operations that can fail return `Result<T>`, and streams return `IAsyncEnumerable<T>`. Every method takes a `CancellationToken`.
- **All ports are in the Domain**, technical ones too. Where the port is implemented depends on what it does:

  | The port… | Example | Implemented in |
  |---|---|---|
  | does I/O against an external system (database, bus, HTTP API) | `I<Concept>Persistence` | a `BE/<Svc>/<Solution>.<Svc>.Infrastructure.<Infra>` project (see "Choose the infrastructure") |
  | only reads facts about the running process (configuration, machine name, version) | `IEnvironmentProvider` in `Environment/` | `Hosting/<Solution>.<Svc>.Host/Infrastructure/`, as `internal sealed`, `[Export(typeof(I<Thing>Provider)), Shared]`, with the `CA1812` suppression copied from `EnvironmentProvider` |

  A process-facts provider never gets its own Infrastructure project: it has no dependency to isolate and nothing to replace, and those facts belong to the Host. Name those ports `I<Thing>Provider`, and business ports `I<Concept>Persistence`.

## 4. The Domain csproj

Add these once, if they aren't there yet:

```xml
<!--
  The value objects keep their FromStored / From factories internal: rebuilding one from a stored value
  skips validation, so it is not public API. The persistence adapter is the only assembly that legitimately
  needs it - it owns the value converters - so it is the only one let in.
-->
<ItemGroup>
  <InternalsVisibleTo Include="<Solution>.<Svc>.Infrastructure.<Infra>" />
</ItemGroup>

<ItemGroup>
  <PackageReference Include="Arc4u.Data" />
  <PackageReference Include="Arc4u.Results" />
  <PackageReference Include="Arc4u.FluentValidation" />
</ItemGroup>
```

`<Infra>` is the project chosen in "Choose the infrastructure". Use its **assembly name**, which is its project name unless its csproj sets `AssemblyName`. Package versions come from the central `Directory.Packages.props`, so don't add a `Version`.

## 5. The adapter in the chosen Infrastructure

For an EF Core infrastructure (a project with a `DatabaseContext`), use the `efcore-persistence` skill: it owns the mapping (one value converter per value object, read back through `From` / `FromStored`, never `Parse`), the DbSet, the `<Concept>Persistence` adapter and the migration.

For any other kind of infrastructure (MongoDB, an HTTP client…), keep the same contract: a class `[Export(typeof(I<Concept>Persistence))]`, rehydration only through `From` / `FromStored`, domain types in and out.

## Final check

1. Every property of the root is a value object, and none is a primitive.
2. Every value object has a private constructor, a `Parse` returning `Result<T>`, a private static validator, and an `internal FromStored` (for the id: a public `Parse(Guid)` rejecting `Guid.Empty` and an `internal From`).
3. Length and range limits are `public const` and the adapter uses those constants.
4. The root has a private constructor matching its properties, a `Create` returning `Result<T>` that mints the id, and no public setters.
5. `I<Concept>Persistence` is in the Domain, uses only domain types, and every method takes a `CancellationToken`.
6. `InternalsVisibleTo` names the chosen Infrastructure assembly, which contains the adapter.
7. Every file uses the namespace `<Company>.<Solution>.<Svc>.Domain`.

Then build the Domain and the Infrastructure project:

```bash
dotnet build BE/<Svc>/<Solution>.<Svc>.Domain
dotnet build BE/<Svc>/<Solution>.<Svc>.Infrastructure.<Infra>
```

Fix new warnings as well as errors. In the summary, list the files touched, which infrastructure implements the port and why it was chosen (named by the user, the only one, or the user's answer), and whether a migration is still needed.
