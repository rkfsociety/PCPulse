#!/usr/bin/env bash
set -euo pipefail

pid="${1:-}"
package="${2:-}"
target="${3:?Target directory required}/PCPulse"
log="${4:?Log path required}"
mode="${5:-apply}"
backup="$target.previous"
pending="$target.pending"
healthy="$target.healthy"
child=""
log_message() { mkdir -p -- "$(dirname -- "$log")"; printf '[%s] [updater] %s\n' "$(date -Is)" "$*" >> "$log"; }
restore_previous() {
  [[ -f "$backup" ]] || { log_message "Резервная копия отсутствует"; return 1; }
  cp -p -- "$backup" "$target.restore"
  mv -f -- "$target.restore" "$target"
  rm -f -- "$pending" "$healthy"
  log_message "Предыдущая версия восстановлена."
}
on_error() {
  local code=$?
  trap - ERR
  log_message "Ошибка обновления (код $code)." || true
  if [[ -f "$pending" ]]; then
    if [[ -n "$child" ]]; then kill "$child" 2>/dev/null || true; wait "$child" 2>/dev/null || true; fi
    if restore_previous; then nohup "$target" >/dev/null 2>&1 9>&- & fi
  fi
  exit "$code"
}
exec 9>"$target.update-lock"
flock -n 9 || { log_message "Обновление уже выполняется."; exit 1; }
if [[ "$mode" == recover ]]; then
  if [[ -f "$pending" ]]; then restore_previous; nohup "$target" >/dev/null 2>&1 9>&- & fi
  exit 0
fi
trap on_error ERR
[[ "$pid" =~ ^[0-9]+$ && "$pid" -gt 0 ]]
for ((i=0; i<300; i++)); do
  kill -0 "$pid" 2>/dev/null || break
  sleep 0.2
done
if kill -0 "$pid" 2>/dev/null; then log_message "PCPulse не завершился за 60 секунд."; exit 1; fi
[[ ! -e "$pending" && -f "$target" && -f "$package" ]]
# Extract only the expected executable. Archive paths and links are never written to disk.
entry="$(tar -tzf "$package" | grep -Ex '(\./)?PCPulse' )"
[[ "$entry" == PCPulse || "$entry" == ./PCPulse ]]
tar -xOzf "$package" -- "$entry" > "$target.new"
[[ -s "$target.new" ]]
chmod 755 "$target.new"
cp -p -- "$target" "$backup"
token="$(cat /proc/sys/kernel/random/uuid)"
printf '%s' "$token" > "$pending"
rm -f -- "$healthy"
mv -f -- "$target.new" "$target"
nohup "$target" --update-ack "$token" >/dev/null 2>&1 9>&- &
child=$!
for ((i=0; i<240; i++)); do
  kill -0 "$child" 2>/dev/null || { log_message "Новая версия завершилась."; false; }
  if [[ -f "$healthy" && "$(cat "$healthy")" == "$token" ]]; then
    rm -f -- "$pending" "$backup" "$healthy" "$package"
    log_message "Обновление успешно подтверждено."
    exit 0
  fi
  sleep 0.25
done
log_message "Новая версия не подтвердила запуск."
false
