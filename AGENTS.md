# MutualFundConsolidated — Agent Notes

## Git workflow (user preference — always follow)

Never commit directly to `master`. For every change:

1. `git checkout -b feature/<short-name>` (from up-to-date `master`)
2. Commit with a concise message
3. `git push -u origin <branch>`
4. User merges the PR on GitHub, then sync: `git checkout master && git pull` and delete the merged branch (local + remote)

## Project layout

- `MutualFund.ConsolidatedAPI/` — .NET modular monolith (Auth, Investment, Nav, Scheme modules; API + Application layers per module)
- `MutualFundShell-Web/` — Angular shell app (portfolio, analytics, orders, family, schemes features)
- Other `MutualFund*-Web` apps — per-module UIs

## Common commands

- Backend build: `dotnet build MutualFund.ConsolidatedAPI/...sln` (or the .slnx)
- Frontend build: `cd MutualFundShell-Web && npx ng build`
- Frontend dev: `npx ng serve` → http://localhost:4200 (API at https://localhost:7187)

## Conventions

- Backend queries: plain scoped classes in `*.Application`, registered in that module's `DependencyInjection.cs`; controllers resolve investor scope via `TryResolveInvestorScope`.
- Frontend: standalone components, services in `core/services`, models in `core/models`.
