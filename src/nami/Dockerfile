# Base images are pinned by the digest of their multi-architecture index: the same Dockerfile builds linux/amd64 and
# linux/arm64 natively (NativeAOT does not cross-compile here). Move a tag and its digest together.
FROM oven/bun:1.5.0@sha256:01967713f1169462f5d7a800801b3371a1061262bb44b9425a9049cee5d8eed8 AS mcp
# The repository's layout: nami-mcp compiles skills/nami-debug/SKILL.md (src/nami.mcp/src/skills.ts) and its icon
# (src/nami.mcp/src/icon.ts) into itself.
WORKDIR /source/src/nami.mcp
COPY src/nami.mcp/package.json src/nami.mcp/bun.lock ./
RUN bun install --frozen-lockfile
COPY skills/ /source/skills/
COPY docs/assets/ /source/docs/assets/
COPY src/nami.mcp/ ./
RUN bun run build

FROM mcr.microsoft.com/dotnet/sdk:11.0.101@sha256:d50f6bd1a60bcc7a16eb0ea542e5663a7ddba5308a35f106c53e5c4465873831 AS build
WORKDIR /source
RUN apt-get update && apt-get install -y --no-install-recommends clang zlib1g-dev && rm -rf /var/lib/apt/lists/*
COPY . .
RUN dotnet publish src/nami/nami.csproj -c Release -o /app -nodeReuse:false -p:UseSharedCompilation=false
# Debug symbols stay out of the image: nami.dbg (the engine's native symbols, larger than the engine) and the
# .pdb files of its libraries. They go to the stage "symbols" below.
RUN mkdir /symbols && find /app -maxdepth 1 -type f \( -name '*.dbg' -o -name '*.pdb' \) -exec mv -t /symbols {} + \
    && test -s /symbols/nami.dbg
# The runtime image has no shell, so the data directory is made here and copied with its owner.
RUN mkdir /data

# The symbols of this build and nothing else, for whoever debugs a crash of the image's engine:
#   docker build -f src/nami/Dockerfile --target symbols --output type=local,dest=symbols .
# The container workflow archives them with every image it builds. The default target, the image, does not hold them.
FROM scratch AS symbols
COPY --from=build /symbols /

# Ubuntu 26.04 chiseled: glibc, libgcc and libstdc++ (all that the engine, Bun and libduckdb.so load), no shell, no
# package manager, user app (1654). Not -extra: the engine runs with InvariantGlobalization and reads no time zone.
FROM mcr.microsoft.com/dotnet/runtime-deps:11.0.1-resolute-chiseled@sha256:35afbb04b2c3bef1648e794eec329de7124c1bc492fcfd3e600dbd704e5e8f90
# /app and everything in it belong to root, so the process (user app) can read and run its engine and AOT-compiled
# MCP host (`nami-mcp`, which also serves `--healthcheck`) but not replace them. COPY makes the directory: WORKDIR
# would make it for the user this base image runs as, and the owner of a directory renames and removes what is in it.
COPY --from=build --chown=0:0 /app /app
COPY --from=mcp --chown=0:0 /source/src/nami.mcp/dist/nami-mcp /app/nami-mcp
WORKDIR /app
# A fresh named volume mounted here takes this directory's owner, so the store is writable without root.
COPY --from=build --chown=1654:1654 /data /data
# ASPNETCORE_HTTP_PORTS: the base image sets 8080 for ASP.NET Core's default listener; the engine binds its own
# two, and Kestrel warned at every start that it overrides the address.
ENV NAMI_BIND_ADDRESS=0.0.0.0 NAMI_DATA_PATH=/data/nami.duckdb NODE_ENV=production \
    ASPNETCORE_HTTP_PORTS=
EXPOSE 4318 4317 5100
USER app
HEALTHCHECK --interval=30s --timeout=5s --start-period=30s --start-interval=2s --retries=3 \
  CMD ["/app/nami-mcp", "--healthcheck"]
ENTRYPOINT ["/app/nami-mcp", "--engine", "/app/nami"]
