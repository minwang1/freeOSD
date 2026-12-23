#!/usr/bin/env bash
# Generates categorized release notes for a freeOSD release.
#
# Usage: generate-release-notes.sh <version> <previous-tag-or-empty> <repo> <output-file>
#
# Commits between <previous-tag> (exclusive) and HEAD are grouped by their
# conventional-commit prefix, followed by download instructions for the two
# Windows x64 archives produced by the release workflow.
set -euo pipefail

version="${1:?version is required}"
previous_tag="${2:-}"
repo="${3:?repo (owner/name) is required}"
output="${4:?output file is required}"

tag="v${version}"
range="${previous_tag:+${previous_tag}..}HEAD"

declare -A titles=(
  [feat]="New features"
  [fix]="Fixes"
  [refactor]="Refactoring"
  [docs]="Documentation"
  [test]="Tests"
  [build]="Build"
  [chore]="Chores"
  [other]="Other changes"
)
order=(feat fix refactor docs test build chore other)

tmpdir="$(mktemp -d)"
trap 'rm -rf "$tmpdir"' EXIT
for key in "${order[@]}"; do
  : > "$tmpdir/$key"
done

while IFS='|' read -r full short subject; do
  [[ -z "${subject:-}" ]] && continue
  # The automated version bump commit is not a user-facing change.
  [[ "$subject" =~ ^chore\(release\): ]] && continue
  prefix=""
  if [[ "$subject" =~ ^([a-zA-Z]+)(\([^\)]*\))?!?: ]]; then
    prefix="$(printf '%s' "${BASH_REMATCH[1]}" | tr '[:upper:]' '[:lower:]')"
  fi
  if [[ -n "$prefix" && -n "${titles[$prefix]:-}" ]]; then
    key="$prefix"
  else
    key="other"
  fi
  printf -- '- %s ([%s](https://github.com/%s/commit/%s))\n' \
    "$subject" "$short" "$repo" "$full" >> "$tmpdir/$key"
done < <(git log --no-merges --reverse --format='%H|%h|%s' "$range")

{
  echo "## Download"
  echo
  echo "| Asset | Contents | Requirement |"
  echo "|---|---|---|"
  echo "| \`freeOSD-win-x64-native-aot-${tag}.zip\` | Self-contained Native AOT application; \`.pdb\` debug symbols are excluded | Windows x64; no separate .NET Runtime installation required |"
  echo "| \`freeOSD-win-x64-framework-dependent-${tag}.zip\` | Framework-dependent publish output; \`.pdb\` debug symbols are excluded | Windows x64; a compatible .NET 10 Runtime must be installed |"
  echo
  echo "Download and extract the archive, then run \`freeOSD.exe\`. On first use, enable DDC/CI in the monitor's menu and rescan in freeOSD."
  echo
  echo "## What's changed"
  echo

  has_changes=false
  for key in "${order[@]}"; do
    if [[ -s "$tmpdir/$key" ]]; then
      has_changes=true
      echo "### ${titles[$key]}"
      echo
      cat "$tmpdir/$key"
      echo
    fi
  done
  if [[ "$has_changes" == false ]]; then
    echo "No user-facing changes."
    echo
  fi

  if [[ -n "$previous_tag" ]]; then
    echo "**Full changelog**: https://github.com/${repo}/compare/${previous_tag}...${tag}"
  else
    echo "**Full changelog**: https://github.com/${repo}/commits/${tag}"
  fi
} > "$output"
