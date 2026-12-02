# signora-migrate: the EF Core migration bundle plus an entrypoint that reads the password from a
# secret file (infrastructure.md §3). Build from the repository root: infrastructure/deploy/build.sh.

FROM mcr.microsoft.com/dotnet/sdk:10.0.404@sha256:046c6df62a10abcd536338aeefa0aba0faa63d028f35250e50ef62feb2a034db AS build
WORKDIR /src
COPY . .
# global.json pins the 10.0.1xx band, which MCR no longer ships; the image's SDK is newer. Same major, and
# the self-contained bundle and the published apps get the current runtime patch.
RUN sed -i 's/"latestPatch"/"latestFeature"/' global.json
# A self-contained bundle for the build host's architecture. The locked restore checks the packages against the lock file;
# the bundle then restores again for its runtime identifier, which a lock file without that identifier cannot check (NU1004).
RUN dotnet tool restore \
    && dotnet restore packages/shared/Signora.Core --locked-mode \
    && case "$(uname -m)" in x86_64) rid=linux-x64 ;; aarch64) rid=linux-arm64 ;; *) echo "unsupported architecture" >&2; exit 1 ;; esac \
    && dotnet ef migrations bundle --project packages/shared/Signora.Core --self-contained -r "$rid" -o /out/efbundle

FROM mcr.microsoft.com/dotnet/runtime-deps:10.0.15@sha256:79e0513834a4c614656507f698eb5f117918a87cbabb825f6b6421abd02f5259
WORKDIR /app
COPY --from=build /out/efbundle ./
COPY infrastructure/docker/migrate-entrypoint.sh ./entrypoint.sh
ENV DOTNET_EnableDiagnostics=0 HOME=/tmp DOTNET_BUNDLE_EXTRACT_BASE_DIR=/tmp/.net
USER app
ENTRYPOINT ["/app/entrypoint.sh"]
