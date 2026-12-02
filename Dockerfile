FROM mcr.microsoft.com/dotnet/sdk:10.0.403 AS build
WORKDIR /source
COPY global.json Directory.Build.props ./
COPY src/AirportTransferReport.Api/AirportTransferReport.Api.csproj src/AirportTransferReport.Api/
RUN dotnet restore src/AirportTransferReport.Api/AirportTransferReport.Api.csproj
COPY src/AirportTransferReport.Api/ src/AirportTransferReport.Api/
COPY sql/optimized-report.sql sql/
RUN dotnet publish src/AirportTransferReport.Api/AirportTransferReport.Api.csproj --no-restore -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0.14 AS final
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app ./
ENV ASPNETCORE_HTTP_PORTS=8080
USER $APP_UID
EXPOSE 8080
HEALTHCHECK --interval=5s --timeout=3s --start-period=10s --retries=12 CMD curl --fail --silent --output /dev/null 'http://127.0.0.1:8080/api/reports/daily?from=2026-12-05&to=2026-12-06' || exit 1
ENTRYPOINT ["dotnet", "AirportTransferReport.Api.dll"]
