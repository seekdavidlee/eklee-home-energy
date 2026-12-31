FROM node:24-alpine AS frontend
WORKDIR /ui
COPY Eklee.HomeEnergy.UI/package*.json ./
RUN npm ci --include=dev --ignore-scripts --engine-strict --no-audit --no-fund
COPY Eklee.HomeEnergy.UI/ ./
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0-alpine AS backend
WORKDIR /src
COPY Directory.Build.targets ./
COPY Eklee.HomeEnergy/ Eklee.HomeEnergy/
RUN dotnet publish Eklee.HomeEnergy -c Release -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine
WORKDIR /app
COPY --from=backend /out/ ./
COPY --from=frontend /ui/dist/ ./wwwroot/
ENV ASPNETCORE_HTTP_PORTS=8080
USER app
EXPOSE 8080
ENTRYPOINT ["dotnet", "Eklee.HomeEnergy.dll"]
