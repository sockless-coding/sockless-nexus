# Build from the repository root: docker build -f deploy/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /repo
# Set by Docker. Without it, the image would hold native libraries for every platform there is.
ARG TARGETARCH
COPY Directory.Build.props global.json ./
COPY src/Sockless.Nexus/Sockless.Nexus.csproj src/Sockless.Nexus/
COPY src/Sockless.Nexus.Protocol/Sockless.Nexus.Protocol.csproj src/Sockless.Nexus.Protocol/
RUN dotnet restore src/Sockless.Nexus -a $TARGETARCH
COPY src/ src/
# Set by the release workflow.
ARG VERSION=0.0.0-dev
RUN dotnet publish src/Sockless.Nexus -c Release -a $TARGETARCH --self-contained false --no-restore -o /app -p:Version=$VERSION

FROM mcr.microsoft.com/dotnet/aspnet:11.0
WORKDIR /app
COPY --from=build /app .
# New named volumes take over this ownership, which is what lets the app run without root.
RUN install -d -o $APP_UID -g $APP_UID -m 700 /keys
USER $APP_UID
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=5s --start-period=30s --start-interval=2s CMD ["dotnet", "Sockless.Nexus.dll", "healthcheck"]
ENTRYPOINT ["dotnet", "Sockless.Nexus.dll"]
