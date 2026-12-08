# Build from the repository root: docker build -f services/platform/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props .editorconfig ./
COPY services/platform/src/ services/platform/src/
RUN dotnet publish services/platform/src/BuildingEngine.Platform/BuildingEngine.Platform.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENV Urls=http://+:8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "BuildingEngine.Platform.dll"]
