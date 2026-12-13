# talent-reservoir-worker: background services. Build context: repo root.
# Base images are pinned by digest (doc 06 §9); bump them deliberately (Renovate).
ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd
ARG RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet:10.0@sha256:e4f02c02f087efd118ac2d279306df7ef2c686945dd9e42e53a5666564830cd7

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
