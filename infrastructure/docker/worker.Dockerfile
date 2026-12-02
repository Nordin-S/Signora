# signora-worker: the published Signora.Worker plus ffmpeg and libvips (infrastructure.md §4).
# Build from the repository root: infrastructure/deploy/build.sh does it from a tag.

FROM mcr.microsoft.com/dotnet/sdk:10.0.404@sha256:046c6df62a10abcd536338aeefa0aba0faa63d028f35250e50ef62feb2a034db AS build
WORKDIR /src
COPY . .
# global.json pins the 10.0.1xx band, which MCR no longer ships; the image's SDK is newer. Same major, and
# the self-contained bundle and the published apps get the current runtime patch.
RUN sed -i 's/"latestPatch"/"latestFeature"/' global.json
RUN dotnet publish apps/worker/Signora.Worker -c Release -o /out -p:RestoreLockedMode=true

FROM mcr.microsoft.com/dotnet/runtime:10.0.15@sha256:b409993d2fb32da00cc82f03e6fbeb3abd4abb8e85807f9b03672bcba3463e0c
RUN apt-get update \
    && apt-get install -y --no-install-recommends ffmpeg libvips-tools \
    && rm -rf /var/lib/apt/lists/*
# The same checks as the CI .NET job: HDR tonemapping needs zscale, the pipeline needs libx264
# and vips >= 8.15 (infrastructure.md §4.1). The build fails when the distribution's packages fall short.
RUN ffmpeg -hide_banner -filters | grep -q zscale \
    && ffmpeg -hide_banner -encoders | grep -q libx264 \
    && version=$(vips --version | sed -E 's/^vips-([0-9]+\.[0-9]+).*/\1/') \
    && echo "libvips $version" \
    && [ "$(printf '8.15\n%s\n' "$version" | sort -V | head -n1)" = "8.15" ]
# Scratch for originals and renditions (Media__ScratchPath). A named volume mounted here takes this ownership.
RUN mkdir /scratch && chown app:app /scratch
WORKDIR /app
COPY --from=build /out ./
ENV DOTNET_EnableDiagnostics=0 HOME=/tmp
USER app
ENTRYPOINT ["dotnet", "Signora.Worker.dll"]
