#!/usr/bin/env sh
# graphdiff(Native AOT·JIT)와 graphql-inspector 의 CLI 전체 실행 시간을 hyperfine 으로 비교합니다.
# 필요: .NET SDK 11, node/npm, hyperfine, bench/data/github.graphql(scripts/fetch-bench-data.sh)
set -eu
cd "$(dirname "$0")/.."
ROOT=$(pwd)
OUT=${TMPDIR:-/tmp}/graphdiff-compare
RID=$(dotnet --info | awk '/RID:/ { print $2; exit }')
mkdir -p "$OUT"

dotnet run -c Release --project bench/GraphDiff.Bench -- dump "$OUT/data"
dotnet build -c Release src/GraphDiff.Cli >/dev/null
dotnet publish src/GraphDiff.Cli -c Release -r "$RID" -p:PublishAot=true -o "$OUT/aot" >/dev/null
if [ ! -x "$OUT/inspector/node_modules/.bin/graphql-inspector" ]; then
  mkdir -p "$OUT/inspector"
  (cd "$OUT/inspector" && npm init -y >/dev/null && npm i --silent --no-fund --no-audit @graphql-inspector/cli graphql)
fi

D=$OUT/data
hyperfine -N -i -w 3 -r 20 \
  -n "graphdiff (Native AOT)" "$OUT/aot/graphdiff schema $D/github.graphql $D/github-new.graphql --no-color" \
  -n "graphdiff (JIT)" "$ROOT/src/GraphDiff.Cli/bin/Release/net11.0/graphdiff schema $D/github.graphql $D/github-new.graphql --no-color" \
  -n "graphql-inspector" "$OUT/inspector/node_modules/.bin/graphql-inspector diff $D/github.graphql $D/github-new.graphql"
