
FROM --platform=linux/amd64 mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY Onlyspans.TargetsController.slnx ./

COPY src/Onlyspans.TargetsController/Onlyspans.TargetsController.csproj src/Onlyspans.TargetsController/

RUN dotnet restore src/Onlyspans.TargetsController/Onlyspans.TargetsController.csproj

COPY src/Onlyspans.TargetsController/ src/Onlyspans.TargetsController/

WORKDIR /src/src/Onlyspans.TargetsController
RUN dotnet build -c Release -o /app/build

FROM build AS publish
RUN dotnet publish -c Release -o /app/publish /p:UseAppHost=false

FROM --platform=linux/amd64 mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

RUN apt-get update && apt-get install -y curl && rm -rf /var/lib/apt/lists/*

COPY --from=publish /app/publish .

ENV ASPNETCORE_ENVIRONMENT=Production

EXPOSE 8080
EXPOSE 8081

HEALTHCHECK --interval=30s --timeout=3s --start-period=10s --retries=3 \
    CMD curl --fail http://localhost:8081/health || exit 1

LABEL org.opencontainers.image.title="Targets Controller" \
      org.opencontainers.image.description="Connection registry for deployment target agents" \
      org.opencontainers.image.vendor="Onlyspans"

ENTRYPOINT ["dotnet", "Onlyspans.TargetsController.dll"]
