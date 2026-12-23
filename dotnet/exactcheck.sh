#!/usr/bin/env bash
# Exactness check: speed-ups must not change results. Dumps the same queries through the fast paths and
# through the reference paths, and diffs them with `DocSearch compare` (ties may reorder; totals, scores and
# facet counts must match):
#   ranking   pruned vs DOCSEARCH_NOPRUNE=1 (every candidate scored), typo tolerance off and on
#   facets    top values without counting every value vs DOCSEARCH_NOTOPFACETS=1 (count every value),
#             and the totals and counts of the ranked pass vs --exhaustive (no fast path, no pruning)
#
#   dotnet/exactcheck.sh [index] [queries...]     default: data/index_facets, data/queries.txt data/hard.txt
#
# Uses dotnet/publish (build it first). Each dump opens the index once: on English Wikipedia (~30s and
# ~7 GB per open) give it a short query file. Exit code 1 when anything differs.
set -u
cd "$(dirname "$0")/.."
B=dotnet/publish/DocSearch.exe; [ -f "$B" ] || B=dotnet/publish/DocSearch
IX=${1:-data/index_facets}
shift || true
QS=("$@")
[ ${#QS[@]} -eq 0 ] && QS=(data/queries.txt data/hard.txt)
OUT=$(mktemp -d)
trap 'rm -rf "$OUT"' EXIT
cat "${QS[@]}" > "$OUT/q.txt"
FACETS=(--facets "type:15,category:20,occupation:20,country:20,born,population")
fail=0

check() { # diff the last two dumps (a, b) under a heading
  local name=$1
  echo "== $name"
  if ! "$B" compare "$OUT/a.jsonl" "$OUT/b.jsonl"; then fail=1; fi
}

"$B" dump "$IX" "$OUT/q.txt" "$OUT/a.jsonl" > /dev/null
DOCSEARCH_NOPRUNE=1 "$B" dump "$IX" "$OUT/q.txt" "$OUT/b.jsonl" > /dev/null
check "ranking: pruned vs unpruned"

"$B" dump "$IX" "$OUT/q.txt" "$OUT/a.jsonl" --fuzzy > /dev/null
DOCSEARCH_NOPRUNE=1 "$B" dump "$IX" "$OUT/q.txt" "$OUT/b.jsonl" --fuzzy > /dev/null
check "ranking: pruned vs unpruned, typo tolerance on"

"$B" dump "$IX" "$OUT/q.txt" "$OUT/a.jsonl" "${FACETS[@]}" > /dev/null
DOCSEARCH_NOTOPFACETS=1 "$B" dump "$IX" "$OUT/q.txt" "$OUT/b.jsonl" "${FACETS[@]}" > /dev/null
check "facets: top values vs every value counted"

"$B" dump "$IX" "$OUT/q.txt" "$OUT/b.jsonl" --exhaustive "${FACETS[@]}" > /dev/null
echo "== facets and totals: fast vs exhaustive (hit order differs by design: exhaustive skips the title-match reorder)"
"$B" compare "$OUT/a.jsonl" "$OUT/b.jsonl" --any-path --counts-only || fail=1

[ $fail -eq 0 ] && echo "ALL EXACT" || echo "DIFFERENCES FOUND"
exit $fail
