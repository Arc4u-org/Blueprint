---
name: efcore-persistence
description: Plug an existing domain concept into an existing EF Core Infrastructure project (BE/<Svc>/<Solution>.<Svc>.Infrastructure.<Infra>, the one with a DatabaseContext). It covers the IEntityTypeConfiguration in Mapping/ with one ValueConverter per value object (write .Value, read back through From / FromStored, never Parse), the column widths taken from the value objects' constants, the DbSet in DatabaseContext.Sets.cs, the <Concept>Persistence adapter that implements the domain port, the InternalsVisibleTo and Host checks, and the migration in the Migrations/<Infra>.MigrationTool project. Use this whenever the user wants to persist, store, save, map or "integrate" a domain entity/aggregate/value object into a database, datalayer, DbContext or EF Core project, implement an I<Concept>Persistence port or repository, add a table or DbSet, write a value converter, or add a migration for a concept, even if they only mention one of those pieces.
metadata:
  guidance-since: "2026.1"
---

# Persisting a domain concept with EF Core

A domain concept reaches the database through five pieces that must agree with each other:

| # | Piece | Location |
|---|---|---|
| 1 | Entity mapping | `<InfraProject>/Mapping/<Concept>Configuration.cs` |
| 2 | DbSet | `<InfraProject>/DatabaseContext.Sets.cs` |
| 3 | Port adapter | `<InfraProject>/<Concept>s/<Concept>Persistence.cs` |
| 4 | Access to the rehydration factories | `InternalsVisibleTo` in the Domain csproj |
| 5 | Migration | `BE/<Svc>/Migrations/<Infra>.MigrationTool/Migrations/` |

`<InfraProject>` is `BE/<Svc>/<Solution>.<Svc>.Infrastructure.<Infra>`. When the context was added with `add-efcore --shared`, it is instead the `<Infra>/` folder of the shared project `BE/<Svc>/<Solution>.<Svc>.Infrastructure/`: every path below is relative to that folder, the namespaces are unchanged, and the assembly name (for `InternalsVisibleTo` and `dotnet build`) is `<Solution>.<Svc>.Infrastructure`.

The reference implementation is **Contract** in `BE/Contract/<Solution>.Contract.Infrastructure.Datalayer/` (`Mapping/ContractConfiguration.cs`, `DatabaseContext.Sets.cs`, `Contracts/ContractPersistence.cs`) and its domain in `BE/Contract/<Solution>.Contract.Domain/Contracts/`. Read them before starting. If the solution has no Contract concept, use an existing concept of the same shape instead, or the code in this skill when there is none. If anything here disagrees with that code, follow the code and tell the user about the difference.

## Resolve the names first

The solution comes from a template, so names differ per repo. Read them, don't assume them:

| Placeholder | Meaning | Where to read it | Example |
|---|---|---|---|
| `<Solution>` | Solution name | the `.slnx`/`.sln` at the repo root | `Guidance` |
| `<Company>` | First namespace segment | `<Company>` in the root `Directory.Build.props` | `Dev4u` |
| `<Svc>` | Backend that owns the concept | folder under `BE/` | `Contract` |
| `<Concept>` | Aggregate root, singular PascalCase | the user's request | `Contract` |
| `<Infra>` | Last segment of the Infrastructure project | the `BE/<Svc>/<Solution>.<Svc>.Infrastructure.<Infra>` project folder | `Datalayer` |
| `<Db>` | Connection string key / database | `GetConnectionString("…")` in the Host `Program.cs` | `GuidanceTest` |

The adapter's namespaces follow the folders: `<Company>.<Solution>.<Svc>.Infrastructure.<Infra>` for the context, `….Mapping` for configurations, `….<Concept>s` for the adapter. The domain types are all in the flat `<Company>.<Solution>.<Svc>.Domain`, so one `using` brings them in.

## Before writing code

1. **The domain must exist.** Find `<Concept>.cs`, its value objects and `I<Concept>Persistence.cs` in `BE/<Svc>/<Solution>.<Svc>.Domain/<Concept>s/`. If they are missing, or the root exposes primitives instead of value objects, design them first with the `domain-model` skill: this skill maps a domain, it doesn't invent one.
2. **Pick the Infrastructure project.** The user named it → use it. Only one EF Core project (one with a `DatabaseContext`) exists → use it and say so. Several and none named → ask with AskUserQuestion, one option per project. No EF Core project → stop and tell the user; this skill does not scaffold one.
3. **Read what the project already has**: `DatabaseContext.cs` (default schema, `ApplyConfigurationsFromAssembly`), `DatabaseContext.Sets.cs`, the existing `Mapping/*Configuration.cs` and `*/…Persistence.cs`. New files copy their shape.
4. **Note the tracking behaviour.** The Host registers the context with `AddDbContextPool` and `UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)`, and the migration tool does the same. Entities come back **detached**, which decides how updates are written (step 3).

## Name collision: alias the root when it matches a namespace

When `<Concept>` is also a segment of the namespace (the `Contract` class inside `Dev4u.Guidance.Contract.…`), the bare name `<Concept>` resolves to the namespace, not the class, in every Infrastructure file. The Contract example solves it with a **using alias** in each file that names the root:

```csharp
using <Concept>Entity = <Company>.<Solution>.<Svc>.Domain.<Concept>;
```

and uses `<Concept>Entity` everywhere in that file (the domain class keeps its business name and carries a `CA1724` suppression). When there is no collision, use `<Concept>` directly and skip the alias. The rest of this skill writes `<Concept>Entity`; read it as `<Concept>` in that case.

## 1. The mapping — how a value object reaches a column

This is the heart of the skill. A root has no primitive properties: every property is a value object (see `domain-model`), so every property needs a **value converter** that turns the value object into the column's primitive and back.

```csharp
using System.Diagnostics.CodeAnalysis;
using <Company>.<Solution>.<Svc>.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using <Concept>Entity = <Company>.<Solution>.<Svc>.Domain.<Concept>;

namespace <Company>.<Solution>.<Svc>.Infrastructure.<Infra>.Mapping;

/// <summary>
/// Maps <see cref="<Concept>Entity"/> to the <Concept>s table. Every value object is read back through its
/// From / FromStored factory, never Parse: a row written under an earlier rule must still load.
/// </summary>
[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes",
    Justification = "DatabaseContext instantiates this configuration by reflection through ApplyConfigurationsFromAssembly.")]
internal sealed class <Concept>Configuration : IEntityTypeConfiguration<<Concept>Entity>
{
    public void Configure(EntityTypeBuilder<<Concept>Entity> builder)
    {
        builder.ToTable("<Concept>s");

        builder.HasKey(c => c.Id);

        // Id: a Guid minted by the domain (Guid.CreateVersion7), never by the database.
        builder.Property(c => c.Id)
            .HasConversion(id => id.Value, stored => <Concept>Id.From(stored))
            .ValueGeneratedNever();

        // Required string value object: the column width is the domain's own constant.
        builder.Property(c => c.Name)
            .HasConversion(name => name.Value, stored => <Concept>Name.FromStored(stored))
            .HasMaxLength(<Concept>Name.MaxLength)
            .IsRequired();

        // Optional value object (nullable property on the root, ParseOptional in the domain).
        builder.Property(c => c.License)
            .HasConversion(license => license!.Value, stored => <Concept>License.FromStored(stored))
            .IsRequired(false);
    }
}
```

What each part does, and why:

- **`HasConversion(write, read)` per value object.** The *write* lambda unwraps `.Value`; the provider type (the column type) is inferred from it — `Guid` → `uniqueidentifier`, `string` → `nvarchar`, `int` → `int`. The *read* lambda rebuilds the value object.
- **Read through `From` (id) / `FromStored` (everything else), never `Parse`.** `Parse` validates and returns a `Result`; a converter can't return a failure, and a row stored under an earlier, looser rule must still load after a rule tightens. `From`/`FromStored` are `internal` in the Domain and skip validation — that is why the Domain grants `InternalsVisibleTo` to this assembly (step 4). If a value object has no `FromStored`, add it to the Domain (same shape as `ContractName.FromStored`), don't fall back to `Parse(...).Value`.
- **The id: `ValueGeneratedNever()`.** The domain mints the id in `Create`, so the entity has its identity before it is saved; EF must not try to generate or expect one from the database.
- **Column limits come from the value object's constants**: `.HasMaxLength(<Concept><Property>.MaxLength)`. The rule and the schema then can't drift apart; never type a literal width. Numeric range constants (`MinValue`/`MaxValue`, as in `ContractLicense`) are **not** mapped to the schema — the Contract example maps them as a plain `int` with no check constraint; don't add one unless the user asks.
- **Required vs optional.** Non-nullable property → `.IsRequired()`. Nullable property (`<Concept><Property>?`) → `.IsRequired(false)`, which makes the column nullable (the Contract migration shows `License … int, nullable: true`). The `!` in `license!.Value` only silences the nullable warning: EF Core never passes `null` into a converter, it stores `NULL` itself and doesn't call the read lambda for it.
- **Queries on value objects just work.** Because the converter is on the property, `context.<Concept>s.FirstOrDefaultAsync(c => c.Id == id)` with `id` a `<Concept>Id` translates to `WHERE Id = @p` on the converted Guid. Don't unwrap to `c.Id.Value` in queries: EF can't translate a member access on a converted property.
- **Construction by the private constructor.** EF materializes the root through its private constructor, binding each parameter by name to a mapped property (`id` → `Id`, `name` → `Name`, `license` → `License`) with the converter already applied, so it receives value objects. The Domain's constructor parameter names must therefore match the property names; get-only properties (`Id { get; }`) and `private set` are fine. If materialization fails with "No suitable constructor", fix the parameter names in the Domain, never add a public/parameterless constructor.
- **The table** goes into the context's default schema (`DatabaseContext.DefaultSchema`, `app`), so don't pass a schema to `ToTable` unless the concept truly belongs elsewhere.
- **The configuration is `internal sealed`** and picked up by `ApplyConfigurationsFromAssembly` in `OnModelCreating` — adding the file is enough; never touch `OnModelCreating` for a new entity. Keep the `CA1812` suppression with its justification.

### Cases the Contract example doesn't cover

Follow these only when the domain actually has them, and mention in the summary that they go beyond the reference:

| Domain shape | Mapping |
|---|---|
| Value object wrapping an enum | `HasConversion(v => v.Value.ToString(), s => X.FromStored(Enum.Parse<E>(s)))` + `HasMaxLength(X.MaxLength)` — store names, not ordinals, so reordering the enum doesn't corrupt data. The width is a `MaxLength` constant on the value object (add it to the Domain if missing), never a literal |
| Value object wrapping a `decimal` | add `.HasPrecision(p, s)` from constants on the value object (add them if missing) |
| Value object with several fields (e.g. an address) | `builder.ComplexProperty(c => c.Address, a => { a.Property(x => x.Street)…; })` — each inner primitive still gets its width from the value object's constants |
| Reference to another aggregate | store only its id value object (`<Other>Id`) with the same `From` converter and `.IsRequired()`; no navigation property across aggregates. EF only indexes a foreign key it knows about through a navigation, so when the port queries by that id (`Get…By<Other>Async`) add `builder.HasIndex(c => c.<Other>Id);` yourself — otherwise the query scans the table |

## 2. The DbSet

In `DatabaseContext.Sets.cs` (create this partial if it is missing, with the same namespace as `DatabaseContext`):

```csharp
using Microsoft.EntityFrameworkCore;
using <Concept>Entity = <Company>.<Solution>.<Svc>.Domain.<Concept>;

namespace <Company>.<Solution>.<Svc>.Infrastructure.<Infra>;

public partial class DatabaseContext
{
    public DbSet<<Concept>Entity> <Concept>s => Set<<Concept>Entity>();
}
```

Expression-bodied `Set<T>()`, one line per concept, like the existing ones; `DatabaseContext.cs` itself stays untouched.

## 3. The adapter implementing the port

`<InfraProject>/<Concept>s/<Concept>Persistence.cs`, one method per operation of `I<Concept>Persistence` — no more:

```csharp
using System.Runtime.CompilerServices;
using Arc4u.Dependency.Attribute;
using Arc4u.Results;
using <Company>.<Solution>.<Svc>.Domain;
using FluentResults;
using Microsoft.EntityFrameworkCore;
using <Concept>Entity = <Company>.<Solution>.<Svc>.Domain.<Concept>;

namespace <Company>.<Solution>.<Svc>.Infrastructure.<Infra>.<Concept>s;

[Export(typeof(I<Concept>Persistence))]
public class <Concept>Persistence(DatabaseContext context) : I<Concept>Persistence
{
    public async Task<Result<<Concept>Entity>> SaveAsync(<Concept>Entity <concept>, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(<concept>);

        context.<Concept>s.Add(<concept>);

        var written = await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return written > 0
            ? Result.Ok(<concept>)
            : Result.Fail($"<Concept> {<concept>.Id} was not saved.");
    }

    public async Task<Result<<Concept>Entity>> UpdateAsync(<Concept>Entity <concept>, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(<concept>);

        // The context reads with NoTracking, so the <concept> comes back detached: attach it as modified.
        context.<Concept>s.Update(<concept>);

        var written = await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return written > 0
            ? Result.Ok(<concept>)
            : Result.Fail($"<Concept> {<concept>.Id} was not updated.");
    }

    public async Task<Result<<Concept>Entity>> GetByIdAsync(<Concept>Id id, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);

        var <concept> = await context.<Concept>s
            .FirstOrDefaultAsync(c => c.Id == id, cancellationToken)
            .ConfigureAwait(false);

        // A ProblemDetailError, not a plain error: a plain one reaches the client as 400, while a missing
        // <concept> is a 404 (NotFound over gRPC). This project has no ASP.NET reference, hence the literal.
        return <concept> is null
            ? Result.Fail(ProblemDetailError.Create($"<Concept> {id} was not found.")
                .WithTitle("<Concept> not found.")
                .WithStatusCode(404))
            : Result.Ok(<concept>);
    }

    public async IAsyncEnumerable<<Concept>Entity> GetAllAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var <concept> in context.<Concept>s.AsAsyncEnumerable().WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return <concept>;
        }
    }
}
```

- **`[Export(typeof(I<Concept>Persistence))]`** (Arc4u) is the only registration. `Arc4u.Dependency.Tool` generates `Register<Infra>Types()` for this assembly, which the Host already calls; no `services.Add…` by hand.
- **Domain types in and out.** The adapter takes and returns the root and its value objects, never DTOs or `Guid`s. Expected failures are `Result`s with a readable message, not exceptions, and their error type decides the status the client gets: **not found** is a `ProblemDetailError` with status 404 (404 over REST, `NotFound` over gRPC); **nothing written** stays a plain `Result.Fail` (400). A plain `Result.Fail` for "not found" would reach the client as 400, and a use case can't tell it apart from other failures without parsing the message.
- **Every await has `ConfigureAwait(false)`**, the streaming method has `[EnumeratorCancellation]`, and every method guards its reference arguments with `ArgumentNullException.ThrowIfNull`.
- **A filtered stream** (`GetBy<Other>Async`) is `GetAllAsync` with a `Where` on the value object before `AsAsyncEnumerable()`: `context.<Concept>s.Where(c => c.<Other>Id == <other>Id)` — compare value objects, never `.Value`.
- **Writes of a detached root use `Update`** (the NoTracking default). A delete, if the port has one, is `context.<Concept>s.Remove(<concept>)` or `Where(c => c.Id == id).ExecuteDeleteAsync(…)`, with the same "0 rows → `Result.Fail`" rule.

## 4. Access and wiring checks

These are usually in place already; verify them and fix what's missing:

- **Domain csproj** has `<InternalsVisibleTo Include="<Solution>.<Svc>.Infrastructure.<Infra>" />` (the assembly name — the project name unless its csproj sets `AssemblyName`). Without it the converters can't call `From`/`FromStored` and the mapping won't compile.
- **Infrastructure csproj** references the Domain project and nothing else (it is an outward adapter).
- **Host**: references the Infrastructure project, registers `AddDbContextPool<…DatabaseContext>` with `GetConnectionString("<Db>")`, lists the assembly under `Application:Dependency:Assemblies` in `Configs/appsettings.json`, and calls `services.Register<Infra>Types()`. If any is missing, tell the user — the port won't resolve at runtime.

## 5. The migration

The migrations live in `BE/<Svc>/Migrations/<Infra>.MigrationTool` (its `Add-Migration.txt` has the exact commands and paths), never in the adapter. After building, from the repo root:

```bash
dotnet ef migrations add Add<Concept> --project BE/<Svc>/Migrations/<Infra>.MigrationTool --startup-project BE/<Svc>/Migrations/<Infra>.MigrationTool --context DatabaseContext
```

- Name it after the change (`Add<Concept>`, `Add<Concept><Property>`), like the existing `AddContract`.
- Scaffolding only reads the model; it doesn't need the database. If `dotnet ef` isn't installed or the scaffold fails, don't hand-write the migration — tell the user it is still needed and give the command.
- **Read the generated `Up`** and check it against the mapping: table in the default schema, `Id uniqueidentifier NOT NULL` primary key, string widths equal to the `MaxLength` constants, nullability matching required/optional. A mismatch means a mapping bug; fix the configuration, remove the migration and scaffold again. `dotnet ef migrations remove` connects to the database to check that the migration isn't applied; when no database is reachable, add `--force`, but only for a migration you just scaffolded and know is unapplied.
- Never apply it (`apply-all`, `database update`) unless the user asks: it changes a real database.

## Final check

1. Every property of the root is mapped with a converter; none is ignored or left to EF convention.
2. Every read lambda uses `From` (id) or `FromStored`, never `Parse`.
3. The id is `ValueGeneratedNever()`; every string has `HasMaxLength(<ValueObject>.MaxLength)`; required/optional matches the nullability of the root's property.
4. Every other-aggregate id the port queries by has a `HasIndex`.
5. The configuration is `internal sealed` in `Mapping/` with the `CA1812` suppression; `OnModelCreating` is unchanged.
6. The DbSet is in `DatabaseContext.Sets.cs`; the adapter is `[Export(typeof(I<Concept>Persistence))]` and implements exactly the port's methods.
7. The alias is used in every file where `<Concept>` collides with a namespace.
8. `InternalsVisibleTo` names this assembly; the Host wiring is in place.
9. The migration exists and its `Up` matches the mapping, or the user has been told it is still needed.

Then build:

```bash
dotnet build BE/<Svc>/<Solution>.<Svc>.Infrastructure.<Infra>
dotnet build BE/<Svc>/Migrations/<Infra>.MigrationTool
dotnet build BE/<Svc>/Hosting/<Solution>.<Svc>.Host
```

Fix new warnings as well as errors. In the summary, list the files touched, which Infrastructure project was used and why (named, the only one, or the user's answer), any mapping that goes beyond the Contract reference, and whether the migration was scaffolded or is still needed.
