#!/usr/bin/env sh
# 벤치마크용 GitHub 공개 GraphQL 스키마를 bench/data 에 받습니다.
set -eu
cd "$(dirname "$0")/.."
mkdir -p bench/data
curl -fsSL -o bench/data/github.graphql https://raw.githubusercontent.com/octokit/graphql-schema/main/schema.graphql
wc -c bench/data/github.graphql
