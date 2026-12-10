#!/usr/bin/env bash
# Runs the SQL Server integration tests against a disposable local container.
# Mirrors the `integration` job in .github/workflows/ci.yml.
#
# Usage: deployment/sqlserver-integration-tests.sh
#
# Optional environment:
#   SPO2SQL_TEST_SQL_PORT      host port to publish (default: a free port)
#   SPO2SQL_TEST_SQL_KEEP=1    keep the container after the run for debugging
#   SPO2SQL_TEST_SQL_CONTAINER container name (default: spo2sql-integration-sql)
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CONTAINER_NAME="${SPO2SQL_TEST_SQL_CONTAINER:-spo2sql-integration-sql}"
IMAGE="${SPO2SQL_TEST_SQL_IMAGE:-mcr.microsoft.com/mssql/server:2022-latest}"
SA_PASSWORD="${SPO2SQL_TEST_SQL_PASSWORD:-Spo2Sql!Test2026}"
HOST_PORT="${SPO2SQL_TEST_SQL_PORT:-}"
TEST_PROJECT="$REPO_ROOT/tests/SPO2SQL.IntegrationTests/SPO2SQL.IntegrationTests.csproj"

command -v docker >/dev/null || {
    echo "docker is required" >&2
    exit 1
}
docker info >/dev/null 2>&1 || {
    echo "docker daemon is not running" >&2
    exit 1
}

created=0
cleanup() {
    if [[ "$created" == 1 && "${SPO2SQL_TEST_SQL_KEEP:-0}" != 1 ]]; then
        docker rm -f "$CONTAINER_NAME" >/dev/null 2>&1 || true
    fi
}
trap cleanup EXIT

if docker container inspect "$CONTAINER_NAME" >/dev/null 2>&1; then
    echo "Reusing container $CONTAINER_NAME"
    docker start "$CONTAINER_NAME" >/dev/null
else
    echo "Starting $IMAGE as $CONTAINER_NAME"
    if [[ -n "$HOST_PORT" ]]; then
        docker run -d --name "$CONTAINER_NAME" \
            -e ACCEPT_EULA=Y \
            -e MSSQL_SA_PASSWORD="$SA_PASSWORD" \
            -p "127.0.0.1:$HOST_PORT:1433" \
            "$IMAGE" >/dev/null
    else
        docker run -d --name "$CONTAINER_NAME" \
            -e ACCEPT_EULA=Y \
            -e MSSQL_SA_PASSWORD="$SA_PASSWORD" \
            -p "127.0.0.1::1433" \
            "$IMAGE" >/dev/null
    fi
    created=1
fi

HOST_PORT="$(docker port "$CONTAINER_NAME" 1433/tcp | sed -n '1s/.*://p')"
[[ -n "$HOST_PORT" ]] || {
    echo "could not determine published port" >&2
    exit 1
}

echo "Waiting for SQL Server on port $HOST_PORT..."
SQLCMD=/opt/mssql-tools18/bin/sqlcmd
if ! docker exec "$CONTAINER_NAME" test -x "$SQLCMD"; then
    SQLCMD=/opt/mssql-tools/bin/sqlcmd
fi
ready=0
for _ in $(seq 1 60); do
    if docker exec "$CONTAINER_NAME" "$SQLCMD" \
        -S localhost -U sa -P "$SA_PASSWORD" -C -Q "SELECT 1" >/dev/null 2>&1; then
        ready=1
        break
    fi
    sleep 2
done
if [[ "$ready" != 1 ]]; then
    echo "SQL Server did not become ready" >&2
    docker logs "$CONTAINER_NAME" >&2 || true
    exit 1
fi
echo "SQL Server is ready"

export SPO2SQL_TEST_SQL_CONNECTION="Server=localhost,$HOST_PORT;Database=master;User Id=sa;Password=$SA_PASSWORD;TrustServerCertificate=true;Encrypt=true"

dotnet build "$TEST_PROJECT" -warnaserror
dotnet test "$TEST_PROJECT" --no-build
