#!/usr/bin/env bash
# ZFS snapshots of the data datasets (doc 09 §4): nightly, keep 14 daily and 6 monthly; optionally `zfs send` them
# to a backup pool. Run as root where the datasets live (the Proxmox host or the VM), e.g. from a systemd timer:
#   zfs-snapshot.sh tank/talent-reservoir/garage [backup/talent-reservoir/garage]
set -euo pipefail
dataset="${1:?usage: zfs-snapshot.sh DATASET [TARGET_DATASET]}"
target="${2:-}"
prefix="tr"
today="$(date -u +%Y-%m-%d)"
snap="$dataset@$prefix-$today"
zfs list -H -o name "$snap" >/dev/null 2>&1 || zfs snapshot "$snap"

# Retention: the 14 newest, plus the first snapshot of each of the 6 newest months.
mapfile -t snaps < <(zfs list -H -t snapshot -o name -s creation -d 1 "$dataset" | grep "@$prefix-")
declare -A keep=()
for s in "${snaps[@]: -14}"; do keep["$s"]=1; done
declare -A first_of_month=()
for s in "${snaps[@]}"; do m="${s##*@$prefix-}"; m="${m:0:7}"; [[ -n "${first_of_month[$m]:-}" ]] || first_of_month[$m]="$s"; done
for m in $(printf '%s\n' "${!first_of_month[@]}" | sort | tail -6); do keep["${first_of_month[$m]}"]=1; done
for s in "${snaps[@]}"; do
  [[ -n "${keep["$s"]:-}" ]] && continue
  zfs destroy "$s"; echo "destroyed $s"
done

if [[ -n "$target" ]]; then
  last="$(zfs list -H -t snapshot -o name -s creation -d 1 "$target" 2>/dev/null | grep "@$prefix-" | tail -1 || true)"
  if [[ -n "$last" && "${last##*@}" != "${snap##*@}" ]]; then
    zfs send -i "$dataset@${last##*@}" "$snap" | zfs receive -F "$target"
  elif [[ -z "$last" ]]; then
    zfs send "$snap" | zfs receive -F "$target"
  fi
  echo "sent $snap to $target"
fi
