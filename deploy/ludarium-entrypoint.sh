#!/usr/bin/env bash
set -Eeuo pipefail

# Supervises the embedded PostgreSQL and the Ludarium API in one container.
#
# Shutdown order matters: the API is stopped first so it can finish in-flight work and close its
# connections, then PostgreSQL is stopped with a fast shutdown (SIGINT: roll back open transactions,
# write a shutdown checkpoint). A smart shutdown (SIGTERM) would wait for the API's pooled
# connections, and a SIGKILL inside the old 10-second window left the cluster "not properly shut
# down". The orchestrator's stop timeout must exceed the sum of these windows (compose and the
# Unraid template use 90 seconds).
readonly api_stop_seconds=25
readonly postgres_stop_seconds=30
readonly postgres_immediate_stop_seconds=5
readonly app_user="${PUID:-1654}:${PGID:-1654}"

# The API never runs as root: a root PUID or PGID would give a library scan, an archive inspection or
# a native player write access to everything the container can reach. Refused before PostgreSQL starts.
for id_name in PUID PGID; do
  id_value="${!id_name:-1654}"
  if ! [[ "$id_value" =~ ^[0-9]+$ ]] || [[ "$id_value" == 0 ]]; then
    echo "Ludarium configuration is invalid (exit 78): ${id_name} must be a numeric, non-root id. PostgreSQL was not started." >&2
    exit 78
  fi
done

# Conservative settings for a shared host. All of them are accepted on the command line at server
# start, so no preload or second restart is needed. The API's Npgsql pool (MaxPoolSize 32) stays
# below max_connections, leaving room for operator sessions, pg_dump and autovacuum workers.
# listen_addresses keeps PostgreSQL off every network interface; the API connects over 127.0.0.1.
postgres_settings=(
  -c listen_addresses=127.0.0.1
  -c max_connections=64
  -c shared_buffers=256MB
  -c work_mem=8MB
  -c log_min_duration_statement=1000
  -c log_autovacuum_min_duration=1000
)

postgres_pid=""
app_pid=""
shutdown_requested=0

wait_for_exit() {
  local pid="$1" seconds="$2"
  for _ in $(seq 1 $((seconds * 2))); do
    kill -0 "$pid" 2>/dev/null || return 0
    sleep 0.5
  done
  ! kill -0 "$pid" 2>/dev/null
}

stop_app() {
  [[ -n "$app_pid" ]] || return 0
  if kill -0 "$app_pid" 2>/dev/null; then
    kill -TERM "$app_pid" 2>/dev/null || true
    if ! wait_for_exit "$app_pid" "$api_stop_seconds"; then
      echo "The Ludarium API did not stop within ${api_stop_seconds} seconds; killing it." >&2
      kill -KILL "$app_pid" 2>/dev/null || true
    fi
  fi
  wait "$app_pid" 2>/dev/null || true
  app_pid=""
}

stop_postgres() {
  [[ -n "$postgres_pid" ]] || return 0
  if kill -0 "$postgres_pid" 2>/dev/null; then
    # SIGINT is PostgreSQL's fast shutdown, the same as `pg_ctl stop -m fast`.
    kill -INT "$postgres_pid" 2>/dev/null || true
    if ! wait_for_exit "$postgres_pid" "$postgres_stop_seconds"; then
      echo "PostgreSQL did not finish a fast shutdown within ${postgres_stop_seconds} seconds; requesting an immediate shutdown." >&2
      kill -QUIT "$postgres_pid" 2>/dev/null || true
      if ! wait_for_exit "$postgres_pid" "$postgres_immediate_stop_seconds"; then
        echo "PostgreSQL did not stop; killing it." >&2
        kill -KILL "$postgres_pid" 2>/dev/null || true
      fi
    fi
  fi
  wait "$postgres_pid" 2>/dev/null || true
  postgres_pid=""
}

terminate_children() {
  stop_app
  stop_postgres
}

shutdown() {
  shutdown_requested=1
  trap - TERM INT
  echo "Stop requested; stopping the Ludarium API, then PostgreSQL." >&2
  terminate_children
  exit 0
}
trap shutdown TERM INT

# Rewrites pg_hba.conf so only the local socket and loopback may connect. Older data directories
# initialised by the official PostgreSQL image carry `host all all all scram-sha-256`, which let
# every container on the compose network reach the database. The authentication methods already
# used for the socket and for loopback are preserved, so existing logins (the API over 127.0.0.1,
# `docker exec ... pg_dump` over the socket) keep working. Prints "changed" when the file was rewritten.
enforce_local_only_hba() {
  local hba="$PGDATA/pg_hba.conf"
  [[ -f "$hba" ]] || return 0
  local local_method host_method
  local_method="$(awk '$1 == "local" && $2 == "all" && $3 == "all" { print $4; exit }' "$hba")"
  host_method="$(awk '$1 == "host" && $2 == "all" && $3 == "all" && $4 == "127.0.0.1/32" { print $5; exit }' "$hba")"
  case "$local_method" in trust|peer|scram-sha-256|md5) ;; *) local_method=trust ;; esac
  case "$host_method" in trust|scram-sha-256|md5) ;; *) host_method=trust ;; esac

  local candidate="$hba.ludarium-new"
  {
    printf '# Managed by ludarium-entrypoint.sh and rewritten on every container start.\n'
    printf '# PostgreSQL listens on 127.0.0.1 only; no other host or container may connect.\n'
    printf 'local   all             all                                     %s\n' "$local_method"
    printf 'host    all             all             127.0.0.1/32            %s\n' "$host_method"
    printf 'host    all             all             ::1/128                 %s\n' "$host_method"
    printf 'local   replication     all                                     %s\n' "$local_method"
    printf 'host    replication     all             127.0.0.1/32            %s\n' "$host_method"
    printf 'host    replication     all             ::1/128                 %s\n' "$host_method"
  } > "$candidate"
  if cmp -s "$candidate" "$hba"; then
    rm -f "$candidate"
    return 0
  fi
  chown --reference="$hba" "$candidate"
  chmod --reference="$hba" "$candidate"
  mv -f "$candidate" "$hba"
  echo "pg_hba.conf restricted to the local socket and loopback." >&2
  echo changed
}

# Validate the deployment configuration before anything starts. A rejected configuration exits with
# EX_CONFIG (78) so a bad deploy.env fails fast instead of crash-looping after PostgreSQL started.
if gosu "${PUID:-1654}:${PGID:-1654}" /usr/share/dotnet/dotnet /app/Ludarium.Api.dll --validate-config; then
  :
else
  validation_status=$?
  echo "Ludarium configuration is invalid (exit ${validation_status}); PostgreSQL was not started. Fix the deployment environment and redeploy." >&2
  exit 78
fi

for app_directory in /app/data /app/cache /app/exports /app/backups; do
  [[ -d "$app_directory" ]] || continue
  current_owner="$(stat -c '%u:%g' "$app_directory")"
  if [[ "$current_owner" != "$app_user" ]]; then
    chown -R "$app_user" "$app_directory"
  fi
done

# The folder shared with the emulator updater sidecar (ADR 0098) lives under /app/data. Both run as the
# app user; Docker may have created it as root when the updater started first.
if [[ "${LUDARIUM_EMULATOR_UPDATES_ROOT:-}" == /app/data/* ]]; then
  install -d -o "${PUID:-1654}" -g "${PGID:-1654}" -m 0755 "$LUDARIUM_EMULATOR_UPDATES_ROOT" "$LUDARIUM_EMULATOR_UPDATES_ROOT/requests"
  chown -R "$app_user" "$LUDARIUM_EMULATOR_UPDATES_ROOT"
fi

enforce_local_only_hba >/dev/null
/usr/local/bin/docker-entrypoint.sh postgres "${postgres_settings[@]}" &
postgres_pid=$!
for attempt in $(seq 1 60); do
  if pg_isready --host=127.0.0.1 --username="${POSTGRES_USER:-ludarium}" --dbname="${POSTGRES_DB:-ludarium}" >/dev/null 2>&1; then break; fi
  if ! kill -0 "$postgres_pid" 2>/dev/null; then wait "$postgres_pid"; exit $?; fi
  if [[ "$attempt" == "60" ]]; then echo "PostgreSQL did not become ready within 60 seconds" >&2; terminate_children; exit 1; fi
  sleep 1
done

# A first start initialises the cluster inside docker-entrypoint.sh, which appends a network-wide
# host rule; restrict it again and reload the running server.
if [[ "$(enforce_local_only_hba)" == "changed" ]]; then
  kill -HUP "$postgres_pid"
fi

/usr/local/bin/repair-postgres-collation.sh

gosu "${PUID:-1654}:${PGID:-1654}" /usr/share/dotnet/dotnet /app/Ludarium.Api.dll &
app_pid=$!
set +e
wait -n "$postgres_pid" "$app_pid"
first_status=$?
set -e

if [[ "$shutdown_requested" == "1" ]]; then
  exit 0
fi

if ! kill -0 "$postgres_pid" 2>/dev/null; then
  echo "PostgreSQL exited unexpectedly; stopping the Ludarium API." >&2
  terminate_children
  [[ "$first_status" == "0" ]] && exit 1
  exit "$first_status"
fi

echo "The Ludarium API exited; stopping embedded PostgreSQL." >&2
terminate_children
exit "$first_status"
