#!/usr/bin/env bash
# Converts enwiki dump parts to JSONL as their downloads complete (size matches the server's).
# Usage: normalize_parts.sh <dump dir with sizes.txt> <out dir> <concurrent>
set -u
src=$1; out=$2; par=$3
B="$(dirname "$0")/publish/DocSearch.exe"; [ -f "$B" ] || B="${B%.exe}"
while :; do
  pending=0
  while read f size; do
    j="$out/${f%.bz2}.jsonl"
    [ -f "$j" ] && continue
    pending=1
    [ -f "$j.running" ] && continue
    have=$(stat -c %s "$src/$f" 2>/dev/null || echo 0)
    [ "$have" = "$size" ] || continue
    while [ "$(ls "$out"/*.running 2>/dev/null | wc -l)" -ge "$par" ]; do sleep 5; done
    touch "$j.running"
    ( "$B" normalize "$src/$f" "$j" > "$out/${f%.bz2}.log" 2>&1; rm -f "$j.running" ) &
  done < "$src/sizes.txt"
  [ "$pending" = 0 ] && break
  sleep 20
done
wait
echo "all parts converted"
