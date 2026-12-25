FROM mcr.microsoft.com/dotnet/sdk:10.0
WORKDIR /src
COPY backend/Ledger.Api/Ledger.Api.csproj backend/Ledger.Api/
COPY backend/Ledger.Tests/Ledger.Tests.csproj backend/Ledger.Tests/
RUN dotnet restore backend/Ledger.Tests
COPY backend/ backend/
RUN dotnet build backend/Ledger.Tests -c Release --no-restore
ENV LEDGER_API_DLL=/src/backend/Ledger.Api/bin/Release/net10.0/Ledger.Api.dll
CMD ["dotnet", "test", "backend/Ledger.Tests", "-c", "Release", "--no-build", "--logger", "trx;LogFileName=ledger-tests.trx", "--logger", "console;verbosity=detailed", "--results-directory", "/results"]
