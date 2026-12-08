#!/bin/sh
set -eu

repo="$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)"
version="$(tr -d '\r\n' < "$repo/VERSION")"

printf '%s' "$version" | grep -Eq '^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$' || {
  echo "VERSION is not a semantic version" >&2
  exit 1
}

require_literal() {
  file="$1"
  grep -F "$version" "$repo/$file" >/dev/null || {
    echo "$file does not reference release $version" >&2
    exit 1
  }
}

# Executable deployment surfaces are intentionally pinned to the exact release. Human runbooks use
# VERSION dynamically so their examples cannot become stale on every RC bump.
for file in \
  CHANGELOG.md \
  deploy/compose.yml \
  deploy/ludarium-unraid.xml \
  deploy/unraid/my-Ludarium.xml
do
  require_literal "$file"
done

grep -F 'release="$(tr -d' "$repo/deploy/README.md" >/dev/null || {
  echo "deploy/README.md does not derive operator examples from VERSION" >&2
  exit 1
}
grep -F '../VERSION' "$repo/deploy/README.md" >/dev/null || {
  echo "deploy/README.md does not read the repository VERSION file" >&2
  exit 1
}
grep -F 'default_release="$(tr -d' "$repo/deploy/run-security-gates.sh" >/dev/null || {
  echo "run-security-gates.sh does not derive its default image tag from VERSION" >&2
  exit 1
}

grep -F 'ReadAllText('"'"'$(MSBuildThisFileDirectory)VERSION'"'"')' "$repo/Directory.Build.props" >/dev/null || {
  echo "Directory.Build.props does not derive the assembly version from VERSION" >&2
  exit 1
}
for dockerfile in Dockerfile Dockerfile.unraid
do
  grep -E '^COPY .*VERSION.*Directory.Build.props|^COPY .*Directory.Build.props.*VERSION' "$repo/$dockerfile" >/dev/null || {
    echo "$dockerfile does not copy VERSION into the build context" >&2
    exit 1
  }
done
grep -RFq --include='*.cs' 'ReleaseIdentity.Version' "$repo/src/Ludarium.Api" || { echo "the API does not report ReleaseIdentity.Version" >&2; exit 1; }
grep -F 'release_identity="$(tr' "$repo/deploy/run-candidate-gate.sh" >/dev/null

if grep -R -n -E --include='*.cs' '0\.4\.[0-9]+-rc\.[0-9]+' \
  "$repo/src/Ludarium.Api" "$repo/src/Ludarium.Application" "$repo/src/Ludarium.Infrastructure" |
  grep -v -F "$version"; then
  echo "A runtime release identifier bypasses ReleaseIdentity" >&2
  exit 1
fi

printf 'release identity verified: %s\n' "$version"
