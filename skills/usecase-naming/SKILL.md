---
name: usecase-naming
description: Naming convention for use-case classes (commands and queries) in the UseCases projects of an Arc4u guidance solution, and for the lookup methods of the domain services in the Domain projects (a Registry, Catalog or Removal class next to an aggregate). Use when creating, renaming or reviewing a use case — a class that changes state (Create/Update/Delete…) or reads it (Get/Find/List/Search) — or a domain-service method that reads aggregates, or when asked how a use case, its file, its method or its injected parameter should be named.
metadata:
  guidance-since: "2026.1"
---

# Use-case naming

Every use case is one class whose name says what it does, so a call site reads like a sentence:
`getProductById.GetAsync(id, ct)`, `createProduct.CreateAsync(request, ct)`.

No technical suffix: never `…Command`, `…Query`, `…Handler`, `…BL`, `…Service`. Never a `Query…` prefix either.

## Commands (change state)

A command is named `<Verb><DomainObject>[<Aspect>]` and **never contains the word `Command`** — not as a suffix, prefix or anywhere else in the class, file, parameter or test name.

e.g. `CreateProduct`, `DeleteCompany`, `UpdateCompanyBillingAddress`, `ResetUserLicenseKey`,
`AddUserContext`, `RemoveAllUserContextsFromCompany`.

| Wrong | Right |
|---|---|
| `CreateProductCommand` | `CreateProduct` |
| `UpdateCompanyNameCommand updateCompanyNameCommand` | `UpdateCompanyName updateCompanyName` |
| `CreateTemplateCommandTests` | `CreateTemplateTests` |

- The verb comes first and is the business action: Create, Update, Delete, Add, Remove, Reset, Synchronize…
- The domain object is the aggregate or entity acted on (`Product`, `Company`, `UserContext`), singular.
- `Update<DomainObject><Aspect>` when the command changes one aspect only (`UpdateContractName`).
- The method repeats the verb: `CreateAsync`, `UpdateAsync`, `DeleteAsync`.

## Queries (read state)

Choose the verb from **what is returned and what happens when nothing matches**:

| Verb | Returns | Nothing matches | Example |
|---|---|---|---|
| **Get**`<Entity>By<Key>` | `Result<T>`, exactly one | Failed result (not found) | `GetProductById` |
| **Find**`<Entity>By<Key>` | `Result<T?>`, zero or one | `null`, not an error | `FindUserByEmail` |
| **List**`<Entities>[Of<Scope>]` | collection (`IAsyncEnumerable<T>`, `Result<List<T>>`…), fixed or scoped by a parent | empty | `ListContractsOfCompany` |
| **Search**`<Entities>` | collection filtered by optional criteria and/or paged | empty | `SearchUsers(criteria)` |

Rules:

- **Find is never a collection.** In .NET `Find` means zero-or-one (`List<T>.Find`, `DbSet.Find`).
- **Get vs Find is a contract, not a style.** If callers treat "missing" as an error, it is `Get` and returns a failure; if "missing" is a normal outcome (uniqueness check, optional lookup), it is `Find` and returns `T?`. Do not return `T?` from a `Get`.
- **No `All`.** `ListProducts` already means all products.
- **Prepositions:**
  - `By<Key>` — the lookup key: `GetCompanyByName`, `FindAssetByLicenseProductVersion` (chain keys without `And`).
  - `Of<Scope>` — the owning parent that scopes the set: `ListUsersOfCompany`, `GetContractByNameOfCompany`.
  - `Via<Source>` — a non-default source or identity used to resolve it, last: `FindUserContextByLicenseViaCache`, `ListAssetsByProductVersionViaUser`.
  - Do not use `From`, `For`, `In`, `ForA…`.
- **Current-user queries** that read the identity from the token: `FindCurrentUser`, `GetCurrentUser`.
- **Method name is the verb only**, because the class already carries the key and scope: `GetAsync`, `FindAsync`, `ListAsync`, `SearchAsync`. Overloads take the different key types (`FindAsync(Guid)`, `FindAsync(UserId)`). A variant keeps the verb: `FindWithNoContentAsync`.
- `Exists<Entity>By<Key>` / `Count<Entities>` only for queries returning a bool or a number.

## Domain services (Domain projects)

A domain service (`CompanyRegistry`, `ContractRegistry`, `ProductCatalog`, `CompanyRemoval`…) holds the rules of
an aggregate that need the other aggregates. Its read methods follow the same Get / Find / List / Search contract
as the queries above, so `_catalog.GetAsync(id)` promises what `GetProductById.GetAsync(id)` promises.

- The class names the aggregate and the role, so the method is the **verb only**; the key is given by the
  parameter types, as overloads: `GetAsync(ProductId)`, `GetAsync(ProductName)`,
  `GetAsync(CompanyId, ContractName)`.
- `Get` fails when nothing matches (404); never `GetExisting…`: existing is what `Get` already means.
- A lookup of several keys where **every one must exist** is still a `Get`: `GetAsync(IReadOnlyCollection<ProductId>)`
  fails and reports each missing key. It is not a `List`, which returns an empty or partial collection, and
  never `GetAll…`.
- Commands keep their business verb: `RegisterAsync`, `RenameAsync`, `ChangeVatAsync`, `RemoveAsync`.

| Before | After |
|---|---|
| `ProductCatalog.GetExistingAsync(ProductId)` | `ProductCatalog.GetAsync(ProductId)` |
| `ProductCatalog.GetAllExistingAsync(ids)` | `ProductCatalog.GetAsync(ids)` |
| `ContractRegistry.GetExistingAsync(companyId, name)` | `ContractRegistry.GetAsync(companyId, name)` |

Persistence ports (`I…Persistence`) are not domain services: leave their methods (`GetByIdAsync` returning `T?`)
and the extension methods written on them as they are.

## File, parameter and test names

- File name = class name (`GetProductById.cs`); one use case per file.
- Injected parameter / field = camelCase class name: `GetProductById getProductById`, `ListProducts listProducts`.
- Test class = class name + `Tests` (`CreateTemplateTests`).

## Examples (before → after)

| Before | After |
|---|---|
| `CreateProductCommand.CreateAsync` | `CreateProduct.CreateAsync` |
| `QueryProductById.GetByIdAsync` → `Result<Product>` | `GetProductById.GetAsync` |
| `QueryProductByName.GetByNameAsync` → `Result<Product?>` | `FindProductByName.FindAsync` |
| `QueryAllProducts.GetAllAsync` | `ListProducts.ListAsync` |
| `QueryAllProductIn.GetAllAsync(ids)` | `ListProductsByIds.ListAsync(ids)` |
| `QueryUsersByCompany.GetUsersByCompanyAsync` | `ListUsersOfCompany.ListAsync` |
| `QueryContractByNameByCompany` | `GetContractByNameOfCompany` |
| `QueryUserContextFromCacheByLicense` | `FindUserContextByLicenseViaCache` |
| `QueryAssetsByProductAndVersionForACompanyFromUser` | `ListAssetsByProductVersionViaUser` |

## When renaming existing use cases

1. Decide Get vs Find from the actual return type and how callers handle "missing"; flag any `T?` that callers always treat as an error.
2. Rename class, file, injected parameters, `ILogger<T>` arguments, tests and docs together; leave persistence/repository interfaces (`I…Persistence.GetByIdAsync`) alone — they are not use cases.
3. Rename the public method declarations, then let the compiler find the call sites (errors CS1061/CS0103) instead of text-replacing method names that persistence interfaces share.
4. Build every target framework and run the UseCases tests.
