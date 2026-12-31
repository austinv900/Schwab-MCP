# syntax=docker/dockerfile:1

# The output is portable IL, so always build on the native platform, even for arm64 images.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props SchwabMcp.slnx ./
COPY src/SchwabMcp.Server/SchwabMcp.Server.csproj src/SchwabMcp.Server/
COPY tests/SchwabMcp.FakeSchwab/SchwabMcp.FakeSchwab.csproj tests/SchwabMcp.FakeSchwab/
COPY tests/SchwabMcp.UnitTests/SchwabMcp.UnitTests.csproj tests/SchwabMcp.UnitTests/
COPY tests/SchwabMcp.IntegrationTests/SchwabMcp.IntegrationTests.csproj tests/SchwabMcp.IntegrationTests/
RUN dotnet restore SchwabMcp.slnx
COPY . .

# `docker build --target test .` runs the tests.
FROM build AS test
RUN dotnet test --solution SchwabMcp.slnx -c Release --no-restore

FROM build AS publish
ARG VERSION=1.0.0
RUN dotnet publish src/SchwabMcp.Server/SchwabMcp.Server.csproj -c Release --no-restore -o /app /p:UseAppHost=false -p:Version=$VERSION && mkdir /data

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_NOLOGO=1
COPY --from=publish /app .
# A new volume copies this owner, so the server can write to it without running as root.
COPY --from=publish --chown=$APP_UID:$APP_UID /data /data
VOLUME /data
USER $APP_UID
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=5s --start-period=10s \
  CMD ["dotnet", "SchwabMcp.Server.dll", "--healthcheck"]
ENTRYPOINT ["dotnet", "SchwabMcp.Server.dll"]
