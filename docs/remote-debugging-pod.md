# Remote debugging in Docker / Kubernetes

How ClrVoyant lets an agent debug a .NET app running in a container or POD. This is
the conceptual/architecture guide; the operational quickstart (commands, manifest,
image) lives in [`deploy/`](../deploy/README.md).

Decisions behind this: [ADR-0009](adr/0009-http-transport-mandatory-auth.md)
(HTTP+auth), [ADR-0010](adr/0010-pod-remote-debug-topology.md) (sidecar topology),
[ADR-0008](adr/0008-cross-os-heap-read.md) (Linux heap read).

## The one idea to get right: two separate links

```mermaid
flowchart LR
    agent["Agent (Claude)<br/>outside the cluster"]
    subgraph pod["POD — shared PID namespace"]
        app["app container<br/>.NET app + PDB"]
        subgraph side["clrvoyant sidecar"]
            srv["ClrVoyant server"]
            eng["netcoredbg + ClrMD"]
            srv --> eng
        end
    end
    agent -->|"LINK 1: HTTP + bearer<br/>(kubectl port-forward)"| srv
    eng -->|"LINK 2: debugger pipes in /tmp,<br/>memory reads (CAP_SYS_PTRACE)"| app
```

1. **Agent → MCP server** — over **HTTP** (with a bearer token). This is the link
   HTTP transport unlocks: the agent is on your laptop, the server is in the cluster.
2. **Server → debugged process** — netcoredbg and ClrMD have **no network attach**.
   netcoredbg talks to the app's runtime through pipes in `/tmp`; ClrMD reads the
   process's memory through the kernel. Both are *local*. So ClrVoyant must live **in the same POD** as the app.

Takeaway: **HTTP makes only the agent remote. The engine stays glued to the app.**
That is why the deployment is a sidecar — not ClrVoyant somewhere else reaching in.

## What the sidecar needs from the app

By default the containers of a POD share neither processes nor files: the sidecar would
not see the app's process at all. Five ingredients fix that:

| Ingredient | Why |
|---|---|
| `shareProcessNamespace: true` | One POD-wide PID namespace, so the sidecar sees the app in `/proc` (this is what makes `list_processes` work). |
| `/tmp` shared by both containers | The app's runtime creates there the pipes the debugger connects to. Without it, `debug_attach` fails (`0x80131c08`). |
| The app's files and .NET runtime in the sidecar, **at the same paths** | The debugger opens the app's assemblies and PDBs, and libraries of its exact runtime, by the paths the app loaded them from. Without the files, breakpoints never bind; without the runtime, the attach fails. This is why the sidecar image is built from the app's image. |
| `CAP_SYS_PTRACE` on the sidecar | The kernel asks for it when ClrMD reads the memory of a process that is not its child, or anything of a process of another user. Not granted by default; a hardened cluster may refuse it. |
| **PDBs in the app image** | Without `.pdb` there is no line↔IL map: no source breakpoints, no local variable names. The app image must be debug-friendly. |

## End-to-end flow

### A. Build the images

First the server's image, from [`deploy/Dockerfile`](../deploy/Dockerfile):
- `sdk` stage (.NET 10 SDK image): `dotnet publish` the server. Publish stages netcoredbg for **all
  supported RIDs** under `/app/tools/netcoredbg/<rid>/` (downloaded + SHA-256
  verified at publish time with built-in MSBuild tasks).
- `aspnet` runtime stage (HTTP needs the ASP.NET shared framework): copies the
  publish output and `chmod +x` the Linux launcher(s) — **no download here**.
  `NetcoredbgLocator` then picks the image's RID. Build arm64 with
  `docker buildx build --platform linux/arm64`.
- Sets `CLRVOYANT_TRANSPORT=http` and, explicitly, `CLRVOYANT_HTTP_URL=http://0.0.0.0:3001`.
  The server's own default is loopback; the sidecar is reached through the pod network,
  so the image opts in to all interfaces (the server logs a warning saying so, and the
  bearer token stays the gate). The **token is not baked in**: the server fails closed
  without `CLRVOYANT_AUTH_TOKEN`.

Then the sidecar's, from [`deploy/sidecar.Dockerfile`](../deploy/sidecar.Dockerfile): your app's
image plus the server and its own copy of .NET 10 under `/clrvoyant`. The app's files and
runtime are where they are in the app's container because it is the same image. It is rebuilt
with every app image.

### B. Deploy — [`deploy/clrvoyant-sidecar.yaml`](../deploy/clrvoyant-sidecar.yaml)
A `Deployment` with `shareProcessNamespace: true`, the `app` container, the
`clrvoyant` sidecar and a `/tmp` volume mounted in both, plus a ClusterIP `Service`. The token comes from a `Secret` **you
create** with `kubectl create secret` (the manifest contains none). The image lines
hold a version placeholder (`X.Y.Z`): pin the exact versions you built, never
`:latest`. The sidecar's `securityContext` adds only `SYS_PTRACE`, and sets
`allowPrivilegeEscalation: false` and the `RuntimeDefault` seccomp profile; it also
sets resource requests and a memory limit (starting points, not measurements). A
stricter non-root, drop-all-capabilities, read-only-filesystem profile is present only
as a commented block: with it attach and breakpoints work, and the Task tools fail.

### C. Create the Secret and connect the agent
```sh
kubectl create secret generic clrvoyant-auth \
  --from-literal=token="$(openssl rand -hex 32)"
kubectl apply -f deploy/clrvoyant-sidecar.yaml
kubectl port-forward deploy/my-app-with-debugger 3001:3001
```
```json
{ "mcpServers": { "clrvoyant-pod": {
    "type": "http",
    "url": "http://127.0.0.1:3001",
    "headers": { "Authorization": "Bearer <token>" }
}}}
```
The bearer middleware rejects anything without the right token with `401` (the
`Bearer` scheme is matched case-insensitively) and logs each refusal with the remote
address.

### D. The debug session (what the agent does)
1. `list_processes()` — sees processes in the shared PID namespace, with their command
   lines (which can contain secrets); finds the app's PID.
2. `debug_attach(<pid>)` — netcoredbg connects to the app's runtime and becomes the
   controller (can stop it, set breakpoints, step). On a busy node or a cold disk this can take
   longer than netcoredbg's fixed 5 s; the server then waits up to 30 s more for it to complete.
   If the call still fails that way, the app can be left frozen: restart the pod.
3. `set_function_breakpoint`, `continue`, `get_callstack`, `get_variables`, … — as local.
   The app's sources are not in the sidecar, so `set_breakpoint` cannot match a line by its
   `content` there.
4. `list_tasks` / `get_async_graph` — **ClrMD reads the heap passively**
   (read-only) *while netcoredbg holds the process*.

While the app is held at a stop it answers nothing: a liveness probe restarts it. If the
sidecar dies during a stop, the app stays frozen until the pod is restarted.

## The two-engine coexistence on Linux (the technical heart)

On Windows ClrMD takes a PSS snapshot (a frozen copy). That API is Windows-only,
and Linux allows only one ptrace tracer per process. The fear was that netcoredbg was
that tracer, and ClrMD couldn't read while it held the process. The Linux spike showed the
two coexist: the production path is `AttachToProcess(suspend:false)`, a read-only memory
read (`process_vm_readv`) with **no ptrace stop**. Measured since: netcoredbg is not a
ptrace tracer at all (`TracerPid` is 0 while it holds the process); it asks the runtime,
through ICorDebug
(see [ADR-0008](adr/0008-cross-os-heap-read.md) and `spike/linux/FINDINGS.md`).

## Security (read before deploying)

An authenticated caller can attach a debugger and **`evaluate` code** in the app
process — i.e. arbitrary code execution in that POD. Therefore:

- The server **fails closed** (no token → won't start). Outside the image it listens on
  loopback unless told otherwise; the image binds all interfaces for the pod network.
- The token gives full control of every debug session on that sidecar, including
  `debug_launch` with arbitrary `env` (for example `DOTNET_STARTUP_HOOKS`) and
  `list_processes` command lines; there is no per-caller identity.
- Keep the endpoint **cluster-internal**: ClusterIP + `port-forward` (or mTLS at an
  ingress). **Never** a public Service/Ingress.
- Treat it as **break-glass / non-prod**: rotate the token by redeploying (it is read
  once at startup), restrict reach to port 3001 with a `NetworkPolicy`.

Full threat model: [docs/security.md](security.md).

## Local-only Docker (no Kubernetes)

The server's image (from `deploy/Dockerfile`) runs as a plain container if you just want HTTP
transport locally:
```sh
TOKEN="$(openssl rand -hex 32)"   # keep it: the client needs it
docker run --rm -e CLRVOYANT_AUTH_TOKEN="$TOKEN" \
  -p 127.0.0.1:3001:3001 --cap-add=SYS_PTRACE your-registry/clrvoyant:X.Y.Z
```
The image listens on all interfaces inside the container; publish the port on
loopback only (`127.0.0.1:` above) unless you mean to expose it. Debugging a process
in *another* container needs what the pod needs: the sidecar image built from the app's
image, a shared PID namespace (`--pid=container:<id>`), the same volume on `/tmp` in both,
and `SYS_PTRACE`. [`scripts/smoke-sidecar.ps1`](../scripts/smoke-sidecar.ps1) does exactly this.
