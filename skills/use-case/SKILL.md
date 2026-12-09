---
name: use-case
description: Implement a business need as a use case in a backend's UseCases project (BE/<Svc>/<Solution>.<Svc>.UseCases) — an [Export, Scoped] class whose one method parses the raw input into value objects, orchestrates the domain root and its ports, and returns a FluentResults Result<T>, composed with the Arc4u.Results chain (Then / ThenAsync for the next step, Ensure, EnsureNotNull, Compensate, Recover, Match, and OnSuccess* / OnFailed / LogIfFailed for actions that cannot fail), with ValidationError and ProblemDetailError chosen so the client gets the right HTTP / gRPC status. Use this whenever the user wants to add, write, change or test a use case, implement a business rule, feature, command, query or workflow in the UseCases project, orchestrate calls to the domain and its persistence ports, chain or combine Result / Task<Result> values, or decide which error a business failure returns (not found, conflict, forbidden, invalid input), even if they never say "use case" or "Arc4u.Results".
metadata:
  guidance-since: "2026.1"
---

# Implementing a business need as a use case

A use case is the **only place where a business need is orchestrated**. The transports (gRPC service, minimal API, job) map the wire format, call exactly one use case method and map its `Result` back; the Domain holds the rules of one concept; the use case reads the input, drives the domain and its ports in order, and says what went wrong in terms a client can act on.

| # | Piece | Location |
|---|---|---|
| 1 | The use case | `BE/<Svc>/<Solution>.<Svc>.UseCases/<Concept>s/<Verb><Concept>.cs` |
| 2 | Its tests | `BE/<Svc>/Tests/<Solution>.<Svc>.UseCases.Tests/<Verb><Concept>Tests.cs` |

The reference is `Environment/GetEnvironmentInfo.cs` and its `GetEnvironmentInfoTests.cs`. The domain it orchestrates follows the `domain-model` skill (Contract: `ContractName.Parse`, `Contract.Create`, `IContractPersistence`). If the solution has no Contract concept, take those shapes from the `domain-model` and `efcore-persistence` skills. If anything here disagrees with that code, follow the code and tell the user.

## Resolve the names first

| Placeholder | Meaning | Where to read it | Example |
|---|---|---|---|
| `<Solution>` | Solution name | the `.slnx`/`.sln` at the repo root | `Guidance` |
| `<Company>` | First namespace segment | `<Company>` in the root `Directory.Build.props` | `Dev4u` |
| `<Svc>` | Backend that owns the need | folder under `BE/` | `Contract` |
| `<Concept>` | Domain concept the use case drives | the user's request / the Domain folder | `Contract` |
| `<Verb>` | What the need does, business wording | the user's request | `Register`, `ChangeLicense`, `Get` |

Every use case is in the **flat namespace** `<Company>.<Solution>.<Svc>.UseCases`, whatever its folder. A concept named like a namespace segment (`Contract`) is referred to through the alias the Domain asks for: `using ContractEntity = <Company>.<Solution>.<Svc>.Domain.Contract;`.

## Before writing code

1. **Read the Domain concept** the need touches: its value objects (`Parse` / `ParseOptional`), its root (`Create`, state-changing methods returning `Result`), its port (`I<Concept>Persistence`). A use case never builds a value object or a root any other way.
2. **Missing piece in the Domain?** Add it there first with the `domain-model` skill: a value object for a new input, a method on the root for a new state change, an operation on the port. Business rules of one concept belong to the root or its value objects, not to the use case. Two cases come up often:
   - **An id arrives from outside** (`Guid` on the wire) and the id value object only has an `internal From`: add `public static Result<<Concept>Id> Parse(Guid value)` to it, copied from `ContractId.Parse` (a `NotEmpty` validator, so `Guid.Empty` is a `ValidationError`), and tell the user. Never call `From` / `FromStored` from a use case: they skip validation and exist only for the persistence adapter.
   - **The port returns `Result<<Concept>?>` with `Ok(null)` for "not found"**: turn it into a 404 in the use case with `EnsureNotNull(() => ProblemDetailError.Create(…).WithStatusCode(404))` right after the call (see "Change"). The rest of the chain then receives a value that is not `null`.
   - **The port's "not found" is a plain `Result.Fail("…")`**: it reaches the client as 400, not 404. Say so to the user and propose changing the adapter to return a `ProblemDetailError` with status 404, as `ContractPersistence.GetByIdAsync` does (see "Choosing the error"); don't paper over it in the use case by parsing messages.
3. **One need = one use case class, one public method.** Reuse happens through the Domain and the ports, not by one use case calling another.

## 1. The shape of a use case

```csharp
using Arc4u.Dependency.Attribute;
using Arc4u.Results;
using <Company>.<Solution>.<Svc>.Domain;
using FluentResults;
using <Concept>Entity = <Company>.<Solution>.<Svc>.Domain.<Concept>;   // only when the concept clashes with a namespace

namespace <Company>.<Solution>.<Svc>.UseCases;

/// <summary>
/// <The business need, in one sentence.>
/// </summary>
[Export, Scoped]
public sealed class <Verb><Concept>(I<Concept>Persistence persistence)
{
    public async Task<Result<<Concept>Entity>> <Verb><Concept>Async(string name, int? license, CancellationToken cancellationToken = default)
    {
        // 1. read the input   2. drive the domain   3. persist   4. log a failure once
    }
}
```

- **`[Export, Scoped]`**: picked up by the generated `services.RegisterUseCasesTypes()`; scoped, like the ports (a `DbContext` is scoped). No manual DI registration.
- **Dependencies are ports only** (`I<Concept>Persistence`, `I<Thing>Provider`), injected by the primary constructor. Never a `DbContext`, `HttpClient`, `IConfiguration` or `System.Environment` call: those are behind a port so the use case stays unit-testable.
- **One public method `<Verb><Concept>Async`** returning `Task<Result<T>>` (or `Task<Result>` when there is nothing to return), taking a `CancellationToken` last and passing it to every port call.
- **Input is primitives** (`string`, `int?`, `Guid`) or, above ~3 of them, a `sealed record <Verb><Concept>Command` next to the use case. The transport maps its wire type to those primitives; **the use case parses them**, so validation is identical for gRPC, REST and jobs, and it is unit-tested once.
- **Output is a domain type** (the root, a value, a domain read model). Never a proto message or DTO: mapping to the wire is the transport's job.
- **No business `throw`, no `try/catch`.** Failures are `Result`s. An exception is a bug or an outage; it propagates, and the transport turns it into a generic 500 with the activity id (see "Exceptions").

## 2. The two toolboxes and what each is for

The chain reads like the business need only when each call does the job it is made for. Arc4u.Results provides two families, and the difference between them is the whole point:

- **Steps** (`Then`, `Ensure`, `EnsureNotNull`, `Compensate`, `Recover`) **take a result and produce a new one.** A step that fails stops the chain, and its errors reach the caller.
- **Actions** (`OnSuccess*`, `OnFailed`, `LogIfFailed`) **run code that cannot fail and return the result they received, unchanged.** Logging, publishing a notification, filling a cache, setting a variable.

The steps, `Match` and the compile-time checks below come with a recent Arc4u.Results 9.0 preview (see its CHANGELOG). If `Then` does not resolve, the solution references an older package: tell the user, and in the meantime write `Bind` (with `using FluentResults.Extensions;`) for `Then` / `ThenAsync`, and `Bind(v => v.Method().ToResult(v))` for `Ensure` (named `Check` in some earlier previews). Every overload and its exact behaviour is in the `result-extensions` skill.

| Need | Use | From |
|---|---|---|
| Next step that can fail, depends on the previous value; the chain continues with **its** result (and its value, which can be of another type) | `Then(v => …)` when the step returns a `Result`; `ThenAsync(v => …)` when it returns a `Task<Result>` | Arc4u.Results |
| Step that can fail but whose own result carries no value (a business method on the root): **keep** the current value | `Ensure(v => v.DoSomething(…))` / `EnsureAsync(…)` | Arc4u.Results |
| A successful result whose value is `null` must be a failure (not found) | `EnsureNotNull(() => error)` | Arc4u.Results |
| After a failure, run a clean-up that can itself fail; the result stays failed, with the clean-up errors added | `Compensate(errors => …)` / `CompensateAsync(…)` | Arc4u.Results |
| After a failure, replace it with a fallback (cache, default); when the fallback fails too, both errors are kept | `Recover(errors => …)` / `RecoverAsync(…)` | Arc4u.Results |
| Turn the final result into another type (a response, a message) | `Match(onSuccess, onFailed)` / `MatchAsync(…)` | Arc4u.Results |
| Transform a success value, cannot fail | `Map(v => …)` | FluentResults (`using FluentResults.Extensions;` on a `Task<Result<T>>`) |
| Validate several inputs and report **all** failures at once | `Result.Merge(r1, r2, …)` | FluentResults |
| Guard on a condition | `Result.FailIf(cond, error)` / `Result.OkIf(cond, error)` | FluentResults |
| Call third-party code that throws for an *expected* failure | `Result.Try(() => …, ex => error)` | FluentResults |
| Action on success that cannot fail (log, publish, audit, set a variable) | `OnSuccess` / `OnSuccessNotNull` / `OnSuccessNull` (+ `…Async`) | Arc4u.Results |
| Action on failure, or collect the errors of independent steps elsewhere | `OnFailed(errors => …)` / `OnFailed(globalResult)` (+ `OnFailedAsync`) | Arc4u.Results |
| Log a failure through the configured `IResultLogger` | `LogIfFailed()` | Arc4u.Results on `Task<Result>`, FluentResults on `Result` |

`Then` is FluentResults' `Bind` under the name of the Arc4u chain, available on `Result`, `Result<T>`, `Task<…>` and `ValueTask<…>`. Use `Then` in new code: the chain then reads in one vocabulary and needs no `FluentResults.Extensions`.

Rules that follow from how they are implemented:

- **An action never changes the result, and the compiler enforces it.** Passing a callback that returns a result to `OnSuccess*` / `OnFailed` (or to their `…Async` twins, when the task produces a result) is a compile error (`CS0619`, "the result of the callback, and its errors, would be discarded"). The message names the step to use instead: `Then`, `Ensure`, `Compensate` or `Recover`. To discard a result on purpose, write a statement lambda: `x => { Step(x); }`.
- **A step short-circuits**: once a step fails, the following `Then` / `Ensure` / `Map` lambdas are skipped and the errors flow to the end. Write the steps in business order and let the chain carry the failure; don't test `IsFailed` after each step.
- **Every step keeps the reasons of the previous ones.** The final result carries the successes and errors of every step that ran, in order, so nothing a step reported is lost.
- **`Then` or `ThenAsync` is decided by what the callback returns**, not by the receiver. `Then` also works on a `Task<Result<T>>` (it awaits it first); a callback returning `Task<Result>` needs `ThenAsync` (`Then(t => repo.UpdateAsync(t))` does not compile). The same goes for `Ensure` / `EnsureAsync`, `Compensate` / `CompensateAsync`, `Recover` / `RecoverAsync`, `Match` / `MatchAsync`.
- **Sync name ⇒ sync callback.** `OnSuccess(async x => …)` does not compile either (it would run as `async void`). Use `OnSuccessAsync` / `OnSuccessNotNullAsync` / `OnFailedAsync` and await the chain. Every `…Async` method takes a callback returning a `Task`: adapt a `ValueTask` with `.AsTask()` or `async x => await …`.
- **`await` the whole chain once, with `.ConfigureAwait(false)` at the end** (the analyzers require it). Chaining on `Task<Result<T>>` works without intermediate awaits.
- **`result.Value` throws on a failed result.** Read `ValueOrDefault`, or only read the value inside the callbacks of the chain.
- **No exception becomes a `Result` by itself.** An exception thrown in any callback propagates. Only `Result.Try` converts one.

## 3. Choosing the error

The error type decides what the client receives. `Arc4u.AspNetCore.Results` (`ToProblemDetails`) and `Arc4u.AspNetCore.gRpc` (`ToRpcException`) read the errors of a failed result **in this order, and the first category found wins**:

| Business situation | Return | REST | gRPC |
|---|---|---|---|
| Unexpected technical failure | an `ExceptionalError` (only via `Result.Try`), or let the exception propagate | 500, generic message + activity id; details only in the log | `Internal` |
| Input breaks a rule of a value object / root | `ValidationError` — what `Parse` returns via `ToResultErrors()`; `ValidationError.Create(msg).WithCode(code).WithSeverity(…)` for a rule of the use case | 422 `ValidationProblemDetails`, messages grouped by severity | `InvalidArgument` + the messages in the status details |
| Something the caller asked for is not there | `ProblemDetailError.Create(detail).WithTitle(…).WithStatusCode(404)` | 404 | `NotFound` |
| State conflict (already exists, concurrent change) | `ProblemDetailError …WithStatusCode(409)` | 409 | `Aborted` |
| Precondition of the business process not met | `ProblemDetailError …WithStatusCode(412)` | 412 | `FailedPrecondition` |
| Caller not allowed for this particular item | `ProblemDetailError …WithStatusCode(403)` | 403 | `PermissionDenied` |
| Anything else | plain `Result.Fail("…")` | 400 | `InvalidArgument` |

Consequences:

- **Pick a typed error in a use case.** A plain `Result.Fail("…")` is always a 400; it's acceptable only when 400 is what you mean.
- **Validation errors hide everything else.** A result carrying both a `ValidationError` and a `ProblemDetailError` is rendered as 422. Validate first, and stop (the chain does) before doing work that can fail differently.
- **Only the first `ProblemDetailError` is rendered.** Return one per failure; several validation messages are fine, several problem details are not.
- **`Title`, `Detail`, codes and metadata are visible to the client**: business wording, no stack traces, SQL or internal ids of other systems. Use `Severity.Warning` / `Severity.Info` on a `ValidationError` for messages that aren't blocking but must be shown.
- Use `StatusCodes.*` constants (`Microsoft.AspNetCore.Http`) only if the UseCases project already references ASP.NET; otherwise write the number and a comment (`.WithStatusCode(404) // Not Found`) rather than adding a web dependency to the use cases.

## 4. Orchestration patterns

### Create: parse every input, then create, then save

```csharp
public async Task<Result<ContractEntity>> RegisterContractAsync(string name, int? license, CancellationToken cancellationToken = default)
{
    // Parse every input before stopping, so the caller sees all its mistakes at once, not one per call.
    var contractName = ContractName.Parse(name);
    var contractLicense = ContractLicense.ParseOptional(license);

    var input = Result.Merge(contractName, contractLicense);
    if (input.IsFailed)
    {
        return input.LogIfFailed().ToResult<ContractEntity>();
    }

    return await ContractEntity.Create(contractName.Value, contractLicense.Value)
        .ThenAsync(contract => persistence.SaveAsync(contract, cancellationToken))
        .LogIfFailed()
        .ConfigureAwait(false);
}
```

- `Result.Merge` keeps every `ValidationError`, so a 422 lists all invalid fields. Chaining the parses with `Then` would report only the first one; use `Then` for steps that depend on each other, `Merge` for independent checks.
- `.Value` is safe after the `IsFailed` guard; that guard is the one `if` a use case normally has.
- `ThenAsync` on a `Result<T>` returns a `Task<Result<U>>`, so the rest of the chain continues on the task without an intermediate `await`.

### Change: load, apply the business method, save

```csharp
public async Task<Result<ContractEntity>> ChangeContractLicenseAsync(Guid id, int? license, CancellationToken cancellationToken = default)
{
    var input = Result.Merge(ContractId.Parse(id), ContractLicense.ParseOptional(license));   // see "Before writing code" for ContractId.Parse
    // …guard as above, then:

    return await persistence.GetByIdAsync(contractId, cancellationToken)
        .Ensure(contract => contract.ChangeLicense(newLicense))             // the root's Result; the contract is kept
        .ThenAsync(contract => persistence.UpdateAsync(contract, cancellationToken))
        .LogIfFailed()
        .ConfigureAwait(false);
}
```

- The state change is **a method on the root that returns `Result`**; the use case only sequences load → change → save. If you find yourself writing an `if` about the concept's own state in the use case, that rule belongs in the root.
- `Ensure` runs the root's method and keeps the contract for `UpdateAsync` when it succeeds; when it fails, its errors end the chain. `Then(contract => contract.ChangeLicense(newLicense))` would continue with a plain `Result` and lose the contract.
- When the port returns `Result<ContractEntity?>` with `Ok(null)` for "not found", add the 404 right after the load:

  ```csharp
  return await persistence.GetByIdAsync(contractId, cancellationToken)
      .EnsureNotNull(() => ProblemDetailError.Create($"No contract with the id {id}.").WithStatusCode(404))   // Not Found
      .Ensure(contract => contract.ChangeLicense(newLicense))
      .ThenAsync(contract => persistence.UpdateAsync(contract, cancellationToken))
      .LogIfFailed()
      .ConfigureAwait(false);
  ```

### Query: absent means 404, not `Ok(null)`

```csharp
public Task<Result<ContractEntity>> GetContractAsync(Guid id, CancellationToken cancellationToken = default)
{
    return ContractId.Parse(id)
        .ThenAsync(contractId => persistence.GetByIdAsync(contractId, cancellationToken))
        .LogIfFailed();
}
```

A use case that looks up one item returns a failure (404 `ProblemDetailError`, from the port or the use case) when it is missing. `Ok(null)` forces every transport to invent its own "not found"; reserve it for values that are legitimately optional, which transports then handle with `Match(onSuccessNotNull, onSuccessNull, onFailed)`. Lists stream from the port (`IAsyncEnumerable<T>`) and are returned as `Result<IReadOnlyList<T>>` or passed through, never with a failure for "empty".

### Several independent steps: collect every failure

When steps don't depend on each other and the caller must see every failure (bulk import, a checklist of preconditions), accumulate into one result with `OnFailed(globalResult)`:

```csharp
var global = Result.Ok();

foreach (var line in lines)
{
    await ImportLineAsync(line, cancellationToken)
        .OnFailed(global)                // copies the errors of a failed step into global
        .ConfigureAwait(false);
}

return global.LogIfFailed();
```

`OnFailed(global)` adds to `global` in place (FluentResults `WithErrors`); `global` becomes failed as soon as one step fails. This is the only pattern where a use case keeps going after a failure: say in a comment why partial work is acceptable.

### Actions after success

```csharp
return await ContractEntity.Create(name, license)
    .ThenAsync(contract => persistence.SaveAsync(contract, cancellationToken))
    .OnSuccessNotNullAsync(contract => publisher.PublishAsync(new ContractRegistered(contract.Id), cancellationToken))
    .LogIfFailed()
    .ConfigureAwait(false);
```

The action runs only after a successful save and leaves the result untouched; `PublishAsync` returns a plain `Task`. When the call can fail and its failure must fail the use case, it returns a `Result` and is a step: `EnsureAsync(contract => publisher.PublishAsync(…))` keeps the contract as the value of the use case. Writing it in `OnSuccessNotNullAsync` does not compile, because its errors would be discarded.

### After a failure: clean up or fall back

```csharp
// The document was stored before the failing step: delete it, and report both failures if the delete fails too.
return await storage.UploadAsync(document, cancellationToken)
    .ThenAsync(uri => persistence.SaveAsync(Attachment.Create(uri), cancellationToken))
    .CompensateAsync(_ => storage.DeleteAsync(document.Name, cancellationToken))
    .LogIfFailed()
    .ConfigureAwait(false);

// The rate service is down: answer with the last known rate instead.
return await rates.GetAsync(currency, cancellationToken)
    .RecoverAsync(_ => cache.GetLastRateAsync(currency, cancellationToken))
    .LogIfFailed()
    .ConfigureAwait(false);
```

- `Compensate` keeps the result failed: the caller still learns that the use case failed, and an error of the clean-up is added, not lost.
- `Recover` replaces the failure: use it only when the fallback is a correct business answer. When the fallback fails too, the result carries both errors.

### Exceptions

- Default: don't catch. The transport produces a 500 with the activity id, and the exception is logged with its stack.
- A third-party call that throws for an **expected** business case (a parser, an SDK throwing "not found"): wrap only that call, and translate it into the business error:

  ```csharp
  var parsed = Result.Try(() => Iban.Parse(raw), _ => ValidationError.Create("The IBAN is not valid.").WithCode("IBAN_INVALID"));
  ```

  Keep the lambda to the single call that can throw; a broad `Result.Try` around a whole workflow hides bugs as business errors.

## 5. Logging

- `Result.Setup(cfg => cfg.Logger = …IResultLogger)` is done once in the Host's `Program.cs`; Arc4u's `FluentLogger` then logs each error at its own level (a `ValidationError` at its severity, with its code; an `ExceptionalError` as an exception; anything else as error).
- **Call `LogIfFailed()` once per use case, at the end of the chain** (or on the early-return guard). Not after each step (duplicate lines), and not in the transport (it doesn't know the business context).
- Technical logging (`logger.Technical()…`) is for the Host and the adapters; a use case needs no `ILogger` unless the need has a business event worth tracing.

## 6. Tests (always)

Every use case gets `BE/<Svc>/Tests/<Solution>.<Svc>.UseCases.Tests/<Verb><Concept>Tests.cs`, in the style of `GetEnvironmentInfoTests`: xUnit `[Fact]`, AutoFixture with `AutoMoqCustomization`, ports frozen with `_fixture.Freeze<Mock<I…>>()`, the use case created with `_fixture.Create<…>()`, AwesomeAssertions, `// arrange / // act / // assert`.

Cover, at least:

| Case | Arrange | Assert |
|---|---|---|
| Success | ports return `Result.Ok(…)` (use `It.IsAny<…>()` and `.ReturnsAsync((T x, CancellationToken _) => Result.Ok(x))` to echo the root) | `IsSuccess`, the value's properties, the port was called once |
| Each invalid input | an input that breaks each value object rule | `result.HasError<ValidationError>().Should().BeTrue()`, **and** the persistence port was `Times.Never` called |
| All invalid inputs together | every input invalid | the number of `ValidationError`s equals the number of invalid inputs (proves `Merge`) |
| Each port failure | a port returns `Result.Fail(…)` / a `ProblemDetailError` | the use case fails with that error (`HasError<ProblemDetailError>(e => e.StatusCode == 404)`) and later steps were not called |

The domain objects are real (never mocked): they are pure and their validation is part of what the use case promises. Only ports are mocked. Run:

```bash
dotnet test BE/<Svc>/Tests/<Solution>.<Svc>.UseCases.Tests
```

## Final check

1. The class is `[Export, Scoped] public sealed`, in `<Company>.<Solution>.<Svc>.UseCases`, and depends only on ports.
2. One public `…Async` method returning `Task<Result<T>>` / `Task<Result>`, with a `CancellationToken` passed to every port call.
3. Every input goes through a value object `Parse` / `ParseOptional`; independent inputs are combined with `Result.Merge`; no `From` / `FromStored` outside the adapter.
4. Dependent steps are `Then` / `ThenAsync` (or `Map`); a business method of the root is chained with `Ensure`; "not found" from `Ok(null)` is `EnsureNotNull`; `OnSuccess*` / `OnFailed*` only run actions that cannot fail; `ThenAsync`, `EnsureAsync`… for a callback returning a `Task`, and no `async` lambda on a non-`Async` method.
5. Each failure has the error type that gives the right status (table in step 3); no business `throw`, no broad `try/catch`, no plain `Result.Fail` where a 404/409/412 was meant.
6. `LogIfFailed()` once per path, `.ConfigureAwait(false)` on the awaited chain.
7. Tests cover success, each validation failure (with the port never called), and each port failure.

Then build and test:

```bash
dotnet build BE/<Svc>/<Solution>.<Svc>.UseCases
dotnet test BE/<Svc>/Tests/<Solution>.<Svc>.UseCases.Tests
```

Fix new warnings as well as errors. If a transport must expose the use case, continue with the `grpc-service` skill. In the summary, list the files touched, any Domain change made or still needed (a missing `Parse` on an id, a port returning a plain error for "not found"), and the test results.
