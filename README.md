# Octo Platform Services

A consolidation service that hosts cross-cutting platform concerns for OctoMesh: the public `_configuration` discovery endpoint that external clients (Refinery Studio, Office Integration, PowerBI / Power Query) use to find every other OctoMesh service, read-only tenant / blueprint / service-drift observability endpoints, and (since Phase 4) ownership of the `System.UI` Construction Kit model and its service-managed blueprints. Picking up these concerns from the now-retired `octo-frontend-admin-panel`.

## Overview

`Meshmakers.Octo.Backend.PlatformServices` is an ASP.NET Core service that runs alongside the rest of the OctoMesh backend. It:

- Serves a tenant-scoped `_configuration` endpoint (`GET /{tenantId}/_configuration`) returning the 10-field `TenantConfigurationDto` (asset / bot / communication / reporting / mesh-adapter / AI service URLs, issuer, system tenant id, CrateDB admin URL, Grafana URL).
- Exposes read-only `/system/v1/...` controllers for tenant, blueprint, and service-drift observability (admin-only).
- Owns the `System.UI` CK model (on `ckLanguage: 2` since 2.12.0, AB#8601: every type and record stays `derivable: Any`, published under `ck-models/v3/` only) and applies the cockpit dashboards (the tenant cockpit board ships the octo-meshboard attention list and KPI widgets since `System.UI.TenantCockpit-1.1.0` and the per-user "Recently opened" widget since 1.3.0, AB#5558) + the cross-cutting `System.TenantMode` seed as service-managed blueprints on every tenant lifecycle event (consumes `PosCreateTenant` / `PosUpdateTenant` from the distribution event hub). `System.TenantMode-1.1.0` (AB#5497) seeds `PublishWorkloadObservability` / `PublishCkModelObservability = true`, so observability is on by default for every tenant; a higher embedded version rolls forward to all tenants on the next cold start.
- Ships the `System.UI/Folder` type and the `System.UI/FolderItem` association role (System.UI 2.10.0, AB#3444): folders of the Refinery Studio library (`Folder.Scope`, e.g. `Queries`; optional `Folder.SortOrder`), nested through the `System.UI/FolderParent` role (top-level folders have no parent), holding persistent queries through `FolderItem` (a query sits in at most one folder). RT import does not enforce the ZeroOrOne multiplicities of `FolderItem`/`FolderParent` — importers must not create duplicate memberships; deleting a folder does not cascade — clients move its subfolders and items up to the parent first.
- Ships the `System.UI/EntityForm` type (System.UI 2.8.0; 2.9.0 adds reference display attributes; System.UI 2.7.0 is the plain System 2.5 repin), which describes how the Refinery Studio lists, creates and edits entities of a CK type, and the service-managed blueprint `System.UI.EntityForms` that seeds the generic `form-default` (on `System/Entity`) plus the configuration forms (SFTP, Grafana, Discord, Loxone, E-Mail sender/receiver; since 1.1.0 also WeClapp, EDA, Energy Community; since 1.2.0 also SAP, Microsoft Graph, finAPI, Helm repository, service accounts, the three AI forms, tenant mode as singleton and tenant configuration; since 1.3.0 also the detail forms of adapters, pools, applications and data flows; since 1.4.0 their Helm repository picker shows URL and channel; 1.4.1 raises the System.UI floor to 2.9.0; 1.5.0 makes the adapter/application/pool forms work on System.Communication 3.x and 4.x — dual `ManagedBy`/`HostedBy` fields plus a `form-deployment-site` next to `form-pool`; 1.6.0 adds the "Resources" section — CPU and memory requests and limits — to the adapter and application forms; 1.8.7 (1.7.0 to 1.8.6 were never released) reworks the AI configuration form — optional API key, an Endpoint URL field, the provider endpoint in a Legacy section, help texts, temperature 0–2 (Anthropic accepts 0–1, OpenAI-compatible endpoints 0–2) — adds the MCP configuration form and checks the AI endpoint and MCP server URLs in the form) into every tenant. Tenants override a delivered form by creating their own `EntityForm` for the same type.

The service deliberately seeds **no identity data** — the dead `octo-admin-panel` OIDC client was removed alongside the legacy admin panel. See `docs/concepts/phase-4-system-ui-ownership.md` for the consolidation history.

## Published packages

The repository produces one NuGet package (the service host project itself is `IsPackable=false` and ships as a container image):

- **Meshmakers.Octo.ConstructionKit.Models.System.Ui** — the `System.UI` construction kit model owned by this service.

## Project structure

| Project | Description |
| --- | --- |
| `src/PlatformServices` | ASP.NET Core service host (not packable). |
| `src/SystemUiCkModel` | The `System.UI` construction kit model (packable). |
| `tests/PlatformServices.ContractTests` | Snapshot tests for the `TenantConfigurationDto` shape — CI fails on any field-set / property-name / trailing-slash drift. |

## Build

```bash
dotnet build Octo.PlatformServices.sln
```

For local development with monorepo-built dependencies, use the `DebugL` configuration (consumes packages from `../nuget`):

```bash
dotnet build Octo.PlatformServices.sln -c DebugL
```

## Test

```bash
dotnet test Octo.PlatformServices.sln
```

## Run locally

```bash
dotnet run --project src/PlatformServices/PlatformServices.csproj -c DebugL --urls=http://localhost:5024
curl http://localhost:5024/octosystem/_configuration
```

Configuration is environment-variable driven with the `OCTO_` prefix; the `PlatformServiceUrlsOptions` block under `OCTO_PLATFORMSERVICES__*` carries every downstream service URL the discovery endpoint hands out.

## Documentation

The complete OctoMesh documentation is available at https://docs.meshmakers.cloud.

## License

Released under the MIT License.
