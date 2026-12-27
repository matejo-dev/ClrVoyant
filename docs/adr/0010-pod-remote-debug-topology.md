# ADR-0010: Remote/POD debugging topology (sidecar)

- **Status:** Accepted
- **Date:** 2026-06-04

## Context

We want an agent to debug a .NET app running in Kubernetes. There are two distinct
links: **agent ↔ server** (can be remote) and **server ↔ target process** (cannot:
netcoredbg and ClrMD read the process locally via ptrace / `/proc`, with no network
attach). So the server must be co-located with the app.

## Decision

Run ClrVoyant as a **sidecar container in the same POD** as the app:

- **`shareProcessNamespace: true`** so the sidecar sees the app's process in
  `/proc` (enables `list_processes` → `debug_attach`).
- **`CAP_SYS_PTRACE`** on the sidecar so netcoredbg can attach and ClrMD can read
  `/proc/<pid>/mem` (see [0008](0008-cross-os-heap-read.md)).
- The agent reaches the sidecar over **HTTP + bearer**
  ([0009](0009-http-transport-mandatory-auth.md)), kept **cluster-internal**
  (ClusterIP + `kubectl port-forward`, never a public Ingress).
- The **app image must ship PDBs** for source-level debugging.

Artifacts: `deploy/Dockerfile` (publishes the server, which bundles netcoredbg for
all supported RIDs under `tools/netcoredbg/<rid>/`; the image uses its own arch),
`deploy/clrvoyant-sidecar.yaml`, `deploy/README.md`. The full data flow is in
`docs/remote-debugging-pod.md`.

## Consequences

- HTTP makes only the *agent* remote; the engine stays local to the target —
  validated by the Linux spike and the end-to-end `ServerSmoke`.
- Requires elevated POD settings (`shareProcessNamespace`, `SYS_PTRACE`) that
  hardened clusters drop by default — a deliberate, operator-granted capability.
- This is a **break-glass / non-prod** capability: an authenticated caller gets
  code execution in the POD. Governance lives in `docs/security.md`.

## Alternatives considered

- **ClrVoyant outside the POD, attach across the boundary** — impossible: no network
  attach for netcoredbg/ClrMD. Rejected.
- **Same container (app + debugger in one image)** — simplest PID namespace but
  couples debugger to the app image. Documented as an option; sidecar is the default
  for decoupling.
- **Ephemeral debug container** (`kubectl debug`) — attractive (no standing
  sidecar) but the process/PID-namespace and capability story is the same; a future
  variant, not the initial decision.

## Update (2026-11-25)

The topology is unchanged. The artefacts changed:

- `deploy/Dockerfile` builds on the .NET 10 SDK and ASP.NET Core 10 images and sets
  `CLRVOYANT_HTTP_URL=http://0.0.0.0:3001` explicitly (the server's own default is
  loopback, see [0009](0009-http-transport-mandatory-auth.md)).
- `deploy/clrvoyant-sidecar.yaml` no longer contains a placeholder token `Secret`: the
  Secret is created with `kubectl create secret`, so applying the manifest cannot
  deploy a known token. The image is pinned to an explicit version (`X.Y.Z` to be
  replaced; never `:latest`).
- The sidecar's `securityContext` enables `allowPrivilegeEscalation: false`, the
  `RuntimeDefault` seccomp profile and adds only `SYS_PTRACE`; it sets resource requests
  and a memory limit (starting points, not measurements).
- Running as non-root, dropping all capabilities and a read-only root file system are
  present only as a **commented, untested** block: for a non-root user the added
  capability is not in the effective set, so ptrace of a process owned by another uid is
  expected to fail. It has not been validated against a real attach.

## Update (2026-12-23): the sidecar image is built from the app's image

The decision (a sidecar, HTTP for the agent only) stands. The recipe did not work as written;
trying it between two containers showed why. The spike and `ServerSmoke` had debugged a program
the server launched itself, over stdio, in one container.

| Pod | `debug_attach` | Breakpoints |
|---|---|---|
| as shipped until 0.5.0 | fails, `0x80131c08` | - |
| plus a `/tmp` volume in both containers | works | never bind |
| plus the app's files at the same path | works | bind and hit |
| the same, with a .NET 8 app and only .NET 10 in the sidecar | fails, `0x80131c3c` | - |

The debugger reaches the runtime through pipes the runtime creates in `/tmp`, and opens the
app's assemblies, PDBs and exact runtime by the paths the app loaded them from. So:

- **The sidecar image is the app's image plus ClrVoyant** (`deploy/sidecar.Dockerfile`): files
  and runtime match by construction, for any app runtime version. The server brings its own
  .NET 10 under `/clrvoyant`, so nothing of the app's image is overwritten. The cost is one
  sidecar image per app image. This narrows the "decoupling" that made the sidecar the default
  above: the containers stay separate, the images do not.
- **`/tmp` is a volume shared by both containers.**
- **The sidecar runs as root.** With the commented non-root block and the app's uid, attach and
  breakpoints work and the Task tools fail (`kernel.yama.ptrace_scope=1`).
- **CI runs the whole session** (`scripts/smoke-sidecar.ps1`) on linux-x64, in containers that
  share what the pod shares. The manifest itself was tried once, on k3s 1.34, with .NET 8 and
  10 apps.

`CAP_SYS_PTRACE` is not what lets netcoredbg attach, as the decision above says: netcoredbg is
not a ptrace tracer. ClrMD's memory read needs it, and so does inspecting a process of another user.

Alternative considered: one generic sidecar image, with an init container copying the app into
a volume mounted in both at the same path. One image for all apps, but the runtime has to be
matched separately and the manifest is longer. Rejected.
