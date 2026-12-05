# signora-api: the published Signora.Api plus the SPA build in wwwroot (blueprint D2).
# Build from the repository root: infrastructure/deploy/build.sh does it from a tag.

FROM node:26.14.0-slim@sha256:0266f6c9d930c7e62881a56f737231ea23fc02b0e96703da0784a09032f71389 AS web
WORKDIR /src/apps/web
COPY apps/web/package.json apps/web/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY apps/web ./
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0.404@sha256:046c6df62a10abcd536338aeefa0aba0faa63d028f35250e50ef62feb2a034db AS build
WORKDIR /src
COPY . .
# global.json pins the 10.0.1xx band, which MCR no longer ships; the image's SDK is newer. Same major, and
# the self-contained bundle and the published apps get the current runtime patch.
RUN sed -i 's/"latestPatch"/"latestFeature"/' global.json
# Locked restore, like CI. The contract is generated and checked in CI, not here.
RUN dotnet publish apps/api/Signora.Api -c Release -o /out \
    -p:RestoreLockedMode=true -p:OpenApiGenerateDocuments=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0.15@sha256:8f53668f73aeeaa7a97b2306c11c982889bbb9e2f30f2054e791ebc42658aa1c
WORKDIR /app
COPY --from=build /out ./
COPY --from=web /src/apps/web/dist ./wwwroot
ENV DOTNET_EnableDiagnostics=0
# The base image sets ASPNETCORE_HTTP_PORTS=8080; appsettings.json "Urls" binds 8080 and 8081, and Kestrel warns about the override.
ENV ASPNETCORE_HTTP_PORTS=
USER app
ENTRYPOINT ["dotnet", "Signora.Api.dll"]
