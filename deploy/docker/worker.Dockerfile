# talent-reservoir-worker: background services. Build context: repo root.
# Base images are pinned by digest (doc 06 §9); bump them deliberately (Renovate).
ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0@sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff
ARG RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet:10.0@sha256:446dbac5f41166b69462c29c109999b5bfc893993c4fe112cfe4a25e953272c5

FROM ${SDK_IMAGE} AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props .editorconfig TalentReservoir.sln ./
COPY src/TalentReservoir.Domain/*.csproj src/TalentReservoir.Domain/
COPY src/TalentReservoir.Application/*.csproj src/TalentReservoir.Application/
COPY src/TalentReservoir.Infrastructure/*.csproj src/TalentReservoir.Infrastructure/
COPY src/TalentReservoir.Worker/*.csproj src/TalentReservoir.Worker/
RUN dotnet restore src/TalentReservoir.Worker/TalentReservoir.Worker.csproj
COPY src/ src/
COPY prompts/ prompts/
COPY schemas/ schemas/
ARG VERSION=0.1.0-dev
RUN dotnet publish src/TalentReservoir.Worker/TalentReservoir.Worker.csproj -c Release --no-restore \
      -p:InformationalVersion=${VERSION} -o /app

# aspnet runtime (not runtime): Infrastructure uses ASP.NET Data Protection and health check types.
FROM ${RUNTIME_IMAGE}
# The base image is pinned by digest; its OS packages still get the security fixes published since (CI: Trivy).
RUN (for i in 1 2 3 4 5; do apt-get update && break; echo 'apt mirror not ready, retrying'; sleep 20; done) && apt-get upgrade -y --no-install-recommends && rm -rf /var/lib/apt/lists/*
# Free software (ADR 0023): the license and third-party notices travel with the image.
LABEL org.opencontainers.image.licenses="AGPL-3.0-or-later" \
      org.opencontainers.image.title="talent-reservoir-worker"
COPY LICENSE THIRD_PARTY_NOTICES.md /licenses/
WORKDIR /app
COPY --from=build /app ./
ENV DOTNET_gcServer=0 DOTNET_NOLOGO=1
USER 10001:10001
HEALTHCHECK --interval=15s --timeout=5s --start-period=30s --retries=3 CMD ["dotnet", "TalentReservoir.Worker.dll", "healthcheck"]
ENTRYPOINT ["dotnet", "TalentReservoir.Worker.dll"]
