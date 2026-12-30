# dotnet-app-template

A template repository for a C# service on .NET 10 with ASP.NET Core minimal APIs on the bnidp platform:
JSON logs, `/healthz`, `/readyz`, Prometheus metrics on a port of their own, one example route, a non-root image
without a shell for linux/amd64 and linux/arm64, Helm values for the platform chart and thin CI callers.

It is built and tested against LearnKube's
[Kubernetes production readiness checklist](https://learnkube.com/production-best-practices) of 40 items:
[what the template does, what the platform does and what is left to you](https://github.com/bnidp/platform/blob/main/docs/production-readiness.md).

## What is in it

| Path | What |
|---|---|
| `Service/` | The service. `Config`: every setting is a required environment variable. `Routes`: `/healthz`, `/readyz`, `/v1/hello`. `Observe`: limits, metrics, log line and request ID around all of them. `Server`: the two ports, limits of Kestrel; `/metrics` on `METRICS_PORT` only. `JsonLines`: the log. `Program`: start and shutdown. |
| `Containerfile` | Multi-stage: .NET SDK, then `dotnet/aspnet` on chiseled Ubuntu, both pinned by digest, user 65532. |
| `Directory.Packages.props`, `packages.lock.json` | Versions of the packages in one place, and their checksums. |
| `.editorconfig` | Every analyzer of the SDK is on and an error; the few that are off say why. |
| `licenses/` | Texts of the licences of the packages, for the image. |
| `deploy/values.yaml`, `values-{preview,staging,prod}.yaml` | Values of `charts/app`. No image tag, host or platform label: the platform provides them. |
| `mise.toml` | Tools and the tasks `dev`, `test`, `lint`, `fmt`, `image`, `conformance`. |
| `.github/workflows/` | `ci`, `preview`, `release` call the reusable workflows of `bnidp/.github`; `release-please` makes release PRs and starts `release`. |

Every setting `<NAME>` can come from a file that `<NAME>_FILE` names. Use that for secrets.

## Development

```sh
mise install && lefthook install
mise run dev          # PORT 8080, metrics on 9090
mise run test
mise run lint         # dotnet format, analyzers, osv-scanner, licences, toolchain match
mise run fmt
mise run lock         # after a change of the packages
mise run image        # linux/arm64 image <directory>:dev
mise run conformance  # the image, run as the platform runs it; needs docker
```

## A new app

Nothing in here has to be renamed. The platform creates the repository from this template when an app
enters its [catalog](https://github.com/bnidp/platform/blob/main/docs/onboarding.md): it sets the settings,
the label `preview` and `.github/CODEOWNERS`, which this template therefore does not have. The name of the
app is the name of the repository. The namespace is called `Service` in every app; rename it if you like.

Replace this README with your own. When `/v1/hello` goes, give the task `conformance` in `mise.toml` another
request of the app.

## A database

`database: {postgres: {}}` in `deploy/values.yaml` makes one. What the code needs is a diff in
[docs/database.md](docs/database.md): `git apply docs/database.md`.

## Traces

Every request but the probes has a span, and its lines in the log have the `trace_id`. The platform says where spans go
(`OTEL_EXPORTER_OTLP_ENDPOINT`); without that, as on a laptop, there are none. `Service/Traces.cs` makes them.
When the app calls another one, `HttpClient` hands the trace on by itself.
[Traces on the platform](https://github.com/bnidp/platform/blob/main/docs/contracts.md#traces).

## Resources

The request is the limit. It fits this template, not your app: measure, then set it. The heap may take 75% of it,
which .NET reads by itself. The garbage collector works with one heap and without a thread in the background; with
several CPUs and more than about 1 GiB try `ServerGarbageCollection` in `Service.csproj`. There is no CPU limit.

A request that takes too long ends when its `CancellationToken` does: take one in every handler and pass it on. The
analyzers complain when you forget to.

## The image

| Runtime | Compressed, MB | Known vulnerabilities, critical / high |
|---|---|---|
| framework-dependent on `aspnet:*-chiseled` (this) | 51 | 0 / 0 |
| the same on Azure Linux distroless | 61 | 0 / 0 |
| self-contained and trimmed on `runtime-deps:*-chiseled` | 23 | 0 / 0 |
| native AOT on `runtime-deps:*-chiseled` | 12 | 0 / 0 |

Idle, all of them take 13 to 28 MiB. Under load native AOT takes 14 to 24 MiB, the others 33 to 45.

Trimming and native AOT remove what no code names. Libraries that work with reflection then fail, some only when
they run, and the build cannot treat every warning as an error. An app whose libraries all support it can switch:
`PublishAot`, the SDK image `-aot` and the runtime image `runtime-deps`. It was measured with this template, but is
not what CI tests.

The image has no ICU and no time zones (`InvariantGlobalization`): text is compared and formatted the same way in
every culture, and `TimeZoneInfo` knows UTC only. An app that needs more takes the runtime image `-chiseled-extra`
and sets `InvariantGlobalization` to `false`.

## Delivery

- **Pull request**: `ci.yaml` runs `app-ci` (lint, tests, a render of `deploy/`, conformance) and
  `lint-workflows`. With the label `preview` (branches of this repository only), `preview.yaml` builds and
  signs `ghcr.io/bnidp/<app>:pr-<n>-<head sha>`.
- **main**: release-please opens a release PR. Merging it creates the tag `v<version>` and starts
  `release.yaml`.
- **Tag `v*`**: `app-release` builds both platforms, scans, signs and attests the image and only
  then publishes the tag. Kargo discovers the tag and promotes it; nothing here writes to `gitops`.

Commits follow [Conventional Commits](https://www.conventionalcommits.org/).
