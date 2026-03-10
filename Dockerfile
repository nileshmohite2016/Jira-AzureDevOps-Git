## Build stage
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /build

COPY NuGet.config ./
COPY src/JiraCodeGenAutomation.csproj ./src/
RUN dotnet restore src/JiraCodeGenAutomation.csproj

COPY src/ ./src/
RUN dotnet publish src/JiraCodeGenAutomation.csproj -c Release -o /out --no-restore

## Runtime stage
FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app

# Install Node.js (GitHub MCP) + uv binary (Jira MCP) - no heavy Python packages
RUN apt-get update && \
    apt-get install -y curl && \
    curl -fsSL https://deb.nodesource.com/setup_20.x | bash - && \
    apt-get install -y nodejs && \
    npm install -g @modelcontextprotocol/server-github && \
    curl -LsSf https://astral.sh/uv/install.sh | UV_INSTALL_DIR=/usr/local/bin sh && \
    apt-get clean && \
    rm -rf /var/lib/apt/lists/*

COPY --from=build /out .

ENV ASPNETCORE_URLS=http://+:8080
ENV ASPNETCORE_ENVIRONMENT=Production

EXPOSE 8080
ENTRYPOINT ["dotnet", "JiraCodeGenAutomation.dll"]
