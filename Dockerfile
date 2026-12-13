# SPO2SQL — one-shot scheduled synchronizer.
# Build:  docker build -t spo2sql:local .
# Run:    docker run --rm --env-file spo2sql.env -v /path/to/XmlConfig:/app/XmlConfig:ro spo2sql:local --validate-only
#         docker run --rm --env-file spo2sql.env -v /path/to/XmlConfig:/app/XmlConfig:ro spo2sql:local
# See deployment/environment.example for the SPO2SQL_* variables.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/SPO2SQL.Console/SPO2SQL.Console.csproj \
      -c Release -r linux-x64 --self-contained false \
      -o /app/publish

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS runtime
WORKDIR /app
RUN groupadd --system spo2sql && useradd --system --gid spo2sql --home-dir /app spo2sql
COPY --from=build /app/publish ./
USER spo2sql
ENTRYPOINT ["./SPO2SQL.Console"]
CMD ["--validate-only"]
