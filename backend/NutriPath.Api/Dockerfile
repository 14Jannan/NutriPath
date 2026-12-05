# Build from the repository root (the project links the evaluation question sets from docs/):
#   docker build -f backend/NutriPath.Api/Dockerfile -t nutripath-api .
#   docker build -f backend/NutriPath.Api/Dockerfile --target migrator -t nutripath-migrator .

# --- Build stage ---
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY backend/NutriPath.Api/NutriPath.Api.csproj backend/NutriPath.Api/
RUN dotnet restore backend/NutriPath.Api/NutriPath.Api.csproj
COPY backend/NutriPath.Api/ backend/NutriPath.Api/
COPY docs/evaluation/ docs/evaluation/
RUN dotnet publish backend/NutriPath.Api/NutriPath.Api.csproj -c Release -o /app/publish --no-restore

# --- Migration bundle: applies EF Core migrations, then exits ---
FROM build AS bundle
RUN dotnet tool install --global dotnet-ef --version 10.0.12
ENV PATH="${PATH}:/root/.dotnet/tools"
RUN dotnet ef migrations bundle --project backend/NutriPath.Api --configuration Release \
    --self-contained -r linux-x64 -o /app/efbundle

FROM mcr.microsoft.com/dotnet/runtime-deps:10.0 AS migrator
WORKDIR /app
COPY --from=bundle /app/efbundle .
USER app
# The connection string comes from the environment at run time.
ENTRYPOINT ["sh", "-c", "./efbundle --connection \"$ConnectionStrings__Default\""]

# --- Runtime stage (default) ---
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
USER app
EXPOSE 8080
ENTRYPOINT ["dotnet", "NutriPath.Api.dll"]
