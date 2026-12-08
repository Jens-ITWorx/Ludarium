#!/bin/sh
set -eu

repo="$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)"
image="${LUDARIUM_IMAGE:?set the exact candidate image to qualify}"
build_network="${LUDARIUM_DOCKER_BUILD_NETWORK:-default}"
expected_ps2_sha="6aea567889af50ead03e76249b5b669cac564735b3381f357416f28c38f69669"
expected_ps2_bytes=522240
playwright_image="mcr.microsoft.com/playwright:v1.62.1-noble@sha256:dcc5531e97840b9b5e794f2814476b21571c5124a3fca2267d73041f56e7580e"
ps2sdk_image="ps2dev/ps2sdk@sha256:c4226cbba6035f798477cf665af6f553088818e4f53e3c979fe4586bb0ed3a6a"
alpine_image="alpine:3.23@sha256:fd791d74b68913cbb027c6546007b3f0d3bc45125f797758156952bc2d6daf40"

case "$build_network" in default|host) ;; *) echo "Play!.js qualification build network is not allowlisted: $build_network" >&2; exit 2 ;; esac

tag="$(printf '%s' "${GITHUB_RUN_ID:-local}-${GITHUB_RUN_ATTEMPT:-1}-$$" | tr -c 'A-Za-z0-9_.-' '-')"
prefix="ludarium-playjs-$tag"
network="$prefix"
app="$prefix-app"
fixture_image="$prefix-fixture"
driver_image="$prefix-driver"
browser_image="$prefix-browser"
fixture_volume="$prefix-fixture"
data_volume="$prefix-data"
cache_volume="$prefix-cache"
exports_volume="$prefix-exports"
postgres_volume="$prefix-postgres"
work="$(mktemp -d)"
admin_token="qualification-admin-token-0123456789abcdef0123456789abcdef"
postgres_password="qualification-postgres-0123456789abcdef0123456789abcdef"

cleanup() {
  docker rm -f "$app" >/dev/null 2>&1 || true
  docker network rm "$network" >/dev/null 2>&1 || true
  for volume in "$fixture_volume" "$data_volume" "$cache_volume" "$exports_volume" "$postgres_volume"; do
    docker volume rm "$volume" >/dev/null 2>&1 || true
  done
  docker image rm "$fixture_image" "$driver_image" "$browser_image" >/dev/null 2>&1 || true
  rm -rf "$work"
}
trap cleanup EXIT HUP INT TERM

# Build the deterministic PS2SDK fixture entirely inside the managed Docker daemon. The resulting
# ISO is copied into a named volume and mounted read-only into Ludarium, so a remote DinD daemon does
# not need any runner-host bind path.
cat > "$work/Dockerfile.fixture" <<EOF
FROM $ps2sdk_image AS build
RUN apk add --no-cache make gmp mpfr4 mpc1 xorriso >/dev/null
WORKDIR /fixture
COPY . .
RUN make >/dev/null \
 && xorrisofs -quiet -iso-level 2 -V LUDARIUM_PS2 -o "/Ludarium PS2 Fixture.iso" \
      --modification-date=2026081100000000 --set_all_file_dates 2026081100000000 \
      SYSTEM.CNF ludarium.elf \
 && test "\$(sha256sum '/Ludarium PS2 Fixture.iso' | awk '{print \$1}')" = "$expected_ps2_sha" \
 && test "\$(stat -c '%s' '/Ludarium PS2 Fixture.iso')" = "$expected_ps2_bytes"
FROM $alpine_image
COPY --from=build ["/Ludarium PS2 Fixture.iso", "/Ludarium PS2 Fixture.iso"]
CMD ["sh","-c","cp '/Ludarium PS2 Fixture.iso' '/out/Ludarium PS2 Fixture.iso' && chmod 0444 '/out/Ludarium PS2 Fixture.iso'"]
EOF
docker build --network "$build_network" -f "$work/Dockerfile.fixture" -t "$fixture_image" \
  "$repo/fixtures/synthetic/browserplay/ps2"

docker volume create "$fixture_volume" >/dev/null
docker run --rm -v "$fixture_volume:/out" "$fixture_image"

# A tiny API driver keeps curl/jq out of the hardened Ludarium image while remaining inside the same
# isolated Docker network as the candidate.
cat > "$work/Dockerfile.driver" <<EOF
FROM $alpine_image
RUN apk add --no-cache curl jq >/dev/null
EOF
docker build --network "$build_network" -f "$work/Dockerfile.driver" -t "$driver_image" "$work"

# Build the exact browser gate and its locked JS dependencies into an ephemeral image. Browser
# binaries come from the digest-pinned Playwright image used by Ludarium's other release gates.
docker build --network "$build_network" -f - -t "$browser_image" "$repo/src/Ludarium.Web" <<EOF
FROM $playwright_image
WORKDIR /work
COPY package.json package-lock.json ./
RUN npm ci --ignore-scripts
COPY e2e/live-browserplay-ps2.mjs e2e/live-browserplay-ps2.mjs
ENTRYPOINT ["node","e2e/live-browserplay-ps2.mjs"]
EOF

docker network create "$network" >/dev/null
for volume in "$data_volume" "$cache_volume" "$exports_volume" "$postgres_volume"; do
  docker volume create "$volume" >/dev/null
done

docker run -d --name "$app" --network "$network" \
  --read-only \
  --cap-drop=ALL \
  --cap-add=CHOWN --cap-add=DAC_OVERRIDE --cap-add=FOWNER --cap-add=KILL --cap-add=SETGID --cap-add=SETUID \
  --security-opt=no-new-privileges \
  --tmpfs /tmp --tmpfs /var/run/postgresql \
  -e "ConnectionStrings__Ludarium=Host=127.0.0.1;Database=ludarium;Username=ludarium;Password=$postgres_password;GSS Encryption Mode=Disable" \
  -e "LUDARIUM_ADMIN_TOKEN=$admin_token" \
  -e "POSTGRES_DB=ludarium" -e "POSTGRES_USER=ludarium" -e "POSTGRES_PASSWORD=$postgres_password" \
  -e "PUID=1654" -e "PGID=1654" -e "TZ=UTC" \
  -v "$data_volume:/app/data:rw" \
  -v "$cache_volume:/app/cache:rw" \
  -v "$exports_volume:/app/exports:rw" \
  -v "$postgres_volume:/var/lib/postgresql/data:rw" \
  -v "$fixture_volume:/library/ps2-fixture:ro" \
  "$image" >/dev/null

# Wait for Docker health instead of guessing at bootstrap duration.
deadline=$(( $(date +%s) + 180 ))
while :; do
  health="$(docker inspect --format '{{if .State.Health}}{{.State.Health.Status}}{{else}}{{.State.Status}}{{end}}' "$app" 2>/dev/null || true)"
  [ "$health" = "healthy" ] && break
  [ "$health" != "exited" ] || { docker logs "$app" >&2 || true; echo "Play!.js qualification candidate exited" >&2; exit 3; }
  [ "$(date +%s)" -lt "$deadline" ] || { docker logs "$app" >&2 || true; echo "Play!.js qualification candidate did not become healthy" >&2; exit 3; }
  sleep 2
done

game_id="$(docker run --rm --network "$network" \
  -e "BASE=http://$app:8734/api/v1" -e "TOKEN=$admin_token" "$driver_image" sh -eu -c '
    auth="Authorization: Bearer $TOKEN"
    created="$(curl -fsS -H "$auth" -H "Content-Type: application/json" \
      -d "{\"name\":\"PS2 qualification\",\"path\":\"/library/ps2-fixture\",\"kind\":\"Rom\",\"recursive\":true,\"hashPolicy\":\"Sha256\",\"inspectArchives\":false,\"maxConcurrency\":1}" \
      "$BASE/libraries")"
    library_id="$(printf "%s" "$created" | jq -r .id)"
    curl -fsS -X POST -H "$auth" "$BASE/libraries/$library_id/verify" | \
      jq -e ".verification.available and .verification.readable and .verification.isReadOnly" >/dev/null
    scan_id="$(curl -fsS -X POST -H "$auth" -H "Content-Type: application/json" \
      -d "{\"mode\":\"Integrity\"}" "$BASE/libraries/$library_id/scans" | jq -r .id)"
    deadline=$(( $(date +%s) + 180 ))
    while :; do
      scan="$(curl -fsS -H "$auth" "$BASE/scans/$scan_id")"
      state="$(printf "%s" "$scan" | jq -r .state)"
      [ "$state" != "Failed" ] || { printf "%s\n" "$scan" >&2; exit 4; }
      [ "$state" = "Completed" ] && break
      [ "$(date +%s)" -lt "$deadline" ] || { echo "PS2 qualification scan timed out" >&2; exit 4; }
      sleep 2
    done
    game_id="$(curl -fsS -G -H "$auth" --data-urlencode "q=PS2 Fixture" "$BASE/games" | jq -r ".items[0].id // empty")"
    [ -n "$game_id" ] || { echo "PS2 qualification game was not materialized" >&2; exit 5; }
    printf "%s" "$game_id"
  ')"

[ -n "$game_id" ] || { echo "PS2 qualification did not return a game id" >&2; exit 5; }

# Play!.js needs crossOriginIsolated, which Chromium grants only to trustworthy origins. Sharing the
# candidate's network namespace lets the browser reach it as http://127.0.0.1, a trustworthy origin,
# without TLS or insecure-origin flags.
docker run --rm --network "container:$app" \
  -e "PLAYWRIGHT_BASE_URL=http://127.0.0.1:8734" \
  -e "LUDARIUM_ADMIN_TOKEN=$admin_token" \
  -e "BROWSERPLAY_GAME_ID=$game_id" \
  -e "BROWSERPLAY_BYTES=$expected_ps2_bytes" \
  "$browser_image"

# Recheck the source mount after the real browser session: qualification must not have mutated it.
docker inspect "$app" --format '{{range .Mounts}}{{if eq .Destination "/library/ps2-fixture"}}{{.RW}}{{end}}{{end}}' | grep -Fx false >/dev/null
printf 'Play!.js qualification passed image=%s game=%s fixture_sha256=%s\n' "$image" "$game_id" "$expected_ps2_sha"
