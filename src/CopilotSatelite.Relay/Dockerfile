# Copilot Satelite relay container image. Build from the repository root:
#   docker build -f src/CopilotSatelite.Relay/Dockerfile -t satelite-relay .

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /repo

# Restore first, using only the project files, so the restore layer is cached between source edits
COPY Directory.Build.props ./
COPY src/CopilotSatelite.Relay/CopilotSatelite.Relay.csproj src/CopilotSatelite.Relay/
RUN dotnet restore src/CopilotSatelite.Relay/CopilotSatelite.Relay.csproj

# Build and publish the relay
COPY src/CopilotSatelite.Relay/ src/CopilotSatelite.Relay/
RUN dotnet publish src/CopilotSatelite.Relay/CopilotSatelite.Relay.csproj -c Release -o /app --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app ./

# Listen on 8080 as the built-in non-root 'app' user
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "CopilotSatelite.Relay.dll"]
