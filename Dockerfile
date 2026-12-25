# HomeDashboard API container. The Windows agent is not part of this image;
# run it on a Windows host and point the dashboard at it.

FROM node:22-alpine AS web-build
WORKDIR /web
COPY web/package*.json ./
RUN npm install
COPY web/ ./
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Directory.Build.props NuGet.Config global.json ./
COPY src/ ./src/
# The API serves the dashboard shell from src/HomeDashboard.Api/wwwroot.
COPY --from=web-build /web/dist/ ./src/HomeDashboard.Api/wwwroot/
RUN dotnet publish src/HomeDashboard.Api/HomeDashboard.Api.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app ./
EXPOSE 5000
ENTRYPOINT ["dotnet", "HomeDashboard.Api.dll"]
