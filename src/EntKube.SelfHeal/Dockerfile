# The self-heal watchdog — entit.azurecr.io/entkube-selfheal.
#
# A small in-cluster program that restarts Deployments the Kubernetes deployment controller has stopped
# acting on (docs/self-heal.md). It talks to the cluster's own API with the pod's ServiceAccount and
# nothing else: no kubectl, no helm, no volume.
#
# Build from the repository root:
#   docker build -f src/EntKube.SelfHeal/Dockerfile -t entit.azurecr.io/entkube-selfheal:<tag> .
#
# The tag is the version in the catalog entry "entkube-selfheal" (ComponentCatalog.cs); scripts/release.sh
# reads it from there, so the image that is built is always the one the catalog installs.

# Compiles on BUILD_PLATFORM and cross-publishes for the image's architecture — the same arrangement, for
# the same reasons, as src/EntKube.TelemetryNode/Dockerfile.
ARG BUILD_PLATFORM=$BUILDPLATFORM
FROM --platform=${BUILD_PLATFORM} mcr.microsoft.com/dotnet/sdk:10.0.101 AS build

ARG TARGETARCH

WORKDIR /src

# global.json too, so the SDK this is built with is the one the repository pins.
COPY global.json ./
COPY Directory.Build.props ./
COPY src/EntKube.SelfHeal/EntKube.SelfHeal.csproj src/EntKube.SelfHeal/
RUN ARCH="$(echo "$TARGETARCH" | sed 's/^amd64$/x64/')" && \
    dotnet restore src/EntKube.SelfHeal/EntKube.SelfHeal.csproj -a "$ARCH"

COPY src/EntKube.SelfHeal/ src/EntKube.SelfHeal/
RUN ARCH="$(echo "$TARGETARCH" | sed 's/^amd64$/x64/')" && \
    dotnet publish src/EntKube.SelfHeal/EntKube.SelfHeal.csproj \
    -c Release \
    -a "$ARCH" \
    --self-contained false \
    -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

COPY --from=build /app/publish .

# The unprivileged user the .NET images ship with, by NUMBER (1654). The catalog manifest sets
# runAsNonRoot, and the kubelet can only verify that against a numeric user.
USER $APP_UID

ENV ASPNETCORE_URLS=http://+:8080
ENV ASPNETCORE_ENVIRONMENT=Production

EXPOSE 8080

ENTRYPOINT ["dotnet", "entkube-selfheal.dll"]
