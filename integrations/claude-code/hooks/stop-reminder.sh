#!/usr/bin/env bash
# ContextColony Stop hook for Claude Code.
#
# Default mode ("notify"): shows a non-blocking reminder to the user via systemMessage. Claude stops normally.
#
# Optional mode ("nudge", set CONTEXTCOLONY_STOP_MODE=nudge): asks Claude ONCE per session to call
# submit_task_learning before finishing. It never blocks when stop_hook_active is true (Claude Code is
# already continuing because of a stop hook) and never more than once per session, so it cannot loop.
#
# This hook must never break a session: every failure path exits 0.
set -euo pipefail
trap 'exit 0' ERR

input="$(cat 2>/dev/null || true)"
mode="${CONTEXTCOLONY_STOP_MODE:-notify}"
message="Reminder: if this task produced reusable knowledge, ask Claude to call submit_task_learning (and submit_knowledge_feedback) so ContextColony can share it."

json_field() {
  # json_field <name>: best-effort extraction of a top-level scalar from the hook input.
  if command -v jq >/dev/null 2>&1; then
    printf '%s' "$input" | jq -r --arg f "$1" '.[$f] // empty' 2>/dev/null || true
  else
    printf '%s' "$input" | tr -d '\n' | sed -n "s/.*\"$1\"[[:space:]]*:[[:space:]]*\"\{0,1\}\([^\",}]*\).*/\1/p" || true
  fi
}

if [[ "$mode" == "nudge" ]]; then
  active="$(json_field stop_hook_active)"
  session="$(json_field session_id)"
  session="${session//[^A-Za-z0-9_-]/}"
  marker="${TMPDIR:-/tmp}/contextcolony-stop-${session:-unknown}"
  if [[ "$active" != "true" && -n "$session" && ! -e "$marker" ]]; then
    : >"$marker" 2>/dev/null || true
    printf '%s\n' '{"decision":"block","reason":"Before finishing: if this task produced knowledge useful to future engineers or agents (decisions, gotchas, business rules, fixes), call the ContextColony submit_task_learning tool with a summary and evidence file paths, and submit_knowledge_feedback for entries that helped or misled you. If nothing is worth recording, simply finish."}'
    exit 0
  fi
  exit 0
fi

printf '{"systemMessage":"%s"}\n' "$message"
exit 0
