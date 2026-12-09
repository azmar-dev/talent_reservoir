# talent-reservoir-api: ASP.NET Core API + the React build served from wwwroot. Build context: repo root.
# Base images are pinned by digest (doc 06 §9); bump them deliberately (Renovate).
ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0@sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff
ARG RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet:10.0@sha256:446dbac5f41166b69462c29c109999b5bfc893993c4fe112cfe4a25e953272c5
ARG NODE_IMAGE=node:22-alpine@sha256:1314fb30ec37592d5845e5a160d522c0e680972aa534549940b8d73bde88481a

FROM ${NODE_IMAGE} AS web
RUN corepack enable
WORKDIR /web
COPY web/package.json web/pnpm-lock.yaml web/pnpm-workspace.yaml ./
COPY web/tools/openapi-gen/package.json tools/openapi-gen/
# Only the app's own dependencies (tools/openapi-gen is a dev-time generator).
RUN pnpm install --frozen-lockfile --filter @talent-reservoir/web
COPY web/ ./
RUN pnpm build

FROM ${SDK_IMAGE} AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props .editorconfig TalentReservoir.sln ./
COPY src/TalentReservoir.Domain/*.csproj src/TalentReservoir.Domain/
COPY src/TalentReservoir.Application/*.csproj src/TalentReservoir.Application/
COPY src/TalentReservoir.Infrastructure/*.csproj src/TalentReservoir.Infrastructure/
COPY src/TalentReservoir.Api/*.csproj src/TalentReservoir.Api/
RUN dotnet restore src/TalentReservoir.Api/TalentReservoir.Api.csproj
COPY src/ src/
COPY prompts/ prompts/
COPY schemas/ schemas/
ARG VERSION=0.1.0-dev
RUN dotnet publish src/TalentReservoir.Api/TalentReservoir.Api.csproj -c Release --no-restore \
      -p:InformationalVersion=${VERSION} -o /app \
 && rm -rf /app/wwwroot && mkdir -p /app/wwwroot
COPY --from=web /web/dist/ /app/wwwroot/

FROM ${RUNTIME_IMAGE}
# The base image is pinned by digest; its OS packages still get the security fixes published since (CI: Trivy).
RUN (for i in 1 2 3 4 5; do apt-get update && break; echo 'apt mirror not ready, retrying'; sleep 20; done) && apt-get upgrade -y --no-install-recommends && rm -rf /var/lib/apt/lists/*
# Free software (ADR 0023): the license and third-party notices travel with the image.
LABEL org.opencontainers.image.licenses="AGPL-3.0-or-later" \
      org.opencontainers.image.title="talent-reservoir-api"
COPY LICENSE THIRD_PARTY_NOTICES.md /licenses/
WORKDIR /app
COPY --from=build /app ./
ENV ASPNETCORE_URLS=http://0.0.0.0:8080 \
    DOTNET_gcServer=0 \
    DOTNET_NOLOGO=1
USER 10001:10001
EXPOSE 8080
HEALTHCHECK --interval=15s --timeout=5s --start-period=20s --retries=3 CMD ["dotnet", "TalentReservoir.Api.dll", "healthcheck"]
ENTRYPOINT ["dotnet", "TalentReservoir.Api.dll"]
