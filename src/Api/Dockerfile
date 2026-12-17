# Stage 1: Build
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /build

# Copy solution and project files for restore
COPY WcagAnalyzer.sln ./
COPY src/Api/WcagAnalyzer.Api.csproj src/Api/
COPY src/Application/WcagAnalyzer.Application.csproj src/Application/
COPY src/Domain/WcagAnalyzer.Domain.csproj src/Domain/
COPY src/Infrastructure/WcagAnalyzer.Infrastructure.csproj src/Infrastructure/
COPY src/Tests/WcagAnalyzer.Tests.csproj src/Tests/
COPY src/Tests.E2E/WcagAnalyzer.Tests.E2E.csproj src/Tests.E2E/
RUN dotnet restore

# Copy all source and publish
COPY src/ src/
RUN dotnet publish src/Api/WcagAnalyzer.Api.csproj -c Release -o /app

# Install Playwright browsers. Avoid the PowerShell dotnet tool (dotnet tool install
# --global PowerShell) — its NuGet package is currently broken ("DotnetToolSettings.xml
# was not found in the package"). playwright.ps1 is just a thin wrapper around the Node
# CLI bundled alongside it, so invoke that directly instead.
RUN NODE_BIN=$(find /app/.playwright/node -maxdepth 2 -type f -name node | head -n 1) && \
    test -n "$NODE_BIN" && \
    "$NODE_BIN" /app/.playwright/package/cli.js install --with-deps chromium

# Stage 2: Runtime
FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app

# Install Chromium dependencies needed at runtime
RUN apt-get update && apt-get install -y --no-install-recommends \
    libnss3 \
    libnspr4 \
    libatk1.0-0t64 \
    libatk-bridge2.0-0t64 \
    libcups2t64 \
    libdrm2 \
    libdbus-1-3 \
    libxkbcommon0 \
    libatspi2.0-0t64 \
    libxcomposite1 \
    libxdamage1 \
    libxfixes3 \
    libxrandr2 \
    libgbm1 \
    libpango-1.0-0 \
    libcairo2 \
    libasound2t64 \
    libwayland-client0 \
    fonts-liberation \
    fonts-noto-color-emoji \
    curl \
    && rm -rf /var/lib/apt/lists/*

# Copy Playwright browsers from build stage
COPY --from=build /root/.cache/ms-playwright /root/.cache/ms-playwright

# Copy published app
COPY --from=build /app .

# Create data directory for SQLite
RUN mkdir -p /app/data

ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

ENTRYPOINT ["dotnet", "WcagAnalyzer.Api.dll"]
