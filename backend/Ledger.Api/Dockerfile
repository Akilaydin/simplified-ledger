FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY backend/Ledger.Api/Ledger.Api.csproj backend/Ledger.Api/
RUN dotnet restore backend/Ledger.Api
COPY backend/Ledger.Api/ backend/Ledger.Api/
RUN dotnet publish backend/Ledger.Api -c Release --no-restore -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
COPY --from=build /app .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Ledger.Api.dll"]
