# Production image: the Vue client and the .NET 10 API in one container (the API serves the client from the same origin).
FROM node:22-bookworm-slim AS web
WORKDIR /src
COPY package.json package-lock.json ./
RUN npm ci --ignore-scripts
COPY web web
RUN npm run build:web

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS api
WORKDIR /src
COPY src/Boekhouding.Api/Boekhouding.Api.csproj src/Boekhouding.Api/
RUN dotnet restore src/Boekhouding.Api/Boekhouding.Api.csproj
COPY src src
RUN dotnet publish src/Boekhouding.Api -c Release -o /out --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=api /out .
COPY --from=web /src/web/dist wwwroot
# Folder for the Data Protection keys (they encrypt MFA secrets); mounted as a volume, owned by the non-root app user.
RUN mkdir /keys && chown $APP_UID /keys
ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    WebDist=/app/wwwroot \
    DataProtection__KeysPath=/keys
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Boekhouding.Api.dll"]
