#!/usr/bin/env bash
# Builds the three production images on the host from a release tag (infrastructure.md §4, §10).
#
#   infrastructure/deploy/build.sh v1.3.0
#
# Refuses a tag that does not match v*, a checkout that is not at the tag, and a dirty working
# tree. The images are built from `git archive` of the tag, so nothing outside the tag gets in.
# Each image is tagged with the version and the commit SHA: signora-api:v1.3.0, signora-api:<sha>.
set -euo pipefail

tag=${1:?usage: build.sh vX.Y.Z}
case "$tag" in v*) ;; *) echo "error: '$tag' is not a v* tag" >&2; exit 1 ;; esac

cd "$(git rev-parse --show-toplevel)"
git rev-parse -q --verify "refs/tags/$tag" >/dev/null || { echo "error: no tag '$tag' (git fetch --tags)" >&2; exit 1; }
commit=$(git rev-parse "$tag^{commit}")
[ "$(git rev-parse HEAD)" = "$commit" ] || { echo "error: HEAD is not at $tag (git checkout $tag)" >&2; exit 1; }
[ -z "$(git status --porcelain)" ] || { echo "error: working tree is not clean" >&2; exit 1; }

context=$(mktemp -d)
trap 'rm -rf "$context"' EXIT
git archive "$commit" | tar -x -C "$context"

for image in api worker migrate; do
  docker build "$context" \
    --file "$context/infrastructure/docker/$image.Dockerfile" \
    --label "org.opencontainers.image.version=$tag" \
    --label "org.opencontainers.image.revision=$commit" \
    --tag "signora-$image:$tag" \
    --tag "signora-$image:${commit:0:12}"
done

echo "built signora-{api,worker,migrate}:$tag (${commit:0:12}); set SIGNORA_VERSION=$tag in .env, then: docker compose up -d"
