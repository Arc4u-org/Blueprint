---
name: result-extensions
description: Reference for the Arc4u.Results package — the extension methods that chain FluentResults Result / Result<T> / Task<Result> / ValueTask<Result> values (steps Then / ThenAsync, Ensure / EnsureAsync, EnsureNotNull, Compensate / CompensateAsync, Recover / RecoverAsync; actions OnSuccess / OnSuccessNotNull / OnSuccessNull / OnFailed and their …Async twins; Match / MatchAsync; LogIfFailed), the errors ProblemDetailError and ValidationError with WithValidationError, and the result logger (AddResultLogger, FluentLogger). Use this whenever the user writes, reviews, fixes or explains code that combines results in any layer (domain, adapter, use case, gRPC / REST transport, job), picks the right overload, hits a CS0619 "callback returns a result" or "async callback on a synchronous method" compile error, wonders why errors are lost or a chain did not stop, or asks what Arc4u.Results offers — even if they only say "the Result chain", "OnSuccess", "Bind" or "FluentResults".
metadata:
  guidance-since: "2026.1"
---

# Arc4u.Results: chaining results

`Arc4u.Results` (namespace `Arc4u.Results`, `Arc4u.Results.Validation`, `Arc4u.Results.Logging`) extends FluentResults so a sequence of operations that can fail reads top to bottom without an `if` per step. It ships in the Arc4u 9.0 previews (`<Arc4uVersion>` in `Directory.Packages.props`); the source is [Arc4u.Results](https://github.com/GFlisch/Arc4u/tree/master/src/Arc4u.Results). If what follows disagrees with the package the solution references, follow the package and tell the user.

This skill is the **API reference**. How a use case orchestrates the domain with it, which error a business failure returns, and how it is tested is in the `use-case` skill.

## The one distinction that matters

Every method is either a **step** or an **action**:

| | Steps | Actions |
|---|---|---|
| Methods | `Then`, `Ensure`, `EnsureNotNull`, `Compensate`, `Recover` (+ `…Async`) | `OnSuccess`, `OnSuccessNotNull`, `OnSuccessNull`, `OnFailed` (+ `…Async`), `LogIfFailed` |
| Callback | returns a `Result` (it can fail) | returns `void` / `Task` (it cannot fail) |
| Returns | a **new** result: the reasons of the previous one followed by those of the callback | the result it received, **unchanged** |
| Use for | the next business operation, a guard, a clean-up, a fallback | logging, publishing, caching, setting a variable, collecting errors |

`Match` / `MatchAsync` ends a chain: it turns the result into something else (a response, a DTO, a message).

Two compile-time guards keep the distinction honest (both are `[Obsolete(error: true)]` overloads, so the build fails with `CS0619` and a message that names the fix):

1. **A callback returning a result passed to an action** (`OnSuccess(v => v.Rename(name))`) — its errors would be lost. Use a step (`Ensure`, `Then`, `Compensate`, `Recover`), or a statement lambda `v => { v.Rename(name); }` to discard it on purpose.
2. **An async callback passed to a non-`Async` method** (`OnSuccess(async v => await …)`) — it would run as `async void`. Use the `…Async` twin and await the chain.

## Receivers and the Async suffix

Every method exists on `Result`, `Result<T>`, `Task<Result>`, `Task<Result<T>>`, `ValueTask<Result>` and `ValueTask<Result<T>>` (the `NotNull` / `Null` variants and `EnsureNotNull` only where there is a value). So a chain continues on a task without intermediate `await`s.

**The suffix is decided by the callback, never by the receiver**:

- No suffix → synchronous callback. `Then` on a `Task<Result<T>>` awaits it, then calls a sync callback.
- `…Async` → the callback returns a `Task` / `Task<Result…>`. Always returns a `Task` (or `ValueTask` on a `ValueTask` receiver) that must be awaited; nothing ever blocks.
- A callback returning a `ValueTask` is adapted with `.AsTask()` or `async x => await …` (a `Func<ValueTask>` overload would make every async lambda ambiguous).

`await` the whole chain once, at the end, with `.ConfigureAwait(false)`.

## Steps

### `Then` / `ThenAsync` — the next operation

```csharp
Result<Order> order = Customer.Parse(raw)
    .Then(customer => Order.Create(customer, lines));          // Result<Customer> → Result<Order>

Task<Result<Order>> saved = Order.Create(customer, lines)
    .ThenAsync(o => repository.SaveAsync(o, ct));              // callback returns Task<Result<Order>>
```

- FluentResults' `Bind` under the Arc4u name, for every receiver; prefer it in new code (no `using FluentResults.Extensions;` needed).
- Runs only on success; the chain continues with **the callback's result and value** (any type, or no value: `Func<T, Result>` gives a `Result`).
- On failure the callback is skipped and the errors flow on. On success the new result carries the reasons of both, in order.
- Overloads: `Func<Result>`, `Func<Result<TNew>>` (on `Result`), `Func<T, Result>`, `Func<T, Result<TNew>>` (on `Result<T>`), and the `Task<…>` versions for `ThenAsync`.

### `Ensure` / `EnsureAsync` — a check that keeps the value

```csharp
return await repository.GetByIdAsync(id, ct)                   // Task<Result<Template>>
    .Ensure(template => template.Rename(name))                 // Result: template kept on success
    .ThenAsync(template => repository.UpdateAsync(template, ct))
    .ConfigureAwait(false);
```

- Only on `Result<T>` receivers. The callback is `Func<T, IResultBase>` (any result); its **value is ignored**, the original value is kept when it succeeds.
- When it fails, the result fails with its errors (no value). Reasons of both are kept.
- Use it for a business method of an aggregate that returns `Result`, a guard (`v => Result.FailIf(v.IsLocked, …)`), an authorization check. `Then(v => v.Rename(name))` would continue with a plain `Result` and lose `v`.
- `EnsureAsync` takes `Func<T, Task<TResult>> where TResult : IResultBase`.
- Some earlier previews called it `Check` / `CheckAsync`; it is now `Ensure`.

### `EnsureNotNull` — `Ok(null)` becomes a failure

```csharp
Task<Result<Template>> template = repository.FindAsync(id, ct)          // Task<Result<Template?>>
    .EnsureNotNull(() => ProblemDetailError.Create($"No template {id}.").WithStatusCode(404));
```

- On `Result<T?>`; returns `Result<T>` typed as not nullable, so the rest of the chain needs no `!`.
- The error factory (`Func<IError>`) is only called when the value is `null`. A failed result keeps its errors.
- A nullable **value type** (`int?`) comes back as is, still nullable.

### `Compensate` / `CompensateAsync` — clean up after a failure

```csharp
return await storage.UploadAsync(file, ct)
    .ThenAsync(uri => repository.SaveAsync(Attachment.Create(uri), ct))
    .CompensateAsync(errors => storage.DeleteAsync(file.Name, ct))      // undo the upload
    .ConfigureAwait(false);
```

- Runs only on failure, receives `IReadOnlyCollection<IError>`, returns any result.
- The result **stays failed** whatever the clean-up returns; the clean-up's reasons (an error included) are appended, so neither failure is lost.
- A success passes through untouched (and keeps its value).

### `Recover` / `RecoverAsync` — replace a failure with a fallback

```csharp
return await rates.GetAsync(currency, ct)
    .RecoverAsync(errors => cache.GetLastRateAsync(currency, ct))
    .ConfigureAwait(false);
```

- Runs only on failure. The callback returns the **same** result type (`Result` or `Result<T>`).
- Fallback succeeds → its result is returned and the original errors are dropped (the failure is handled). Fallback fails → both sets of reasons are kept.
- Use only when the fallback is a correct answer; otherwise `Compensate`.

## Actions

All return the received result unchanged, so they can be placed anywhere in a chain. An exception thrown by the callback propagates.

| Method | Runs when | Callback shapes |
|---|---|---|
| `OnSuccess` | success | `Action`, `Action<T>` |
| `OnSuccessNotNull` | success and value not `null` | `Action`, `Action<T>` |
| `OnSuccessNull` | success and value `null` | `Action` |
| `OnFailed` | failure | `Action<IReadOnlyCollection<IError>>` |
| `OnFailed(globalResult)` | failure | copies the errors into `globalResult` (`Result` or `Result<TGlobal>`) in place |
| `…Async` twins | same | `Func<Task>`, `Func<T, Task>`, `Func<IReadOnlyCollection<IError>, Task>` |

```csharp
var result = await GetOrderAsync(id)
    .OnSuccessNotNull(order => logger.Technical().LogInformation($"Order {order.Id} found."))
    .OnSuccessNull(() => metrics.Miss())
    .OnSuccessNotNullAsync(order => publisher.PublishAsync(new OrderRead(order.Id), ct))
    .LogIfFailed()
    .ConfigureAwait(false);
```

Collecting the errors of independent operations — the only pattern that keeps going after a failure:

```csharp
var global = Result.Ok();
foreach (var line in lines)
{
    await ImportAsync(line, ct).OnFailed(global).ConfigureAwait(false);   // global becomes failed on the first error
}
return global;
```

If the side effect can fail and that failure must fail the chain, it is not an action: make it return a `Result` and use `Ensure` / `EnsureAsync` (keeps the value) or `Then`.

## `Match` / `MatchAsync` — end the chain

```csharp
string message = await UpdateAsync(id, name)
    .Match(() => "Template updated.", errors => $"Not updated: {errors.First().Message}")
    .ConfigureAwait(false);

IResult response = await GetAsync(id)                          // Task<Result<Template?>>
    .Match(t => Results.Ok(t.ToDto()), () => Results.NoContent(), errors => Results.Problem(…))
    .ConfigureAwait(false);
```

- Exactly one callback is called; `Match` returns what it produces (`TOut`), so no variable is assigned from inside a callback.
- Forms: `(onSuccess, onFailed)` on `Result`; `(onSuccess(T), onFailed)` on `Result<T>`; `(onSuccessNotNull(T), onSuccessNull, onFailed)` on `Result<T?>`.
- `MatchAsync` takes callbacks returning `Task<TOut>` (all of them).
- For transports, `Arc4u.AspNetCore.Results` (`ToProblemDetails`, `ToGenericMessage`, the `ActionResult` / `TypedResults` mappers) and `Arc4u.AspNetCore.gRpc` (`ToRpcException`) already map errors; use `Match` around them rather than re-implementing the mapping.

## Errors

### `ProblemDetailError` (`Arc4u.Results`)

```csharp
ProblemDetailError.Create("No contract with the id 42.")   // Detail (= Message)
    .WithTitle("Contract not found")
    .WithStatusCode(404)                                     // Not Found
    .WithType(new Uri("https://…/contract-not-found"))
    .WithInstance($"/contracts/{id}")
    .WithSeverity("Error")
    .WithMetadata("contractId", id);
```

Converts implicitly to a failed `Result` (`return ProblemDetailError.Create(…).WithStatusCode(409);` in a method returning `Result`). The status drives the transport mapping: REST status as is; gRPC 400→`InvalidArgument`, 401→`Unauthenticated`, 403→`PermissionDenied`, 404→`NotFound`, 409→`Aborted`, 412→`FailedPrecondition`, 422→`InvalidArgument`, 429→`ResourceExhausted`, 501→`Unimplemented`, 503→`Unavailable`, 504→`DeadlineExceeded`, anything else→`Internal`. Everything on it is visible to the client.

### `ValidationError` (`Arc4u.Results.Validation`)

```csharp
ValidationError.Create("The name is required.").WithCode("NAME_REQUIRED").WithSeverity(Severity.Warning);

result.WithValidationError("The name is too long.", "NAME_TOO_LONG", Severity.Error);   // on Result and Result<T>
```

`Severity` is `Error` (default), `Warning`, `Info`. Converts implicitly to a failed `Result`. Rendered as 422 `ValidationProblemDetails` (REST) / `InvalidArgument` (gRPC), and **takes precedence over any `ProblemDetailError`** in the same result. FluentValidation results become `ValidationError`s through `Arc4u.FluentValidation` (`ToResultErrors`, `ValidateWithResult`).

Which error to use for which business situation: see "Choosing the error" in the `use-case` skill. A plain `Result.Fail("…")` is a 400; an `ExceptionalError` (from `Result.Try`) is a 500 with a generic message.

## Logging

- **Register once** in the host: `services.AddResultLogger();` — registers `FluentLogger` as `IResultLogger` and a hosted service (inserted first) that calls `Result.Setup(cfg => cfg.Logger = …)`. Outside a host, call `serviceProvider.UseResultLogger()` after building the provider. Without either, `LogIfFailed` logs nothing.
- **`LogIfFailed(LogLevel logLevel = LogLevel.Error)`**: Arc4u adds it on `Task<…>` / `ValueTask<…>`; on `Result` / `Result<T>` it is FluentResults' own method. Returns the result unchanged.
- `FluentLogger` writes business logs: a `ValidationError` at the level of its `Severity` with its `Code`; an `IExceptionalError` as an exception; any other error at `logLevel`; then the non-error reasons (successes) at Information.
- Call it **once per chain, at the end** — every step keeps the reasons of the previous ones, so logging mid-chain duplicates lines.

## Rules that follow from the implementation

- **Short-circuit**: once a step fails, later `Then` / `Ensure` / `EnsureNotNull` callbacks are skipped; only `Compensate`, `Recover`, `OnFailed*`, `LogIfFailed` and `Match` react to a failure. Don't test `IsFailed` between steps.
- **Nothing is lost**: every step returns a new result with the reasons of the previous result followed by its own (except a successful `Recover`, which replaces the failure on purpose).
- **Independent checks are not a chain**: `Then` reports only the first failure. Validate several inputs with FluentResults' `Result.Merge(r1, r2, …)` so the caller sees every error.
- **No exception becomes a result**: an exception in any callback propagates. Only FluentResults' `Result.Try(() => …, ex => error)` converts one; keep it around the single call that throws for an expected reason.
- **`result.Value` throws on a failure**: read values inside callbacks, or use `ValueOrDefault`.
- **Every callback argument is null-checked** (`ArgumentNullException`).
- What FluentResults already does stays FluentResults: `Map` (transform a value, cannot fail), `Merge`, `FailIf` / `OkIf`, `Try`, `ToResult`, `HasError<T>()`, `WithError`, `WithSuccess`.

## Quick picker

| I want to… | Use |
|---|---|
| run the next operation that can fail, continue with its value | `Then` / `ThenAsync` |
| run an operation that can fail, keep the current value | `Ensure` / `EnsureAsync` |
| fail when a successful value is `null` | `EnsureNotNull(() => error)` |
| transform the value, cannot fail | `Map` (FluentResults) |
| validate several independent inputs | `Result.Merge` (FluentResults) |
| undo work after a failure, stay failed | `Compensate` / `CompensateAsync` |
| replace a failure with a fallback | `Recover` / `RecoverAsync` |
| side effect on success / on failure | `OnSuccess*` / `OnFailed` (+ `…Async`) |
| aggregate failures of independent operations | `OnFailed(globalResult)` |
| log the failure | `LogIfFailed()` once, at the end |
| produce a response / DTO / message | `Match` / `MatchAsync` |

## Final check when reviewing a chain

1. Every callback returning a `Result` is in a step, never an action (the build enforces it, but statement lambdas `{ …; }` that discard a result deserve a second look).
2. `…Async` exactly where the callback returns a `Task`; no `async` lambda on a non-`Async` method; `ValueTask` callbacks adapted with `.AsTask()`.
3. `Ensure` (not `Then`) when the value must survive a check; `EnsureNotNull` right after a lookup that returns `Ok(null)`.
4. Independent validations merged with `Result.Merge`, not chained.
5. Errors typed (`ValidationError`, `ProblemDetailError` with a status) so the transport returns the intended status.
6. One `LogIfFailed()` at the end, one `await … .ConfigureAwait(false)` for the whole chain, `AddResultLogger()` registered in the host.
