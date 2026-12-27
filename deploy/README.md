# Remote debugging in a POD

ClrVoyant can run **inside a Kubernetes POD** as a sidecar so an agent can debug a
.NET app running in the cluster. The manifest here was tried on k3s 1.34 (linux-x64) with
.NET 8 and .NET 10 apps: attach, breakpoint, `evaluate`, `list_tasks`. CI repeats the same
session without a cluster, in containers that share what the pod's containers share
([`scripts/smoke-sidecar.ps1`](../scripts/smoke-sidecar.ps1)). Not tried on arm64.

## What "remote" means here

Only the **agent ↔ server** link is remote (over HTTP). The debug engine is
**local** to the target:

```
  agent (laptop)  ──HTTP + bearer──►  ClrVoyant sidecar  ──netcoredbg/ClrMD──►  app process
  (outside cluster)   port-forward       (in the POD)        (same POD, same PID ns)
```

```mermaid
flowchart LR
    agent["agent (laptop)<br/>outside cluster"]
    subgraph pod["POD — same PID namespace"]
        side["ClrVoyant sidecar"]
        app["app process"]
    end
    agent -->|"HTTP + bearer<br/>(port-forward)"| side
    side -->|"netcoredbg / ClrMD<br/>(local)"| app
```

netcoredbg and ClrMD have no network attach — they read the app process locally.
So ClrVoyant must be **co-located with the app** (sidecar in the same POD, sharing
the PID namespace). HTTP transport is what lets the agent reach it from outside.

## Pieces

- **[Dockerfile](Dockerfile)** — builds the server's Linux image on the .NET 10 SDK and
  ASP.NET Core images: publishes the server and bundles the architecture-matching
  `netcoredbg` (linux-x64, or linux-arm64 when built with
  `docker buildx build --platform linux/arm64`). HTTP transport; no token baked in. The
  image sets `CLRVOYANT_HTTP_URL=http://0.0.0.0:3001` **explicitly**: the server's own
  default is loopback, and a sidecar is reached through the pod network (the server logs
  a warning for the non-loopback bind).
- **[sidecar.Dockerfile](sidecar.Dockerfile)** — builds the sidecar for **your** app: the app's
  own image plus ClrVoyant (with its own copy of .NET 10 under `/clrvoyant`, so the app's
  runtime is untouched). One per app image: rebuild it when the app image changes.
- **[clrvoyant-sidecar.yaml](clrvoyant-sidecar.yaml)** — a Deployment with
  `shareProcessNamespace: true`, the app container, the ClrVoyant sidecar with
  `CAP_SYS_PTRACE`, a `/tmp` volume mounted in both, and the auth token from a Secret that **you create** with
  `kubectl create secret` (the manifest ships no token, so applying it unedited
  cannot deploy a known one). It also sets `allowPrivilegeEscalation: false`, the
  `RuntimeDefault` seccomp profile and resource requests/limits (heap inspection
  is memory-hungry: size the memory limit to the app's heap). A stricter
  non-root / read-only-filesystem profile is included as a commented block, with what
  works and what does not: the Task tools fail with it.

**Pin the images by version.** The manifest uses `X.Y.Z` tags,
not `:latest`: a mutable tag lets the container that can attach to and evaluate
code in your app change silently on the next pull. Build and push an explicit
version tag and put it in the `image:` line.

## Requirements

The manifest and `sidecar.Dockerfile` meet the first four; if you write your own, each is needed.

1. **The app's files and its exact .NET runtime in the sidecar, at the same paths.** Without
   the app's assemblies and PDBs, breakpoints never bind; without its runtime version, the attach
   fails (seen with a .NET 8 app and a sidecar holding only .NET 10).
2. **A shared `/tmp`.** The runtime creates there the pipes the debugger connects to. Without
   it, `debug_attach` fails with `0x80131c08`. It is a volume mounted in both containers, so it
   hides what the app image has in `/tmp`.
3. **`shareProcessNamespace: true`**, so the sidecar sees the app's process.
4. **`CAP_SYS_PTRACE`** on the sidecar, which runs as root: ClrMD reads the app's memory for
   the Task tools. Neither this nor the shared namespace is granted by default, and a hardened
   cluster may refuse them.
5. **PDBs in the app image** — without `.pdb` files you get no source lines or
   locals (only native/IL-level). Ship a debug-friendly image.
6. **A glibc-based app image** (Debian, Ubuntu, not Alpine: netcoredbg has no musl build) with
   **.NET 8+**, on `linux-x64` or `linux-arm64`. Build both images for the app's architecture
   (`docker buildx build --platform linux/arm64`).

## What a session does to the app

- **While the debugger holds it at a stop, the app answers nothing**: requests hang and a
  liveness probe restarts it. Leave the probe out of the pod you debug, or give it time.
- **If the sidecar dies during a stop, the app stays frozen.** Restart the pod.
- **If `debug_attach` fails with `0x80004005`, restart the pod before trying again.**
  netcoredbg gives the attach a fixed 5 s, and a first attach on a busy node or a cold disk can
  take longer. The app was then left frozen, and a second attach failed too.

## Connect an agent

```sh
# 1) Build the server's image, then the sidecar for your app image; push the sidecar.
#    Explicit version tags, not :latest.
docker build -t your-registry/clrvoyant:X.Y.Z -f deploy/Dockerfile .
docker build -t your-registry/your-dotnet-app-clrvoyant:X.Y.Z -f deploy/sidecar.Dockerfile \
  --build-arg CLRVOYANT_IMAGE=your-registry/clrvoyant:X.Y.Z \
  --build-arg APP_IMAGE=your-registry/your-dotnet-app:X.Y.Z deploy
docker push your-registry/your-dotnet-app-clrvoyant:X.Y.Z

# 2) Create the auth Secret (a strong random token; the manifest contains none)
kubectl create secret generic clrvoyant-auth \
  --from-literal=token="$(openssl rand -hex 32)"

# 3) Put the two image names and tags in the manifest's `image:` lines, then apply
kubectl apply -f deploy/clrvoyant-sidecar.yaml

# 4) Forward the MCP port (keep it cluster-internal — no public Ingress)
kubectl port-forward deploy/my-app-with-debugger 3001:3001
```

Point your MCP client at the HTTP endpoint with the bearer token:

```json
{
  "mcpServers": {
    "clrvoyant-pod": {
      "type": "http",
      "url": "http://127.0.0.1:3001",
      "headers": { "Authorization": "Bearer <the-secret-token>" }
    }
  }
}
```

Then have the agent **attach to the app process**: in the shared PID namespace the
app is visible from the sidecar, so the agent calls `list_processes()` to find the
app's pid and `debug_attach(<pid>)` to attach to it. From there `set_breakpoint`,
`continue`, `list_tasks`, etc. behave as locally, except that the app's sources are not in the
sidecar: `set_breakpoint` with `content` has no file to search, so use
`set_function_breakpoint`, or `line` with the source path recorded in the PDB. Enabling
`set_auto_attach(true)` makes the sidecar discover .NET children via `/proc` too.

## Security posture (read before deploying)

An authenticated caller can attach a debugger, set breakpoints, and **evaluate
code** in the app process — i.e. arbitrary code execution in that POD. Therefore:

- The server **fails closed**: HTTP refuses to start without `CLRVOYANT_AUTH_TOKEN`.
  Failed authentications are logged with the caller's address (`auth -> denied
  remote=<address>`; behind `port-forward` that is the forwarder's address).
- The token gives full control of every debug session on the sidecar, with no per-caller
  identity. That includes `debug_launch` with arbitrary environment variables (for
  example `DOTNET_STARTUP_HOOKS`, which loads an assembly into the new process) and
  `list_processes`, whose command lines can contain secrets.
- Keep the endpoint **cluster-internal** (ClusterIP + `port-forward`, or mTLS).
  Do **not** expose it via a public Service/Ingress.
- The shipped manifest adds only `SYS_PTRACE` (it does not drop the other default
  capabilities) and enables `allowPrivilegeEscalation: false` and the `RuntimeDefault`
  seccomp profile. The sidecar runs as root; the non-root / drop-all-capabilities profile is
  left commented out because the Task tools fail with it.
- You build the image yourself from this repository. The release artefacts (the NuGet
  package) come with a `SHA256SUMS` file and a build-provenance attestation; how to
  verify them is in the supply-chain section of [docs/security.md](../docs/security.md).
- Treat this as a **break-glass / non-prod** capability; rotate the token by
  redeploying (it is read once at startup), and use a `NetworkPolicy` to restrict who
  can reach port 3001.
