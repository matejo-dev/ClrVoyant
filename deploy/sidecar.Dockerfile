# The debug sidecar for ONE application image: that image plus ClrVoyant.
#
# Why it starts from the app's image: the debugger needs, inside the sidecar and at the same
# paths as in the app's container, (1) the app's assemblies and PDBs, or breakpoints never bind,
# and (2) the exact .NET runtime the app runs on, or the attach fails. Starting from the app's
# image gives both by construction. Rebuild it whenever the app image changes.
#
# Build (ClrVoyant's own image first, from deploy/Dockerfile; see README.md):
#   docker build -f deploy/sidecar.Dockerfile \
#     --build-arg CLRVOYANT_IMAGE=your-registry/clrvoyant:X.Y.Z \
#     --build-arg APP_IMAGE=your-registry/your-dotnet-app:X.Y.Z \
#     -t your-registry/your-dotnet-app-clrvoyant:X.Y.Z deploy
#
# The app image must be glibc based (Debian, Ubuntu, ...): netcoredbg has no musl (Alpine) build.
ARG CLRVOYANT_IMAGE
ARG APP_IMAGE
FROM ${CLRVOYANT_IMAGE} AS clrvoyant

FROM ${APP_IMAGE}
# Root, whatever user the app image sets: a non-root process does not get CAP_SYS_PTRACE in its
# effective set, and needs it to read the memory of a process of another user.
USER root
# The server runs on its own copy of .NET, outside the paths apps use, so the app's image may hold
# any runtime version (or none, for a self-contained app) and nothing of it is overwritten.
COPY --from=clrvoyant /usr/share/dotnet /clrvoyant/dotnet
COPY --from=clrvoyant /app /clrvoyant/server
# Not the app's directory: ASP.NET Core reads appsettings.json from the working directory, and the
# app's could move the server's endpoint.
WORKDIR /clrvoyant/server
# See Dockerfile: the token is supplied at deploy time, and the server refuses to start without it.
# NOTE: the ENV of the app's image applies to the server too. Startup hooks, profilers or Kestrel
# endpoints set there are best unset in the sidecar's `env`.
ENV CLRVOYANT_TRANSPORT=http \
    CLRVOYANT_HTTP_URL=http://0.0.0.0:3001
EXPOSE 3001
ENTRYPOINT ["/clrvoyant/dotnet/dotnet", "/clrvoyant/server/ClrVoyant.Server.dll"]
CMD []
