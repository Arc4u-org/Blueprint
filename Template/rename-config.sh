#!/usr/bin/env bash
# Renames the config model of the template packs next to this script.
#
# The config Id appears in three places, and this script changes all of them:
#   - file names:   appsettings.<Env>.<Id>.json, appsettings.<Env>.<Id>.<Sts>.json, ...
#   - config.json:  "Id" and "Company"
#   - Deploy.txt:   the -c <Id> argument of arc4u.licmanager
#
# Usage:
#   ./rename-config.sh [options] <NewId>
#
# Options:
#   --from <OldId>      Current Id. Default: the Id read from config.json (required when it holds several configs).
#   --company <Name>    Value for "Company". Default: <NewId>.
#   -n, --dry-run       Show what would change, change nothing.
#   -h, --help          Show this help.
#
# Example:
#   ./rename-config.sh Acme
#   ./rename-config.sh --company AcmeCorp Acme
set -euo pipefail

usage() { sed -n '2,/^set -euo/{/^set -euo/d;s/^# \{0,1\}//;p;}' "$0"; }
die() { echo "error: $*" >&2; exit 1; }

from="" company="" dry_run=0 new_id=""
while [[ $# -gt 0 ]]; do
  case "$1" in
    --from)    [[ $# -ge 2 ]] || die "--from needs a value"; from="$2"; shift 2 ;;
    --company) [[ $# -ge 2 ]] || die "--company needs a value"; company="$2"; shift 2 ;;
    -n|--dry-run) dry_run=1; shift ;;
    -h|--help) usage; exit 0 ;;
    -*) die "unknown option: $1" ;;
    *) [[ -z "$new_id" ]] || die "only one new Id expected"; new_id="$1"; shift ;;
  esac
done

[[ -n "$new_id" ]] || { usage; exit 1; }
company="${company:-$new_id}"

# A dot would add a segment to the file names, which the generator splits on.
valid='^[A-Za-z][A-Za-z0-9_]*$'
[[ "$new_id" =~ $valid ]]  || die "invalid Id '$new_id': use letters, digits and _ only, starting with a letter"
[[ "$company" =~ $valid ]] || die "invalid company '$company': use letters, digits and _ only, starting with a letter"

root="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
packs=()
for cfg in "$root"/*/config.json; do
  [[ -f "$cfg" ]] && packs+=("$(dirname "$cfg")")
done
[[ ${#packs[@]} -gt 0 ]] || die "no template pack (folder with a config.json) found in $root"

# Find the current Id.
if [[ -z "$from" ]]; then
  ids="$(sed -n 's/^[[:space:]]*"Id"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "${packs[@]/%//config.json}" | sort -u)"
  count="$(printf '%s\n' "$ids" | grep -c . || true)"
  [[ "$count" -eq 1 ]] || die "found $count config Ids ($(echo $ids)); pass the one to rename with --from"
  from="$ids"
fi
[[ "$from" != "$new_id" ]] || die "the config is already named '$new_id'"

# Replace in place with perl: same behavior on macOS, Linux and Git Bash, and keeps BOMs and line endings.
replace() { # file, perl expression
  if [[ $dry_run -eq 1 ]]; then
    echo "  would edit: ${1#$root/}"
  else
    FROM="$from" TO="$new_id" COMPANY="$company" perl -pi -e "$2" "$1"
  fi
}

echo "Renaming config '$from' to '$new_id' (Company: '$company')"
[[ $dry_run -eq 1 ]] && echo "(dry run: nothing is changed)"

for pack in "${packs[@]}"; do
  echo "Pack ${pack#$root/}:"

  # 1. File names: every file with a name segment equal to the old Id.
  renamed=0
  while IFS= read -r -d '' file; do
    dir="$(dirname "$file")" name="$(basename "$file")"
    new_name="$(FROM="$from" TO="$new_id" perl -e '
      my @s = split /\./, $ARGV[0], -1;
      print join ".", map { $_ eq $ENV{FROM} ? $ENV{TO} : $_ } @s;' "$name")"
    [[ "$new_name" != "$name" ]] || continue
    [[ ! -e "$dir/$new_name" ]] || die "${dir#$root/}/$new_name already exists"
    if [[ $dry_run -eq 0 ]]; then mv "$file" "$dir/$new_name"; fi
    echo "  ${file#$root/} -> $new_name"
    renamed=$((renamed + 1))
  done < <(find "$pack" -type f -name "*.$from.*" -print0)
  echo "  $renamed file(s) renamed"

  # 2. config.json: Id and Company of the renamed config only.
  cfg="$pack/config.json"
  grep -q "\"Id\"[[:space:]]*:[[:space:]]*\"$from\"" "$cfg" || die "no config with Id '$from' in ${cfg#$root/}"
  replace "$cfg" '
    if (/"Id"\s*:\s*"\Q$ENV{FROM}\E"/) { $in = 1; s/("Id"\s*:\s*")\Q$ENV{FROM}\E"/$1$ENV{TO}"/ }
    elsif (/"Id"\s*:/) { $in = 0 }
    s/("Company"\s*:\s*")[^"]*"/$1$ENV{COMPANY}"/ if /"Company"\s*:/ && $in && !$done++;'
done

# 3. Deploy.txt: the -c argument.
deploy="$root/Deploy.txt"
if [[ -f "$deploy" ]]; then
  echo "Deploy.txt:"
  replace "$deploy" 's/(\s-c\s+)\Q$ENV{FROM}\E(?=\s|$)/$1$ENV{TO}/g'
fi

# Anything left is worth a look: the old name may also be part of a host, a namespace or a comment.
if [[ $dry_run -eq 0 ]]; then
  left="$(grep -rIlw --exclude=rename-config.sh --exclude=Rename-Config.ps1 -- "$from" "$root" || true)"
  if [[ -n "$left" ]]; then
    echo "warning: '$from' still appears in:"
    echo "$left" | sed "s|^$root/|  |"
  fi
fi
echo "Done."
