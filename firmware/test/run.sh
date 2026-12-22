#!/bin/sh
# Board tests on a PC: sh firmware/test/run.sh [case]
here=$(cd "$(dirname "$0")" && pwd)
tmp=$(mktemp -d) || exit 1
trap 'rm -rf "$tmp"' EXIT
cp "$here/../lamp_hub/ota_secret.h.example" "$tmp/ota_secret.h"   # the owner's own ota_secret.h, if there, is found first
export REPO="$here/../.." ASAN_OPTIONS=detect_leaks=0
fail=0

if [ -z "$1" ] || [ "$1" = access_test ]; then
  if g++ -std=c++17 -Wall -I"$here" -I"$here/host" -I"$here/../lamp_hub" "$here/access_test.cpp" -o "$tmp/access" && out=$("$tmp/access"); then echo "ok access_test"
  else echo "FAIL access_test $out"; fail=1; fi
  [ "$1" = access_test ] && exit $fail
fi

g++ -std=c++17 -Wall -O1 -fsanitize=address,undefined -fno-sanitize-recover=all -I"$here/host" -I"$tmp" -I"$here/../lamp_hub" "$here/spec_board.cpp" -o "$tmp/board" || { echo "FAIL build"; exit 1; }
# one process per case, so every case starts from a freshly powered board; they run side by side
cases=${1:-$("$tmp/board" --list)}
for c in $cases; do
  { "$tmp/board" "$c" >"$tmp/$c.out" 2>"$tmp/$c.err" || touch "$tmp/$c.bad"; } &
done
wait
for c in $cases; do
  out=$(grep -E '^(ok|FAIL) ' "$tmp/$c.out")
  if [ -e "$tmp/$c.bad" ]; then fail=1; case $out in FAIL*) ;; *) out="FAIL $c 0 crashed: $(grep -m1 -E 'runtime error|ERROR' "$tmp/$c.err")";; esac; fi
  echo "$out"
done
exit $fail
