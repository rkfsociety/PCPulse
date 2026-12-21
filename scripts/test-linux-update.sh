#!/usr/bin/env bash
set -euo pipefail
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
export XDG_DATA_HOME="$work/data"
mkdir -p "$work/source" "$work/install path"
printf '#!/usr/bin/env bash\nexit 0\n' > "$work/source/PCPulse"
printf 'icon' > "$work/source/PCPulse.png"
cp "$root/scripts/install-linux.sh" "$work/source/install.sh"
bash "$work/source/install.sh" --dir "$work/install path"
target="$work/install path/PCPulse"
grep -q 'mode=installed' "$work/install path/pcpulse-install.ini"
test -f "$XDG_DATA_HOME/applications/pcpulse.desktop"
printf 'user data' > "$work/install path/user-data"

mkdir "$work/package"
printf '#!/usr/bin/env bash\nexit 1\n' > "$work/package/PCPulse"
tar -czf "$work/bad.tar.gz" -C "$work/package" PCPulse
original="$(sha256sum "$target")"
if bash "$root/scripts/apply-update.sh" 2147483647 "$work/bad.tar.gz" "$work/install path" "$work/log"; then
  echo 'Expected startup failure' >&2; exit 1
fi
test "$(sha256sum "$target")" = "$original"
test ! -e "$target.pending"
test "$(cat "$work/install path/user-data")" = 'user data'

printf '#!/usr/bin/env bash\nprintf "%%s" "$2" > "$0.healthy"\nsleep 2\n' > "$work/package/PCPulse"
tar -czf "$work/good.tar.gz" -C "$work/package" PCPulse
bash "$root/scripts/apply-update.sh" 2147483647 "$work/good.tar.gz" "$work/install path" "$work/log"
test ! -e "$target.pending"
test ! -e "$target.previous"
test "$(cat "$work/install path/user-data")" = 'user data'

cp "$work/source/PCPulse" "$target.previous"
printf interrupted > "$target.pending"
bash "$root/scripts/apply-update.sh" 0 '' "$work/install path" "$work/log" recover
test ! -e "$target.pending"
echo 'Linux update tests passed.'
