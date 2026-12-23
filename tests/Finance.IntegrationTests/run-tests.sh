#!/usr/bin/env bash
# Поднимает временные PostgreSQL, RabbitMQ и Redis, запускает тесты и удаляет контейнеры.
# ./run-tests.sh                              все тесты
# ./run-tests.sh "Approach=TopDown"           один подход
set -euo pipefail
project="$(cd "$(dirname "$0")" && pwd)"
id="it-$$"
trap 'docker rm -fv "$id-pg" "$id-mq" "$id-redis" >/dev/null 2>&1 || true' EXIT

docker run -d --name "$id-pg" -e POSTGRES_PASSWORD=test --tmpfs /var/lib/postgresql/data postgres:16.6 -c fsync=off -c max_connections=300 >/dev/null
docker run -d --name "$id-mq" -e RABBITMQ_DEFAULT_USER=test -e RABBITMQ_DEFAULT_PASS=test rabbitmq:3.13.7-management >/dev/null
docker run -d --name "$id-redis" redis:7.4.1 >/dev/null

ready() { for _ in $(seq 60); do "$@" >/dev/null 2>&1 && return; sleep 1; done; echo "Не дождался: $*" >&2; docker logs --tail 20 "$3" >&2; exit 1; }
ready docker exec "$id-pg" pg_isready -h 127.0.0.1 -U postgres
ready docker exec "$id-mq" rabbitmq-diagnostics -q check_port_connectivity
ip() { docker inspect -f '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' "$1"; }
export IT_POSTGRES="$(ip "$id-pg")" IT_RABBIT="$(ip "$id-mq")" IT_REDIS="$(ip "$id-redis")"

# global.json требует SDK 9; из другой папки подойдёт и SDK 10, а runtime 10 заменит runtime 9
export DOTNET_ROLL_FORWARD=Major
cd /
# IT_NO_BUILD=1 позволяет запускать несколько подходов одновременно на уже собранных тестах
dotnet test "$project" -c Release --nologo -v q ${IT_NO_BUILD:+--no-build} --logger "console;verbosity=normal" --logger trx ${1:+--filter "$1"}
