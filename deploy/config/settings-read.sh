#!/usr/bin/env bash
#
# Shared settings-file readers (ticket #132): one shape for "read one key from
# deploy/config/settings.json (comment-tolerant), empty when absent". Sourced by the
# scripts that consume single settings keys:
#   source deploy/config/settings-read.sh
#   value="$(setting_str Key)"      # string keys ("…")
#   value="$(setting_int Key)"      # integer keys (123)
# The caller fails closed on an empty value (every key is explicit — nothing defaults).
#
# Shellcheck note: the sed expressions interpolate the key name only — callers pass
# literal key identifiers, never untrusted input.
#
SETTINGS_FILE="${SETTINGS_FILE:-deploy/config/settings.json}"

setting_str() {   # setting_str <Key> — the first `"Key": "…"` string value in the file
  sed -n "s/^[[:space:]]*\"$1\"[[:space:]]*:[[:space:]]*\"\\([^\"]*\\)\".*/\\1/p" "$SETTINGS_FILE" | head -n1
}

setting_int() {   # setting_int <Key> — the first `"Key": 123` integer value in the file
  sed -n "s/^[[:space:]]*\"$1\"[[:space:]]*:[[:space:]]*\\([0-9][0-9]*\\).*/\\1/p" "$SETTINGS_FILE" | head -n1
}

# require_setting <Key> <value> — the caller's fail-closed check, one message shape
require_setting() {   # require_setting <Section:Key> <value>
  local key="$1" value="$2"
  if [ -z "$value" ]; then
    echo "$key is missing or empty in $SETTINGS_FILE" >&2
    exit 1
  fi
}
